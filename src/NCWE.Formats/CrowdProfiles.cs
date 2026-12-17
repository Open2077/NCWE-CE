// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using NCWE.Core;
using NCWE.Formats.CustomMeshes;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Archive.IO;
using WolvenKit.RED4.Types;

namespace NCWE.Formats;

public sealed record NativeCrowdProfile(int Index, string Kind, CrowdProfile Profile)
{
    public string Label => $"{Index} · {string.Join(", ", Profile.Periods.SelectMany(p => p.Characters).Select(c => c.Record.Replace("Character.", "")).Distinct().Take(3))}";
    public override string ToString() => Label;
}

public static class CrowdProfiles
{
    public const string RegistryPath = @"base\worlds\03_night_city\_compiled\default\always_loaded_1.streamingsector";

    public static CR2WFile ReadSector(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        using var reader = new CR2WReader(stream);
        reader.ParsingError += error => error is InvalidDefaultValueEventArgs;
        if (reader.ReadFile(out var file) != EFileReadErrorCodes.NoError || file?.RootChunk is not worldStreamingSector)
            throw new InvalidDataException("Cannot read the native population registry.");
        return file;
    }
    public static gameCrowdCreationDataRegistry Registry(worldStreamingSector sector) => sector.Nodes.Select(n => n.Chunk)
        .OfType<worldCommunityRegistryNode>().Select(n => n.CrowdCreationRegistry?.Chunk).Single(r => r?.CreationData.Count > 0)!;

