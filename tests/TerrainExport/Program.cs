// SPDX-License-Identifier: GPL-3.0-only
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Archive.IO;
using System.Text;
using NCWE.Core;
using NCWE.Core.Terrain;
using NCWE.Formats;
using WolvenKit.RED4.Types;

static StreamingDescriptor Sector(ulong hash, float min, float max) =>
    new(1, 0, new(hash, $"sector-{hash}", "archive", null, 0), new(new(min, 0, 0), new(max, 10, 10)),
        0, "Exterior", new(0, ""), 0, 0, []);

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    Console.WriteLine($"PASS {name}");
}

var area = FoliageArea.Around([TerrainCell.At(0, 0), TerrainCell.At(1280, 0)]);
var sectors = area.Sectors([Sector(1, -64, 0), Sector(2, 500, 600), Sector(3, 1472, 1500)], default);
Check(sectors.Select(s => s.Hash).SequenceEqual([1UL, 3UL]), "Distant edits exclude intervening sectors and include reach boundaries");
Check(!area.Intersects(500, 20, 500, 20) && area.Intersects(1280, 20, 1280, 20), "A spanning sector excludes plants in the gap");

var adjacent = FoliageArea.Around([TerrainCell.At(0, 0), TerrainCell.At(128, 0)]);
var shared = adjacent.Sectors([Sector(1, 100, 140), Sector(1, 120, 200), Sector(2, 100, 140)], default);
Check(shared.Select(s => s.Hash).SequenceEqual([1UL, 2UL]) && adjacent.Intersects(128, 0, 128, 0),
    "Overlapping edits visit each sector once and keep distinct sectors");

var warnings = new List<string>();
var legacy = new InvalidRTTIEventArgs("AccessPointControllerPS.accessPointSkillChecks", "handle:HackingContainer",
    "handle:APChallangeContainer", new CHandle<APChallangeContainer>());
Check(GameArchiveIndex.HandleFoliageError(legacy, "sector-1", warnings.Add) && legacy.Value is CHandle<HackingContainer>
    && warnings.Count == 1 && warnings[0].Contains("sector-1") && warnings[0].Contains(legacy.ActualType),
    "Legacy device field is recoverable with a sector diagnostic");
var unknown = new InvalidRTTIEventArgs("worldFoliageNode.populationSpanInfo", "worldFoliagePopulationSpanInfo", legacy.ActualType, null);
Check(!GameArchiveIndex.HandleFoliageError(unknown, "sector-2", warnings.Add) && warnings.Count == 1,
    "Foliage mismatches remain fatal");

var token = new CancellationToken(true);
try
{
    area.Sectors([Sector(1, 0, 10)], token).ToArray();
    throw new Exception("Cancellation ignored");
}
catch (OperationCanceledException ex) { Check(ex.CancellationToken == token, "Cancellation propagates"); }

// Write a legacy field under a temporary name, then restore its equal-length name
// in the string table so the reader encounters a real type mismatch.
var device = new AccessPointControllerPS();
const string temporary = "accessPointSkillCheckX";
device.AddDynamicProperty(temporary, typeof(CHandle<APChallangeContainer>));
device.SetProperty(temporary, new CHandle<APChallangeContainer>(new APChallangeContainer()));
using var output = new MemoryStream();
var sector = new worldStreamingSector();
sector.Nodes.Add(new(new worldFoliageNode()));
sector.AddDynamicProperty("device", typeof(CHandle<AccessPointControllerPS>));
sector.SetProperty("device", new CHandle<AccessPointControllerPS>(device));
using var source = new CR2WFile { RootChunk = sector };
using (var writer = new CR2WWriter(output, Encoding.UTF8, true)) writer.WriteFile(source);
var bytes = output.ToArray();
int offset = bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(temporary));
bytes[offset + temporary.Length - 1] = (byte)'s';
using var reader = new CR2WReader(new MemoryStream(bytes));
warnings.Clear();
using var parsed = GameArchiveIndex.ReadFoliageSector(reader, "sector-3", warnings.Add);
Check(parsed.RootChunk is worldStreamingSector copy && copy.Nodes.Single().Chunk is worldFoliageNode
    && warnings.Count == 1, "Sector retains foliage after a legacy device mismatch");

using var invalid = new CR2WReader(new MemoryStream(new byte[256]));
try
{
    using var ignored = GameArchiveIndex.ReadFoliageSector(invalid, "sector-4", warnings.Add);
    throw new Exception("Unreadable sector accepted");
}
catch (InvalidDataException ex) { Check(ex.Message.Contains("sector-4"), "Unreadable sector fails with its path"); }
