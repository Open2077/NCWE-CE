// SPDX-License-Identifier: GPL-3.0-only
// The game's colour grade in the game render (GameRender.cs).
// The game tone-maps and grades a frame in one step, through a 3D LUT. Its environment names it: the master
// env base\weather\24h_basic\cp2077_master_env_ep1_v006.env sets ColorGradingAreaSettings.ldrLut to
// base\weather\24h_basic\luts\cp2077_gen_lut_nge_v017.xbm, input CMF_ArriLogC, output CMF_Linear (the sunny
// weather state does not override it); a place overrides it through a trigger area (AreaGrade.cs).
// The texture is 32 x 32 x 32 RGBA32F (TRF_HDRFloat, TEXTYPE_3D, TCM_None), sampled trilinear. Its input is the
// scene's light encoded by the input mapping: ARRI LogC3 (EI 800, sRGB primaries), sRGB or linear; its output
// is linear (encoded to sRGB here) or already sRGB, by the output mapping. The file holds it green-upwards;
// WolvenKit's DDS export flips its rows (the RED Modding wiki's "flip vertical").
// Each LUT is read once from the archives off the UI thread (FogFeed.QueueRead) and uploaded as a Texture3D;
// the one in use is bound at t125 with a clamped linear sampler at s6 wherever Studio's values are.
// The material shading's Display() takes it in place of Studio's ACES curve when StudioParams[4].x
// is 1 (game render, LUT loaded, view_settings effects.game_grade on); StudioParams[5] = (input mapping,
// output mapping, 0, 0), the game's EColorMappingFunction values (0 linear, 1 sRGB, 2 ArriLogC).
// Studio's frames are neutral where the game's are graded: at the City Hall forecourt at midnight the
// ground's level matched (0.045 against the game's 0.049) but the game's shadows hold almost no blue.
// Through this LUT a Studio frame takes the capture's colour (noon mean 0.186, 0.217, 0.207 against the game's
// 0.188, 0.222, 0.202).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using Vector4 = System.Numerics.Vector4;
using Vortice.Direct3D11;
using Vortice.DXGI;
using NCWE.Core;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	// view_settings effects.grade_emissive (0.02 to 1): emissive surfaces and screens under the game's LUT.
	// Studio's emissive levels were set for its ACES curve, which flattens them; the LUT keeps their range,
	// and the City Hall canopy panel and the ad posters burned white beside the game's midnight capture.
	public static float GradeEmissive { get; set; } = 0.3f;

	// For view_settings: the LUT grading the frame, and the area that chose it (empty for the environment's own).
	public static string GradeLutShown { get; private set; } = "";

	private readonly Dictionary<string, ID3D11ShaderResourceView> _gradeViews = new(StringComparer.OrdinalIgnoreCase);

	// The LUT bound at t125 (the binding code read this field).
	private ID3D11ShaderResourceView? _gradeView;

	private ID3D11SamplerState? _gradeSampler;

	private bool _gradeBroken;

	private Vector4 _gradeMapping;

	// StudioParams[4].x: 1 when a game LUT grades this frame; _gradeMapping goes to StudioParams[5].
	private float GradeNow()
	{
		if (!GameRender || !GradeState.On || _gradeBroken)
		{
			GradeLutShown = "";
			return 0f;
		}
		AreaGradeState.Area? area = AreaGradeState.Current(FogFeedState.LastEye);
		string path = area?.Lut ?? GradeState.BaseLut;
		if (area != null)
		{
			GradeState.RequestLut?.Invoke(path);
		}
		if (!GradeState.Texels.ContainsKey(path))
		{
			// The area's LUT is not read yet: the environment's own meanwhile.
			area = null;
			path = GradeState.BaseLut;
		}
		if (ViewOf(path) is not { } view)
		{
			GradeLutShown = "";
			return 0f;
		}
		_gradeView = view;
		_gradeMapping = new Vector4(area?.InputMapping ?? GradeState.BaseInput, area?.OutputMapping ?? GradeState.BaseOutput, 0f, 0f);
		GradeLutShown = area != null ? $"{path} (area, priority {area.Priority})" : path;
		return 1f;
	}

	private unsafe ID3D11ShaderResourceView? ViewOf(string path)
	{
		if (_gradeViews.TryGetValue(path, out ID3D11ShaderResourceView? known))
		{
			return known;
		}
		if (!GradeState.Texels.TryGetValue(path, out byte[]? texels))
		{
			return null;
		}
		try
		{
			int n = GradeState.Size;
			ID3D11Texture3D texture;
			fixed (byte* p = texels)
			{
				texture = Device.CreateTexture3D(new Texture3DDescription
				{
					Width = (uint)n,
					Height = (uint)n,
					Depth = (uint)n,
					MipLevels = 1,
					Format = Format.R32G32B32A32_Float,
					Usage = ResourceUsage.Immutable,
					BindFlags = BindFlags.ShaderResource
				}, new SubresourceData((IntPtr)p, (uint)(n * 16), (uint)(n * n * 16)));
			}
			ID3D11ShaderResourceView view = Device.CreateShaderResourceView(texture);
			texture.Dispose();
			_gradeSampler ??= Device.CreateSamplerState(new SamplerDescription
			{
				Filter = Filter.MinMagMipLinear,
				AddressU = TextureAddressMode.Clamp,
				AddressV = TextureAddressMode.Clamp,
				AddressW = TextureAddressMode.Clamp,
				MaxLOD = float.MaxValue
			});
			_gradeViews[path] = view;
			Touch();
			return view;
		}
		catch (Exception ex)
		{
			_gradeBroken = true;
			StudioLog.Error("grade", $"{path}: not uploaded, the game render keeps Studio's tone curve", ex);
			return null;
		}
	}
}
