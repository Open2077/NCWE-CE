// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using NCWE.Core;
using WolvenKit.RED4.CR2W.JSON;
using WolvenKit.RED4.Types;

namespace NCWE.Formats.Puppets;

public sealed record NifAnimationOption(string Id, string Animation, string Bank, string Workspot, PlacementTransform Offset,
    string Phase, float Duration = 0, float ClipFront = 0, float ClipEnd = 0, float Stretch = 1, bool RootMotion = true);
public sealed record NifAnimationOptions(NifAnimationOption[] Options, string[] Diagnostics);

public static class NifPreviewCatalog
{
    // Interoperability metadata (resource identifiers and placements), no meshes,
    // animation buffers or framework scripts. Reference: NIF 041f17e4730d0a14c3686697997d5f23522ca7f5.
    private static readonly Lazy<IReadOnlyDictionary<string, NifPreviewScene>> Scenes = new(() =>
    {
        using var stream = typeof(NifPreviewCatalog).Assembly.GetManifestResourceStream("NCWE.Formats.Puppets.NativeInteractionScenes.json")
            ?? throw new FileNotFoundException("NIF preview definitions are missing.");
        return JsonSerializer.Deserialize<NifPreviewScene[]>(stream)!.ToDictionary(s => s.Scene, StringComparer.Ordinal);
    });
    public static string ScenePath(string type) => @"nif\quest\" + (type switch
    {
        "couch" => "sit_tv", "chair" => "sit", "bar" => "sit_drink_smoke", "bed" => "sleep", "netrunnerChair" => "netrunner_chair", _ => NifCatalog.Get(type).Id
    }) + ".scene";
    public static NifPreviewScene Reference(string type) => Scenes.Value[ScenePath(type)];
}

// Resolves the actual workspot tree and scene animation banks from the local game.
// It returns choices rather than pretending to execute the game's quest scripts.
public sealed class NifAnimationResolver(GameArchiveIndex index)
{
    private readonly ConcurrentDictionary<string, JsonNode> _workspots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string[]> _bankNames = new(StringComparer.Ordinal);

    public NifAnimationOptions ResolveWorkspot(string path, PuppetBody body, CancellationToken cancellation = default) =>
        Resolve(null, body, new(path, [], [], [new("root", path, new([0, 0, 0], [0, 0, 0, 1]), [])]), cancellation);

