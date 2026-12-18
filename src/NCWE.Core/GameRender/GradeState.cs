// SPDX-License-Identifier: GPL-3.0-only
// The game's colour grading LUTs as GradeFeed reads them from the archives, for the renderer.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using Vector4 = System.Numerics.Vector4;

namespace NCWE.Core;

public static class GradeState
{
	// The master environment's LDR LUT and its mappings (ArriLogC in, linear out).
	public const string BaseLut = @"base\weather\24h_basic\luts\cp2077_gen_lut_nge_v017.xbm";

	public const int BaseInput = 2;

	public const int BaseOutput = 0;

	public const int Size = 32;

	// Each LUT's texels, Size^3 RGBA32F in the file's order (blue slices, green rows, red columns), once read.
	public static readonly ConcurrentDictionary<string, byte[]> Texels = new(StringComparer.OrdinalIgnoreCase);

	// view_settings effects.game_grade: the game's LUT in the game render, on by default.
	public static bool On { get; set; } = true;

	// GradeFeed.Request(path): reads a LUT once, when the archive index is known.
	public static Action<string>? RequestLut { get; set; }
}
