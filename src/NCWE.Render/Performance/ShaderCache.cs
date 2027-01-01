// SPDX-License-Identifier: GPL-3.0-only
// Compiled shaders kept between renderers and between runs.
// Every D3DRenderer compiles its HLSL in its constructor, on the thread that creates it. Measured on
// this machine with D3DRenderer.ForComposition: 3.2 to 4.4 s for the 1.0.0 original and 9.7 to
// 13.2 s with every shader of this build. Studio makes a second renderer for the Add tab's thumbnails, and
// the prefab pictures and previews make more, so the first picture froze the window for
// the length of a full compile, and so did every launch. The renderers call
// ShaderCache.Compile in place of Vortice's Compiler.Compile: the result is kept
// by the hash of the source, entry point and profile, in memory for the next renderer and in
// Cache\Shaders-v1 in the state folder for the next run. A changed shader has a new hash, so
// no entry is ever stale. A file that is not whole bytecode is compiled again and replaced.
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Vortice.D3DCompiler;
using NCWE.Core;

namespace NCWE.Render;

public static class ShaderCache
{
	private static readonly string Folder = StudioState.Cache("Shaders-v1");

	private static readonly ConcurrentDictionary<string, byte[]> Memory = new ConcurrentDictionary<string, byte[]>();

	private static readonly TimeSpan KeepFor = TimeSpan.FromDays(21);

	private static int _pruned;

	private static int _compiled;

	private static int _fromDisk;

	// Same signature and result as Vortice's Compiler.Compile(source, entry, sourceName, profile).
	public static ReadOnlyMemory<byte> Compile(string source, string entryPoint, string sourceName, string profile)
	{
		string key = Key(source, entryPoint, profile);
		if (Memory.TryGetValue(key, out byte[]? known))
		{
			return known;
		}
		string file = Path.Combine(Folder, key + ".cso");
		byte[]? stored = Read(file);
		if (stored != null)
		{
			Memory[key] = stored;
			int count = System.Threading.Interlocked.Increment(ref _fromDisk);
			if (count == 1)
			{
				StudioLog.Debug("shader-cache", $"first shader of this run read from {Folder}");
			}
			return stored;
		}
		var watch = System.Diagnostics.Stopwatch.StartNew();
		byte[] bytecode = Compiler.Compile(source, entryPoint, sourceName, profile).ToArray();
		Memory[key] = bytecode;
		Write(file, bytecode);
		int compiled = System.Threading.Interlocked.Increment(ref _compiled);
		if (watch.ElapsedMilliseconds >= 250)
		{
			StudioLog.Debug("shader-cache", $"{sourceName} {entryPoint} {profile}: compiled in {watch.ElapsedMilliseconds} ms ({compiled} compiled this run)");
		}
		return bytecode;
	}

	// The entry points of one source, compiled side by side: the material stages take up to a minute each the first time, one after
	// the other several. One that fails is left to Compile, which reports it.
	public static void Warm(string source, string sourceName, string profile, params string[] entryPoints)
	{
		System.Threading.Tasks.Parallel.ForEach(entryPoints, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 6) }, entry =>
		{
			try
			{
				Compile(source, entry, sourceName, profile);
			}
			catch (Exception)
			{
			}
		});
	}

	private static string Key(string source, string entryPoint, string profile)
	{
		byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(source + "\0" + entryPoint + "\0" + profile));
		return Convert.ToHexString(hash, 0, 16);
	}

	// Whole DXBC bytecode only: the magic, and the total size the header declares equal to the file's.
	private static byte[]? Read(string file)
	{
		try
		{
			PruneOnce();
			if (!File.Exists(file))
			{
				return null;
			}
			byte[] bytes = File.ReadAllBytes(file);
			if (bytes.Length < 32 || bytes[0] != (byte)'D' || bytes[1] != (byte)'X' || bytes[2] != (byte)'B' || bytes[3] != (byte)'C' || BitConverter.ToUInt32(bytes, 24) != (uint)bytes.Length)
			{
				StudioLog.Warn("shader-cache", $"{Path.GetFileName(file)} is not whole bytecode: compiled again");
				return null;
			}
			File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
			return bytes;
		}
		catch (Exception ex)
		{
			StudioLog.Warn("shader-cache", $"{Path.GetFileName(file)} not read, compiled again: {ex.GetType().Name}: {ex.Message}");
			return null;
		}
	}

	private static void Write(string file, byte[] bytecode)
	{
		try
		{
			System.IO.Directory.CreateDirectory(Folder);
			string temp = file + "." + Environment.ProcessId + "." + Environment.CurrentManagedThreadId + ".tmp";
			File.WriteAllBytes(temp, bytecode);
			File.Move(temp, file, overwrite: true);
		}
		catch (Exception ex)
		{
			StudioLog.Warn("shader-cache", $"{Path.GetFileName(file)} not written: {ex.GetType().Name}: {ex.Message}");
		}
	}

	// Files a shader edit left behind: dropped once their last use is older than KeepFor.
	private static void PruneOnce()
	{
		if (System.Threading.Interlocked.Exchange(ref _pruned, 1) == 1 || !System.IO.Directory.Exists(Folder))
		{
			return;
		}
		int removed = 0;
		foreach (string file in System.IO.Directory.EnumerateFiles(Folder, "*.cso"))
		{
			try
			{
				if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > KeepFor)
				{
					File.Delete(file);
					removed++;
				}
			}
			catch (IOException)
			{
				// In use by another Studio: left for its next run.
			}
		}
		if (removed > 0)
		{
			StudioLog.Info("shader-cache", $"{removed} unused compiled shader(s) older than {KeepFor.TotalDays:0} days removed");
		}
	}
}
