// SPDX-License-Identifier: GPL-3.0-only
// The render side of the Assets mode, an empty scene to check assets.
// Flags the mode's ui/ code drives, through view_settings (RenderSettings.cs) or directly:
// - GameWorldOff (effects.game_world_off): the placements whose id starts with "s:" (the game's, see
//   SourceAnchor) leave the world sets, so the draw list and the shadow, sun and sky caster lists lose them.
//   The game's decals, preview lights (those that match no project light), fog volumes and particles go too.
//   The distant city is made of such placements. No sky: the background takes its place.
//   Studio's streaming is held on an empty set while the flag is on (AssetsMode.Tick), which evicts the sectors.
// - the background (effects.background_top, effects.background_bottom): two linear colours, top and bottom.
// - the ambient (effects.ambient_color, effects.ambient_strength): StudioParams[12], [13] (reads them).
// - the stage pass (effects.grid, effects.grid_fade, effects.floor_shadow, effects.floor_shadow_strength): one
//   fullscreen pass after the world: a grid and a floor that draws only the shadows it receives, at z = 0.
// - the transparent capture (RequestTransparentCapture): the next drawn frame runs without background, grid, fog
//   volumes, bloom and overlays, then is read back as RGBA with straight alpha.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NCWE.Core;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

// Parks Studio's streaming while the game world is off (UI thread, from FogFeed.Update, five times a second).
internal static class AssetsMode
{
	private const string Part = "assets-mode";
	private static bool _parked, _broken;

	private static long _parkedAt, _sampled;

	public static long PrivateMbBefore { get; private set; }

	public static long PrivateMbNow { get; private set; }

	public static long ManagedMbBefore { get; private set; }

	public static long ManagedMbNow { get; private set; }

	public static int SectorsBefore { get; private set; }

	public static int SectorsNow { get; private set; }

	public static bool Parked => _parked;

	public static string Note { get; private set; } = "";

	public static void Tick(StudioSession session, EditorDocument document)
	{
		try
		{
			// Studio resets its hold when the game opens (the streamer starts), so the hold is taken
			// again whenever the flag is on, a streamer runs and the hold is back to Follow.
			bool streaming = session._streamer != null;
			bool following = session.Hold == LoadingHold.Follow;
			if (D3DRenderer.GameWorldOff && streaming && following && !_broken)
			{
				if (!_parked || document.ResidentSectors.Count > SectorsBefore)
				{
					SectorsBefore = document.ResidentSectors.Count;
					PrivateMbBefore = Process.GetCurrentProcess().PrivateMemorySize64 >> 20;
					ManagedMbBefore = GC.GetTotalMemory(false) >> 20;
				}
				session.ParkStreaming();
				_parked = true;
				_parkedAt = _sampled = Environment.TickCount64;
				Note = "parked";
				StudioLog.Info(Part, $"streaming parked: {SectorsBefore} sectors resident, private {PrivateMbBefore} MB, managed {ManagedMbBefore} MB");
			}
			else if (!D3DRenderer.GameWorldOff && _parked)
			{
				session.FollowCamera();
				_parked = false;
				Note = "released";
				StudioLog.Info(Part, "streaming follows the camera again");
			}
			if (_parked)
			{
				SectorsNow = document.ResidentSectors.Count;
				long now = Environment.TickCount64;
				if (now - _sampled >= 2000)
				{
					_sampled = now;
					PrivateMbNow = Process.GetCurrentProcess().PrivateMemorySize64 >> 20;
					ManagedMbNow = GC.GetTotalMemory(false) >> 20;
				}
			}
		}
		catch (Exception ex)
		{
			_broken = true;
			StudioLog.Error(Part, "streaming not parked", ex);
		}
	}
}
