// SPDX-License-Identifier: GPL-3.0-only
// What shows a linked group (LinkedGroups.cs).
// - The Outliner: a chain button on every folder row, before its count. Solid on a linked group (a click
//   unlinks it), faint on a plain folder (a click links it). Added to each row's own grid when ListView
//   realises or recycles its container (ContainerContentChanging), so rows keep Studio's template.
// - The 3D view: amber corner brackets around each wholly selected group (Studio's overlay lines, rebuilt
//   when the selection or the document changes, appended at each BuildOverlays), and a label with its
//   name and count above it (Studio's ImGui overlay window, after the light handles in DrawGizmo).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ImGuiNET;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

internal static class LinkedGroupViews
{
	private const string Part = "groups";
	private const string ChainTag = "lp-chain";

	private static readonly Vector4 BracketColor = new(1f, 0.722f, 0.302f, 1f);

	private static MainWindow? _window;

	private sealed record Shown(string Name, int Count, Vector3 Low, Vector3 High, bool Member);

	private static (long Selection, long Revision) _key = (-1, -1);

	private static List<Shown> _shown = new();

	private static DebugLine[] _lines = Array.Empty<DebugLine>();

	private static bool _labelFailed;

	// ---- Outliner ----

	// From OutlinerFix.Attach, at the end of MainWindow's constructor.
	public static void Attach(MainWindow window)
	{
		try
		{
			if (!LinkedGroups.On)
			{
				return;
			}
			_window = window;
			if (window.OutlinerList is not ListView list)
			{
				StudioLog.Warn(Part, "MainWindow.OutlinerList not found: no chain buttons");
				return;
			}
			list.ContainerContentChanging += (_, e) =>
			{
				if (!e.InRecycleQueue)
				{
					if (e.Item is OutlinerRow row)
					{
						Chain(e.ItemContainer, row);
					}
				}
			};
			StudioLog.Info(Part, "chain buttons attached to the Outliner rows");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "chain buttons not attached", ex);
		}
	}

	private static void Chain(Microsoft.UI.Xaml.Controls.Primitives.SelectorItem container, OutlinerRow row)
	{
		try
		{
			if (container.ContentTemplateRoot is not Grid root || root.Children.OfType<Grid>().FirstOrDefault() is not Grid inner)
			{
				return;
			}
			Button? button = inner.Children.OfType<Button>().FirstOrDefault(b => b.Name == ChainTag);
			if (button == null)
			{
				// One more column before the count: every child at column 3 or after moves one to the right.
				foreach (FrameworkElement child in inner.Children.OfType<FrameworkElement>())
				{
					int column = Grid.GetColumn(child);
					if (column >= 3)
					{
						Grid.SetColumn(child, column + 1);
					}
				}
				inner.ColumnDefinitions.Insert(3, new ColumnDefinition { Width = GridLength.Auto });
				button = new Button
				{
					Name = ChainTag, Width = 20, Height = 22, Padding = new Thickness(0), Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
					BorderThickness = new Thickness(0), IsTabStop = false, Content = new FontIcon { Glyph = LinkedGroups.Glyph, FontSize = 12 },
				};
				button.Click += (sender, _) => Guard("chain", () =>
				{
					if (((Button)sender).Tag is string id && Session is { } session)
					{
						LinkedGroups.SetLinked(session, id, !LinkedGroups.IsGroup(id));
					}
				});
				Grid.SetColumn(button, 3);
				inner.Children.Add(button);
			}
			bool folder = row.IsFolder is true;
			string? id = row.Id;
			if (!folder || id == null || !id.StartsWith("f:", StringComparison.Ordinal))
			{
				button.Visibility = Visibility.Collapsed;
				button.Tag = null;
				return;
			}
			bool linked = LinkedGroups.IsGroup(id);
			button.Tag = id;
			button.Visibility = Visibility.Visible;
			var icon = (FontIcon)button.Content;
			icon.Opacity = linked ? 1 : 0.35;
			icon.Foreground = (Brush)(Application.Current.Resources.TryGetValue(linked ? "AccentBrush" : "TextSecondaryBrush", out object? b) ? b : Application.Current.Resources["TextSecondaryBrush"]);
			ToolTipService.SetToolTip(button, linked ? L.T("Unlink group") : L.T("Link as group"));
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "chain button not set on a row", ex);
		}
	}

	private static StudioSession? Session => _window?.Session;

	// ---- 3D view ----

	// From RepeatHooks.Overlays (StudioSession.BuildOverlays, every Tick): the brackets of each wholly selected group.
	public static void Overlays(StudioSession session)
	{
		if (!LinkedGroups.On)
		{
			return;
		}
		try
		{
			long selection = session.SelectionVersion;
			long revision = session.Document.Revision;
			if ((selection, revision) != _key)
			{
				_key = (selection, revision);
				Rebuild(session);
			}
			if (_lines.Length > 0)
			{
				session._renderer.OverlayLines.AddRange(_lines);
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "group brackets not drawn", ex);
			_lines = Array.Empty<DebugLine>();
			_shown = new List<Shown>();
		}
	}

	private static void Rebuild(StudioSession session)
	{
		var shown = new List<Shown>();
		var groups = LinkedGroups.WholeSelected(session);
		bool member = false;
		if (groups.Count == 0 && LinkedGroups.SingleMember(session) is { } single)
		{
			groups.Add(single);
			member = true;
		}
		foreach ((string group, string name, IReadOnlyList<string> members) in groups)
		{
			Vector3 lo = new(float.PositiveInfinity), hi = new(float.NegativeInfinity);
			foreach (string id in members)
			{
				if (AnnotateMarks.ObjectCorners(session, id) is { } corners)
				{
					foreach (Vector3 c in corners)
					{
						lo = Vector3.Min(lo, c);
						hi = Vector3.Max(hi, c);
					}
				}
			}
			if (lo.X <= hi.X)
			{
				shown.Add(new Shown(name, members.Count, lo, hi, member));
			}
		}
		var lines = new List<DebugLine>(shown.Count * 24);
		foreach (Shown s in shown)
		{
			// A lone member: the group's brackets dimmed, the member keeps Studio's own outline.
			Vector4 color = s.Member ? new Vector4(BracketColor.X * 0.5f, BracketColor.Y * 0.5f, BracketColor.Z * 0.5f, 1f) : BracketColor;
			Vector3 size = s.High - s.Low;
			Vector3 arm = Vector3.Min(size * 0.2f, new Vector3(0.6f));
			for (int i = 0; i < 8; i++)
			{
				var corner = new Vector3((i & 1) == 0 ? s.Low.X : s.High.X, (i & 2) == 0 ? s.Low.Y : s.High.Y, (i & 4) == 0 ? s.Low.Z : s.High.Z);
				var inward = new Vector3((i & 1) == 0 ? 1 : -1, (i & 2) == 0 ? 1 : -1, (i & 4) == 0 ? 1 : -1);
				Vector3 v = Coordinates.GameToView(corner);
				lines.Add(new DebugLine(v, Coordinates.GameToView(corner + new Vector3(inward.X * arm.X, 0, 0)), color));
				lines.Add(new DebugLine(v, Coordinates.GameToView(corner + new Vector3(0, inward.Y * arm.Y, 0)), color));
				lines.Add(new DebugLine(v, Coordinates.GameToView(corner + new Vector3(0, 0, inward.Z * arm.Z)), color));
			}
		}
		_shown = shown;
		_lines = lines.ToArray();
		D3DRenderer.Touch();
	}

	// Called from ViewportController.DrawGizmo, after LightHandles.Draw, inside Studio's overlay window.
	public static void DrawLabel(ViewportController controller)
	{
		if (_labelFailed || _shown.Count == 0)
		{
			return;
		}
		try
		{
			StudioSession? s = controller.Session;
			if (s == null)
			{
				return;
			}
			var viewport = (Vector2)controller.ViewportPixels!;
			bool relative = controller.Renderer.CameraRelative;
			SceneCamera camera = s.Camera;
			CameraFrame frame = camera.GetFrame(viewport.X / viewport.Y, relative);
			ImDrawListPtr dl = ImGui.GetWindowDrawList();
			foreach (Shown g in _shown)
			{
				var top = new Vector3((g.Low.X + g.High.X) / 2, (g.Low.Y + g.High.Y) / 2, g.High.Z);
				if (Project(top, frame, viewport) is not { } at)
				{
					continue;
				}
				string text = g.Member ? L.F("{0} · member of linked group · {1} objects", g.Name, g.Count) : L.F("{0} · linked group · {1} objects", g.Name, g.Count);
				Vector2 size = ImGui.CalcTextSize(text);
				Vector2 origin = at - new Vector2(size.X / 2, size.Y + 14);
				dl.AddRectFilled(origin - new Vector2(8, 4), origin + size + new Vector2(8, 4), ImGui.ColorConvertFloat4ToU32(new Vector4(0.106f, 0.110f, 0.122f, 0.95f)), 10f);
				dl.AddRect(origin - new Vector2(8, 4), origin + size + new Vector2(8, 4), ImGui.ColorConvertFloat4ToU32(BracketColor), 10f);
				dl.AddText(origin, ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 1f)), text);
			}
		}
		catch (Exception ex)
		{
			// Once: a failure here would otherwise log at every frame.
			_labelFailed = true;
			StudioLog.Error(Part, "group labels off for this run", ex);
		}
	}

	// Studio's projection (StudioSession.Project, 1.0.0): game point to viewport pixels, null behind the camera.
	private static Vector2? Project(Vector3 game, CameraFrame frame, Vector2 viewport)
	{
		Vector4 v = Vector4.Transform(new Vector4(Coordinates.GameToView(game) - frame.Origin, 1f), frame.ViewProjection);
		if (v.W <= 0.0001f)
		{
			return null;
		}
		return new Vector2((v.X / v.W * 0.5f + 0.5f) * viewport.X, (0.5f - v.Y / v.W * 0.5f) * viewport.Y);
	}

	internal static int BracketLines => _lines.Length;

	internal static IEnumerable<string> Labels => _shown.Select(s => $"{s.Name} · {s.Count}");

	private static void Guard(string what, Action action)
	{
		try
		{
			action();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"{what} failed", ex);
		}
	}
}
