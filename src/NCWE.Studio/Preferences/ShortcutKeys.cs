// SPDX-License-Identifier: GPL-3.0-only
// Default keys computed at start: the radial menu on ², because R
// also turns the selection with the Blender keys.
// StudioSettings.DefaultShortcuts stores keys as VirtualKey names, and ActionFor compares them with
// the pressed key's VirtualKey: a fixed "222" would be ² on AZERTY but the apostrophe on QWERTY.
// Radial maps scan code 0x29, the physical key left of 1, to the current layout's virtual key, so
// the menu sits on that key whatever the layout; R when the layout has none. Called from
// StudioSettings' static constructor.
using System;
using System.Runtime.InteropServices;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

public static class ShortcutKeys
{
	private const uint ScanLeftOfOne = 0x29;

	private const uint MapScanToVirtual = 1;

	[DllImport("user32.dll")]
	private static extern uint MapVirtualKeyW(uint code, uint mapType);

	public static string Radial()
	{
		try
		{
			uint vk = MapVirtualKeyW(ScanLeftOfOne, MapScanToVirtual);
			return vk == 0 ? "R" : ((Windows.System.VirtualKey)vk).ToString();
		}
		catch (Exception ex)
		{
			StudioLog.Error("shortcuts", "the key left of 1 not read, the radial menu stays on R", ex);
			return "R";
		}
	}
}