    public NifAnimationOptions Resolve(NifInteraction? interaction, PuppetBody body, NifPreviewScene? scene = null, CancellationToken cancellation = default)
    {
        scene ??= NifPreviewCatalog.Reference(interaction?.Type ?? throw new ArgumentNullException(nameof(interaction)));
        var result = new List<NifAnimationOption>(); var diagnostics = new List<string>();
        var availableBanks = scene.Banks.ToList();
        var settings = interaction?.Settings() ?? new JsonObject();
        bool Allowed(string name) =>
            !(settings["enableSmoke"]?.GetValue<bool>() == false && (name.Contains("smok", StringComparison.OrdinalIgnoreCase) || name.Contains("cigarette", StringComparison.OrdinalIgnoreCase))) &&
            !(settings["enableDrink"]?.GetValue<bool>() == false && (name.Contains("drink", StringComparison.OrdinalIgnoreCase) || name.Contains("sip", StringComparison.OrdinalIgnoreCase)));
        var workspots = scene.Workspots.AsEnumerable();
        if (interaction?.Type == "couch")
        {
            // These are the scene's nif_sit_type branches, not arbitrary poses.
            string id = (settings["sitType"]?.GetValue<int>() ?? 1) switch { 2 => "170", 3 => "176", _ => "36" };
            workspots = workspots.Where(w => w.Id == id);
        }
        foreach (var workspot in workspots.OrderBy(w => w.Offset.Transform.Position.LengthSquared()))
        {
            cancellation.ThrowIfCancellationRequested();
            if (!Allowed(workspot.Resource)) continue;
            var tree = _workspots.GetOrAdd(workspot.Resource, path =>
            {
                using var file = index.ReadFile(path) ?? throw new FileNotFoundException("Workspot is missing: " + path);
                if (file.RootChunk is not workWorkspotResource resource || resource.WorkspotTree.Chunk is null) throw new InvalidDataException("Invalid workspot: " + path);
                return JsonNode.Parse(RedJsonSerializer.Serialize(resource.WorkspotTree.Chunk))!;
            });
            var all = NifSceneReader.Walk(tree).Where(n => n["$type"]?.ToString().StartsWith("work", StringComparison.Ordinal) == true).ToArray();
            var roots = workspot.Entries.Select(id => all.FirstOrDefault(n => n["id"] is JsonObject entryId && NifSceneReader.Number(entryId["id"]) == id)).OfType<JsonObject>().ToArray();
            if (roots.Length == 0)
            {
                if (workspot.Entries.Length > 0) diagnostics.Add("Requested workspot entry is absent in this game version; showing its available poses: " + workspot.Resource);
                roots = tree["rootEntry"]?["Data"] is JsonObject root ? [root] : [];
            }
            string rig = PuppetProfiles.Cyberpunk(body).Rigs[0];
            string playerRig = body == PuppetBody.Female ? @"base\characters\entities\player\player_woman_skeleton.rig" : @"base\characters\entities\player\player_man_skeleton.rig";
            foreach (var entry in tree["finalAnimsets"]?.AsArray() ?? [])
            {
                string sourceRig = NifSceneReader.Text(entry?["rig"]?["DepotPath"]);
                if (sourceRig != rig && sourceRig != playerRig) continue;
                foreach (var setup in (entry?["animations"]?["cinematics"]?.AsArray() ?? []).Concat(entry?["animations"]?["gameplay"]?.AsArray() ?? []))
                {
                    string path = NifSceneReader.Text(setup?["animSet"]?["DepotPath"]);
                    if (path.EndsWith(".anims", StringComparison.OrdinalIgnoreCase) && !availableBanks.Any(b => b.Path == path))
                        availableBanks.Add(new(path, (int)NifSceneReader.Number(setup?["priority"]), []));
                }
            }
            foreach (var root in roots)
                foreach (var entry in NifSceneReader.Walk(root))
                {
                    string kind = entry["$type"]?.ToString() ?? "";
                    foreach (string field in new[] { "idleAnim", "animName" })
                    {
                        string name = NifSceneReader.Text(entry[field]);
                        if (!NifSceneReader.ValidName(name) || !Allowed(name)) continue;
                        string phase = field == "idleAnim" ? "Idle" : kind.Contains("Entry") ? "Enter" : kind.Contains("Exit") ? "Exit" : "Workspot";
                        Add($"workspot:{workspot.Id}:{name}", name, workspot.Resource, workspot.Offset.Transform, phase);
                    }
                }
        }
        foreach (var clip in scene.Clips)
        {
            if (!Allowed(clip.Animation)) continue;
            Add(clip.Id, clip.Animation, "", clip.Offset.Transform, "Scene", clip);
        }
        return new(result.ToArray(), diagnostics.Distinct().ToArray());

        void Add(string id, string name, string workspot, PlacementTransform offset, string phase, NifSceneClip? clip = null)
        {
            var candidates = availableBanks.Where(b => index.Contains(b.Path)).OrderByDescending(b => GenderScore(b.Path, body)).ThenByDescending(b => b.Priority).ToArray();
            var bank = candidates.FirstOrDefault(b => b.Animations.Contains(name, StringComparer.Ordinal));
            if (bank is null)
                bank = candidates.FirstOrDefault(b => !b.Path.Contains(@"\facial\", StringComparison.OrdinalIgnoreCase) && BankNames(b.Path).Contains(name, StringComparer.Ordinal));
            if (bank is null) { diagnostics.Add("Animation source is unavailable: " + name); return; }
            if (result.Any(o => o.Animation == name && o.Bank == bank.Path && o.Offset == offset)) return;
            result.Add(new(id, name, bank.Path, workspot, offset, phase, clip?.Duration ?? 0, clip?.ClipFront ?? 0, clip?.ClipEnd ?? 0, clip?.Stretch ?? 1, clip?.RootMotion ?? true));
        }
    }
    private string[] BankNames(string path) => _bankNames.GetOrAdd(path, resource =>
    {
        using var file = index.ReadFile(resource);
        return file?.RootChunk is animAnimSet set ? set.Animations.Select(a => a.Chunk?.Animation.Chunk?.Name.ToString() ?? "").ToArray() : [];
    });
    private static int GenderScore(string path, PuppetBody body)
    {
        bool female = path.Contains("female", StringComparison.OrdinalIgnoreCase) || path.Contains("_wa_", StringComparison.OrdinalIgnoreCase);
        bool male = !female && (path.Contains("male", StringComparison.OrdinalIgnoreCase) || path.Contains("_ma_", StringComparison.OrdinalIgnoreCase));
        return (body == PuppetBody.Female && female || body == PuppetBody.Male && male ? 100 : male || female ? -100 : 0)
            + (path.Contains("player", StringComparison.OrdinalIgnoreCase) ? 10 : 0);
    }
}
