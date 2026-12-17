// SPDX-License-Identifier: GPL-3.0-only
namespace NCWE.Mcp;

// The VFX workspace of Studio (api.vfx.*): effects made in a scene of their own, edited part by
// part or as a whole JSON document, played, looked at and saved into the user's effects library.
internal sealed partial class ToolCatalog
{
    private void RegisterVfx()
    {
        Add("vfx_editor", "VFX editor",
            """
            Studio's VFX workspace: visual effects made and edited in a scene of their own (the user sees it open and every change play), in the manner of Unreal's Niagara and Unity's particle editors. An effect = emitters (each: emission, particle spawn modules, particle update modules, render) + lights + sounds on a time line. The modules are the game's own particle modules, played by the same simulation as the 3D view.
            Actions:
            - catalog: modules (keys, parameters with types, defaults, units), drawers, materials and their parameters, suggested game pictures, presets. Read it first.
            - state: what is open (emitters, modules, selection, time, particles). library: the user's saved effects. open {on}: show or leave the workspace.
            - new {preset, name} (presets: empty, campfire, magic_orb, impact) or new {effect} with a whole effect; load {id|name}; from_game {path}: a copy of a game .effect/.particle to start from.
            - import {path, prefix}: a package (a folder of <name>.vfx.json effects whose renderers name PNGs of the folder, e.g. "textures/fire.png") into the library; the first opens. texture {path, name}: an image file as a picture of the library (the reply's path goes in a renderer's textures). textures: the library's pictures.
            - get: the whole effect as JSON (snake_case). put {effect}: replaces it all (one undo step); the best way to write a complex effect at once.
            - edit {target, set}: merges fields into one part. target: effect | emitter:<i|name> | emission:<i|name> | module:<emitter>/<i|kind> | renderer:<emitter> | light:<i|name> | sound:<i>. A module takes its parameters by key, e.g. set {"lifetime": {"random":[0.8,1.2]}, "world_space": true}.
            - add {what: emitter (preset or emitter object, name, at) | module (emitter, kind) | light (name) | sound (event) | burst (emitter, time, count, time_range, repeat), set}. remove {target} (burst: target burst:<emitter>, index). move {target, to}. select {target}. undo / redo {steps}.
            - play {playing, speed, loop, restart, seek seconds, motion still|circle|line}. view {yaw, pitch, distance, frame, grid, shapes, bounds, background [r,g,b], exposure}.
            - screenshot {yaw, pitch, distance, frame, time (pauses at that second), max_width}: the scene as an image. Look at your effect from several angles and times.
            - place {position}: saves the open effect and places it in the world (an Effect element of the project, in front of the camera or at [x,y,z] game space); the workspace closes. Exports (export_mod ArchiveXL or Open77) cook its .effect, .particle and pictures into the archive.
            - export {ids|names, path, name}: library effects alone as an ArchiveXL mod (their .effect, .particle and pictures; no world, nothing placed) in a new folder of path: for effects a game mode plays and moves by their effect paths (Open77 Open77.effects / Open77.vfx, e.g. spell projectiles). Zip its archive/pc/mod for an Open77 resource's preload_mod.
            - save {name}: into the library (id, and the depot path ncwe\vfx\<id>\<id>.effect it will have). rename {id, name}, duplicate {id}, delete {id}.
            Values: a number or [x,y,z] (constant), {"random":[min,max]}, {"ramp":[start,end]}, {"curve":[[t,v],...]} with t 0..1 over the particle's life. Sizes are HALF extents in metres; rotations in turns (1 = 360°); colors 0..1; game space Z up. Fire and smoke use the blackbody material (a fire picture: red heat, green scatter, blue shade); glows, sparks and magic the generic one (a picture, a tint, a brightness, additive). Ribbons (renderer drawer "facing_trail"; "trail" is the game's other kind, mostly ground marks) join the particles in birth order: a ribbon needs particles that move apart (speed, or an effect that moves: play motion circle|line, a projectile in the game); textures_per_unit sets how often its picture repeats per metre (0.05 stretches it); an emitter's sub_frame_emission true spreads the births of each frame along the way the effect moved (unbroken trails behind a fast projectile, whose position the game updates in steps). Not drawn here (kept and exported as they are): beams, screen effects, heat haze, liquids.
            """,
            """{"type":"object","properties":{"action":{"type":"string","enum":["catalog","state","library","open","new","load","from_game","import","texture","textures","get","put","edit","add","remove","move","select","undo","redo","play","view","screenshot","save","place","rename","duplicate","delete","export"]},"on":{"type":"boolean"},"preset":{"type":"string"},"prefix":{"type":"string"},"name":{"type":"string"},"id":{"type":"string"},"path":{"type":"string","description":"from_game: depot path of a .effect or .particle"},"effect":{"type":"object","description":"A whole effect (as get returns it)"},"target":{"type":"string"},"set":{"type":"object"},"what":{"type":"string","enum":["emitter","module","light","sound","burst"]},"emitter":{"description":"Index or name of an emitter; add what=emitter: a whole emitter object","anyOf":[{"type":"integer"},{"type":"string"},{"type":"object"}]},"kind":{"type":"string","description":"A module key (catalog)"},"event":{"type":"string"},"at":{"type":"integer"},"to":{"type":"integer"},"index":{"type":"integer"},"time":{"type":"number"},"count":{"type":"integer"},"time_range":{"type":"number"},"repeat":{"type":"number"},"steps":{"type":"integer"},"playing":{"type":"boolean"},"speed":{"type":"number"},"loop":{"type":"boolean"},"restart":{"type":"boolean"},"seek":{"type":"number"},"motion":{"type":"string","enum":["still","circle","line"]},"yaw":{"type":"number"},"pitch":{"type":"number"},"distance":{"type":"number"},"frame":{"type":"boolean"},"grid":{"type":"boolean"},"shapes":{"type":"boolean"},"bounds":{"type":"boolean"},"background":{"type":"array","items":{"type":"number"}},"exposure":{"type":"number"},"max_width":{"type":"integer"},"position":{"type":"array","items":{"type":"number"}},"settle_ms":{"type":"integer"},"ids":{"type":"array","items":{"type":"string"},"description":"export: library effect ids"},"names":{"type":"array","items":{"type":"string"},"description":"export: library effect names"}},"required":["action"]}""",
            async (a, ct) =>
            {
                string action = a["action"]!.GetValue<string>();
                a.Remove("action");
                // The emitter of add/edit given as a number travels as text (targets take names or indices).
                if (a["emitter"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<int>(out int index)) a["emitter"] = index.ToString();
                if (action == "screenshot") return await Image("api.vfx.screenshot", a, ct, ".png");
                return ToolResult.Json(await Call("api.vfx." + action, a, ct, action is "from_game" or "load" or "put" or "export" ? Slow : Quick));
            });
    }
}
