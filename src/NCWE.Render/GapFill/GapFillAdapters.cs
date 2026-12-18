// SPDX-License-Identifier: GPL-3.0-only
// The seams of the gap fill gesture to the Inspector's cage and
// key strip. Until those exist, the six faces of the selection's box are computed here from its oriented box, and the
// readout goes to Studio's status bar and the gesture's own chip. Switching to Cage.Faces() and KeyStrip.Show,
// Amount and Hide changes the bodies below and nothing else.
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using NCWE.Core;

namespace NCWE.Render;

// One face of an oriented box: the box axis, the side (+1 or -1), the outward normal, the centre and the four
// corners (game space), in a fixed winding.
internal readonly record struct FaceInfo(int Axis, int Sign, Vector3 Normal, Vector3 Centre, Vector3[] Quad);

internal static class GapFillAdapters
{
	// ---- Faces (replaces Cage.Faces()) ----

	// The six faces, in the order +axis0, -axis0, +axis1, -axis1, +axis2, -axis2.
	internal static FaceInfo[] Faces(in OBox box)
	{
		var faces = new FaceInfo[6];
		for (int i = 0; i < 3; i++)
		{
			int j = (i + 1) % 3, k = (i + 2) % 3;
			for (int s = 0; s < 2; s++)
			{
				int sign = s == 0 ? 1 : -1;
				Vector3 n = box.Axis(i) * sign;
				Vector3 c = box.Center + n * box.HalfOf(i);
				Vector3 a = box.Axis(j) * box.HalfOf(j), b = box.Axis(k) * box.HalfOf(k);
				faces[i * 2 + s] = new FaceInfo(i, sign, n, c, new[] { c - a - b, c + a - b, c + a + b, c - a + b });
			}
		}
		return faces;
	}

	internal static FaceInfo Face(in OBox box, int axis, int sign) => Faces(box)[axis * 2 + (sign > 0 ? 0 : 1)];

	// ---- Readout: the shared key strip (KeyStrip), plus the status bar ----

	private static IEditSession? _session;

	internal static string Mode = "", Detail = "";

	internal static (string Key, string What)[] Keys = Array.Empty<(string, string)>();

	internal static bool Shown { get; private set; }

	internal static void Attach(IEditSession session) => _session = session;

	internal static void Show(string mode, string detail, (string Key, string What)[] keys)
	{
		Mode = mode;
		Detail = detail;
		Keys = keys;
		Shown = true;
		KeyStrip.Show(mode, detail, keys, owner: StripOwner);
		SetStatus();
	}

	internal static void Amount(string value, string detail)
	{
		Detail = value + (detail.Length > 0 ? " · " + detail : "");
		SetStatus();
	}

	internal static void Hide()
	{
		Shown = false;
		Mode = Detail = "";
		if (KeyStrip.Owner == StripOwner)
		{
			KeyStrip.Hide();
		}
	}

	private const string StripOwner = "fill";

	private static void SetStatus()
	{
		if (_session != null)
		{
			_session.Status = Mode + " · " + Detail;
		}
	}

	// ---- Modifier keys ----

	[DllImport("user32.dll")]
	private static extern short GetAsyncKeyState(int key);

	internal static bool CtrlHeld => (GetAsyncKeyState(0x11) & 0x8000) != 0;

	internal static bool AltHeld => (GetAsyncKeyState(0x12) & 0x8000) != 0;
}
