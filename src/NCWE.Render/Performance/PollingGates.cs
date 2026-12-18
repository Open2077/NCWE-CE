// SPDX-License-Identifier: GPL-3.0-only
// Studio's own per-frame rebuilds, done only when their inputs changed.
// - Preview lights (StudioSession.UpdatePreviewLights, every frame): FogFeed.Update still runs first at each call;
//   then SkipLights answers true, and the light list Studio built last stays with the renderer,
//   while the document, the published sectors, a drag preview, a light draft, the game light nodes read, the
//   advertisement lights, a render setting, the game world switch and the camera to the metre are all the same
//   and no playing effect has lights (effect lights animate). The renderer's light stamps run at each drawn frame regardless.
//   When the list is rebuilt, HideFar drops before the 256-light cut the game lights the game itself hides at this
//   distance: autoHideDistance of the light's node, -1 meaning max(30, 8 x radius) as Studio uses for a new light,
//   0 never hiding. Project lights follow the same rule; a light without a node read yet is kept.
// - Overlays (StudioSession.BuildOverlays, every frame): SkipOverlays answers true while Studio's own overlay inputs
//   are the same and no overlay is being built in the background; Studio's lines and fills of the last build are
//   then copied back into the cleared lists, and Studio's own overlays (Repeat, linked groups, the gap fill)
//   append after them as on every frame. OverlaysBuilt keeps a copy of Studio's lists at the end of each build.
// The inputs are read through accessors compiled once (no reflection per frame, no allocation): a member that is
// missing turns that gate off for the run, with one log line. NCWE_POLLING_GATES=0 turns both gates and the
// light hiding off, to measure. NCWE_POLLING_STATS=1 logs the counters once a second
// from the per-frame call.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Linq.Expressions;
using System.Numerics;
using System.Threading;
using NCWE.Core;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	// The render settings' version (Touch()), for the gates of PollingGates.
	internal static long SettingsVersion => Interlocked.Read(ref _settingsVersion);
}
