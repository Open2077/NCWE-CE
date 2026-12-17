// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Core.Animation;
using NCWE.Core.Animation.Locomotion;
using NCWE.Formats.Animation;

namespace NCWE.Studio.Session;

// The animation studio's side of the session: the user's animation library (animations and
// locomotion styles, shared by every project) and the sources animations are built from, read
// once and kept while they are used.
internal sealed partial class StudioSession
{
    public AnimLibrary Animations { get; } = new(Path.Combine(StudioSettings.StateDirectory, "Animations"));

    private readonly Dictionary<string, (DateTime Written, AnimSource Source)> _animSources = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _animSourceGate = new();

    // The source of an animation (null for an empty one): its file in the library, or the game's
    // animation it copies. Reading can take seconds (a large FBX): call it off the UI thread.
    public AnimSource? AnimationSource(AnimAsset asset, CancellationToken cancel = default)
    {
        switch (asset.Kind)
        {
            case AnimSourceKind.Empty: return null;
            case AnimSourceKind.File:
            {
                string path = Animations.SourcePath(asset);
                var written = File.GetLastWriteTimeUtc(path);
                lock (_animSourceGate) if (_animSources.TryGetValue(path, out var known) && known.Written == written) return known.Source;
                var source = AnimationImportWorker.Read(path, cancel);
                lock (_animSourceGate) { if (_animSources.Count > 16) _animSources.Clear(); _animSources[path] = (written, source); }
                return source;
            }
            default:
            {
                var index = Index ?? throw new InvalidOperationException(Loc.T("Open the game first: its animations are read from it."));
                string key = asset.GameResource + "|" + asset.GameAnimation;
                lock (_animSourceGate) if (_animSources.TryGetValue(key, out var known)) return known.Source;
                var source = GameAnimations.Read(index, asset.GameResource, asset.GameAnimation, cancel);
                lock (_animSourceGate) { if (_animSources.Count > 16) _animSources.Clear(); _animSources[key] = (default, source); }
                return source;
            }
        }
    }

    // The animation on a body, as the studio shows it and exports it.
    public RigAnimation BuildAnimation(AnimAsset asset, AnimBody body, CancellationToken cancel = default)
        => AnimBuild.Build(asset, AnimationSource(asset, cancel), body, cancel);

    // A graph whose clips name animations of the library (LocomotionClip.Animation = an
    // animation's id) as an Open77 locomotion package: each clip built on both bodies, cooked,
    // and the resource written into the folder. A package folder this exporter wrote before is
    // replaced (an Open77 package is regenerated, never edited by hand).
    public async Task<LocomotionPackageResult?> ExportLocomotionAsync(LocomotionGraph graph, string folder, IProgress<string>? progress = null)
    {
        if (Busy || Index is not { } index) { Error = Loc.T("Open the game and wait for the current operation to finish."); return null; }
        if (InsideGame(folder, index.GameDirectory)) { Error = Loc.T("Choose an export folder outside the game installation."); return null; }
        if (graph.Clips.Length == 0) { Error = Loc.T("Add at least one animation to the package."); return null; }
        Busy = true; Error = "";
        using var cancel = _exportCancel = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        var ct = cancel.Token;
        try
        {
            var result = await Task.Run(() =>
            {
                var clips = new Dictionary<string, (RigAnimation Male, RigAnimation Female)>(StringComparer.Ordinal);
                foreach (var c in graph.Clips)
                {
                    var asset = Animations.Get(c.Animation) ?? throw new InvalidDataException(Loc.F("The clip {0} plays an animation that is not in your library.", c.Id));
                    progress?.Report(Loc.F("Building {0}…", asset.Name));
                    clips[c.Id] = (BuildAnimation(asset, AnimBody.Male, ct), BuildAnimation(asset, AnimBody.Female, ct));
                }
                RemovePreviousPackage(Path.Combine(folder, "open77_locomotion_" + graph.Id));
                return LocomotionPackage.Export(index, index.GameDirectory, graph, clips, folder, progress, ct);
            }, ct);
            LastExportDirectory = result.ResourceDirectory;
            Status = Loc.F("Open77 package {0} written to {1}", result.ResourceName, result.ResourceDirectory);
            return result;
        }
        catch (OperationCanceledException) { if (!_shutdown.IsCancellationRequested) Status = Loc.T("Export cancelled"); return null; }
        catch (Exception ex) { Error = ex.Message; Status = Loc.T("Export failed"); return null; }
        finally { _exportCancel = null; Busy = false; }
    }

    public sealed record PackageExport(LocomotionPackageResult Result, string? ExampleDirectory);

    public async Task<LocomotionCollectionResult?> ExportLocomotionCollectionAsync(string id, string name,
        IReadOnlyList<string> packages, string folder)
    {
        if (Busy) { Error = Loc.T("Wait for the current operation to finish."); return null; }
        if (Index is { } index && InsideGame(folder, index.GameDirectory))
        { Error = Loc.T("Choose an export folder outside the game installation."); return null; }
        Busy = true; Error = "";
        using var cancel = _exportCancel = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        try
        {
            var paths = packages.Select(p =>
            {
                if (Path.IsPathFullyQualified(p)) return p;
                var style = Animations.GetStyle(p) ?? throw new KeyNotFoundException("No saved package " + p + "; use a library id/name or an absolute exported resource path.");
                if (style.Open77.LastExport is null || style.Open77.LastStamp != style.Stamp(Animations.Get))
                    throw new InvalidOperationException("Export the current version of " + style.Name + " before grouping it.");
                return style.Open77.LastResourceDirectory;
            }).ToArray();
            var result = await Task.Run(() => LocomotionCollection.Export(id, name, paths, folder, cancel.Token), cancel.Token);
            LastExportDirectory = result.ResourceDirectory;
            Status = Loc.F("Open77 collection {0} written to {1}", result.ResourceName, result.ResourceDirectory);
            return result;
        }
        catch (OperationCanceledException) { if (!_shutdown.IsCancellationRequested) Status = Loc.T("Export cancelled"); return null; }
        catch (Exception ex) { Error = ex.Message; Status = Loc.T("Export failed"); return null; }
        finally { _exportCancel = null; Busy = false; }
    }

