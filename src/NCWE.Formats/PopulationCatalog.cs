// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using WolvenKit.RED4.TweakDB;
using WolvenKit.RED4.TweakDB.Helper;
using WolvenKit.RED4.Types;

namespace NCWE.Formats;

public sealed record PopulationCharacter(string Record, string Template, string Appearance, ImmutableArray<string> Appearances, bool Crowd)
{
    public string Label => Record.StartsWith("Character.", StringComparison.Ordinal) ? Record[10..] : Record;
    public override string ToString() => Label;
}
public sealed record PopulationWorkspot(string Path)
{
    public string Label => System.IO.Path.GetFileNameWithoutExtension(Path.Replace('\\', '/'));
    public override string ToString() => Label;
}
public sealed record PopulationCatalog(ImmutableArray<PopulationCharacter> Characters, ImmutableArray<PopulationWorkspot> Workspots)
{
    // Loaded on a worker: neither archive parsing nor TweakDB decompression runs on the UI thread.
    public static PopulationCatalog Load(GameArchiveIndex index, CancellationToken cancellation = default, Action<string>? progress = null)
    {
        progress?.Invoke("Loading character names…");
        var names = new TweakDBStringHelper();
        using (var table = typeof(WolvenKit.Common.Services.TweakDBService).Assembly.GetManifestResourceStream("WolvenKit.Common.Resources.tweakdbstr.kark"))
            if (table is not null) names.LoadFromStream(table);
        var characters = new Dictionary<ulong, PopulationCharacter>();
        foreach (string file in new[] { "tweakdb.bin", "tweakdb_ep1.bin" })
        {
            string path = System.IO.Path.Combine(index.GameDirectory, "r6", "cache", file);
            if (!File.Exists(path)) continue;
            progress?.Invoke("Reading " + file + "…");
            using var stream = File.OpenRead(path);
            using var reader = new TweakDBReader(stream);
            reader.ReadFile(out var db);
            if (db is null) throw new InvalidDataException("Cannot read the game's NPC records: " + path);
            int read = 0;
            progress?.Invoke($"Reading {db.Records.Count:N0} records from {file}…");
            foreach (var (id, type) in db.Records)
            {
                if (++read % 25000 == 0) progress?.Invoke($"{read:N0}/{db.Records.Count:N0} records · {characters.Count:N0} characters");
                cancellation.ThrowIfCancellationRequested();
                if (type != typeof(gamedataCharacter_Record)) continue;
                string record = names.GetString((ulong)id) ?? PopulationNodes.RecordText(id);
                // TweakDB's GetRecordType/GetFlatValue helpers scan entire pools. Enumerate
                // records once and access Flats directly by the extended record hash. This
                // also works for native records whose original name is unavailable.
                IRedType? Flat(string field)
                {
                    byte[] suffix = System.Text.Encoding.ASCII.GetBytes("." + field);
                    ulong raw = id;
                    ulong hash = WolvenKit.Core.CRC.Crc32Algorithm.Append((uint)raw, suffix) + (((raw >> 32) + (ulong)suffix.Length) << 32);
                    return db.Flats.GetValue(hash);
                }
                if (Flat("entityTemplatePath") is not CResourceAsyncReference<CResource> entity) continue;
                string template = entity.DepotPath.GetResolvedText() ?? "";
                // Abstract/base records have no entity. Retain concrete records whose resources
                // are present in this archive profile; custom records can also be entered in the UI.
                if (template.Length == 0 || !index.Contains(template)) continue;
                string appearance = Flat("appearanceName") is CName appearanceName ? PopulationNodes.Text(appearanceName) : "default";
                var crowdNames = Flat("crowdAppearanceNames") as CArray<CName>;
                var appearances = (crowdNames?.Select(PopulationNodes.Text) ?? []).Append(appearance.Length > 0 ? appearance : "default").Distinct().ToImmutableArray();
                bool crowd = Flat("isCrowd") is CBool isCrowd && isCrowd;
                characters[(ulong)id] = new(record, template, appearance.Length > 0 ? appearance : "default", appearances, crowd);
            }
        }
        return new([.. characters.Values.OrderBy(c => c.Record, StringComparer.OrdinalIgnoreCase)],
            [.. index.PathsWithExtension(".workspot").Order(StringComparer.OrdinalIgnoreCase).Select(p => new PopulationWorkspot(p))]);
    }
}
