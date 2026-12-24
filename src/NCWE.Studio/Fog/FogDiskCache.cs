// SPDX-License-Identifier: GPL-3.0-only
// The fog values read from the game's sectors, kept on disk.
// Reading a sector's fog nodes means parsing the whole streaming sector (up to about 1 MB, up to
// 2 s of one core). Done at every launch, that work ran while Studio streamed its own sectors and
// the UI flickered. Each sector is now parsed once: its fog values go to
// Cache\Fog-v2.json in the state folder, read back at the next launch.
// The file names the game build it was read from (Cyberpunk2077.exe's product version and date):
// another build starts an empty cache. Deleting the file is safe.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Vector3 = System.Numerics.Vector3;
using NCWE.Core;
using NCWE.Formats;
using NCWE.Render;

namespace NCWE.Studio;

internal static class FogDiskCache
{
	public readonly record struct Entry(int Node, FogParams Params);

	private const string Part = "fog-cache";

	private const int FlushDelayMs = 3000;

	private static readonly string FilePath = StudioState.Moved(Path.Combine("Cache", "Fog-v2.json"), "local-patch-fog-v2.json");

	private static readonly object Gate = new object();

	private static Dictionary<ulong, Entry[]>? _sectors;

	private static string _game = "";

	private static bool _dirty;

	private static bool _flushScheduled;

	// The cached fog values of a sector, or null when it was never read. index: GameArchiveIndex.
	public static Entry[]? Get(object index, ulong sector)
	{
		lock (Gate)
		{
			EnsureLoaded(index);
			return _sectors!.TryGetValue(sector, out Entry[]? entries) ? entries : null;
		}
	}

	public static void Put(object index, ulong sector, Entry[] entries)
	{
		lock (Gate)
		{
			EnsureLoaded(index);
			_sectors![sector] = entries;
			_dirty = true;
			if (_flushScheduled)
			{
				return;
			}
			_flushScheduled = true;
		}
		Task.Delay(FlushDelayMs).ContinueWith(_ => Flush(), TaskScheduler.Default);
	}

	private static void EnsureLoaded(object index)
	{
		if (_sectors != null)
		{
			return;
		}
		_game = GameTag(index);
		_sectors = new Dictionary<ulong, Entry[]>();
		try
		{
			if (!File.Exists(FilePath))
			{
				return;
			}
			if (JsonNode.Parse(File.ReadAllText(FilePath)) is not JsonObject root)
			{
				StudioLog.Warn(Part, $"{FilePath}: not a JSON object, starting empty");
				return;
			}
			string game = root["game"]?.GetValue<string>() ?? "";
			if (game != _game)
			{
				StudioLog.Info(Part, $"cache made for game build \"{game}\", this one is \"{_game}\": starting empty");
				return;
			}
			_sectors = (root["sectors"] as JsonObject ?? new JsonObject())
				.ToDictionary(kv => ulong.Parse(kv.Key), kv => (kv.Value as JsonArray ?? new JsonArray()).Select(Decode).ToArray());
			StudioLog.Debug(Part, $"{_sectors.Count} sector(s) of fog values read from {FilePath}");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"{FilePath} not read, starting empty", ex);
			_sectors = new Dictionary<ulong, Entry[]>();
		}
	}

	private static void Flush()
	{
		try
		{
			string text;
			int count;
			lock (Gate)
			{
				_flushScheduled = false;
				if (!_dirty || _sectors == null)
				{
					return;
				}
				_dirty = false;
				count = _sectors.Count;
				var sectors = new JsonObject();
				_sectors.ToList().ForEach(kv => sectors[kv.Key.ToString()] = new JsonArray(kv.Value.Select(Encode).ToArray()));
				text = new JsonObject { ["game"] = _game, ["sectors"] = sectors }.ToJsonString();
			}
			Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
			string temp = FilePath + ".tmp";
			File.WriteAllText(temp, text);
			File.Move(temp, FilePath, overwrite: true);
			StudioLog.Debug(Part, $"{count} sector(s) of fog values written to {FilePath}");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"{FilePath} not written", ex);
		}
	}

	// [node, r, g, b, density, absolute, density falloff, blend falloff, ambient scale, visible, absorption, thins with height, priority]
	private static JsonNode Encode(Entry e)
	{
		FogParams p = e.Params;
		return new JsonArray(e.Node, p.Color.X, p.Color.Y, p.Color.Z, p.DensityFactor, p.Absolute ? 1 : 0, p.DensityFalloff, p.BlendFalloff, p.AmbientScale, p.Visible ? 1 : 0,
			p.Absorption, p.Thins ? 1 : 0, p.Priority);
	}

	private static Entry Decode(JsonNode? node)
	{
		JsonArray a = node as JsonArray ?? throw new FormatException("a fog entry is not an array");
		float F(int i) => a[i]!.GetValue<float>();
		return new Entry(a[0]!.GetValue<int>(), new FogParams(new Vector3(F(1), F(2), F(3)), F(4), F(5) != 0, F(6), F(7), F(8), F(9) != 0, F(10), F(11) != 0, (int)F(12)));
	}

	// The game build: Cyberpunk2077.exe's product version and write time, under GameArchiveIndex.GameDirectory.
	internal static string GameTag(object? index)
	{
		try
		{
			string? folder = (index as GameArchiveIndex)?.GameDirectory;
			string exe = Path.Combine(folder ?? "", "bin", "x64", "Cyberpunk2077.exe");
			if (folder == null || !File.Exists(exe))
			{
				StudioLog.Warn(Part, $"game executable not found ({exe}): the cache is not tied to a game build");
				return "unknown";
			}
			return $"{FileVersionInfo.GetVersionInfo(exe).ProductVersion}|{File.GetLastWriteTimeUtc(exe):O}";
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "game build not read", ex);
			return "unknown";
		}
	}
}
