// SPDX-License-Identifier: GPL-3.0-only
// What Studio already selects, made findable and switchable.
//: a click picks decals only with the Element tool or Alt held (ViewportController
// .PickDecals); Shift + drag with the Select tool draws a rectangle (Ctrl adds) that keeps only what is visible
// (StudioSession.SelectInRectangle, MarqueeOccluders). Nothing on screen said either.
// - Two toggles in the tool header, after the Select tool's name and shown with that tool only: “Decals” (a click
//   and the rectangle take decals, as Alt does) and “X-ray” (the rectangle takes everything inside, hidden or not).
//   The Select tool's tooltip names Shift + drag and Alt + click.
// - While the rectangle is drawn, the key strip says what it takes; X there flips X-ray.
// Attach, the key and the pointer come from SplineHooks. Nothing runs on idle frames.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

internal static class SelectionTools
{
	private const string Part = "selection";

	private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

	private static ToggleButton? _decalsButton, _xrayButton;

	public static bool Decals { get; private set; }

	public static bool XRay { get; private set; }

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern short GetAsyncKeyState(int key);

	private static bool AltHeld => (GetAsyncKeyState(0x12) & 0x8000) != 0;

	private static bool _rectShown;

	internal static void Attach(MainWindow window)
	{
		if (window.SelectTool is not ToggleButton select || select.Parent is not Panel column)
		{
			StudioLog.Warn(Part, "MainWindow.SelectTool or its column not found: no Decals and X-ray toggles");
			return;
		}
		string studioTip = ToolTipService.GetToolTip(select) as string ?? "";
		ToolTipService.SetToolTip(select, (studioTip.Length > 0 ? studioTip + "\n" : "") + L.T("Shift + drag: select in a rectangle (Ctrl adds). Alt + click: a decal."));
		HeaderToggles();
		StudioLog.Info(Part, "Decals and X-ray toggles in the tool header, next to the Select tool's name");
	}

