// SPDX-License-Identifier: GPL-3.0-only
using System.Text.Json;
using NCWE.Formats.Puppets;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal sealed partial class Automation
{
    private static object ExecutePuppet(JsonElement c, StudioSession s)
    {
        PuppetBody? body = null;
        if (c.TryGetProperty("body", out var b))
            body = Enum.TryParse<PuppetBody>(b.GetString(), true, out var parsed) && Enum.IsDefined(parsed) ? parsed : throw new ArgumentException("Body must be Male or Female.");
        double? speed = c.TryGetProperty("speed", out var rate) ? rate.GetDouble() : null;
        if (speed is { } r && (!double.IsFinite(r) || r is < .05 or > 4)) throw new ArgumentOutOfRangeException("speed");
        double? opacity = c.TryGetProperty("opacity", out var alpha) ? alpha.GetDouble() : null;
        if (opacity is { } a && (!double.IsFinite(a) || a is < 0 or > 1)) throw new ArgumentOutOfRangeException("opacity");
        if (body is { } value) s.PuppetBody = value;
        if (speed is { } playbackSpeed) s.PuppetPlayback.Speed = playbackSpeed;
        if (opacity is { } puppetOpacity) s.PuppetOpacity = (float)puppetOpacity;
        if (c.TryGetProperty("enabled", out var enabled)) s.PuppetEnabled = enabled.GetBoolean();
        if (c.TryGetProperty("animation", out var animation)) s.ChoosePuppetAnimation(animation.GetString()!);
        s.RefreshPuppet();
        if (c.TryGetProperty("time", out var time)) s.SeekPuppet(time.GetDouble());
        if (c.TryGetProperty("playing", out var playing)) s.PuppetPlayback.Playing = playing.GetBoolean();
        if (c.TryGetProperty("loop", out var loop)) s.PuppetPlayback.Loop = loop.GetBoolean();
        if (c.TryGetProperty("skeleton", out var skeleton)) s.PuppetSkeletonVisible = skeleton.GetBoolean();
        if (c.TryGetProperty("xray", out var xray)) s.PuppetXray = xray.GetBoolean();
        if (c.TryGetProperty("frame", out var frame) && frame.GetBoolean()) s.FramePuppet();
        return new { ok = true, preview = s.PuppetState() };
    }
}
