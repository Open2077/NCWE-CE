// SPDX-License-Identifier: GPL-3.0-only
// A still 3D view is not redrawn.
// Studio redraws the whole scene at each screen refresh (the frame pacer's limit, 60 a second by
// default), even when nothing moves: the world, its lights (up to 256 per pixel), the fog volumes,
// at the window's full size. A maximised Studio left alone keeps the GPU busy for nothing.
// RenderScene first asks SkipStillFrame: true keeps last frame's scene
// texture, which the interface still composes and presents. The scene is drawn when:
// - its inputs changed: camera (view, projection, origin), view size, level of detail, the world's
//   version, the preview lights (a version bumped by SetPreviewLights only when they change), a render
//   setting (Touch());
// - something is on its way or moving: mesh, surface or texture loads, fog and light node reads,
//   particles in the picture (ParticlesSeen.cs), puppets, a shadow cube to draw, or the user's input on the 3D view (pointer and wheel
//   events of ViewportController, keys of the main window, each noting its time through NoteInput: hover
//   and gizmo feedback);
// - within ActiveMs of any of those, so a change's last frames and fades finish;
// - otherwise IdleFps times a second (default 4; fewer in a heavy scene: IdleWait), which keeps animated screens and holograms alive;
//   with the animations stopped, not at all.
// A heavy scene at rest is paced while only the pointer moves over it (ViewScale.cs, WaitsStill).
// Switch: view_settings frame_rate.idle_fps (0 draws every frame, as Studio does); env
// NCWE_IDLE_FPS. Any error turns the gate off for the run and logs it.
using System;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using NCWE.Core;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	public static int IdleFps { get; set; } = int.TryParse(Environment.GetEnvironmentVariable("NCWE_IDLE_FPS"), out int fps) && fps >= 0 && fps <= 60 ? fps : 4;

	private const long ActiveMs = 1500;

	// For view_settings: scenes drawn and kept since start.
	public static long ScenesDrawn { get; private set; }

	public static long ScenesKept { get; private set; }

	private static long _settingsVersion;

	// A render setting changed (view_settings, fog boxes, interior): the next frame draws.
	// Who asked is kept, for DrawReasons.
	public static void Touch([CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
	{
		_touchedBy = (file, line);
		System.Threading.Interlocked.Increment(ref _settingsVersion);
	}

	private static (string File, int Line) _touchedBy = ("", 0);

	private Matrix4x4 _stillView, _stillProjection;

	private Vector3 _stillOrigin;

	private int _stillWidth, _stillHeight;

	private uint _stillLod;

	private long _stillWorld = -1, _stillSettings = -1, _stillActiveUntil, _stillLastDraw;

	// Bumped by StorePreviewLights when the stored lights differ from the last ones.
	private long _previewLightVersion;

	private long _stillLightVersion = -1;

	// When the user last moved the pointer over the 3D view, clicked, scrolled or pressed a key (TickCount64).
	private static long _inputAt;

	private bool[]? _stillVisible;

	// The frame under way only keeps a still view's particles, screens and holograms moving (the exposure does not start over for it).
	private bool _restingDraw;

	private bool _stillBroken;

	// Called first in ViewportController.OnPointerPressed, OnPointerMoved, OnPointerReleased,
	// OnPointerWheel and MainWindow.OnPreviewKeyDown.
	public static void NoteInput() => Volatile.Write(ref _inputAt, Environment.TickCount64);

	private bool SkipStillFrame(SceneCamera camera, uint lod, bool[] visible)
	{
		if (IdleFps <= 0 || _stillBroken || _worldInstances == null)
		{
			return false;
		}
		try
		{
			long now = Environment.TickCount64;
			CameraFrame frame = camera.GetFrame(ViewAspect, CameraRelative);
			bool lights = LightsChanged();
			string changed = frame.View != _stillView || frame.Origin != _stillOrigin ? "camera"
				: frame.Projection != _stillProjection || SceneWidth != _stillWidth || SceneHeight != _stillHeight ? "projection"
				: lod != _stillLod ? "lod"
				: _worldVersion != _stillWorld ? "world"
				: _settingsVersion != _stillSettings ? "settings"
				: lights ? "lights"
				: "";
			if (changed.Length > 0)
			{
				(_stillView, _stillProjection, _stillOrigin) = (frame.View, frame.Projection, frame.Origin);
				(_stillWidth, _stillHeight, _stillLod, _stillVisible) = (SceneWidth, SceneHeight, lod, visible);
				(_stillWorld, _stillSettings) = (_worldVersion, _settingsVersion);
			}
			string reason = changed.Length > 0 ? changed : Busy(frame);
			if (reason.Length > 0)
			{
				_stillActiveUntil = now + ActiveMs;
				LastDrawReason = reason;
			}
			if (now < _stillActiveUntil && changed.Length == 0 && WaitsStill(reason, now) && !OverlayChanged())
			{
				ScenesKept++;
				return true;
			}
			if (now < _stillActiveUntil || (_animateMaterials && now - _stillLastDraw >= IdleWait))
			{
				_stillLastDraw = now;
				_restingDraw = changed.Length == 0 && reason is "" or "input" or "particles" or "puppets";
				ScenesDrawn++;
				CountDraw(reason == "settings" ? $"settings {Path.GetFileNameWithoutExtension(_touchedBy.File)}:{_touchedBy.Line}" : reason.Length > 0 ? reason : now < _stillActiveUntil ? "after-change" : "animation");
				return false;
			}
			ScenesKept++;
			return true;
		}
		catch (Exception ex)
		{
			_stillBroken = true;
			StudioLog.Error("frames", "still-frame gate stopped: every frame draws from now on", ex);
			return false;
		}
	}

	// Loads, reads, animation or the user's hand on Studio: the names of what is under way, or "".
	private string Busy(CameraFrame frame) =>
		_surfaceLoads > 0 || !_surfaceArrivals.IsEmpty ? "surfaces"
		: _textureLoads > 0 || !_textureArrivals.IsEmpty || _textureQueue.Count > 0 || !_reloadArrivals.IsEmpty ? "textures"
		: !_uploadsDone.IsEmpty || _uploadRequests.Count > 0 ? "meshes"
		: !_decalArrivals.IsEmpty || !_particleMeshArrivals.IsEmpty ? "decals"
		: Particles.Count > 0 && ParticlesSeen(frame) ? "particles"
		: Puppets.Count > 0 ? "puppets"
		: FogFeedState.Busy ? "fog-reads"
		: ShadowWork() ? "shadows"
		: SunWork() ? "sun-shadow"
		: SkyWork() ? "sky-occlusion"
		: SightPending() ? "out-of-sight"
		: UserActive() ? "input"
		: "";

	// For view_settings: why the last drawn scene was drawn.
	public static string LastDrawReason { get; private set; } = "";

	// For view_settings: how many scenes each reason had drawn since start.
	private static readonly System.Collections.Generic.Dictionary<string, long> _drawReasons = [];

	public static System.Collections.Generic.KeyValuePair<string, long>[] DrawReasons
	{
		get
		{
			lock (_drawReasons)
			{
				return [.. _drawReasons];
			}
		}
	}

	private static void CountDraw(string reason)
	{
		lock (_drawReasons)
		{
			_drawReasons[reason] = _drawReasons.GetValueOrDefault(reason) + 1;
		}
	}

	// Input on the 3D view or a key in the last ActiveMs.
	private static bool UserActive() => Environment.TickCount64 - Volatile.Read(ref _inputAt) < ActiveMs;

	// The preview lights changed since the last call.
	private bool LightsChanged()
	{
		if (_stillLightVersion == _previewLightVersion)
		{
			return false;
		}
		_stillLightVersion = _previewLightVersion;
		return true;
	}

	// SetPreviewLights' body: stores the lights and bumps the version when they
	// differ from the stored ones. Called only when StudioSession rebuilds its list (PollingGates.cs).
	private void StorePreviewLights(System.Collections.Generic.IReadOnlyList<PreviewLight> lights)
	{
		int count = Math.Min(lights.Count, 256);
		bool changed = count != _previewCount;
		for (int i = 0; i < count; i++)
		{
			PreviewLight light = lights[i];
			if (!changed && !MemoryMarshal.AsBytes(new ReadOnlySpan<PreviewLight>(in light)).SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<PreviewLight>(in _previewLights[i]))))
			{
				changed = true;
			}
			_previewLights[i] = light;
		}
		_previewCount = count;
		if (changed)
		{
			_previewLightVersion++;
		}
	}
}
