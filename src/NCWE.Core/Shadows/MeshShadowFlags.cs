// SPDX-License-Identifier: GPL-3.0-only
// Each mesh's shadow flags, read.
// The game decides per node whether a mesh casts into
// the sun's map (castShadows) and the lamps' maps (castLocalShadows): Default, Always or Never. Default defers to the mesh file's
// cooked flags (castGlobalShadowsCachedInCook, castLocalShadowsCachedInCook) [inferred from the names]. Each chunk of the mesh
// draws in the scene, in the shadow maps or both (rendChunk.renderMask: MCF_RenderInScene 1, MCF_RenderInShadows 2).
// Studio keeps none of it: its preview makes every mesh cast. Read here, with no carrier and no render change:
// - Node flags: SectorReader.Convert calls MeshShadowCapture.Capture first, with the decoded sector.
//   Each placement's pair is read from its node, or from its entry for a cooked node (worldCookedMeshInnerNode: castShadows,
//   castLocalShadows; an instanced mesh entry keeps them as Unknown6 and Unknown7). Only the pairs that are not Default are
//   kept, by (sector, placement index), the placement index being the one in Studio's placement id
//   ("s:<sector hash>:<node>:<placement>:<instance>"). A sector Studio reads back from its snapshot cache skips Convert: what was
//   captured is kept on disk.
// - Mesh flags: by mesh hash, off the UI thread on this file's own read chain at below-normal priority, through the archive
//   index's own CR2W read. Asked for by the shadow maps for their casters (SunShadow.cs, ShadowMaps.cs) and
//   by a request for the meshes it lists: only meshes within shadow reach are read. Nothing runs on a timer.
// - Disk: Cache\MeshShadows-v2.json in the state folder, tagged with the game build (FogDiskCache.GameTag): another build
//   starts empty. Written once after a burst of reads. Studio converts most sectors in its cache worker, a second process
//   (NCWE.Studio.exe --cache-worker): the worker captures and writes, Studio takes the file again when it meets a sector it
//   lacks and the file changed (at most every 2 s), and each merges the other's entries before writing. Deleting the file is
//   safe: what is missing reads as "not read", and a placement not read keeps Studio's behaviour, it casts.
// S2: the sun's map leaves out the placements that do not cast into it (castShadows Never, or Default on a mesh not cooked to
// cast), the light cubes the ones that do not cast into theirs (castLocalShadows), and both leave out a part whose chunk lacks
// MCF_RenderInShadows. A placement or a mesh not read yet casts. Decisions are kept per placement until the flags change
// (Version), which also redraws the maps (ShadowStamp). The sky maps are unchanged. Key: effects.mesh_shadow_flags (default on).
// S3: effects.shadow_mesh_quality picks the level of detail the maps draw (ShadowMaps.cs ShadowMeshQuality).
// Request: view_settings {"check_mesh_shadows": {"list": <metres>}} lists the mesh placements around the camera with their
// node flags, mesh flags, chunk masks and the decisions (sun, local); {"count": <metres>} counts them by node type. The reply's
// effects.mesh_shadows gives what was read.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Vector3 = System.Numerics.Vector3;

namespace NCWE.Core;

public static class MeshShadowFlags
{
	public const string Part = "mesh-shadows";

	// A mesh's shadow flags and its chunks' lod and render masks (EMeshChunkFlags: 1 scene, 2 shadows).
	public sealed record MeshFlags(bool CastGlobal, bool CastLocal, bool IsShadowMesh, byte[] LodMasks, ushort[] RenderMasks);

	// Reads a mesh's flags by hash from the archive index (MeshShadowCapture.ReadMesh); set at startup.
	public static Func<object, ulong, MeshFlags?>? ReadMesh { get; set; }

	private const int FlushDelayMs = 3000;

	private static readonly string FilePath = StudioState.Moved(Path.Combine("Cache", "MeshShadows-v2.json"), "local-patch-meshshadow-v2.json");

	// Per sector hash, one byte per placement index: sun | local << 2 (0 Default, 1 Always, 2 Never), NoMesh for a node that
	// draws no mesh. Cooked meshes carry Always or Never, so a sparse table would hold nearly every placement anyway.
	public static readonly ConcurrentDictionary<ulong, byte[]> Sectors = new();

	public const byte NoMesh = 255;

	public static long _placementsKept;

	public static readonly ConcurrentDictionary<ulong, MeshFlags> Meshes = new();