    // A package of the library exported where it goes (its own folder, or the one given, then
    // kept), with its example gameplay resource beside it when asked; the package remembers
    // what was exported, so the studio can tell when it is out of date.
    public async Task<PackageExport?> ExportPackageAsync(string styleId, string? folder = null, IProgress<string>? progress = null)
    {
        if (Animations.GetStyle(styleId) is not { } style) { Error = Loc.T("The package is not in your library: save it first."); return null; }
        folder = string.IsNullOrWhiteSpace(folder) ? style.Open77.ExportFolder : folder;
        if (string.IsNullOrWhiteSpace(folder)) { Error = Loc.T("Choose where the package goes (an Open77 server's resources folder, for instance)."); return null; }
        var errors = style.Graph.Validate();
        if (errors.Length > 0) { Error = Loc.F("The package is not valid yet: {0}", errors[0]); return null; }
        string stamp = style.Stamp(Animations.Get);
        var result = await ExportLocomotionAsync(style.Graph, folder, progress);
        if (result is null) return null;
        string? example = null;
        if (style.Open77.WriteExample)
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(result.ResourceDirectory, "package.json")));
                var clips = doc.RootElement.GetProperty("clips").EnumerateArray()
                    .Select(c => new Open77Examples.Clip(c.GetProperty("id").GetString() ?? "", style.Graph.Clips.FirstOrDefault(x => x.Id == c.GetProperty("id").GetString())?.Name ?? "", c.GetProperty("duration").GetDouble())).ToList();
                example = Open77Examples.WriteExampleResource(folder, result.ResourceName, style.Graph.Id, style.Graph.Name, clips, style.IsClipPackage);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or KeyNotFoundException)
            {
                Status = Loc.F("The package is written, but not its example resource: {0}", ex.Message);
            }
        // The library's copy remembers it (the latest saved one: the studio may have saved meanwhile).
        if (Animations.GetStyle(styleId) is { } now)
            Animations.SaveStyle(now with
            {
                Open77 = now.Open77 with
                {
                    ExportFolder = folder, LastExport = DateTimeOffset.UtcNow, LastStamp = stamp,
                    LastResourceDirectory = result.ResourceDirectory, LastRevision = result.Revision
                }
            });
        Status = example is null
            ? Loc.F("Open77 package {0} written to {1}", result.ResourceName, result.ResourceDirectory)
            : Loc.F("Open77 package {0} and its example resource written to {1}", result.ResourceName, folder);
        return new PackageExport(result, example);
    }

    // Animations alone as a clip package: no locomotion of their own, played by a server script
    // (Open77.locomotion.playClip) once the package's style is set on the player.
    public Task<LocomotionPackageResult?> ExportClipPackageAsync(string packageId, string packageName, IReadOnlyList<AnimAsset> assets, string folder, IProgress<string>? progress = null)
    {
        var clips = assets.DistinctBy(a => a.Id).Select(a => new LocomotionClip(a.ClipId, a.Name, 1, a.Id)).ToArray();
        return ExportLocomotionAsync(LocomotionGraph.ClipsOnly(packageId, packageName, clips), folder, progress);
    }

    // One animation as .anims files for other tools (a folder per body: man_base, woman_base).
    public async Task<IReadOnlyList<string>?> ExportAnimsAsync(AnimAsset asset, IReadOnlyList<AnimBody> bodies, string folder)
    {
        if (Busy || Index is not { } index) { Error = Loc.T("Open the game and wait for the current operation to finish."); return null; }
        if (InsideGame(folder, index.GameDirectory)) { Error = Loc.T("Choose an export folder outside the game installation."); return null; }
        Busy = true; Error = "";
        using var cancel = _exportCancel = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        var ct = cancel.Token;
        try
        {
            var files = await Task.Run(() => bodies.Distinct().Select(body =>
                LocomotionPackage.WriteAnims(index, BuildAnimation(asset, body, ct), asset.ClipId, Path.Combine(folder, CyberpunkRig.Load(body).Id))).ToList(), ct);
            LastExportDirectory = folder;
            Status = Loc.F("{0} written to {1}", asset.Name, folder);
            return files;
        }
        catch (OperationCanceledException) { if (!_shutdown.IsCancellationRequested) Status = Loc.T("Export cancelled"); return null; }
        catch (Exception ex) { Error = ex.Message; Status = Loc.T("Export failed"); return null; }
        finally { _exportCancel = null; Busy = false; }
    }

    private static bool InsideGame(string folder, string game)
    {
        string a = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string b = Path.GetFullPath(game).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return a.StartsWith(b, StringComparison.OrdinalIgnoreCase);
    }

    // Only a folder that is one of these packages goes: its package.json names the package schema.
    private static void RemovePreviousPackage(string resource)
    {
        if (!Directory.Exists(resource)) return;
        string manifest = Path.Combine(resource, "package.json");
        bool ours = File.Exists(manifest) && File.ReadAllText(manifest).Contains("open77.locomotion-package/1", StringComparison.Ordinal);
        if (!ours) throw new IOException(Loc.F("{0} already exists and is not a locomotion package: choose another folder.", resource));
        Directory.Delete(resource, true);
    }
}
