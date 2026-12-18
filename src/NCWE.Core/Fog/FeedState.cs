// SPDX-License-Identifier: GPL-3.0-only
// What the fog feed (FogFeed) last saw, for the code below Studio: the switch, the document,
// the camera and whether the sector read chain is busy.
using System;
using System.Threading;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;
using Quaternion = System.Numerics.Quaternion;

namespace NCWE.Core;

public static class FogFeedState
{
	// Off at launch, like the original Studio: view_settings effects.fog_volumes,
	// or NCWE_FOG=1 before Studio starts.
	public static bool Enabled { get; set; } = Environment.GetEnvironmentVariable("NCWE_FOG") == "1";

	// The last document and camera seen by Update, for NodeScan (view_settings check_scan).
	public static WeakReference<EditorDocument>? LastDocument { get; set; }

	public static Vector3 LastEye { get; set; }

	// True while the serial sector read chain has work queued (FogFeed.Busy, set by HookSetup.Install).
	public static Func<bool>? BusyProbe { get; set; }

	public static bool Busy => BusyProbe?.Invoke() ?? false;
}