	// The meshes read that hold a chunk drawn in shadows only (S4, ShadowOnlyChunks.cs): the scene looks each batch up here.
	public static readonly ConcurrentDictionary<ulong, MeshFlags> ShadowOnly = new();

	public static MeshFlags? ShadowOnlyFlags(ulong mesh) => !ShadowOnly.IsEmpty && ShadowOnly.TryGetValue(mesh, out MeshFlags? f) ? f : null;

	// Every mesh read goes through here: a shadow-only chunk puts the mesh in ShadowOnly and redraws the scene once.
	private static bool Keep(ulong mesh, MeshFlags flags)
	{
		bool added = Meshes.TryAdd(mesh, flags);
		if (!added)
		{
			Meshes[mesh] = flags;
		}
		if (Array.Exists(flags.RenderMasks, m => (m & 3) == 2) && ShadowOnly.TryAdd(mesh, flags))
		{
			StudioHooks.TouchRenderer?.Invoke();
		}
		return added;
	}

	private static readonly ConcurrentDictionary<ulong, bool> Requested = new();

	private static readonly ConcurrentQueue<ulong> Queue = new();

	private static int _reading, _pending, _loaded, _flushScheduled, _dirty;

	public static int _version;

	private static string _game = "";

	public static long CaptureTicks { get; set; }

	public static int SectorsCaptured { get; set; }

	public static int MeshesRead { get; private set; }

	public static double MeshReadMs { get; private set; }

	// Bumped when flags arrive (a sector captured, a batch of meshes read): the shadow maps redraw with them (SunShadow.cs).
	public static int Version => Volatile.Read(ref _version);

	public static int Pending => Volatile.Read(ref _pending);

	// The project's own meshes, by object id: the pair its node will carry, and the game mesh whose flags a Default defers to (an
	// edited or a dressed mesh is drawn under a key of its own).
	private static readonly ConcurrentDictionary<string, (int Sun, int Local, ulong Mesh)> Project = new(StringComparer.Ordinal);

	// Told as the project's objects are published: the copied node's, else Default.
	public static void SetProject(AuthoredPlacement item)
	{
		(int Sun, int Local) pair = item.Template is { } copied ? NodeFlags(copied.ObjectId) ?? default : default;
		Project[item.Id] = (pair.Sun, pair.Local, item.Mesh.Hash);
	}

	// The placement's node pair, by Studio's placement id: (sun, local), each 0 Default, 1 Always, 2 Never; null when its sector
	// was not captured.
	public static (int Sun, int Local)? NodeFlags(string id)
	{
		if (!TryParseId(id, out ulong sector, out int placement))
		{
			return null;
		}
		EnsureLoaded();
		if (!Sectors.TryGetValue(sector, out byte[]? pairs))
		{
			// Studio's cache worker (a second process) converts most sectors: what it captured reaches this one through the file.
			RefreshFromDisk();
			if (!Sectors.TryGetValue(sector, out pairs))
			{
				return null;
			}
		}
		byte code = placement >= 0 && placement < pairs.Length ? pairs[placement] : NoMesh;
		return code == NoMesh ? null : (code & 3, code >> 2 & 3);
	}

	// "s:<16 hex>:<node>:<placement>:<instance>" (NCWE.Core.SourceAnchor.ObjectId).
	internal static bool TryParseId(string id, out ulong sector, out int placement)
	{
		sector = 0;
		placement = -1;
		if (id.Length < 20 || id[0] != 's' || id[1] != ':' || id[18] != ':'
			|| !ulong.TryParse(id.AsSpan(2, 16), System.Globalization.NumberStyles.HexNumber, null, out sector))
		{
			return false;
		}
		ReadOnlySpan<char> rest = id.AsSpan(19);
		int a = rest.IndexOf(':');
		if (a < 0)
		{
			return false;
		}
		rest = rest[(a + 1)..];
		int b = rest.IndexOf(':');
		return int.TryParse(b < 0 ? rest : rest[..b], out placement);
	}

	// The mesh's flags, or null while not read: the read is asked for.
	public static MeshFlags? MeshFlagsOf(ulong mesh)
	{
		EnsureLoaded();
		if (Meshes.TryGetValue(mesh, out MeshFlags? flags))
		{
			return flags;
		}
		Request(mesh);
		return null;
	}

