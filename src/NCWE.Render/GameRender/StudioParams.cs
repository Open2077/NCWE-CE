// SPDX-License-Identifier: GPL-3.0-only
// Values Studio's shader edits read, and the selection tint.
// Studio paints a selected object 55 % of the way to the selection colour after lighting, so a
// dark object (an unlit rock in an interior) turns flat yellow and cannot be placed by eye. The
// material shading now multiplies the lit colour by lerp(1, yellow, t) and adds a faint
// yellow glow (t x 0.04): texture and shading stay visible. t is StudioParams[0].x (t126, bound
// wherever the lights are), default 0.35; the surface shading lerps its albedo by t. Where the
// buffer is not bound (previews, thumbnails), t is 1.
// Switch: view_settings display.selection_tint (0 to 1); env NCWE_SELECTION_TINT.
// The buffer is written only for a frame that draws (WriteStudioParams, after the still-frame gate), and only
// when its bytes differ from the last upload: a kept frame maps nothing. The values that ask for a redraw
// (selection tint, holograms, the game LUT and its mapping) are compared at each RenderScene, which costs no
// GPU call; a setter here calls Touch() itself.
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using NCWE.Core;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	public static float SelectionTint { get => _selectionTint; set { _selectionTint = value; Touch(); } }

	private static float _selectionTint = float.TryParse(Environment.GetEnvironmentVariable("NCWE_SELECTION_TINT"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float tint) ? Math.Clamp(tint, 0f, 1f) : 0.35f;

	// Holograms (Holograms.cs): on or off, and how strongly they show (0 to 2, 1 = the game's
	// parameters); the hologram pixel shaders multiply their coverage by StudioParams[0].z.
	public static bool HologramsOn { get => _hologramsOn; set { _hologramsOn = value; Touch(); } }

	private static bool _hologramsOn;

	public static float HologramStrength { get => _hologramStrength; set { _hologramStrength = value; Touch(); } }

	private static float _hologramStrength = 1f;

	// Diagnostic (view_settings debug.highlight_screens): the transparent screens of TransparentScreens
	// drawn plain magenta, to find them in captures. StudioParams[0].w.
	public static bool HighlightScreens { get => _highlightScreens; set { _highlightScreens = value; Touch(); } }

	private static bool _highlightScreens;

	private ID3D11Buffer? _studioParamBuffer;

	private ID3D11ShaderResourceView? _studioParamView;

	private Vector4 _studioParamsUploaded = new(float.NaN);

	// StudioParams[4] as last written: a change (the game LUT loaded, its emissive gain) asks for a redraw.
	private Vector4 _gradeUploaded = new(float.NaN);

	private Vector4 _mappingUploaded = new(float.NaN);

	// StudioParams[1]: (material clock in seconds, 1 while the animations run, 1 for the game render's
	// day lights, the lamps' day dimming (GameRender.cs)). Written each drawn frame,
	// without Touch(): the clock alone never asks for a redraw.
	// StudioParams[2], [3]: the game's global fog (GameFog.cs).
	// StudioParams[4]: (1 when the game's LUT grades the frame (GradeLut.cs), the emissive gain under it, the
	// lights-only view's sky reflection in the game render (GameRender.cs), the lamps' share on smoke and steam).
	// StudioParams[5]: the LUT's input and output mapping (GradeLut.cs), the frame's width over its height, the vignette's radius.
	// StudioParams[6..10]: the sun's shadow map (SunShadow.cs).
	// StudioParams[11]: w = 1 while the sky's occlusion maps are valid (SkyOcclusion.cs).
	// StudioParams[12]: the lights-only ambient, colour and strength; [13].x = 1 when set (AssetsMode.cs), [13].y = 1 while the
	// reflection probes' ambient light is on (ProbeAmbient.cs), [13].z = 1 over the game's exposure for what shines by itself (0 without it), [13].w = 1 while the sky is exposed with the scene (AutoExposure.cs).
	// StudioParams[14..17]: the material preview rig (MaterialPreview.cs): [14] fill direction, w = 1 in a preview; [15] fill colour;
	// [16] rim direction; [17] rim colour.
	// StudioParams[18]: area specular and the room's environment colour (AreaSpecular.cs).
	// StudioParams[19]: the reflection probes (ReflectionProbes.cs); [20..27] the screen reflections (ScreenReflections.cs).
	// StudioParams[28], [29]: the ambient occlusion (AmbientOcclusion.cs).
	// StudioParams[30], [31]: the global illumination (GlobalIllumination.cs).
	// StudioParams[32]: x = 1 while the frame keeps its light past white in its alpha (GradeFunction.cs, Bloom.cs).
	private readonly Vector4[] _studioParamValues = new Vector4[33];

	private bool _studioParamsBroken;

	// The bytes of the last upload: a drawn frame whose values are all the same maps nothing.
	private readonly Vector4[] _studioParamsWritten = new Vector4[33];

	private bool _studioParamsWrittenOnce;

	// For view_settings and the measurements: uploads done and skipped since start.
	public static long StudioParamUploads { get; private set; }

	public static long StudioParamSkips { get; private set; }

	// Called at the head of RenderScene, drawn or kept: no GPU call.
	// The renderer Studio draws its scene with (set at each RenderScene), for the static
	// helpers that need it outside a draw (GizmoAxes.Surface).
	internal static D3DRenderer? Current { get; private set; }

	// ReadyState.Sample: the scene-ready state samples each frame; set at startup.
	public static Action<D3DRenderer>? ReadySampler { get; set; }

	private void UploadStudioParams()
	{
		Current = this;
		ReadySampler?.Invoke(this);
		ApplyWorldFilterChange();
		AdvanceCapture();
		if (_studioParamsBroken)
		{
			return;
		}
		try
		{
			// y = 1: the values are set (an unbound buffer reads 0, and the shaders then keep Studio's 0.55).
			var values = new Vector4(SelectionTint, 1f, HologramsOn ? HologramStrength : 0f, HighlightScreens ? 1f : 0f);
			_studioParamValues[0] = values;
			_studioParamValues[4] = new Vector4(GradeNow(), GradeEmissive, NightSkyReflection, ParticleLampGain);
			_studioParamValues[5] = _gradeMapping with { Z = SceneWidth / (float)Math.Max(1, SceneHeight), W = VignetteNow };
			if (values != _studioParamsUploaded || _studioParamValues[4] != _gradeUploaded || _studioParamValues[5] != _mappingUploaded)
			{
				_studioParamsUploaded = values;
				_gradeUploaded = _studioParamValues[4];
				_mappingUploaded = _studioParamValues[5];
				Touch();
			}
		}
		catch (Exception ex)
		{
			_studioParamsBroken = true;
			StudioLog.Error("settings", "Studio shader values not written: selection tint stays at 0", ex);
		}
	}

	// Called after the still-frame gate when the frame draws: the full values, uploaded
	// when they differ from the last upload (the material clock does while the animations run).
	private void WriteStudioParams()
	{
		if (_studioParamsBroken)
		{
			return;
		}
		try
		{
			if (_studioParamBuffer == null)
			{
				_studioParamBuffer = Device.CreateBuffer(new BufferDescription((uint)_studioParamValues.Length * 16u, BindFlags.ShaderResource, ResourceUsage.Dynamic, CpuAccessFlags.Write, ResourceOptionFlags.BufferStructured, 16u));
				_studioParamView = Device.CreateShaderResourceView(_studioParamBuffer);
				_studioParamsWrittenOnce = false;
			}
			_studioParamValues[0] = _studioParamsUploaded;
			_studioParamValues[1] = new Vector4(MaterialTime(System.Diagnostics.Stopwatch.GetElapsedTime(_startTicks).TotalSeconds), AnimateMaterials ? 1f : 0f, DayLights ? 1f : 0f, DayGainNow);
			(_studioParamValues[2], _studioParamValues[3]) = GameFogValues();
			// StudioParams[3].z: 1 in the game render (GameRender.cs), which drops Studio's night x1.6 on emissives.
			_studioParamValues[3].Z = GameRender ? 1f : 0f;
			_studioParamValues[4] = _gradeUploaded;
			_studioParamValues[5] = _mappingUploaded;
			SunParams(_studioParamValues);
			_studioParamValues[11] = SkyParams();
			_studioParamValues[12] = new Vector4(AmbientColor, AmbientStrength);
			_studioParamValues[13] = new Vector4(AmbientSet ? 1f : 0f, ProbeAmbientValue, GameExposed ? MathF.Pow(2f, ExposureEv) / FrameExposure(1f) : 0f, GameExposed && !LightsOnly ? 1f : 0f);
			_studioParamValues[18] = AreaSpecularValues();
			ProbeValues(_studioParamValues);
			ScreenReflectionValues(_studioParamValues);
			AmbientOcclusionValues(_studioParamValues);
			GlobalIlluminationValues(_studioParamValues);
			_studioParamValues[32] = new Vector4(KeepsBeyond ? 1f : 0f, 0f, 0f, 0f);
			ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(_studioParamValues.AsSpan());
			if (_studioParamsWrittenOnce && bytes.SequenceEqual(MemoryMarshal.AsBytes(_studioParamsWritten.AsSpan())))
			{
				StudioParamSkips++;
				return;
			}
			MapCopy(_studioParamBuffer, bytes);
			_studioParamValues.AsSpan().CopyTo(_studioParamsWritten);
			_studioParamsWrittenOnce = true;
			StudioParamUploads++;
		}
		catch (Exception ex)
		{
			_studioParamsBroken = true;
			StudioLog.Error("settings", "Studio shader values not written: selection tint stays at 0", ex);
		}
	}
}
