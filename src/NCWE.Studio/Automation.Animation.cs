// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using NCWE.Core.Animation;
using NCWE.Core.Animation.Locomotion;
using NCWE.Formats.Animation;
using NCWE.Studio.Animation;
using NCWE.Studio.Session;
using NCWE.Studio.Vfx;

namespace NCWE.Studio;

// api.anim.*: the animation studio for agents (the NCWE MCP server's animation_studio tool).
// What an agent does there the user sees: the studio opens, the animation or style edited plays.
// Animations and styles are the library's JSON (camelCase, as get returns them); "set" merges
// fields (keys match ignoring case and underscores: trim_start = trimStart).
internal sealed partial class Automation
{
    private async Task<object> AnimApi(StudioSession s, string op, JsonElement c)
    {
        var w = _window.Anim;
        // Grouping cooked exports does not need a game index or a preview renderer.
        bool bundle = op == "api.anim.package" && Str(c, "action") == "bundle";
        if (!bundle && op is not ("api.anim.state" or "api.anim.library" or "api.anim.game_banks" or "api.anim.game_animations") && !w.IsOpen && !(op == "api.anim.open" && c.TryGetProperty("on", out var on0) && !on0.GetBoolean()))
            if (!_window.SetAnimationOpen(true)) throw new InvalidOperationException("Open the game first: the animation studio plays animations on the game's characters.");
        switch (op)
        {
            case "api.anim.state": return AnimState(w);
            case "api.anim.open":
                _window.SetAnimationOpen(!c.TryGetProperty("on", out var on) || on.GetBoolean());
                return AnimState(w);
            case "api.anim.library":
                return new
                {
                    ok = true,
                    animations = s.Animations.List().Select(a => new { id = a.Id, name = a.Name, clip_id = a.ClipId, kind = a.Kind.ToString().ToLowerInvariant(), source = a.Kind switch { AnimSourceKind.File => a.SourceFile + (a.SourceClip.Length > 0 ? " / " + a.SourceClip : ""), AnimSourceKind.Game => a.GameResource + " / " + a.GameAnimation, _ => "" }, keys = a.Keys.Length, loops = a.Settings.Loop, modified = a.Modified }).ToArray(),
                    styles = s.Animations.ListStyles().Select(x => new { id = x.Id, style_id = x.Graph.Id, name = x.Name, states = x.Graph.States.Length, clips = x.Graph.Clips.Select(cl => new { id = cl.Id, animation = cl.Animation }).ToArray(), modified = x.Modified }).ToArray(),
                    formats = AnimationImporter.Extensions
                };
            case "api.anim.import":
            {
                string path = Str(c, "path") ?? throw new ArgumentException("path of an animation file (FBX, glTF/GLB, BVH, DAE...) is required.");
                if (!File.Exists(path)) throw new FileNotFoundException("No file " + path);
                List<string>? clips = c.TryGetProperty("clips", out var list) && list.ValueKind == JsonValueKind.Array ? [.. list.EnumerateArray().Select(x => x.GetString() ?? "")] : null;
                var saved = await w.ImportFileAsync(path, clips, Str(c, "name"));
                if (saved.Count == 0) throw new InvalidDataException(s.Status);
                await WaitBuilt(w, 60000);
                return new { ok = true, imported = saved.Select(a => new { id = a.Id, name = a.Name, clip = a.SourceClip, clip_id = a.ClipId }).ToArray(), state = AnimState(w) };
            }
            case "api.anim.game_banks":
            {
                var index = s.Index ?? throw new InvalidOperationException("Open the game first.");
                var banks = GameAnimations.Banks(index, Str(c, "query"));
                return new { ok = true, total = banks.Count, banks = banks.Take(Math.Clamp(Int(c, "limit", 100), 1, 2000)).ToArray() };
            }
            case "api.anim.game_animations":
            {
                var index = s.Index ?? throw new InvalidOperationException("Open the game first.");
                string bank = Str(c, "bank") ?? throw new ArgumentException("bank (a .anims path, from game_banks) is required.");
                var entries = GameAnimations.Animations(index, bank);
                return new { ok = true, bank, rig = entries.FirstOrDefault()?.Rig, animations = entries.Select(e => new { name = e.Name, seconds = Math.Round(e.Duration, 3) }).ToArray() };
            }
            case "api.anim.from_game":
            {
                string bank = Str(c, "bank") ?? throw new ArgumentException("bank is required."), animation = Str(c, "animation") ?? throw new ArgumentException("animation is required.");
                w.OpenGame(bank, animation);
                await WaitBuilt(w, 60000);
                return AnimState(w);
            }
            case "api.anim.new":
            {
                if ((Str(c, "kind") ?? "animation") == "style") w.NewStyle(Str(c, "name") ?? "Custom walk style", Str(c, "style_id"));
                else w.NewEmpty(Str(c, "name") ?? "New animation", Float(c, "seconds", 2));
                return AnimState(w);
            }
            case "api.anim.load":
            {
                string id = Str(c, "id") ?? Str(c, "name") ?? throw new ArgumentException("id (or name) is required.");
                if (Str(c, "kind") == "style") w.OpenStyle(s.Animations.GetStyle(id) ?? throw new KeyNotFoundException("No style " + id + " (library lists them)."));
                else w.OpenAnimation(s.Animations.Find(id) ?? throw new KeyNotFoundException("No animation " + id + " (library lists them)."));
                await WaitBuilt(w, 60000);
                return AnimState(w);
            }
            case "api.anim.get":
                return w.EditingStyle
                    ? new { ok = true, kind = "style", style = JsonNode.Parse(w.Style.ToJson()) }
                    : new { ok = true, kind = "animation", animation = JsonNode.Parse(w.Animation.ToJson()) };
            case "api.anim.put":
            {
                if (c.TryGetProperty("style", out var style))
                {
                    var value = LocomotionStyle.FromJson(style.GetRawText()) with { Id = w.Style.Id };
                    w.PutStyle(value);
                }
                else if (c.TryGetProperty("animation", out var anim))
                {
                    var value = AnimAsset.FromJson(anim.GetRawText());
                    value.Id = w.Animation.Id;
                    w.PutAnimation(value);
                    await WaitBuilt(w, 60000);
                }
                else throw new ArgumentException("animation or style (a whole document, as get returns it) is required.");
                return AnimState(w);
            }
            case "api.anim.set":
            {
                // Fields of the animation: name, notes, sourceClip, emptyDuration, settings {...}, mapping {joint: bone|""} (merged; null resets).
                // quiet: as a field of the details would (the details are not rebuilt unless their layout changes).
                bool quiet = c.TryGetProperty("quiet", out var q) && q.GetBoolean();
                w.EditAnimation(a =>
                {
                    var json = JsonNode.Parse(a.ToJson())!.AsObject();
                    if (c.TryGetProperty("set", out var set)) Merge(json, set);
                    else Merge(json, c);
                    var next = AnimAsset.FromJson(json.ToJsonString());
                    next.Id = a.Id;
                    return next;
                }, quiet);
                await WaitBuilt(w, 60000);
                return AnimState(w);
            }
            case "api.anim.key":
            {
                string action = Str(c, "action") ?? "add";
                string bone = Str(c, "bone") ?? w.SelectedJoint ?? throw new ArgumentException("bone (a joint of the game rig: Hips, Spine1, LeftArm...) is required.");
                if (!CyberpunkRig.Load(w.Body).Names.ContainsKey(bone)) throw new ArgumentException("No joint " + bone + " on the game rig (state lists the joints).");
                float time = Float(c, "time", w.Time);
                Vector3 V(string key, Vector3 fallback) => c.TryGetProperty(key, out var e) && e.ValueKind == JsonValueKind.Array ? new(e[0].GetSingle(), e[1].GetSingle(), e[2].GetSingle()) : fallback;
                w.SelectJoint(bone);
                w.EditAnimation(a =>
                {
                    var keys = a.Keys.ToList();
                    int at = keys.FindIndex(k => k.Bone == bone && MathF.Abs(k.Time - time) < 1e-3f);
                    switch (action)
                    {
                        case "remove": if (at >= 0) keys.RemoveAt(at); break;
                        case "clear": keys.RemoveAll(k => k.Bone == bone); break;
                        default:
                            var key = new AnimKey(bone, time, V("rotation", at >= 0 ? keys[at].Rotation : Vector3.Zero), V("move", at >= 0 ? keys[at].Move : Vector3.Zero));
                            if (at >= 0) keys[at] = key; else keys.Add(key);
                            break;
                    }
                    return a with { Keys = [.. keys] };
                });
                await WaitBuilt(w, 60000);
                return AnimState(w);
            }
            case "api.anim.select": w.SelectJoint(Str(c, "joint")); if (Str(c, "graph") is { } g) w.SelectGraph(g); return AnimState(w);
            case "api.anim.mapping":
            {
                if (w.Source is not { } source) throw new InvalidOperationException(w.SourceError.Length > 0 ? w.SourceError : "The animation open has no source skeleton (or it is still being read).");
                var mapping = AnimBuild.Mapping(w.Animation, source.Skeleton);
                return new
                {
                    ok = true, convention = BoneMapping.Convention(source.Skeleton), game_rig = AnimRetarget.IsGameRig(source.Skeleton),
                    source_bones = source.Skeleton.Bones.Select(b => new { name = b.Name, parent = b.Parent >= 0 ? source.Skeleton.Bones[b.Parent].Name : null }).ToArray(),
                    mapping, missing = BoneMapping.Missing(mapping, source.Skeleton), required = BoneMapping.Required, notes = source.Notes,
                    clips = source.Clips.Select(cl => new { name = cl.Name, frames = cl.Frames, fps = cl.Fps, seconds = Math.Round(cl.Duration, 3) }).ToArray()
                };
            }
            case "api.anim.style":
            {
                // Style edits: add_clip {animation (id|name), clip_id}, add_state {name, clip}, add_transition {from, to}, set {fields of the graph, merged}.
                if (!w.EditingStyle) w.ShowStyleMode(true);
                string action = Str(c, "action") ?? "set";
                object? made = null;
                switch (action)
                {
                    case "add_clip":
                        var asset = s.Animations.Find(Str(c, "animation") ?? throw new ArgumentException("animation (id or name of the library) is required.")) ?? throw new KeyNotFoundException("No such animation in the library.");
                        made = w.AddClipToStyle(asset);
                        if (Str(c, "clip_id") is { } clipId && made is string id && id != clipId)
                            w.EditStyle(gr => gr with
                            {
                                Clips = [.. gr.Clips.Select(x => x.Id == id ? x with { Id = clipId } : x)]
                            });
                        break;
                    case "add_state": made = w.AddState(Str(c, "name"), Str(c, "clip")); break;
                    case "add_transition": made = w.AddTransition(Str(c, "from"), Str(c, "to")); break;
                    default:
                        w.EditStyle(gr =>
                        {
                            var json = JsonNode.Parse(gr.ToJson())!.AsObject();
                            Merge(json, c.TryGetProperty("set", out var set) ? set : c);
                            return LocomotionGraph.FromJson(json.ToJsonString());
                        });
                        break;
                }
                await WaitStyle(w, 60000);
                return new { ok = true, made, state = AnimState(w) };
            }
            case "api.anim.package":
            {
                // Packages of the library: op list | create {name, animations, kind clips|style} | add {package, animation}
                // | target {package, folder, auto, example} | export {package, path} | bundle {id, name, packages, path}.
                string action = Str(c, "action") ?? "list";
                LocomotionStyle Package() => (Str(c, "package") is { } p ? s.Animations.GetStyle(p) : w.EditingStyle && w.Style.Id.Length > 0 ? s.Animations.GetStyle(w.Style.Id) : null)
                    ?? throw new KeyNotFoundException("package (id or name of a package of the library) is required.");
                object Describe(LocomotionStyle p) => new
                {
                    id = p.Id, style_id = p.Graph.Id, name = p.Name, kind = p.IsClipPackage ? "clips" : "style", resource = p.ResourceName,
                    clips = p.Graph.Clips.Select(x => new { id = x.Id, animation = x.Animation, name = x.Name }).ToArray(),
                    folder = p.Open77.ExportFolder, auto_export = p.Open77.AutoExport, write_example = p.Open77.WriteExample,
                    last_export = p.Open77.LastExport, up_to_date = p.Open77.LastExport is not null && p.Open77.LastStamp == p.Stamp(s.Animations.Get)
                };
                switch (action)
                {
                    case "bundle":
                    {
                        if (!c.TryGetProperty("packages", out var list) || list.ValueKind != JsonValueKind.Array)
                            throw new ArgumentException("packages is an array of saved package ids/names or absolute exported resource paths.");
                        var result = await s.ExportLocomotionCollectionAsync(
                            Str(c, "id") ?? throw new ArgumentException("A collection id is required."),
                            Str(c, "name") ?? Str(c, "id")!,
                            list.EnumerateArray().Select(p => p.GetString() ?? "").ToArray(),
                            Path.GetFullPath(Str(c, "path") ?? throw new ArgumentException("An output folder path is required.")));
                        if (result is null) throw new InvalidOperationException(s.Error.Length > 0 ? s.Error : "Collection export failed.");
                        return new { ok = true, resource = result.ResourceName, directory = result.ResourceDirectory,
                            zip = result.ZipPath, styles = result.Styles, clips = result.Clips, archives = result.Archives,
                            hint = "Each style keeps its id and transitions. After resource startup, read exports[resource]:catalogue(), then select its id with Open77.locomotion.set. Stop the original resources before loading this collection." };
                    }
                    case "create":
                    {
                        var assets = new List<AnimAsset>();
                        if (c.TryGetProperty("animations", out var items) && items.ValueKind == JsonValueKind.Array)
                            foreach (var item in items.EnumerateArray())
                                assets.Add(s.Animations.Find(item.GetString() ?? "") ?? throw new KeyNotFoundException("No animation " + item.GetString() + " in the library."));
                        string name = Str(c, "name") ?? "My animations";
                        if ((Str(c, "kind") ?? "clips") == "style")
                        {
                            w.NewStyle(name, Str(c, "style_id"));
                            foreach (var a in assets) w.AddClipToStyle(a);
                            w.SaveStyle();
                            return new { ok = true, package = Describe(s.Animations.GetStyle(w.Style.Id)!) };
                        }
                        var made = w.NewClipPackage(name, assets) ?? throw new InvalidOperationException("Not made.");
                        return new { ok = true, package = Describe(made) };
                    }
                    case "add":
                    {
                        var p = Package();
                        var a = s.Animations.Find(Str(c, "animation") ?? throw new ArgumentException("animation is required.")) ?? throw new KeyNotFoundException("No such animation.");
                        if (w.Style.Id != p.Id) w.OpenStyle(p);
                        w.AddClipToStyle(a);
                        w.SaveStyle();
                        return new { ok = true, package = Describe(s.Animations.GetStyle(p.Id)!) };
                    }
                    case "target":
                    {
                        var p = Package();
                        var t = p.Open77;
                        if (Str(c, "folder") is { } folder) t = t with { ExportFolder = Path.GetFullPath(folder) };
                        if (c.TryGetProperty("auto", out var auto)) t = t with { AutoExport = auto.GetBoolean() };
                        if (c.TryGetProperty("example", out var example)) t = t with { WriteExample = example.GetBoolean() };
                        var saved = s.Animations.SaveStyle(p with { Open77 = t });
                        if (w.Style.Id == saved.Id) w.OpenStyle(saved);
                        return new { ok = true, package = Describe(saved) };
                    }
                    case "export":
                    {
                        var p = Package();
                        if (w.EditingStyle && w.Style.Id == p.Id && w.StyleDirty) w.SaveStyle();
                        // A path given: there (and kept); else where the package goes.
                        var result = Str(c, "path") is { } path ? await s.ExportPackageAsync(p.Id, Path.GetFullPath(path)) : await w.ExportPackage(p.Id, chooseFolder: false);
                        if (result is null) throw new InvalidOperationException(s.Error.Length > 0 ? s.Error : "Export failed.");
                        return new { ok = true, resource = result.Result.ResourceName, directory = result.Result.ResourceDirectory, example = result.ExampleDirectory, package = Describe(s.Animations.GetStyle(p.Id)!) };
                    }
                    default:
                        return new { ok = true, packages = s.Animations.ListStyles().Select(Describe).ToArray() };
                }
            }
            case "api.anim.drive":
            {
                if (c.TryGetProperty("inputs", out var inputs) && inputs.ValueKind == JsonValueKind.Object)
                    foreach (var p in inputs.EnumerateObject()) w.SetInput(p.Name, p.Value.ValueKind == JsonValueKind.True ? 1 : p.Value.ValueKind == JsonValueKind.False ? 0 : p.Value.GetDouble());
                if (Str(c, "trigger") is { } trigger) w.Fire(trigger);
                // The preview runs while it is driven.
                if (!w.Playing) w.SetPlaying(true);
                await Task.Delay(Math.Clamp(Int(c, "settle_ms", 600), 0, 10000));
                return AnimState(w);
            }
            case "api.anim.play":
            {
                if (Str(c, "body") is { } body) w.SetBody(body.StartsWith("f", StringComparison.OrdinalIgnoreCase) || body.StartsWith("w", StringComparison.OrdinalIgnoreCase) ? AnimBody.Female : AnimBody.Male);
                if (c.TryGetProperty("restart", out var restart) && restart.GetBoolean()) w.Restart();
                if (c.TryGetProperty("playing", out var playing)) w.SetPlaying(playing.GetBoolean());
                if (c.TryGetProperty("speed", out var speed)) w.SetPlaybackSpeed(speed.GetSingle());
                if (c.TryGetProperty("loop", out var loop)) w.SetLoopPlayback(loop.GetBoolean());
                if (c.TryGetProperty("seek", out var seek)) w.Seek(seek.GetSingle());
                if (c.TryGetProperty("style", out var styleMode)) w.ShowStyleMode(styleMode.GetBoolean());
                await WaitBuilt(w, 60000);
                return AnimState(w);
            }
            case "api.anim.view":
            {
                var v = w.Scene3D ?? throw new InvalidOperationException("The animation scene is not ready.");
                SetAnimView(v, c);
                return new { ok = true, view = new { yaw = v.View.Yaw, pitch = v.View.Pitch, distance = v.View.Distance }, grid = v.ShowGrid, skeleton = v.ShowSkeleton, character = v.ShowCharacter, source = v.ShowSource, follow = v.Follow, root_motion = v.RootMotion };
            }
            case "api.anim.screenshot":
            {
                var v = w.Scene3D ?? throw new InvalidOperationException("The animation scene is not ready.");
                SetAnimView(v, c);
                if (c.TryGetProperty("time", out var time)) w.Seek(time.GetSingle());
                await WaitBuilt(w, 60000);
                await Task.Delay(Math.Clamp(Int(c, "settle_ms", 400), 50, 10000));
                var capture = v.Capture() ?? throw new InvalidOperationException("The animation scene could not be captured.");
                string path = Path.GetFullPath(Str(c, "path") ?? Path.Combine(Path.GetTempPath(), "ncwe-anim.png"));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, VfxImages.Png(capture.Pixels, capture.Width, capture.Height, Math.Clamp(Int(c, "max_width", 1100), 160, 3840)));
                return new { ok = true, path, time = w.Time, model = v.ModelStatus, failed = v.Failed };
            }
            case "api.anim.undo": w.Undo(Math.Clamp(Int(c, "steps", 1), 1, 200)); return AnimState(w);
            case "api.anim.redo": w.Redo(Math.Clamp(Int(c, "steps", 1), 1, 200)); return AnimState(w);
            case "api.anim.save":
            {
                if (w.EditingStyle) { var st = w.SaveStyle() ?? throw new InvalidOperationException("Not saved."); return new { ok = true, kind = "style", id = st.Id, style_id = st.Graph.Id, name = st.Name }; }
                if (Str(c, "name") is { Length: > 0 } name) w.EditAnimation(a => a with { Name = name });
                var saved = w.SaveAnimation() ?? throw new InvalidOperationException("Not saved.");
                return new { ok = true, kind = "animation", id = saved.Id, name = saved.Name, clip_id = saved.ClipId };
            }
            case "api.anim.export":
            {
                string path = Str(c, "path") ?? throw new ArgumentException("path (a folder outside the game) is required.");
                string kind = Str(c, "kind") ?? "clips";
                if (kind == "anims")
                {
                    var files = await s.ExportAnimsAsync(w.Animation, [AnimBody.Male, AnimBody.Female], path) ?? throw new InvalidOperationException(s.Error);
                    return new { ok = true, files };
                }
                LocomotionPackageResult? result;
                if (kind == "style")
                {
                    LocomotionGraph graph = Str(c, "id") is { } styleId ? (s.Animations.GetStyle(styleId) ?? throw new KeyNotFoundException("No style " + styleId)).Graph : w.Style.Graph;
                    if (Str(c, "id") is null && w.EditingStyle) w.SaveStyle();
                    result = await s.ExportLocomotionAsync(graph, path);
                }
                else
                {
                    var assets = new List<AnimAsset>();
                    foreach (var key in new[] { "ids", "names" })
                        if (c.TryGetProperty(key, out var items) && items.ValueKind == JsonValueKind.Array)
                            foreach (var item in items.EnumerateArray())
                                assets.Add(s.Animations.Find(item.GetString() ?? "") ?? throw new KeyNotFoundException("No animation " + item.GetString() + " in the library."));
                    if (assets.Count == 0 && !w.EditingStyle) { if (w.AnimationDirty || w.Animation.Id.Length == 0) w.SaveAnimation(); if (s.Animations.Get(w.Animation.Id) is { } open) assets.Add(open); }
                    string packageId = Str(c, "id") ?? "my_clips";
                    result = await s.ExportClipPackageAsync(packageId, Str(c, "name") ?? packageId, assets, path);
                }
                if (result is null) throw new InvalidOperationException(s.Error.Length > 0 ? s.Error : "Export failed.");
                return new
                {
                    ok = true, resource = result.ResourceName, directory = result.ResourceDirectory, revision = result.Revision, zip = result.ZipPath, archive_sha256 = result.ArchiveSha256, clips = result.Clips, variants = result.Variants,
                    hint = "Copy the resource folder into the server's resources and ensure it; a gameplay resource depends on it, calls Open77.locomotion.set(playerId, '<style id>') then playClip(playerId, '<clip id>'). Clients restart the game once to read the new archive."
                };
            }
            case "api.anim.rename":
            {
                string id = Str(c, "id") ?? throw new ArgumentException("id is required.");
                var a = s.Animations.Rename(id, Str(c, "name") ?? throw new ArgumentException("name is required.")) ?? throw new KeyNotFoundException("No animation " + id);
                return new { ok = true, id = a.Id, name = a.Name };
            }
            case "api.anim.duplicate":
            {
                var a = s.Animations.Duplicate(Str(c, "id") ?? w.Animation.Id) ?? throw new KeyNotFoundException("No such animation.");
                return new { ok = true, id = a.Id, name = a.Name };
            }
            case "api.anim.delete":
            {
                string id = Str(c, "id") ?? throw new ArgumentException("id is required.");
                bool deleted = Str(c, "kind") == "style" ? s.Animations.DeleteStyle(id) : s.Animations.Delete(id);
                return new { ok = deleted };
            }
            default: throw new ArgumentException("Unknown command " + op);
        }
    }

    private static void SetAnimView(AnimViewport v, JsonElement c)
    {
        if (c.TryGetProperty("yaw", out _) || c.TryGetProperty("pitch", out _) || c.TryGetProperty("distance", out _))
        {
            var now = v.View;
            v.SetView(Float(c, "yaw", now.Yaw), Float(c, "pitch", now.Pitch), Float(c, "distance", now.Distance));
        }
        if (c.TryGetProperty("frame", out var frame) && frame.GetBoolean()) v.Frame3D();
        if (c.TryGetProperty("grid", out var grid)) v.ShowGrid = grid.GetBoolean();
        if (c.TryGetProperty("skeleton", out var skeleton)) v.ShowSkeleton = skeleton.GetBoolean();
        if (c.TryGetProperty("character", out var character)) v.ShowCharacter = character.GetBoolean();
        if (c.TryGetProperty("source", out var source)) v.ShowSource = source.GetBoolean();
        if (c.TryGetProperty("follow", out var follow)) v.Follow = follow.GetBoolean();
        if (c.TryGetProperty("root_motion", out var root)) v.RootMotion = root.GetBoolean();
        if (c.TryGetProperty("background", out var bg) && bg.ValueKind == JsonValueKind.Array) v.Background = new(bg[0].GetSingle(), bg[1].GetSingle(), bg[2].GetSingle());
    }

    // The newest edit built (or failed), and the character read.
    private static async Task WaitBuilt(AnimWorkspace w, int timeoutMs)
    {
        var until = Environment.TickCount64 + timeoutMs;
        await Task.Delay(120);
        while (Environment.TickCount64 < until && (w.Building || w.Scene3D is { ModelStatus.Length: > 0, Failed: false } v && v.ModelStatus == Loc.T("Loading the character…"))) await Task.Delay(100);
    }

    private static async Task WaitStyle(AnimWorkspace w, int timeoutMs)
    {
        var until = Environment.TickCount64 + timeoutMs;
        await Task.Delay(120);
        while (Environment.TickCount64 < until && w.BuildingStyle) await Task.Delay(100);
    }

    // Fields of set into a document: keys match ignoring case and underscores; objects merge, the rest replaces.
    private static void Merge(JsonObject into, JsonElement set)
    {
        if (set.ValueKind != JsonValueKind.Object) throw new ArgumentException("set must be an object.");
        static string Norm(string k) => k.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();
        foreach (var p in set.EnumerateObject())
        {
            if (p.Name is "action" or "path") continue;
            string key = into.Select(kv => kv.Key).FirstOrDefault(k => Norm(k) == Norm(p.Name)) ?? p.Name;
            if (p.Value.ValueKind == JsonValueKind.Object && into[key] is JsonObject inner) Merge(inner, p.Value);
            else into[key] = JsonNode.Parse(p.Value.GetRawText());
        }
    }

    private static object AnimState(AnimWorkspace w)
    {
        var v = w.Scene3D;
        var built = w.Built;
        object scene = v is null ? null! : new
        {
            time = Math.Round(w.Time, 3), playing = w.Playing, body = w.Body.ToString().ToLowerInvariant(), fps = Math.Round(v.Fps), worst_frame_ms = Math.Round(v.WorstFrameMs, 1),
            gc0 = v.Collections.Gen0, gc2 = v.Collections.Gen2, failed = v.Failed, model = v.ModelStatus, view = new { yaw = v.View.Yaw, pitch = v.View.Pitch, distance = v.View.Distance }
        };
        if (w.EditingStyle)
        {
            var st = w.Style; var snap = w.Snapshot;
            return new
            {
                ok = true, open = w.IsOpen, kind = "style", id = st.Id, style_id = st.Graph.Id, name = st.Name, dirty = w.StyleDirty, errors = st.Graph.Validate(),
                states = st.Graph.States.Select(x => new { id = x.Id, name = x.Name, motion = x.Motion.Type, clip = x.Motion.Clip, points = x.Motion.Points.Length }).ToArray(),
                transitions = st.Graph.Transitions.Select(t => new { id = t.Id, from = t.From, to = t.To, conditions = t.Conditions.Select(k => $"{k.Parameter} {k.Operator} {k.Value}").ToArray() }).ToArray(),
                clips = st.Graph.Clips.Select(cl => new { id = cl.Id, animation = cl.Animation, error = w.StyleClipErrors.GetValueOrDefault(cl.Id) }).ToArray(),
                building = w.BuildingStyle,
                preview = snap is null ? null : new { state = snap.State, phase = Math.Round(snap.Phase, 3), transition = snap.Transition, samples = snap.Samples.Select(x => new { clip = x.Clip, weight = Math.Round(x.Weight, 3) }).ToArray(), native_weight = Math.Round(snap.NativeWeight, 3), parameters = snap.Parameters },
                scene
            };
        }
        var a = w.Animation;
        return new
        {
            ok = true, open = w.IsOpen, kind = "animation", id = a.Id, name = a.Name, clip_id = a.ClipId, dirty = w.AnimationDirty, source = a.Kind.ToString().ToLowerInvariant(),
            settings = JsonNode.Parse(JsonSerializer.Serialize(a.Settings, AnimAsset.Json)), keys = a.Keys.Length, selected_joint = w.SelectedJoint,
            building = w.Building, error = w.BuildError.Length > 0 ? w.BuildError : null,
            built = built is null ? null : new { frames = built.Frames, fps = built.Fps, seconds = Math.Round(built.Duration, 3), rig = built.Rig.Id, hip_scale = Math.Round(built.HipScale, 4), ground_offset = Math.Round(built.GroundOffset, 4), loop_seam = a.Settings.Loop ? new { degrees = Math.Round(built.LoopSeam().Degrees, 2), metres = Math.Round(built.LoopSeam().Metres, 4) } : null, notes = built.Notes },
            source_clips = w.Source?.Clips.Select(cl => cl.Name).ToArray(),
            scene
        };
    }
}
