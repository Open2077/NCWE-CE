// SPDX-License-Identifier: GPL-3.0-only
// Auto exposure (eye adaptation), off by default.
// Studio exposes every frame at a fixed 1.0 by day and 1.6 at night. With auto exposure on, the
// frame's mean brightness is measured on the GPU (the scene copied into a mip chain, its 1x1 mip
// read back two frames later without stalling) and the exposure moves toward a target, as the
// eye adapts between a bright and a dark place.
// On with NCWE_AUTO_EXPOSURE=1 before Studio starts; the render options menu is.
using System;
using Vortice.Direct3D11;
using Vortice.DXGI;
using NCWE.Core;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	public static bool AutoExposure { get; set; } = Environment.GetEnvironmentVariable("NCWE_AUTO_EXPOSURE") == "1";

	// Exposure offset in stops (view_settings effects.exposure_ev, -4..+4). Fixed exposure: multiplied
	// by 2^EV. Auto exposure: the target brightness moves instead, else the adaptation would undo it.
	// After the tone curve, display brightness grows about as exposure^0.45, hence the factor.
	public static float ExposureEv { get; set; }

	// Mean display brightness the exposure aims at (0..1, after the tone curve): 0.19 measured on an
	// in-game capture of the city hall at 18:33 (r31_north_wall_ingame.jpg, HUD cropped out).
	private const float ExposureTarget = 0.20f;

	// The game render's targets, the mean display brightness of the game's own frames (ray tracing off,
	// this file's luma, the frames cropped to Studio's view): 0.217 at the City Hall at noon and 0.232 at
	// 18:30 with the sun still up, 0.124 there at midnight, 0.092 to 0.109 in the Arasaka jungle at any
	// hour. The game keeps a night darker and an interior darker than a sunny street.
	private const float GameDayTarget = 0.22f;

	private const float GameNightTarget = 0.12f;

	private const float GameInteriorTarget = 0.10f;

	// The target of this frame: the work view's fixed one, or the game render's by the sun and the place.
	private float ExposureTargetNow()
	{
		if (!GameRender)
		{
			return ExposureTarget;
		}
		if (Interior)
		{
			return GameInteriorTarget;
		}
		// Full day once the sun stands about 5 degrees up: the game's 18:30 frame is as bright as noon.
		float day = Math.Clamp(SunHeight / 0.09f, 0f, 1f);
		return GameNightTarget + (GameDayTarget - GameNightTarget) * day;
	}

	// Seconds for the exposure to cover about two thirds of the way to its target.
	private const float ExposureSpeed = 0.6f;

	private const int ExposureRing = 3;

	private ID3D11Texture2D? _aeTexture;

	private ID3D11ShaderResourceView? _aeView;

	private readonly ID3D11Texture2D?[] _aeStaging = new ID3D11Texture2D?[ExposureRing];

	private int _aeFrame;

	private uint _aeWidth, _aeHeight, _aeMips;

	private float _aeScale = 1f;

	private long _aeLastTicks;

	private bool _aeBroken;

	public float ExposureScale => _aeScale;

	// The mean display brightness the exposure measured last, and its target (view_settings).
	public float ExposureMean { get; private set; }

	public float ExposureTargetShown => ExposureTargetNow();

	// The exposure UpdateMaterialFrame sends, from Studio's fixed one.
	private float FrameExposure(float fixedExposure)
	{
		// The game render has no night gain: Studio's x1.6 belongs to its own night preview.
		if (GameRender)
		{
			fixedExposure = 1f;
		}
		return AutoExposure && !_aeBroken ? fixedExposure * _aeScale : fixedExposure * MathF.Pow(2f, ExposureEv);
	}

	// Called at the end of RenderScene, after the scene is resolved.
	private void MeasureExposure()
	{
		if (!AutoExposure || _aeBroken || (object?)_scene == null)
		{
			return;
		}
		try
		{
			EnsureExposureTargets();
			Context.CopySubresourceRegion(_aeTexture!, 0u, 0u, 0u, 0u, _scene, 0u, null);
			Context.GenerateMips(_aeView!);
			int slot = _aeFrame % ExposureRing;
			Context.CopySubresourceRegion(_aeStaging[slot]!, 0u, 0u, 0u, 0u, _aeTexture!, _aeMips - 1, null);
			_aeFrame++;
			if (_aeFrame < ExposureRing)
			{
				return;
			}
			int oldest = _aeFrame % ExposureRing;
			if (Context.Map(_aeStaging[oldest]!, 0u, MapMode.Read, Vortice.Direct3D11.MapFlags.DoNotWait, out MappedSubresource mapped).Failure)
			{
				// The copy is not back yet: draw again, else a still view keeps its last measure and its
				// exposure stops wherever it was.
				Touch();
				return;
			}
			float mean;
			unsafe
			{
				byte* p = (byte*)mapped.DataPointer;
				// B8G8R8A8: display values; their luma, as the tone curve's output.
				mean = (0.0722f * p[0] + 0.7152f * p[1] + 0.2126f * p[2]) / 255f;
			}
			Context.Unmap(_aeStaging[oldest]!, 0u);
			ExposureMean = mean;
			Adapt(mean);
		}
		catch (Exception ex)
		{
			_aeBroken = true;
			StudioLog.Error("exposure", "auto exposure off for this run", ex);
		}
	}

	// The scale moves toward target/mean in a log space, smoothed over time; clamped to 1/8..8, 1/64..8 in
	// the game render.
	private void Adapt(float mean)
	{
		long now = System.Diagnostics.Stopwatch.GetTimestamp();
		float dt = _aeLastTicks == 0 ? 0f : (float)((now - _aeLastTicks) / (double)System.Diagnostics.Stopwatch.Frequency);
		_aeLastTicks = now;
		float target = Math.Clamp(ExposureTargetNow() * MathF.Pow(2f, 0.45f * ExposureEv), 0.02f, 0.9f);
		float wanted = _aeScale * MathF.Pow(target / Math.Max(mean, 0.01f), 1.4f);
		float k = 1f - MathF.Exp(-Math.Min(dt, 0.5f) / ExposureSpeed);
		// The game render reaches lower: a night street with a few strong lamps needs more than 1/8.
		float low = GameRender ? 1f / 64f : 0.125f;
		_aeScale = Math.Clamp(MathF.Exp(MathF.Log(_aeScale) + (MathF.Log(Math.Clamp(wanted, low, 8f)) - MathF.Log(_aeScale)) * k), low, 8f);
		// A still view is not redrawn (StillFrames.cs): keep drawing until the exposure has arrived,
		// else it stops halfway and the frame stays too bright or too dark.
		if (MathF.Abs(MathF.Log(Math.Clamp(wanted, low, 8f) / _aeScale)) > 0.03f)
		{
			Touch();
		}
	}

	private void EnsureExposureTargets()
	{
		Texture2DDescription scene = _scene!.Description;
		if ((object?)_aeTexture != null && scene.Width == _aeWidth && scene.Height == _aeHeight)
		{
			return;
		}
		_aeView?.Dispose();
		_aeTexture?.Dispose();
		Array.ForEach(_aeStaging, s => s?.Dispose());
		_aeWidth = scene.Width;
		_aeHeight = scene.Height;
		_aeMips = (uint)(Math.Floor(Math.Log2(Math.Max(_aeWidth, _aeHeight))) + 1);
		_aeTexture = Device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, _aeWidth, _aeHeight, 1u, _aeMips, BindFlags.ShaderResource | BindFlags.RenderTarget, ResourceUsage.Default, CpuAccessFlags.None, 1u, 0u, ResourceOptionFlags.GenerateMips));
		_aeView = Device.CreateShaderResourceView(_aeTexture);
		for (int i = 0; i < ExposureRing; i++)
		{
			_aeStaging[i] = Device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, 1u, 1u, 1u, 1u, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read, 1u, 0u, ResourceOptionFlags.None));
		}
		_aeFrame = 0;
		StudioLog.Info("exposure", $"auto exposure on: {_aeWidth}x{_aeHeight}, {_aeMips} mips");
	}
}