	// Whether the placement casts into the sun's map and into the lamps' maps. A pair or a mesh not read yet casts, as in Studio.
	public static (bool Sun, bool Local) Casts(string id, ulong mesh)
	{
		(int Sun, int Local)? node;
		if (Project.TryGetValue(id, out var own))
		{
			(node, mesh) = ((own.Sun, own.Local), own.Mesh);
		}
		else
		{
			node = NodeFlags(id);
		}
		if (node is not { } n)
		{
			return (true, true);
		}
		MeshFlags? m = n.Sun == 0 || n.Local == 0 ? MeshFlagsOf(mesh) : null;
		bool sun = n.Sun == 1 || (n.Sun == 0 && (m?.CastGlobal ?? true));
		bool local = n.Local == 1 || (n.Local == 0 && (m?.CastLocal ?? true));
		return (sun, local);
	}

	private static void Request(ulong mesh)
	{
		if (mesh == 0 || LightNodeState.Index is null || !Requested.TryAdd(mesh, true))
		{
			return;
		}
		Interlocked.Increment(ref _pending);
		Queue.Enqueue(mesh);
		if (Interlocked.CompareExchange(ref _reading, 1, 0) == 0)
		{
			Task.Run(ReadQueue);
		}
	}

	// One reader drains the queue at below-normal priority, then raises the version once.
	private static void ReadQueue()
	{
		Thread thread = Thread.CurrentThread;
		ThreadPriority priority = thread.Priority;
		thread.Priority = ThreadPriority.BelowNormal;
		try
		{
			while (true)
			{
				int read = 0;
				long started = System.Diagnostics.Stopwatch.GetTimestamp();
				while (Queue.TryDequeue(out ulong mesh))
				{
					try
					{
						if (LightNodeState.Index is { } index && ReadMesh?.Invoke(index, mesh) is { } flags)
						{
							Keep(mesh, flags);
							read++;
						}
					}
					catch (Exception ex)
					{
						StudioLog.Error(Part, $"mesh {mesh:x16}: shadow flags not read, it keeps casting", ex);
					}
					Interlocked.Decrement(ref _pending);
				}
				if (read > 0)
				{
					double ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
					MeshesRead += read;
					MeshReadMs += ms;
					StudioLog.Debug(Part, $"{read} mesh(es) read for their shadow flags in {ms:F0} ms");
					Interlocked.Increment(ref _version);
					MarkDirty();
				}
				Volatile.Write(ref _reading, 0);
				// A request queued after the last dequeue and before the flag dropped starts no reader: take it here.
				if (Queue.IsEmpty || Interlocked.CompareExchange(ref _reading, 1, 0) != 0)
				{
					return;
				}
			}
		}
		finally
		{
			thread.Priority = priority;
		}
	}

	// The game build the file belongs to: from the archive index (Studio), else from "--game <folder>" on the command line (Studio's
	// cache worker, which has no index). Same tag as FogDiskCache.GameTag.
	private static string? GameTagNow()
	{
		string? folder = LightNodeState.GameDirectory;
		if (folder == null)
		{
			string[] args = Environment.GetCommandLineArgs();
			int at = Array.IndexOf(args, "--game");
			folder = at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
		}
		string exe = Path.Combine(folder ?? "", "bin", "x64", "Cyberpunk2077.exe");
		return folder != null && File.Exists(exe) ? $"{System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).ProductVersion}|{File.GetLastWriteTimeUtc(exe):O}" : null;
	}

	private static DateTime _fileStamp;

	private static long _lastRefresh;

	public static void EnsureLoaded()
	{
		if (Volatile.Read(ref _loaded) != 0)
		{
			return;
		}
		lock (Queue)
		{
			if (_loaded != 0 || GameTagNow() is not { } tag)
			{
				return;
			}
			_game = tag;
			MergeFile();
			Volatile.Write(ref _loaded, 1);
		}
	}

