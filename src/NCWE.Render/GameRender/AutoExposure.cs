// SPDX-License-Identifier: GPL-3.0-only
// Auto exposure (eye adaptation), off by default.
// Studio exposes every frame at a fixed 1.0 by day and 1.6 at night. With auto exposure on, the
// frame's mean brightness is measured on the GPU (the scene copied into a mip chain, its 1x1 mip
// read back two frames later without stalling) and the exposure moves toward a target, as the
// eye adapts between a bright and a dark place.
// The game render exposes as the game does (NCWE.Core GameExposure): a small copy of the frame is read back, its colours taken back
// to the light before the tone curve (GradeInverse), and the level of that light, held within the game's bounds for the hour,
// gives the exposure.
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

	// The game render's own exposure (NCWE.Core GameExposure), without which it keeps the fixed one.
	private bool GameExposed => GameRender && AutoExposure && !_aeBroken;

	// The level the exposure works from, in the game's unit of light; 0 before the first measure.
	private float _aeLevel;

	// How many of the frame's units a cd/m2 makes: by day the lamps are counted DayGainNow times less (GameRender.cs).
	private float FrameUnit => GameExposure.LampUnit / (DayLights ? MathF.Max(DayGainNow, 1f) : 1f);

	private GradeInverse? _gradeInverse;

	private string _gradeInverseOf = "";

	private System.Threading.Tasks.Task<GradeInverse>? _gradeInverseBuild;

	// Measures in a row that changed nothing. The copies come back some frames late, so a still view is drawn until this passes the ring.
	private int _aeQuiet;

	private readonly float[] _aeTaps = new float[GameExposure.Taps * GameExposure.Taps];

	// What each copy on its way back was drawn with: the exposure and the vignette's radius.
	private readonly (float Exposure, float Vignette)[] _aeDrawn = new (float, float)[ExposureRing];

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

	// Copies made, and copies read back.
	private int _aeFrame, _aeRead;

	private uint _aeWidth, _aeHeight, _aeMips;

	// The game render reads back a small copy of the frame (the mip that is at most 256 wide) instead of its one mean pixel.
	private bool _aeSmall;

	private uint _aeTapMip, _aeTapWidth, _aeTapHeight;

	private float _aeScale = 1f;

	private long _aeLastTicks;

	private bool _aeBroken;

	public float ExposureScale => GameExposed ? FrameExposure(1f) : _aeScale;

	// The mean display brightness the exposure measured last (in the game render its level, in cd/m2), and its target (view_settings).
	public float ExposureMean { get; private set; }

	public float ExposureTargetShown => ExposureTargetNow();

	// The exposure UpdateMaterialFrame sends, from Studio's fixed one.
	private float FrameExposure(float fixedExposure)
	{
		if (GameExposed)
		{
			// The exposure of cd/m2, brought to the frame's units.
			return GameExposure.Exposure(_aeLevel > 0f ? _aeLevel : 1f, Hour ?? 12f) / FrameUnit * MathF.Pow(2f, ExposureEv);
		}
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
		// The coverage view's paint is not light: the exposure stays where the scene left it.
		if (!AutoExposure || ProbeCoverage || _aeBroken || (object?)_scene == null)
		{
			return;
		}
		try
		{
			EnsureExposureTargets();
			// In a still view whose exposure has arrived, the redraws that keep its particles and screens moving bring the measure
			// back among themselves: asking for more frames for each of them had it drawn five times over.
			bool resting = _restingDraw && _aeSmall && _aeQuiet > ExposureRing;
			if (_aeQuiet > ExposureRing && !resting)
			{
				// A frame drawn for another reason than the exposure: what it shows comes back some frames later.
				_aeQuiet = 0;
			}
			Context.CopySubresourceRegion(_aeTexture!, 0u, 0u, 0u, 0u, _scene, 0u, null);
			Context.GenerateMips(_aeView!);
			// A queue: a copy the GPU has not finished is never written over, else on a slow frame none would ever come back.
			if (_aeFrame - _aeRead < ExposureRing)
			{
				int slot = _aeFrame % ExposureRing;
				Context.CopySubresourceRegion(_aeStaging[slot]!, 0u, 0u, 0u, 0u, _aeTexture!, _aeSmall ? _aeTapMip : _aeMips - 1, null);
				_aeDrawn[slot] = (FrameExposure(1f), VignetteNow);
				_aeFrame++;
				if (_aeFrame - _aeRead < ExposureRing)
				{
					if (_aeSmall && !resting)
					{
						Touch();
					}
					return;
				}
			}
			int oldest = _aeRead % ExposureRing;
			if (Context.Map(_aeStaging[oldest]!, 0u, MapMode.Read, Vortice.Direct3D11.MapFlags.DoNotWait, out MappedSubresource mapped).Failure)
			{
				// The copy is not back yet: draw again, else a still view keeps its last measure and its
				// exposure stops wherever it was.
				if (!resting)
				{
					Touch();
				}
				return;
			}
			_aeRead++;
			if (_aeSmall)
			{
				float level = GradeBack(out bool ready) is var back && ready ? MeasureLevel(mapped, _aeDrawn[oldest], back) : 0f;
				Context.Unmap(_aeStaging[oldest]!, 0u);
				if (!ready)
				{
					Touch();
					return;
				}
				ExposureMean = level;
				AdaptLevel(level);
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

	// The way back from the frame's colours to its light: the LUT's inverse, built once per LUT off this thread; null for Studio's curve.
	private GradeInverse? GradeBack(out bool ready)
	{
		ready = true;
		if (_studioParamValues[4].X < 0.5f)
		{
			return null;
		}
		string path = GradeLutShown.Split(" (area", 2)[0];
		string key = FormattableString.Invariant($"{path}|{_gradeMapping.X}|{_gradeMapping.Y}");
		if (_gradeInverseBuild is { IsCompleted: true } done)
		{
			_gradeInverse = done.GetAwaiter().GetResult();
			_gradeInverseBuild = null;
		}
		if (key != _gradeInverseOf && _gradeInverseBuild == null && GradeState.Texels.TryGetValue(path, out byte[]? texels))
		{
			(int input, int output) = ((int)_gradeMapping.X, (int)_gradeMapping.Y);
			_gradeInverseOf = key;
			_gradeInverse = null;
			_gradeInverseBuild = System.Threading.Tasks.Task.Run(() => new GradeInverse(texels, GradeState.Size, input, output));
		}
		ready = _gradeInverse != null;
		return _gradeInverse;
	}

	// The level of a frame that came back, from the taps the game takes of its own (GameExposure).
	private unsafe float MeasureLevel(MappedSubresource mapped, (float Exposure, float Vignette) drawn, GradeInverse? back)
	{
		int w = (int)_aeTapWidth, h = (int)_aeTapHeight, n = 0;
		float centre = GameExposure.Centre(Hour ?? 12f), aspect = w / (float)h, unit = 1f / (MathF.Max(drawn.Exposure, 1e-6f) * FrameUnit);
		for (int y = 0; y < GameExposure.Taps; y++)
		{
			for (int x = 0; x < GameExposure.Taps; x++)
			{
				System.Numerics.Vector2 at = GameExposure.Tap(x, y, centre);
				byte* p = (byte*)mapped.DataPointer + Math.Min((int)(at.Y * h), h - 1) * (int)mapped.RowPitch + Math.Min((int)(at.X * w), w - 1) * 4;
				float light = back?.Luminance(p[2] / 255f, p[1] / 255f, p[0] / 255f) ?? 0.2126f * AcesBack(p[2]) + 0.7152f * AcesBack(p[1]) + 0.0722f * AcesBack(p[0]);
				if (p[3] < 255)
				{
					// White hides how bright it is; the frame keeps it in its alpha (GradeFunction.cs, Beyond).
					light = MathF.Max(light, MathF.Pow(2f, (255 - p[3]) * (12f / 255f)) * (0.2126f * p[2] + 0.7152f * p[1] + 0.0722f * p[0]) / Math.Max(1, (int)Math.Max(p[0], Math.Max(p[1], p[2]))));
				}
				_aeTaps[n++] = light * unit / (drawn.Vignette > 0f ? GameExposure.Vignette(at, aspect) : 1f);
			}
		}
		return GameExposure.Level(_aeTaps);
	}

	// Studio's curve run backwards, for a channel.
	private static float AcesBack(byte shown)
	{
		float y = MathF.Pow(Math.Min(shown / 255f, 0.99f), 2.2f), p = 0.59f * y - 0.03f, q = 2.43f * y - 2.51f;
		return (-p - MathF.Sqrt(MathF.Max(p * p - 0.56f * q * y, 0f))) / (2f * q);
	}

	// The level follows the measure in a log space; the first one is taken as it is. A white frame hides how bright it is: each
	// darker one shows more, and the level climbs to it.
	private void AdaptLevel(float level)
	{
		float hour = Hour ?? 12f;
		long now = System.Diagnostics.Stopwatch.GetTimestamp();
		float dt = _aeLastTicks == 0 ? 0f : (float)((now - _aeLastTicks) / (double)System.Diagnostics.Stopwatch.Frequency);
		_aeLastTicks = now;
		float wanted = GameExposure.Held(level, hour);
		float held = _aeLevel > 0f ? GameExposure.Held(_aeLevel, hour) : wanted;
		_aeLevel = held * MathF.Pow(wanted / held, 1f - MathF.Exp(-Math.Min(dt, 0.5f) / ExposureSpeed));
		_aeQuiet = MathF.Abs(MathF.Log(wanted / _aeLevel)) > 0.01f ? 0 : _aeQuiet + 1;
		if (_aeQuiet <= ExposureRing)
		{
			Touch();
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
		if ((object?)_aeTexture != null && scene.Width == _aeWidth && scene.Height == _aeHeight && _aeSmall == GameExposed)
		{
			return;
		}
		_aeView?.Dispose();
		_aeTexture?.Dispose();
		Array.ForEach(_aeStaging, s => s?.Dispose());
		_aeWidth = scene.Width;
		_aeHeight = scene.Height;
		_aeMips = (uint)(Math.Floor(Math.Log2(Math.Max(_aeWidth, _aeHeight))) + 1);
		_aeSmall = GameExposed;
		_aeTapMip = 0u;
		while (Math.Max(_aeWidth, _aeHeight) >> (int)_aeTapMip > 256u)
		{
			_aeTapMip++;
		}
		_aeTapWidth = Math.Max(1u, _aeWidth >> (int)_aeTapMip);
		_aeTapHeight = Math.Max(1u, _aeHeight >> (int)_aeTapMip);
		_aeTexture = Device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, _aeWidth, _aeHeight, 1u, _aeMips, BindFlags.ShaderResource | BindFlags.RenderTarget, ResourceUsage.Default, CpuAccessFlags.None, 1u, 0u, ResourceOptionFlags.GenerateMips));
		_aeView = Device.CreateShaderResourceView(_aeTexture);
		for (int i = 0; i < ExposureRing; i++)
		{
			_aeStaging[i] = Device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, _aeSmall ? _aeTapWidth : 1u, _aeSmall ? _aeTapHeight : 1u, 1u, 1u, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read, 1u, 0u, ResourceOptionFlags.None));
		}
		_aeFrame = _aeRead = 0;
		StudioLog.Info("exposure", $"auto exposure on: {_aeWidth}x{_aeHeight}, {_aeMips} mips");
	}
}