    public static ImmutableArray<NativeCrowdProfile> Load(GameArchiveIndex index)
    {
        using var file = ReadSector(index.ReadBytes(RegistryPath) ?? throw new FileNotFoundException(RegistryPath));
        return [.. Registry((worldStreamingSector)file.RootChunk).CreationData.Select((p, i) => new NativeCrowdProfile(i,
            p.TimePeriods.FirstOrDefault()?.CrowdType.ToString() ?? "Pedestrian", Read(p, i)))];
    }
    public static string Fingerprint(gameCrowdCreationData value) => Convert.ToHexString(SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
        value.TimePeriods.Select(p => new { Hour = p.Hour.ToString(), Kind = p.CrowdType.ToString(), Merge = p.MergeMode.ToString(),
            Density = (float)p.Density_52, Preset = (ulong)p.Density_56, UsePreset = (bool)p.UseDensityPreset, Usage = (float)p.WorkspotsUsage,
            Characters = p.CharactersData.Select(c => new { Record = (ulong)c.CharacterRecordId, Weight = (float)c.Weight }),
            Reduced = p.ReducedCharactersData.Select(c => new { Record = (ulong)c.CharacterRecordId, Weight = (float)c.Weight }) }))));
    public static CrowdProfile Read(gameCrowdCreationData value, int index) => new($"crowd:game:{index}", $"Profile {index}") {
        SourceIndex = index, TemplateIndex = index, SourceFingerprint = Fingerprint(value),
        Periods = [.. value.TimePeriods.Select(p => new CrowdProfilePeriod {
            Density = p.Density_52, DensityPreset = PopulationNodes.Text(p.Density_56), UseDensityPreset = p.UseDensityPreset,
            WorkspotsUsage = p.WorkspotsUsage, Override = p.MergeMode == Enums.gameCrowdCreationDataMergeMode.Override,
            Characters = [.. p.CharactersData.Select(c => new CrowdCharacter(PopulationNodes.RecordText(c.CharacterRecordId), c.Weight))],
            ReducedCharacters = [.. p.ReducedCharactersData.Select(c => new CrowdCharacter(PopulationNodes.RecordText(c.CharacterRecordId), c.Weight))]
        })] };

    public static gameCrowdCreationData Write(CrowdProfile profile, gameCrowdCreationData template)
    {
        profile.Validated();
        var result = (gameCrowdCreationData)template.DeepCopy();
        if (result.TimePeriods.Count != 4) throw new InvalidDataException("The native crowd profile does not contain four daily periods.");
        for (int i = 0; i < 4; i++)
        {
            var source = profile.Periods[i]; var target = result.TimePeriods[i];
            target.Density_52 = source.Density; target.Density_56 = PopulationNodes.Name(source.DensityPreset);
            target.UseDensityPreset = source.UseDensityPreset; target.WorkspotsUsage = source.WorkspotsUsage;
            target.MergeMode = source.Override ? Enums.gameCrowdCreationDataMergeMode.Override : Enums.gameCrowdCreationDataMergeMode.Average;
            target.CharactersData = [.. source.Characters.Select(c => new gameCrowdTemplateCharacterData { CharacterRecordId = PopulationNodes.Record(c.Record), Weight = c.Weight })];
            target.ReducedCharactersData = [.. source.ReducedCharacters.Select(c => new gameCrowdTemplateCharacterData { CharacterRecordId = PopulationNodes.Record(c.Record), Weight = c.Weight })];
        }
        return result;
    }

    // All unaffected nodes and registry fields are retained from the archive profile. Native
    // indices never move. New profiles get deterministic indices, resolved in edited routes.
    public static IReadOnlyDictionary<string, uint> Apply(worldStreamingSector sector, IEnumerable<CrowdProfile> profiles)
    {
        var registry = Registry(sector); int originalCount = registry.CreationData.Count;
        var indices = new Dictionary<string, uint>(StringComparer.Ordinal);
        var sources = registry.CreationData.ToArray();
        var replaced = new HashSet<int>();
        foreach (var p in profiles.OrderBy(p => p.Id, StringComparer.Ordinal))
        {
            p.Validated();
            int template = p.SourceIndex ?? p.TemplateIndex;
            if (template >= originalCount || (p.SourceFingerprint.Length > 0 && Fingerprint(sources[template]) != p.SourceFingerprint))
                throw new InvalidDataException($"Crowd profile '{p.Name}' no longer matches the game's data. Import it again.");
            var native = Write(p, sources[template]);
            int destination = p.SourceIndex ?? registry.CreationData.Count;
            if (p.SourceIndex.HasValue)
            {
                if (!replaced.Add(destination)) throw new InvalidDataException("Two crowd profiles replace the same game profile.");
                registry.CreationData[destination] = native;
            }
            else registry.CreationData.Add(native);
            indices.Add(p.Id, (uint)destination);
        }
        return indices;
    }

    public static (CookedFile File, IReadOnlyDictionary<string, uint> Indices) Build(GameArchiveIndex index, IEnumerable<CrowdProfile> profiles)
    {
        using var file = ReadSector(index.ReadBytes(RegistryPath) ?? throw new FileNotFoundException(RegistryPath));
        var sector = (worldStreamingSector)file.RootChunk;
        var indices = Apply(sector, profiles);
        using var stream = new MemoryStream();
        using (var writer = new CR2WWriter(stream, Encoding.UTF8, true)) writer.WriteFile(file);
        byte[] bytes = stream.ToArray();
        using var check = ReadSector(bytes);
        var actual = (worldStreamingSector)check.RootChunk;
        if (actual.Nodes.Count != sector.Nodes.Count || Registry(actual).CreationData.Count != Registry(sector).CreationData.Count)
            throw new InvalidDataException("The population registry changed during native export.");
        foreach (uint target in indices.Values)
            if (Fingerprint(Registry(actual).CreationData[(int)target]) != Fingerprint(Registry(sector).CreationData[(int)target]))
                throw new InvalidDataException("A crowd profile changed during native export.");
        return (new(RegistryPath, bytes), indices);
    }

    public static IReadOnlyDictionary<string, TrafficLaneEdit> ResolveRoutes(IReadOnlyDictionary<string, TrafficLaneEdit> lanes, IReadOnlyDictionary<string, uint> indices)
        => lanes.ToDictionary(kv => kv.Key, kv => kv.Value with { State = kv.Value.State with {
            Crowd = kv.Value.State.Crowd is { } c ? c with { Fragments = [.. c.Fragments.Select(f => f.ProfileId is { } id
                ? f with { Profile = indices.TryGetValue(id, out var index) ? index : throw new InvalidDataException("Missing crowd profile: " + id), ProfileId = null } : f)] } : null } });
}
