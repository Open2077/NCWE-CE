// SPDX-License-Identifier: GPL-3.0-only
using System.Globalization;
using System.Text;
using NCWE.Core.Animation.Locomotion;

namespace NCWE.Formats.Animation;

// The Lua a developer needs to use an exported package in Open77: snippets shown in the studio,
// and an example gameplay resource written beside the package (<id>_example) that gives every
// player the package once ready and plays its clips on chat commands:
//   /anim <clip> [speed]   /anim stop   /anims   /view (third person, to see yourself)
// Its server/clips.lua is rewritten at each export (the package's clips); open77.lua,
// server/main.lua and client/main.lua are written once and then left to the developer.
public static class Open77Examples
{
    public sealed record Clip(string Id, string Name, double Duration);

    public static string ExampleResourceName(string styleId) => styleId.ToLowerInvariant().Replace('-', '_') + "_example";

    // What a gameplay resource writes in its open77.lua to use the package.
    public static string Manifest(string resourceName, string packageResource) => $$"""
        -- open77.lua of your gameplay resource
        resource '{{resourceName}}'
        server_script 'server/main.lua'
        dependency '{{packageResource}}'
        permissions { 'locomotion.control', 'locomotion.read' }
        """;

    // Server Lua: give the package to a player, play / stop a clip, take it back.
    public static string ServerSnippet(string styleId, IReadOnlyList<Clip> clips, bool clipPackage)
    {
        var s = new StringBuilder();
        s.AppendLine("-- server/main.lua");
        s.AppendLine(clipPackage
            ? "-- A clip package: the game keeps moving the player; its clips play when the script asks."
            : "-- A locomotion style: once set, Open77 plays its states as the player moves.");
        s.AppendLine($"Open77.locomotion.set(playerId, '{styleId}', {{ resetOnDeath = false }})");
        foreach (var c in clips.Take(6))
            s.AppendLine($"local ok, handle = Open77.locomotion.playClip(playerId, '{c.Id}', {{ speed = 1.0, blendInMs = 120, blendOutMs = 160 }})  -- {c.Name}, {c.Duration.ToString("0.##", CultureInfo.InvariantCulture)} s");
        if (clips.Count > 0) s.AppendLine("Open77.locomotion.stopClip(playerId, handle, 160)");
        s.AppendLine("Open77.locomotion.reset(playerId)  -- back to the game's own animations");
        return s.ToString();
    }

    // The example resource (folder <parent>\<ExampleResourceName>): returns its folder.
    public static string WriteExampleResource(string parent, string packageResource, string styleId, string styleName, IReadOnlyList<Clip> clips, bool clipPackage)
    {
        string name = ExampleResourceName(styleId);
        string folder = Path.Combine(parent, name);
        Directory.CreateDirectory(Path.Combine(folder, "server"));
        string manifest = Path.Combine(folder, "open77.lua");
        if (!File.Exists(manifest))
            File.WriteAllText(manifest, $$"""
                -- Example gameplay resource for {{Lua(styleName)}}, written by NCWE Studio's animation studio.
                -- It gives every player the package once ready and plays its clips on chat commands:
                --   /anim <clip> [speed]   /anim stop   /anims   /view (third person, to see yourself)
                -- Change it as you like: NCWE only rewrites server/clips.lua (the package's clips) at each export.
                resource '{{name}}'
                version '1.0.0'
                server_script 'server/clips.lua'
                server_script 'server/main.lua'
                client_script 'client/main.lua'
                dependency '{{packageResource}}'
                permissions { 'locomotion.control', 'locomotion.read', 'network.events', 'perspective.policy', 'camera.style' }

                """);
        var data = new StringBuilder();
        data.AppendLine("-- Written by NCWE Studio at each export of the package: do not edit (main.lua is yours).");
        data.AppendLine($"ANIM_STYLE = '{styleId}'");
        data.AppendLine($"ANIM_CLIP_PACKAGE = {(clipPackage ? "true" : "false")}");
        data.AppendLine("ANIM_CLIPS = {");
        foreach (var c in clips) data.AppendLine($"    {{ id = '{c.Id}', name = '{Lua(c.Name)}', duration = {c.Duration.ToString("0.###", CultureInfo.InvariantCulture)} }},");
        data.AppendLine("}");
        File.WriteAllText(Path.Combine(folder, "server", "clips.lua"), data.ToString());
        string main = Path.Combine(folder, "server", "main.lua");
        if (!File.Exists(main)) File.WriteAllText(main, MainScript);
        string client = Path.Combine(folder, "client", "main.lua");
        if (!File.Exists(client)) { Directory.CreateDirectory(Path.GetDirectoryName(client)!); File.WriteAllText(client, ClientScript); }
        File.WriteAllText(Path.Combine(folder, "README.txt"), Readme(name, packageResource, styleId, clips, clipPackage));
        return folder;
    }

    private static string Lua(string text) => text.Replace("\\", "\\\\").Replace("'", "\\'").Replace("\r", " ").Replace("\n", " ");

    private const string MainScript = """
        -- Gives every player the package once ready, and plays its clips on chat commands.
        -- ANIM_STYLE, ANIM_CLIPS, ANIM_CLIP_PACKAGE come from clips.lua (rewritten by NCWE Studio).
        local playing = {}

        local function reply(source, raw, ok, text)
            print('[anim] ' .. text)
            if source ~= nil and source > 0 then
                TriggerClientEvent('open77:command:result', source, raw or '', ok == true, text)
            end
        end

        local function give(playerId)
            local ok, result = Open77.locomotion.set(playerId, ANIM_STYLE, { resetOnDeath = false })
            print(('[anim] %s for player %s: %s %s'):format(ANIM_STYLE, tostring(playerId), tostring(ok), tostring(result)))
            return ok, result
        end

        -- The player must be ready and alive: a short wait after onPlayerReady.
        AddEventHandler('onPlayerReady', function(playerId)
            playerId = tonumber(playerId)
            CreateThread(function()
                Wait(3000)
                give(playerId)
            end)
        end)

        local function find(id)
            for _, clip in ipairs(ANIM_CLIPS) do
                if clip.id == id or clip.name:lower() == tostring(id):lower() then return clip end
            end
        end

        RegisterCommand('anim', function(source, args, raw)
            source = tonumber(source)
            local what = args[1]
            if what == nil then return reply(source, raw, false, 'usage: /anim <clip> [speed] | /anim stop | /anims') end
            if what == 'stop' then
                local ok, result = Open77.locomotion.stopClip(source, playing[source], 160)
                playing[source] = nil
                return reply(source, raw, ok, 'stopped: ' .. tostring(result))
            end
            local clip = find(what)
            if clip == nil then return reply(source, raw, false, 'no clip ' .. tostring(what) .. ' (/anims lists them)') end
            local ok, handle = Open77.locomotion.playClip(source, clip.id, { speed = tonumber(args[2]) or 1.0, blendInMs = 120, blendOutMs = 160 })
            if not ok then
                -- Not given yet (or taken back): give it, then try again.
                give(source)
                ok, handle = Open77.locomotion.playClip(source, clip.id, { speed = tonumber(args[2]) or 1.0, blendInMs = 120, blendOutMs = 160 })
            end
            if ok then playing[source] = handle end
            reply(source, raw, ok, ok and ('playing ' .. clip.name) or ('refused: ' .. tostring(handle)))
        end, false)

        -- Third person and back: a player sees their own animations.
        RegisterCommand('view', function(source, args, raw)
            TriggerClientEvent('anim:view', tonumber(source))
        end, false)

        RegisterCommand('anims', function(source, args, raw)
            local names = {}
            for _, clip in ipairs(ANIM_CLIPS) do names[#names + 1] = clip.id end
            reply(tonumber(source), raw, true, 'clips: ' .. table.concat(names, ', '))
        end, false)

        """;

    private const string ClientScript = """
        -- /view: third person (to see your own animations), then first person again.
        local third = false

        RegisterNetEvent('anim:view', function()
            third = not third
            if third then
                local ok, reason = Open77.camera.configureThirdPerson({ style = 'shoulder', transition = 0.35,
                    hip = { distance = 3.2, offset = { x = 0, y = 0, z = 0.1 }, fov = 70 },
                    explore = { distance = 3.2, offset = { x = 0, y = 0, z = 0.1 }, fov = 70 } })
                local set, why = Open77.perspective.setThirdPerson(true, true)
                if not ok or not set then print('[anim] third person refused: ' .. tostring(reason or why)) end
            else
                Open77.camera.resetThirdPerson()
                Open77.perspective.clearThirdPersonOverride()
            end
        end)

        """;

    private static string Readme(string name, string packageResource, string styleId, IReadOnlyList<Clip> clips, bool clipPackage) => $$"""
        {{name}}: an example gameplay resource for the Open77 package {{packageResource}} (style id {{styleId}}).

        Install on an Open77 server
          1. Copy both folders, {{packageResource}} and {{name}}, into the server's resources folder.
          2. In the server's config (server.jsonc): add both names to resources.load, and allow the
             package's archive to be sent to players:  "requiredMods": { "enabled": true }
          3. Restart the server (or ensure both resources). Players restart their game once: new
             game files are only read when the game starts.

        In game
          /anims                 lists the clips
          /anim <clip> [speed]   plays one (speed 0.25 to 4)
          /anim stop             stops it
          /view                  third person (see yourself), again for first person
        {{(clipPackage ? "The game keeps moving the player; clips play over it." : "The style plays as the player moves (idle, walk, run...); its clips can also be played with /anim.")}}

        Clips: {{string.Join(", ", clips.Select(c => c.Id))}}

        Lua API: https://open2077.net/docs/custom-locomotion

        """;
}