	// The two toggles, made once: the tool header (ToolHeader.cs) places them after the tool's name and shows them while
	// the Select tool is active.
	internal static ToggleButton[] HeaderToggles()
	{
		if (_decalsButton != null && _xrayButton != null)
		{
			return new[] { _decalsButton, _xrayButton };
		}
		ToggleButton Make(string glyph, string name, string tip, Action<bool> set)
		{
			var b = new ToggleButton { Content = new FontIcon { Glyph = glyph, FontSize = 14 } };
			if (Application.Current.Resources.TryGetValue("BarToggleStyle", out object style) && style is Style bar)
			{
				b.Style = bar;
			}
			// Square, as narrow as the bar's icon buttons: the header keeps its width.
			b.Width = 28;
			b.MinWidth = 0;
			b.Padding = new Thickness(0);
			Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, name);
			ToolTipService.SetToolTip(b, tip);
			b.Click += (_, _) => Guard("toggle", () => set(b.IsChecked == true));
			return b;
		}
		_decalsButton = Make("\uE8B9", L.T("Decals"), L.T("Decals: a click and the rectangle take decals too (as Alt held does)."), on =>
		{
			Decals = on;
			StudioLog.Info(Part, $"decals {(on ? "selectable" : "only with Alt")}");
		});
		_xrayButton = Make("\uE890", L.T("X-ray"), L.T("X-ray: the rectangle takes everything inside it, hidden or not. Off: only what is visible."), SetXRay);
		return new[] { _decalsButton, _xrayButton };
	}

	private static void SetXRay(bool on)
	{
		XRay = on;
		if (_xrayButton != null)
		{
			_xrayButton.IsChecked = on;
		}
		_rectShown = false;
		StudioLog.Info(Part, $"rectangle {(on ? "takes everything inside (X-ray)" : "takes only what is visible")}");
	}

	// Checks (SplineChecks "rectangle"): the toggles set as their buttons do.
	internal static void SetForCheck(bool? xray, bool? decals)
	{
		if (xray is bool x)
		{
			SetXRay(x);
		}
		if (decals is bool d)
		{
			Decals = d;
			if (_decalsButton != null)
			{
				_decalsButton.IsChecked = d;
			}
		}
	}

	// A decal of the session's drawn decal groups (_decalGroups), for the checks' count.
	internal static bool IsDecal(StudioSession session, string id)
	{
		foreach (RenderDecalGroup group in session._decalGroups)
		{
			if (group.Items.Any(d => d.Id == id))
			{
				return true;
			}
		}
		return false;
	}

	// SplineHooks.Key: X while the rectangle is drawn flips X-ray. True when taken.
	internal static bool Key(ViewportController controller, Windows.System.VirtualKey key)
	{
		if (key != Windows.System.VirtualKey.X || !Marquee(controller))
		{
			return false;
		}
		SetXRay(!XRay);
		return true;
	}

	private static bool Marquee(ViewportController controller) =>
		controller._marqueeDragging is true;

	// SplineHooks.Pointer, on the 3D view's pointer events only: while Studio's rectangle is drawn (a move with the
	// left button down, Shift at the press) the key strip says what it takes; the release hides it.
	internal static void Pointer(ViewportController controller, int phase)
	{
		if (phase == 1 && !_rectShown && Marquee(controller))
		{
			_rectShown = true;
			KeyStrip.Show(L.T("Rectangle"), XRay ? L.T("X-ray: everything inside") : L.T("only what is visible"), new[]
			{
				("Ctrl", L.T("add")), ("X", XRay ? L.T("X-ray off") : L.T("X-ray on")), ("Alt", L.T("decals too")),
			}, KeyStrip.Colour(0.133f, 0.890f, 0.949f, 1f), Part);
		}
		else if (phase == 2 && _rectShown)
		{
			_rectShown = false;
			if (KeyStrip.Owner == Part)
			{
				KeyStrip.Hide();
			}
		}
	}

	// Alt is held. Decals are picked only while Studio shows them (as DecalAt). Never throws: answers Studio's count.
	public static int AfterRectangle(int count, StudioSession session, Vector2 a, Vector2 b, Vector2 viewport, bool additive)
	{
		try
		{
			if (!Decals && !AltHeld)
			{
				return count;
			}
			D3DRenderer renderer = session._renderer;
			if (!renderer.ShowDecals
				|| renderer.RenderedWorldCamera is not CameraFrame frame)
			{
				return count;
			}
			Vector2 min = Vector2.Min(a, b), max = Vector2.Max(a, b);
			var found = new List<string>();
			foreach (RenderDecalGroup group in session._decalGroups)
			{
				foreach (RenderDecal decal in group.Items)
				{
					string id = decal.Id;
					Matrix4x4 m = decal.Transform;
					Vector4 v = Vector4.Transform(new Vector4(m.Translation - frame.Origin, 1f), frame.ViewProjection);
					if (v.W <= 0.0001f || Vector3.Distance(m.Translation - frame.Origin, Vector3.Zero) > 300f)
					{
						continue;
					}
					var px = new Vector2((v.X / v.W * 0.5f + 0.5f) * viewport.X, (0.5f - v.Y / v.W * 0.5f) * viewport.Y);
					if (px.X >= min.X && px.X <= max.X && px.Y >= min.Y && px.Y <= max.Y)
					{
						found.Add(id);
					}
				}
			}
			if (found.Count == 0)
			{
				return count;
			}
			var selected = (session.SelectedIds) ?? Array.Empty<string>();
			session.SelectMany(selected.Concat(found).Distinct().ToArray(), true);
			StudioLog.Info(Part, $"rectangle: {found.Count} decal(s) added");
			return count + found.Count;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "decals not added to the rectangle", ex);
			return count;
		}
	}

	private static void Guard(string what, Action action)
	{
		try
		{
			action();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, what + " failed", ex);
		}
	}
}
