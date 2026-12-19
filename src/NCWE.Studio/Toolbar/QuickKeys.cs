// SPDX-License-Identifier: GPL-3.0-only
// The radial menu's key and the Note tool on the tool rail.
// - The radial menu's key (the physical key left of 1, ² on AZERTY) and N for the Note tool are set in
//   Studio's default shortcut table (ShortcutKeys.cs, StudioSettings' static
//   constructor). This file only reads that table, through KeyFor, to show and match the keys.
// - The four note kinds (point, objects, line, box), reached only from the radial menu before, get one
//   Note button after Terrain on the tool rail. While the Note tool is on, a strip beside the rail shows
//   the four kinds, icons and words only, like the rest of the tool rail. N starts the tool with
//   the last kind, N again picks the next kind: the Note button's tooltip says so.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	// NCWE.Studio's NoteKind, in Studio's order.
	private static readonly string[] NoteKinds = { "Point", "Objects", "Line", "Box" };

	// Glyphs of the four kinds and of the Note button.
	private static readonly string[] NoteGlyphs = { "\uE7B7", "\uE8B3", "\uEC26", "\uF158" };

	private const string NoteGlyph = "\uE70B";

	private static ToggleButton? _noteButton;

	private static Border? _noteStrip;

	private static readonly List<ToggleButton> _noteKindButtons = new();

	// The key bound to one of Studio's actions, as Studio writes it ("²", "N").
	private static string StudioKey(string action)
	{
		string key = _studio!.Window._settings.KeyFor(action);
		return MainWindow.KeyText(key);
	}

	// Whether a key event is the key bound to a Studio action, read as Studio's ActionFor does.
	private static bool IsStudioKey(VirtualKey key, string action)
	{
		string bound = _studio!.Window._settings.KeyFor(action);
		string name = key >= VirtualKey.NumberPad0 && key <= VirtualKey.NumberPad9 ? "Number" + (int)(key - VirtualKey.NumberPad0) : key.ToString();
		return string.Equals(bound, name, StringComparison.OrdinalIgnoreCase);
	}

	// ---- The Note button and its kinds ------------------------------------------------------------------------

	private static ViewportController? Viewport() => _studio!.Window._viewport;

	private static StudioSession? ViewportSession() => Viewport()?.Session;

	private static string ToolName() => Viewport() is { } v ? v.Tool.ToString() : "";

	private static int NoteKindIndex()
	{
		NoteKind? kind = ViewportSession() is { } s ? s.NoteKindChoice : null;
		return Math.Max(0, Array.IndexOf(NoteKinds, kind?.ToString()));
	}

	// As Studio's radial does (MainWindow.NoteItem): the kind, then the tool.
	private static void StartNote(int kind)
	{
		StudioSession? session = ViewportSession();
		if (session == null)
		{
			return;
		}
		session.NoteKindChoice = Enum.Parse<NoteKind>(NoteKinds[kind]);
		_studio!.Window.SetTool(EditorTool.Note);
		SyncNotes();
	}

	private static void AttachNotes()
	{
		ToggleButton terrain = _studio!.Window.TerrainTool;
		var rail = (Panel)terrain.Parent;
		var corner = new Polygon
		{
			Points = { new Point(5, 0), new Point(5, 5), new Point(0, 5) },
			Fill = Brush("TextSecondaryBrush"),
			HorizontalAlignment = HorizontalAlignment.Right,
			VerticalAlignment = VerticalAlignment.Bottom,
			Margin = new Thickness(0, 0, -6, -5),
		};
		_noteButton = new ToggleButton
		{
			Style = terrain.Style,
			Tag = "Note",
			Content = new Grid { Children = { new FontIcon { Glyph = NoteGlyph, FontSize = terrain.FontSize }, corner } },
		};
		string tip = L.F("Notes for the agent: a point, objects, a line or a box  ({0}, again: next kind)", StudioKey("Note"));
		ToolTipService.SetToolTip(_noteButton, tip);
		AutomationProperties.SetName(_noteButton, L.T("Notes for the agent"));
		_noteButton.Click += (_, _) => Guard("note tool", () => StartNote(NoteKindIndex()));
		rail.Children.Insert(rail.Children.IndexOf(terrain) + 1, _noteButton);

		// The strip of kinds, beside the rail, in the panel that holds the rail.
		var kinds = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
		string[] labels = { L.T("Point"), L.T("Objects"), L.T("Line"), L.T("Box") };
		string[] tips = { L.T("Note: a point"), L.T("Note: objects"), L.T("Note: a line"), L.T("Note: a box") };
		for (int i = 0; i < NoteKinds.Length; i++)
		{
			int kind = i;
			var button = new ToggleButton
			{
				Height = 30,
				Padding = new Thickness(8, 0, 10, 0),
				CornerRadius = new CornerRadius(4),
				Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = NoteGlyphs[i], FontSize = 14 }, new TextBlock { Text = labels[i], FontSize = 12, VerticalAlignment = VerticalAlignment.Center } } },
			};
			ToolTipService.SetToolTip(button, tips[i]);
			AutomationProperties.SetName(button, tips[i]);
			button.Click += (_, _) => Guard("note kind", () => StartNote(kind));
			_noteKindButtons.Add(button);
			kinds.Children.Add(button);
		}
		var toolBox = _studio.Window.ToolBox;
		var host = (Panel)toolBox.Parent;
		_noteStrip = new Border
		{
			Style = toolBox.Style,
			Padding = new Thickness(3),
			HorizontalAlignment = HorizontalAlignment.Left,
			VerticalAlignment = VerticalAlignment.Top,
			Visibility = Visibility.Collapsed,
			Child = kinds,
		};
		if (host is Grid grid)
		{
			Grid.SetRow(_noteStrip, Grid.GetRow(toolBox));
			Grid.SetColumn(_noteStrip, Grid.GetColumn(toolBox));
			Grid.SetRowSpan(_noteStrip, Grid.GetRowSpan(toolBox));
			Grid.SetColumnSpan(_noteStrip, Grid.GetColumnSpan(toolBox));
		}
		Canvas.SetZIndex(_noteStrip, Canvas.GetZIndex(toolBox) + 1);
		host.Children.Add(_noteStrip);

		// Studio has no tool event: each tool button's IsChecked changes on SetTool, the Note tool unchecks them all.
		foreach (ToggleButton tool in rail.Children.OfType<ToggleButton>().Where(b => b != _noteButton))
		{
			tool.RegisterPropertyChangedCallback(ToggleButton.IsCheckedProperty, (_, _) => Later(() => Guard("note tool state", SyncNotes)));
		}
		toolBox.SizeChanged += (_, _) => Guard("note strip place", PlaceNoteStrip);
		SyncNotes();
	}

	private static void SyncNotes()
	{
		if (_noteButton == null || _noteStrip == null)
		{
			return;
		}
		bool on = ToolName() == "Note";
		_noteButton.IsChecked = on;
		int kind = NoteKindIndex();
		for (int i = 0; i < _noteKindButtons.Count; i++)
		{
			_noteKindButtons[i].IsChecked = on && i == kind;
		}
		_noteStrip.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
		if (on)
		{
			PlaceNoteStrip();
		}
	}

	// Right of the rail, level with the Note button.
	private static void PlaceNoteStrip()
	{
		if (_noteStrip == null || _noteButton == null || _noteStrip.Visibility != Visibility.Visible)
		{
			return;
		}
		var toolBox = _studio!.Window.ToolBox;
		Point at = _noteButton.TransformToVisual(toolBox).TransformPoint(new Point(0, 0));
		_noteStrip.Margin = new Thickness(toolBox.Margin.Left + toolBox.ActualWidth + 4, toolBox.Margin.Top + at.Y - 3, 0, 0);
	}

	// N again while the Note tool is on: the next kind. The first N is Studio's own (its "Note" action).
	private static bool HandleNoteKey(KeyRoutedEventArgs e, bool ctrl, bool shift, bool alt, bool text)
	{
		if (ctrl || shift || alt || text || e.KeyStatus.WasKeyDown || ToolName() != "Note" || !IsStudioKey(e.Key, "Note"))
		{
			return false;
		}
		StartNote((NoteKindIndex() + 1) % NoteKinds.Length);
		e.Handled = true;
		return true;
	}
}