	// A sector this process has not captured: the file again, when another process wrote it since, at most every 2 s.
	private static void RefreshFromDisk()
	{
		long now = Environment.TickCount64;
		if (Volatile.Read(ref _loaded) == 0 || now - Interlocked.Read(ref _lastRefresh) < 2000)
		{
			return;
		}
		Interlocked.Exchange(ref _lastRefresh, now);
		try
		{
			// Looked at and parsed on the thread pool: the file holds thousands of sectors, too much for a render frame, and a
			// file another process is writing can hold even its stamp. What it adds arrives with the version, as a mesh read does.
			Task.Run(() =>
			{
				try
				{
					if (!File.Exists(FilePath) || File.GetLastWriteTimeUtc(FilePath) == _fileStamp)
					{
						return;
					}
					lock (Queue)
					{
						if (MergeFile() > 0)
						{
							Interlocked.Increment(ref _version);
						}
					}
				}
				catch (Exception ex)
				{
					StudioLog.Error(Part, $"{FilePath} not read again", ex);
				}
			});
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"{FilePath} not read again", ex);
		}
	}

	// Adds the file's sectors and meshes this process lacks (what it holds itself wins); answers how many were added. Under the lock.
	private static int MergeFile()
	{
		int added = 0;
		try
		{
			if (!File.Exists(FilePath))
			{
				return 0;
			}
			_fileStamp = File.GetLastWriteTimeUtc(FilePath);
			if (JsonNode.Parse(File.ReadAllText(FilePath)) is not JsonObject root || root["game"]?.GetValue<string>() != _game)
			{
				StudioLog.Info(Part, $"{FilePath}: made for another game build, not used");
				return 0;
			}
			foreach (var (key, value) in root["sectors"] as JsonObject ?? new JsonObject())
			{
				ulong hash = ulong.Parse(key);
				if (Sectors.ContainsKey(hash))
				{
					continue;
				}
				byte[] pairs = Convert.FromBase64String(value!.GetValue<string>());
				if (Sectors.TryAdd(hash, pairs))
				{
					added++;
					Interlocked.Add(ref _placementsKept, pairs.Length);
				}
			}
			foreach (var (key, value) in root["meshes"] as JsonObject ?? new JsonObject())
			{
				ulong hash = ulong.Parse(key);
				if (Meshes.ContainsKey(hash))
				{
					continue;
				}
				JsonArray a = value as JsonArray ?? throw new FormatException("a mesh entry is not an array");
				added += Keep(hash, new MeshFlags(a[0]!.GetValue<int>() != 0, a[1]!.GetValue<int>() != 0, a[2]!.GetValue<int>() != 0,
					(a[3] as JsonArray ?? new JsonArray()).Select(v => v!.GetValue<byte>()).ToArray(),
					(a[4] as JsonArray ?? new JsonArray()).Select(v => v!.GetValue<ushort>()).ToArray())) ? 1 : 0;
			}
			StudioLog.Debug(Part, $"{added} sector(s) or mesh(es) of shadow flags taken from {FilePath}, {Sectors.Count} and {Meshes.Count} known");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"{FilePath} not read", ex);
		}
		return added;
	}

	public static void MarkDirty()
	{
		Volatile.Write(ref _dirty, 1);
		if (Interlocked.CompareExchange(ref _flushScheduled, 1, 0) == 0)
		{
			Task.Delay(FlushDelayMs).ContinueWith(_ => Flush(), TaskScheduler.Default);
		}
	}

	// Studio and its cache worker both write the file: each merges what the other wrote before writing it back.
	private static void Flush()
	{
		try
		{
			Volatile.Write(ref _flushScheduled, 0);
			EnsureLoaded();
			// No game build known yet: the file would lose what it holds; the next capture or read writes it.
			if (Volatile.Read(ref _loaded) == 0 || Interlocked.Exchange(ref _dirty, 0) == 0)
			{
				return;
			}
			string text;
			int sectorCount, meshCount;
			lock (Queue)
			{
				MergeFile();
				var sectors = new JsonObject();
				foreach (var (key, pairs) in Sectors.ToArray())
				{
					sectors[key.ToString()] = Convert.ToBase64String(pairs);
				}
				var meshes = new JsonObject();
				foreach (var (key, m) in Meshes.ToArray())
				{
					meshes[key.ToString()] = new JsonArray(m.CastGlobal ? 1 : 0, m.CastLocal ? 1 : 0, m.IsShadowMesh ? 1 : 0,
						new JsonArray(m.LodMasks.Select(v => (JsonNode?)v).ToArray()), new JsonArray(m.RenderMasks.Select(v => (JsonNode?)v).ToArray()));
				}
				text = new JsonObject { ["game"] = _game, ["sectors"] = sectors, ["meshes"] = meshes }.ToJsonString();
				(sectorCount, meshCount) = (sectors.Count, meshes.Count);
				Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
				string temp = FilePath + "." + Environment.ProcessId + ".tmp";
				File.WriteAllText(temp, text);
				File.Move(temp, FilePath, overwrite: true);
				_fileStamp = File.GetLastWriteTimeUtc(FilePath);
			}
			StudioLog.Debug(Part, $"{sectorCount} sector(s) and {meshCount} mesh(es) of shadow flags written to {FilePath}");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"{FilePath} not written", ex);
		}
	}
}
