// SPDX-License-Identifier: GPL-3.0-only
using System.Text.Json;
using System.Text.Json.Nodes;
using NCWE.Core.Fx;
using NCWE.Studio.Session;
using NCWE.Studio.Vfx;

namespace NCWE.Studio;

// api.vfx.*: the VFX workspace for agents (the NCWE MCP server's vfx_editor tool). What an agent
// does there the user sees: the workspace opens, what is edited is selected, the scene plays it.
// Effects are JSON (VfxAsset, snake_case); "target" names a part: effect, emitter:<i|name>,
// module:<emitter>/<i|kind>, renderer:<emitter>, light:<i|name>, sound:<i>; "set" merges fields
// into it (a module takes its parameters by key; values take a number, [x,y,z], {"random":[a,b]},
// {"ramp":[a,b]}, {"curve":[[t,v],...]} or the full {"mode","a","b","keys"} form).
internal sealed partial class Automation
{
    private async Task<object> VfxApi(StudioSession s, string op, JsonElement c)
    {
        var w = _window.Vfx;
        // Every command but the catalog shows the workspace: the user watches what the agent does.
        if (op is not ("api.vfx.catalog" or "api.vfx.state" or "api.vfx.library") && !w.IsOpen && !(op == "api.vfx.open" && c.TryGetProperty("on", out var on0) && !on0.GetBoolean()))
            if (!_window.SetVfxOpen(true)) throw new InvalidOperationException("Open the game first: the VFX editor needs its pictures.");
        var d = w.Document;
        switch (op)
        {
            case "api.vfx.state": return VfxState(w);
            case "api.vfx.open":
                _window.SetVfxOpen(!c.TryGetProperty("on", out var on) || on.GetBoolean());
                return VfxState(w);
            case "api.vfx.catalog": return VfxCatalogJson();
            case "api.vfx.library":
                return new { ok = true, effects = s.Vfx.List().Select(a => new { id = a.Id, name = a.Name, emitters = a.Emitters.Count, seconds = a.Length, loops = a.Loop, source = a.Source, modified = a.Modified }).ToArray() };
            case "api.vfx.new":
            {
                string preset = Str(c, "preset") ?? "empty";
                var asset = (VfxPresets.Effect(preset) ?? throw new ArgumentException("preset: " + string.Join(", ", VfxPresets.Effects.Select(p => p.Key)))).Make();
                if (Str(c, "name") is { Length: > 0 } name) asset.Name = name;
                if (c.TryGetProperty("effect", out var full)) asset = ParseAsset(full);
                w.NewEffect(asset);
                return VfxState(w);
            }
            case "api.vfx.load":
            {
                string id = Str(c, "id") ?? Str(c, "name") ?? throw new ArgumentException("id (or name) of an effect of the library is required.");
                var asset = s.Vfx.Find(id) ?? throw new KeyNotFoundException("No effect " + id + " in the library (api.vfx.library lists them).");
                if (d.Dirty && d.Asset.Emitters.Count > 0) w.Save();
                w.Open(asset);
                return VfxState(w);
            }
            case "api.vfx.from_game":
            {
                string path = Str(c, "path") ?? throw new ArgumentException("path of a .effect or .particle of the game is required.");
                if (s.Index is null || !s.Index.Contains(path)) throw new FileNotFoundException("The game has no " + path + " (search_assets kind effect/particle finds them).");
                if (!w.OpenGame(path)) throw new InvalidDataException(path + " could not be read.");
                return VfxState(w);
            }
            case "api.vfx.import":
            {
                // A package: a folder (or one .vfx.json) of effects with their PNG pictures.
                string path = Str(c, "path") ?? throw new ArgumentException("path of a folder of .vfx.json effects (or one .vfx.json) is required.");
                if (!File.Exists(path) && !Directory.Exists(path)) throw new FileNotFoundException("No such file or folder: " + path);
                var saved = s.Vfx.ImportPackage(path, Str(c, "prefix"));
                if (saved.Count > 0) w.Open(saved[0]);
                return new { ok = true, imported = saved.Select(a => new { id = a.Id, name = a.Name, emitters = a.Emitters.Count }).ToArray(), open = saved.FirstOrDefault()?.Id };
            }
            case "api.vfx.texture":
            {
                // An image file as a picture of the library; the reply's path goes in a renderer's textures.
                string path = Str(c, "path") ?? throw new ArgumentException("path of an image file is required.");
                return new { ok = true, path = w.ImportTexture(path, Str(c, "name")) };
            }
            case "api.vfx.textures":
                return new { ok = true, textures = s.Vfx.Textures().Select(t => new { name = t, path = VfxPaths.Texture(t) }).ToArray() };
            case "api.vfx.get":
                return new { ok = true, effect = JsonNode.Parse(d.Asset.ToJson(false)), selection = Selection(d.Selection) };
            case "api.vfx.put":
            {
                if (!c.TryGetProperty("effect", out var full)) throw new ArgumentException("effect (the whole effect as api.vfx.get returns it) is required.");
                d.Replace(ParseAsset(full));
                return VfxState(w);
            }
            case "api.vfx.edit":
            {
                var target = Target(d.Asset, Str(c, "target") ?? "effect");
                if (!c.TryGetProperty("set", out var set) || set.ValueKind != JsonValueKind.Object) throw new ArgumentException("set (an object of the fields to change) is required.");
                Apply(d, target, JsonNode.Parse(set.GetRawText())!.AsObject());
                d.Select(target.Selection);
                return new { ok = true, target = target.Name, selection = Selection(d.Selection), part = Part(d.Asset, target) };
            }
            case "api.vfx.add":
            {
                string what = Str(c, "what") ?? throw new ArgumentException("what: emitter, module, light, sound or burst.");
                VfxTarget made;
                switch (what)
                {
                    case "emitter":
                    {
                        var emitter = c.TryGetProperty("emitter", out var full) && full.ValueKind == JsonValueKind.Object ? ParseNode<VfxEmitter>(JsonNode.Parse(full.GetRawText())!)
                            : (VfxPresets.Emitter(Str(c, "preset") ?? "empty") ?? throw new ArgumentException("preset: " + string.Join(", ", VfxPresets.Emitters.Select(p => p.Key)))).Make();
                        if (Str(c, "name") is { Length: > 0 } name) emitter.Name = name;
                        int at = d.AddEmitter(emitter, Int(c, "at", -1));
                        made = Target(d.Asset, "emitter:" + at);
                        break;
                    }
                    case "module":
                    {
                        var owner = Target(d.Asset, "emitter:" + (Str(c, "emitter") ?? Int(c, "emitter", 0).ToString()));
                        string kind = Str(c, "kind") ?? throw new ArgumentException("kind: a module key of api.vfx.catalog.");
                        var def = VfxCatalog.Module(kind) ?? throw new ArgumentException("No module " + kind + ": " + string.Join(", ", VfxCatalog.Modules.Select(m => m.Key)));
                        int index = d.AddModule(owner.Emitter, def.Kind);
                        made = Target(d.Asset, $"module:{owner.Emitter}/{index}");
                        break;
                    }
                    case "light":
                        d.Edit(a => a.Lights.Add(new VfxLight { Name = Str(c, "name") ?? "Light " + (a.Lights.Count + 1) }), structure: true);
                        made = Target(d.Asset, "light:" + (d.Asset.Lights.Count - 1)); break;
                    case "sound":
                        d.Edit(a => a.Sounds.Add(new VfxSound { Event = Str(c, "event") ?? "" }), structure: true);
                        made = Target(d.Asset, "sound:" + (d.Asset.Sounds.Count - 1)); break;
                    case "burst":
                    {
                        var owner = Target(d.Asset, "emitter:" + (Str(c, "emitter") ?? Int(c, "emitter", 0).ToString()));
                        d.Edit(a => a.Emitters[owner.Emitter].Bursts.Add(new VfxBurst { Time = Float(c, "time", 0), Count = Int(c, "count", 10), TimeRange = Float(c, "time_range", 0), Repeat = Float(c, "repeat", 0) }), structure: true);
                        made = owner with { Selection = new(VfxPart.Emission, owner.Emitter) }; break;
                    }
                    default: throw new ArgumentException("what: emitter, module, light, sound or burst.");
                }
                if (c.TryGetProperty("set", out var set) && set.ValueKind == JsonValueKind.Object) Apply(d, made, JsonNode.Parse(set.GetRawText())!.AsObject());
                d.Select(made.Selection);
                return new { ok = true, target = made.Name, selection = Selection(d.Selection), part = Part(d.Asset, made) };
            }
            case "api.vfx.remove":
            {
                var target = Target(d.Asset, Str(c, "target") ?? throw new ArgumentException("target is required."));
                switch (target.Kind)
                {
                    case "emitter": d.RemoveEmitter(target.Emitter); break;
                    case "module": d.RemoveModule(target.Emitter, target.Index); break;
                    case "light": d.Edit(a => a.Lights.RemoveAt(target.Index), structure: true); break;
                    case "sound": d.Edit(a => a.Sounds.RemoveAt(target.Index), structure: true); break;
                    case "burst": d.Edit(a => a.Emitters[target.Emitter].Bursts.RemoveAt(Int(c, "index", 0)), structure: true); break;
                    default: throw new ArgumentException("Only emitters, modules, lights and sounds are removed.");
                }
                return VfxState(w);
            }
            case "api.vfx.move":
            {
                var target = Target(d.Asset, Str(c, "target") ?? throw new ArgumentException("target is required."));
                int to = Int(c, "to", -1);
                if (target.Kind == "emitter") d.MoveEmitter(target.Emitter, to);
                else if (target.Kind == "module") d.MoveModule(target.Emitter, target.Index, to);
                else throw new ArgumentException("Emitters and modules are moved.");
                return VfxState(w);
            }
            case "api.vfx.select":
            {
                var target = Target(d.Asset, Str(c, "target") ?? "effect");
                d.Select(target.Selection);
                // curve: a value of the target shown in the curve editor (module parameter key, "rate", "radius", "intensity").
                if (Str(c, "curve") is { } key)
                {
                    var (channels, color) = target.Kind == "module" && d.Asset.Emitters[target.Emitter].Modules[target.Index].Def.Param(key) is { Type: VfxParamType.Value } p ? (p.Channels, p.Color)
                        : key is "rate" or "radius" or "intensity" ? (1, false) : throw new ArgumentException("curve: a value parameter of the target.");
                    var owner = target.Kind == "emitter" ? new VfxSelection(VfxPart.Emission, target.Emitter) : target.Selection;
                    w.EditCurve(owner, key, channels, color, key);
                }
                return new { ok = true, selection = Selection(d.Selection) };
            }
            case "api.vfx.undo": { int n = Math.Max(1, Int(c, "steps", 1)), done = 0; while (done < n && d.Undo()) done++; return new { ok = true, undone = done }; }
            case "api.vfx.redo": { int n = Math.Max(1, Int(c, "steps", 1)), done = 0; while (done < n && d.Redo()) done++; return new { ok = true, redone = done }; }
            case "api.vfx.save":
            {
                if (Str(c, "name") is { Length: > 0 } name) d.Edit(a => a.Name = name, structure: true);
                var saved = w.Save() ?? throw new InvalidOperationException("The library is not available.");
                return new { ok = true, id = saved.Id, name = saved.Name, effect_path = VfxPaths.Effect(saved.Id) };
            }
            case "api.vfx.place":
            {
                // The open effect saved, placed in the world (in front of the camera, or at position [x,y,z]); the workspace closes.
                System.Numerics.Vector3? at = c.TryGetProperty("position", out var p) && p.ValueKind == JsonValueKind.Array && p.GetArrayLength() == 3 ? new(p[0].GetSingle(), p[1].GetSingle(), p[2].GetSingle()) : null;
                string id = _window.PlaceVfx(at) ?? throw new InvalidOperationException("The effect could not be placed (save it first, open the game).");
                return new { ok = true, id, resource = VfxPaths.Effect(d.Asset.Id), hint = "An Effect element of the project: it plays in the 3D view and an export (ArchiveXL or Open77) writes its game files." };
            }
            case "api.vfx.export":
            {
                // Library effects alone as an ArchiveXL mod (no world): {ids|names, path, name}.
                var ids = new List<string>();
                if (c.TryGetProperty("ids", out var idList) && idList.ValueKind == JsonValueKind.Array)
                    ids.AddRange(idList.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0));
                if (c.TryGetProperty("names", out var nameList) && nameList.ValueKind == JsonValueKind.Array)
                    foreach (var n in nameList.EnumerateArray().Select(x => x.GetString() ?? ""))
                        ids.Add((s.Vfx.Find(n) ?? throw new ArgumentException($"No effect {n} in the library.")).Id);
                foreach (var i in ids) if (s.Vfx.Get(i) is null) throw new ArgumentException($"No effect with id {i} in the library.");
                string path = Str(c, "path") ?? throw new ArgumentException("path (an export folder outside the game) is required.");
                var result = await s.ExportLibraryEffectsAsync(ids.Distinct().ToArray(), path, Str(c, "name") ?? "VFX library effects")
                    ?? throw new InvalidOperationException(s.Error.Length > 0 ? s.Error : "Export failed.");
                return new { ok = true, directory = result.Directory, effects = ids.Distinct().Select(i => new { id = i, effect = VfxPaths.Effect(i) }).ToArray(),
                    hint = "archive\\pc\\mod of the directory goes into the game (or zipped as an Open77 resource's preload_mod); the effects play by their effect paths." };
            }
            case "api.vfx.rename": { var a = s.Vfx.Rename(Str(c, "id") ?? throw new ArgumentException("id is required."), Str(c, "name") ?? ""); return new { ok = true, id = a.Id, name = a.Name }; }
            case "api.vfx.duplicate": { var a = s.Vfx.Duplicate(Str(c, "id") ?? d.Asset.Id); return new { ok = true, id = a.Id, name = a.Name }; }
            case "api.vfx.delete": { s.Vfx.Delete(Str(c, "id") ?? throw new ArgumentException("id is required.")); return new { ok = true }; }
            case "api.vfx.play":
            {
                var v = w.Scene3D ?? throw new InvalidOperationException("The VFX scene is not ready.");
                if (c.TryGetProperty("playing", out var playing)) w.SetPlaying(playing.GetBoolean());
                if (c.TryGetProperty("speed", out var speed)) v.Speed = Math.Clamp(speed.GetSingle(), .01f, 10);
                if (c.TryGetProperty("loop", out var loop)) v.LoopPlayback = loop.GetBoolean();
                if (Str(c, "motion") is { } motion) v.Motion = Enum.Parse<VfxViewport.MotionKind>(motion, true);
                if (c.TryGetProperty("restart", out var restart) && restart.GetBoolean()) v.Restart();
                if (c.TryGetProperty("seek", out var seek)) v.Seek(seek.GetSingle());
                return VfxState(w);
            }
            case "api.vfx.view":
            {
                var v = w.Scene3D ?? throw new InvalidOperationException("The VFX scene is not ready.");
                if (c.TryGetProperty("frame", out var frame) && frame.GetBoolean()) v.FrameEffect();
                if (c.TryGetProperty("yaw", out _) || c.TryGetProperty("pitch", out _) || c.TryGetProperty("distance", out _))
                {
                    var now = v.View;
                    v.SetView(Float(c, "yaw", now.Yaw), Float(c, "pitch", now.Pitch), c.TryGetProperty("distance", out var dist) ? dist.GetSingle() : null);
                }
                if (c.TryGetProperty("grid", out var grid)) v.ShowGrid = grid.GetBoolean();
                if (c.TryGetProperty("shapes", out var shapes)) v.ShowShapes = shapes.GetBoolean();
                if (c.TryGetProperty("bounds", out var bounds)) v.ShowBounds = bounds.GetBoolean();
                if (c.TryGetProperty("background", out var bg) && bg.ValueKind == JsonValueKind.Array) v.Background = new(bg[0].GetSingle(), bg[1].GetSingle(), bg[2].GetSingle());
                if (c.TryGetProperty("exposure", out var exposure)) v.Exposure = exposure.GetSingle();
                return new { ok = true, view = new { yaw = v.View.Yaw, pitch = v.View.Pitch, distance = v.View.Distance }, grid = v.ShowGrid, shapes = v.ShowShapes, bounds = v.ShowBounds, exposure = v.Exposure };
            }
            case "api.vfx.screenshot":
            {
                var v = w.Scene3D ?? throw new InvalidOperationException("The VFX scene is not ready.");
                if (c.TryGetProperty("yaw", out _) || c.TryGetProperty("pitch", out _) || c.TryGetProperty("distance", out _))
                {
                    var now = v.View;
                    v.SetView(Float(c, "yaw", now.Yaw), Float(c, "pitch", now.Pitch), c.TryGetProperty("distance", out var dist) ? dist.GetSingle() : null);
                }
                if (c.TryGetProperty("frame", out var frame) && frame.GetBoolean()) v.FrameEffect();
                if (c.TryGetProperty("time", out var time)) { w.SetPlaying(false); v.Seek(time.GetSingle()); }
                // A few frames with the final state (and the pictures read in).
                await Task.Delay(Math.Clamp(Int(c, "settle_ms", 400), 50, 5000));
                var capture = v.Capture() ?? throw new InvalidOperationException("The VFX scene could not be captured.");
                string path = Path.GetFullPath(Str(c, "path") ?? Path.Combine(Path.GetTempPath(), "ncwe-vfx.png"));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, VfxImages.Png(capture.Pixels, capture.Width, capture.Height, Math.Clamp(Int(c, "max_width", 1100), 160, 3840)));
                return new { ok = true, path, time = v.Time, particles = v.Particles, emitters_drawn = v.Emitters.Shown, emitters = v.Emitters.Total, renderer = v.Diagnostic() };
            }
            default: throw new ArgumentException("Unknown command " + op);
        }
    }

    private static object Selection(VfxSelection s) => new { part = s.Part.ToString().ToLowerInvariant(), emitter = s.Emitter, index = s.Index };

    private static object VfxState(VfxWorkspace w)
    {
        var d = w.Document; var a = d.Asset; var v = w.Scene3D;
        return new
        {
            ok = true, open = w.IsOpen, id = a.Id, name = a.Name, saved = d.IsSaved, dirty = d.Dirty, seconds = a.Length, loops = a.Loop, source = a.Source,
            emitters = a.Emitters.Select((e, i) => new
            {
                index = i, name = e.Name, enabled = e.Enabled, solo = e.Solo, drawn = VfxCompiler.ToEmitter(e, 1).Drawable, drawer = e.Renderer.Drawer.ToString(), shader = e.Renderer.Shader.ToString(),
                modules = e.Modules.Select((m, k) => new { index = k, kind = m.Def.Key, enabled = m.Enabled }).ToArray()
            }).ToArray(),
            lights = a.Lights.Count, sounds = a.Sounds.Count, selection = Selection(d.Selection), can_undo = d.CanUndo, can_redo = d.CanRedo,
            scene = v is null ? null : new { time = v.Time, playing = v.Playing, particles = v.Particles, fps = Math.Round(v.Fps), failed = v.Failed, view = new { yaw = v.View.Yaw, pitch = v.View.Pitch, distance = v.View.Distance } }
        };
    }

    private static object VfxCatalogJson() => new
    {
        ok = true,
        modules = VfxCatalog.Modules.Select(m => new
        {
            key = m.Key, label = m.Label, stage = m.Stage.ToString().ToLowerInvariant(), description = m.Description, played_in_editor = m.Simulated,
            parameters = m.Params.Select(p => new
            {
                key = p.Key, label = p.Label, type = p.Type.ToString().ToLowerInvariant(), channels = p.Channels, color = p.Color, unit = p.Unit, hint = p.Hint,
                @default = p.Type == VfxParamType.Value ? (object?)JsonNode.Parse(JsonSerializer.Serialize(p.DefaultValue, VfxAsset.CompactJson)) : p.Default, min = p.Min, max = p.Max
            }).ToArray()
        }).ToArray(),
        drawers = VfxCatalog.Drawers.Select(d => new { drawer = JsonNamingPolicy.SnakeCaseLower.ConvertName(d.Drawer.ToString()), label = d.Label, hint = d.Hint }).ToArray(),
        materials = new
        {
            blackbody = new { template = VfxCatalog.BlackbodyTemplate, textures = VfxCatalog.TextureSlots(FxShader.Blackbody), parameters = VfxCatalog.BlackbodyParams },
            generic = new { template = VfxCatalog.GenericTemplate, textures = VfxCatalog.TextureSlots(FxShader.Generic), parameters = VfxCatalog.GenericParams },
            mesh = new { template = VfxCatalog.MeshTemplate, parameters = VfxCatalog.MeshParams }
        },
        textures = VfxCatalog.SuggestedTextures.Select(t => new { path = t.Path, label = t.Label, shader = t.Shader.ToString().ToLowerInvariant(), columns = t.Columns, rows = t.Rows }).ToArray(),
        emitter_presets = VfxPresets.Emitters.Select(p => new { key = p.Key, label = p.Label, description = p.Description }).ToArray(),
        effect_presets = VfxPresets.Effects.Select(p => new { key = p.Key, label = p.Label, description = p.Description }).ToArray(),
        values = "A value: a number or [x,y,z] (constant), {\"random\":[min,max]}, {\"ramp\":[start,end]}, {\"curve\":[[t,v],...]} (t 0..1 over the life; v a number or [x,y,z]), or {\"mode\":\"random\",\"a\":[...],\"b\":[...],\"uniform\":true}.",
        units = "Sizes are half extents in metres; rotations in turns (1 = 360°); colors 0..1; game space Z up."
    };

    // --- Targets ----------------------------------------------------------------------------------------

    private readonly record struct VfxTarget(string Kind, string Name, int Emitter, int Index, VfxSelection Selection);

    private static VfxTarget Target(VfxAsset a, string text)
    {
        string kind = text, rest = "";
        int colon = text.IndexOf(':');
        if (colon >= 0) { kind = text[..colon].Trim().ToLowerInvariant(); rest = text[(colon + 1)..].Trim(); }
        int Emitter(string name)
        {
            if (int.TryParse(name, out int i) && i >= 0 && i < a.Emitters.Count) return i;
            int found = a.Emitters.FindIndex(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            return found >= 0 ? found : throw new KeyNotFoundException($"No emitter {name}: " + string.Join(", ", a.Emitters.Select((e, k) => $"{k} {e.Name}")));
        }
        switch (kind)
        {
            case "effect": return new("effect", "effect", -1, -1, VfxSelection.Effect);
            case "emitter": case "emission": { int e = Emitter(rest); return new("emitter", "emitter:" + e, e, -1, new(kind == "emission" ? VfxPart.Emission : VfxPart.Emitter, e)); }
            case "renderer": case "render": { int e = Emitter(rest); return new("renderer", "renderer:" + e, e, -1, new(VfxPart.Renderer, e)); }
            case "burst": { int e = Emitter(rest); return new("burst", "burst:" + e, e, -1, new(VfxPart.Emission, e)); }
            case "module":
            {
                int slash = rest.LastIndexOf('/');
                if (slash < 0) throw new ArgumentException("module:<emitter>/<index or kind>, e.g. module:0/lifetime.");
                int e = Emitter(rest[..slash]); string m = rest[(slash + 1)..];
                var list = a.Emitters[e].Modules;
                int index = int.TryParse(m, out int k) && k >= 0 && k < list.Count ? k : list.FindIndex(x => x.Def.Key.Equals(m, StringComparison.OrdinalIgnoreCase) || x.Kind.ToString().Equals(m, StringComparison.OrdinalIgnoreCase));
                if (index < 0) throw new KeyNotFoundException($"Emitter {a.Emitters[e].Name} has no module {m}: " + string.Join(", ", list.Select((x, n) => $"{n} {x.Def.Key}")));
                return new("module", $"module:{e}/{index}", e, index, new(VfxPart.Module, e, index));
            }
            case "light":
            {
                int i = int.TryParse(rest, out int k) ? k : a.Lights.FindIndex(l => l.Name.Equals(rest, StringComparison.OrdinalIgnoreCase));
                if (i < 0 || i >= a.Lights.Count) throw new KeyNotFoundException("No light " + rest);
                return new("light", "light:" + i, -1, i, new(VfxPart.Light, -1, i));
            }
            case "sound":
            {
                int i = int.TryParse(rest, out int k) ? k : a.Sounds.FindIndex(x => x.Event.Equals(rest, StringComparison.OrdinalIgnoreCase));
                if (i < 0 || i >= a.Sounds.Count) throw new KeyNotFoundException("No sound " + rest);
                return new("sound", "sound:" + i, -1, i, new(VfxPart.Sound, -1, i));
            }
            default: throw new ArgumentException("target: effect, emitter:<i|name>, emission:<emitter>, module:<emitter>/<i|kind>, renderer:<emitter>, light:<i|name>, sound:<i>.");
        }
    }

    private static object? Part(VfxAsset a, VfxTarget t) => t.Kind switch
    {
        "emitter" or "burst" => JsonNode.Parse(JsonSerializer.Serialize(a.Emitters[t.Emitter], VfxAsset.CompactJson)),
        "renderer" => JsonNode.Parse(JsonSerializer.Serialize(a.Emitters[t.Emitter].Renderer, VfxAsset.CompactJson)),
        "module" => JsonNode.Parse(JsonSerializer.Serialize(a.Emitters[t.Emitter].Modules[t.Index], VfxAsset.CompactJson)),
        "light" => JsonNode.Parse(JsonSerializer.Serialize(a.Lights[t.Index], VfxAsset.CompactJson)),
        "sound" => JsonNode.Parse(JsonSerializer.Serialize(a.Sounds[t.Index], VfxAsset.CompactJson)),
        _ => new { name = a.Name, length = a.Length, loop = a.Loop, prewarm = a.Prewarm, emitters = a.Emitters.Count }
    };

    // Merges set into the part (one undo step): the part as JSON, its fields replaced (objects merged), read back.
    private static void Apply(VfxDocument d, VfxTarget t, JsonObject set)
    {
        // A failure leaves the effect as it was: the change is made on a copy the document only keeps when it ends.
        d.Edit(a =>
        {
            {
                switch (t.Kind)
                {
                    case "effect":
                    {
                        var node = JsonNode.Parse(a.ToJson(false))!.AsObject();
                        foreach (var key in new[] { "emitters", "lights", "sounds", "id" }) if (set.ContainsKey(key)) throw new ArgumentException($"{key}: edit them through their own targets (or api.vfx.put the whole effect).");
                        Merge(node, set);
                        var next = VfxAsset.FromJson(node.ToJsonString());
                        a.Name = next.Name; a.Length = next.Length; a.Loop = next.Loop; a.LoopStart = next.LoopStart; a.LoopEnd = next.LoopEnd; a.Prewarm = next.Prewarm;
                        a.AutoHideDistance = next.AutoHideDistance; a.Notes = next.Notes; a.Source = next.Source;
                        break;
                    }
                    case "emitter":
                    {
                        var node = JsonNode.Parse(JsonSerializer.Serialize(a.Emitters[t.Emitter], VfxAsset.CompactJson))!.AsObject();
                        if (set["spawn_rate"] is { } rate) set["spawn_rate"] = ValueNode(rate);
                        Merge(node, set);
                        var next = ParseNode<VfxEmitter>(node);
                        if (!next.Name.Equals(a.Emitters[t.Emitter].Name, StringComparison.Ordinal)) next.Name = a.UniqueEmitterName(next.Name, a.Emitters[t.Emitter]);
                        a.Emitters[t.Emitter] = next;
                        break;
                    }
                    case "renderer":
                    {
                        var node = JsonNode.Parse(JsonSerializer.Serialize(a.Emitters[t.Emitter].Renderer, VfxAsset.CompactJson))!.AsObject();
                        Merge(node, set);
                        a.Emitters[t.Emitter].Renderer = ParseNode<VfxRenderer>(node);
                        break;
                    }
                    case "module":
                    {
                        var module = a.Emitters[t.Emitter].Modules[t.Index];
                        var def = module.Def;
                        // Parameters by their keys, beside the module's own fields (enabled, values, numbers, flags).
                        var node = JsonNode.Parse(JsonSerializer.Serialize(module, VfxAsset.CompactJson))!.AsObject();
                        var direct = new JsonObject();
                        foreach (var (key, value) in set.ToList())
                        {
                            if (def.Param(key) is not { } p) { direct[key] = value?.DeepClone(); continue; }
                            string bag = p.Type switch { VfxParamType.Value => "values", VfxParamType.Toggle => "flags", _ => "numbers" };
                            node[bag] ??= new JsonObject();
                            node[bag]![p.Key] = p.Type switch
                            {
                                VfxParamType.Value => ValueNode(value!),
                                VfxParamType.Toggle => JsonValue.Create(value!.GetValueKind() == JsonValueKind.True || value.GetValueKind() == JsonValueKind.Number && value.GetValue<double>() != 0),
                                _ => value is JsonArray array ? array.DeepClone() : new JsonArray(value!.DeepClone())
                            };
                        }
                        foreach (var key in direct.Select(p => p.Key).ToList())
                            if (key is not ("enabled" or "values" or "numbers" or "flags")) throw new ArgumentException($"{def.Key} has no parameter {key}: " + string.Join(", ", def.Params.Select(p => p.Key)));
                        if (direct["values"] is JsonObject values) foreach (var (k, v) in values.ToList()) values[k] = ValueNode(v!);
                        Merge(node, direct);
                        node["kind"] = JsonValue.Create(JsonNamingPolicy.SnakeCaseLower.ConvertName(module.Kind.ToString()));
                        a.Emitters[t.Emitter].Modules[t.Index] = ParseNode<VfxModule>(node);
                        break;
                    }
                    case "light":
                    {
                        var node = JsonNode.Parse(JsonSerializer.Serialize(a.Lights[t.Index], VfxAsset.CompactJson))!.AsObject();
                        foreach (var key in new[] { "radius", "intensity" }) if (set[key] is { } v) set[key] = ValueNode(v);
                        Merge(node, set);
                        a.Lights[t.Index] = ParseNode<VfxLight>(node);
                        break;
                    }
                    case "sound":
                    {
                        var node = JsonNode.Parse(JsonSerializer.Serialize(a.Sounds[t.Index], VfxAsset.CompactJson))!.AsObject();
                        Merge(node, set);
                        a.Sounds[t.Index] = ParseNode<VfxSound>(node);
                        break;
                    }
                    default: throw new ArgumentException("This target is not edited with set.");
                }
            }
        }, structure: true);
    }

    private static T ParseNode<T>(JsonNode node) => JsonSerializer.Deserialize<T>(node.ToJsonString(), VfxAsset.Json) ?? throw new JsonException("Empty " + typeof(T).Name);

    private static VfxAsset ParseAsset(JsonElement e) => VfxAsset.FromJson(e.ValueKind == JsonValueKind.String ? e.GetString()! : e.GetRawText());

    // Objects merged key by key; anything else replaced.
    private static void Merge(JsonObject target, JsonObject patch)
    {
        foreach (var (key, value) in patch.ToList())
        {
            if (value is JsonObject child && target[key] is JsonObject existing && !LooksLikeValue(child)) Merge(existing, child);
            else target[key] = value?.DeepClone();
        }
    }

    private static bool LooksLikeValue(JsonObject o) => o.ContainsKey("mode") || o.ContainsKey("random") || o.ContainsKey("ramp") || o.ContainsKey("curve");

    // The short forms of a value written as the effect file holds it.
    private static JsonNode ValueNode(JsonNode value)
    {
        static float[] Four(JsonNode n) => n is JsonArray a ? Enumerable.Range(0, 4).Select(i => a.Count == 0 ? 0f : a[Math.Min(i, a.Count - 1)]!.GetValue<float>()).ToArray() : Enumerable.Repeat(n.GetValue<float>(), 4).ToArray();
        static JsonArray Arr(float[] v) => new(v.Select(x => (JsonNode)JsonValue.Create(x)).ToArray());
        bool uniform = value is JsonValue;
        switch (value)
        {
            case JsonValue:
            case JsonArray:
            {
                var v = Four(value);
                return new JsonObject { ["mode"] = "constant", ["a"] = Arr(v), ["b"] = Arr(v), ["uniform"] = uniform };
            }
            case JsonObject o when o["random"] is JsonArray r && r.Count == 2:
                return new JsonObject { ["mode"] = "random", ["a"] = Arr(Four(r[0]!)), ["b"] = Arr(Four(r[1]!)), ["uniform"] = o["uniform"]?.GetValue<bool>() ?? r[0] is JsonValue, ["per_channel"] = o["per_channel"]?.GetValue<bool>() ?? true };
            case JsonObject o when o["ramp"] is JsonArray r && r.Count == 2:
                return new JsonObject { ["mode"] = "start_end", ["a"] = Arr(Four(r[0]!)), ["b"] = Arr(Four(r[1]!)), ["uniform"] = o["uniform"]?.GetValue<bool>() ?? r[0] is JsonValue };
            case JsonObject o when o["curve"] is JsonArray keys:
            {
                var list = new JsonArray();
                bool scalar = true;
                foreach (var k in keys)
                {
                    if (k is not JsonArray pair || pair.Count < 2) throw new ArgumentException("curve keys are [time, value] pairs (time 0..1).");
                    var rest = pair.Count == 2 ? pair[1]! : new JsonArray(pair.Skip(1).Select(x => x!.DeepClone()).ToArray());
                    scalar &= rest is JsonValue;
                    list.Add(new JsonObject { ["time"] = pair[0]!.GetValue<float>(), ["value"] = Arr(Four(rest)) });
                }
                return new JsonObject { ["mode"] = "curve", ["keys"] = list, ["uniform"] = o["uniform"]?.GetValue<bool>() ?? scalar };
            }
            case JsonObject o when o.ContainsKey("mode"):
            {
                var copy = o.DeepClone().AsObject();
                if (copy["mode"]?.GetValue<string>() is "ramp" or "startend" or "start-end") copy["mode"] = "start_end";
                foreach (var key in new[] { "a", "b" }) if (copy[key] is { } v and not JsonArray) copy[key] = Arr(Four(v)); else if (copy[key] is JsonArray arr) copy[key] = Arr(Four(arr));
                return copy;
            }
            default: throw new ArgumentException("A value: a number, [x,y,z], {\"random\":[a,b]}, {\"ramp\":[a,b]}, {\"curve\":[[t,v],...]} or {\"mode\",\"a\",\"b\"}.");
        }
    }
}
