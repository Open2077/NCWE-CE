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
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Types;
using NCWE.Core;
using NCWE.Formats;
using NCWE.Render;

namespace NCWE.Studio;

public static class GradeFeed
{
	private const string Part = "grade";

	private static readonly ConcurrentDictionary<string, bool> Requested = new(StringComparer.OrdinalIgnoreCase);

	private static object? _index;

	// Called with the archive index by the light request scan (LightNodeFeed.cs): the base LUT.
	internal static void Request(object index)
	{
		_index = index;
		Request(GradeState.BaseLut);
	}

	// Reads a LUT once, when the archive index is known.
	internal static void Request(string path)
	{
		if (_index is not { } index || !Requested.TryAdd(path, true))
		{
			return;
		}
		FogFeed.QueueRead(() =>
		{
			if (((GameArchiveIndex)index).ReadBytes(path) is not byte[] bytes)
			{
				StudioLog.Warn(Part, $"{path}: not in the archives, the game render keeps its other grade");
				return;
			}
			using var input = new System.IO.MemoryStream(bytes);
			using var reader = new WolvenKit.RED4.Archive.IO.CR2WReader(input);
			if (reader.ReadFile(out CR2WFile? file) != WolvenKit.RED4.Archive.IO.EFileReadErrorCodes.NoError
				|| file?.RootChunk is not CBitmapTexture texture
				|| texture.RenderTextureResource?.RenderResourceBlobPC?.Chunk is not rendRenderTextureBlobPC blob)
			{
				StudioLog.Warn(Part, $"{path}: not readable as a texture, the game render keeps its other grade");
				return;
			}
			byte[] data = blob.TextureData.Buffer.GetBytes();
			int expected = GradeState.Size * GradeState.Size * GradeState.Size * 16;
			if (data.Length != expected)
			{
				StudioLog.Warn(Part, $"{path}: {data.Length} bytes of texels, {expected} expected ({GradeState.Size}^3 RGBA32F), left out");
				return;
			}
			GradeState.Texels[path] = data;
			StudioLog.Debug(Part, $"{path}: read, {GradeState.Size}^3 RGBA32F");
			D3DRenderer.Touch();
		}, $"{path} not read");
	}
}
