// SPDX-License-Identifier: GPL-3.0-only
// The tool header. Studio's floating toolbar becomes a row attached
// above the 3D view, by default. A button at its right end detaches it: it is then Studio's own floating card
// again, with its grip, its corners, its drag and its vertical form. The same button attaches it back.
// Attached, the 3D view's Grid (ViewportArea) gets two rows: the header on top, and under it every child the view
// had (the swap chain, the toolbar canvas, the tool column, the hints), so the view's own overlays move down with it.
// The toolbar's controls are Studio's, moved, never rebuilt: their handlers, menus and MCP replies keep working.
// Its order follows the active tool first: the tool's name, then the axes, the pivot and the snapping, then a
// spacer that pushes the camera and view controls to the right end. What a tool does not use is hidden: the pivot
// for Move (a move has no pivot), the snap to nearby objects for Rotate and Scale (it lines up moved faces only).
// The attached or detached state is saved in studio-header.<Studio folder>.json in the state folder.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

internal static class ToolHeader
{
	private const string Part = "header";

	// Studio's tool buttons in the tool column, by field name, and what each shows in the header.
	// Studio's tool buttons, in their column's order.
	private static ToggleButton?[] ToolButtonsOf(MainWindow w) =>
		new ToggleButton?[] { w.SelectTool, w.MoveTool, w.RotateTool, w.ScaleTool, w.PlaceTool, w.RoadTool, w.ElementTool, w.TrafficTool, w.ElevatorTool, w.TerrainTool, w.MeshEditToolButton };

	private static StudioBridge? _studio;

	private static StackPanel? _items;

	private static Border? _card, _row;

	private static Canvas? _canvas;

	private static Grid? _area;

	private static FrameworkElement? _grip, _pivot, _pivotSep, _snapObjects;

	private static FontIcon? _toolIcon;

	private static TextBlock? _toolText;

	private static Button? _detach;

	private static FontIcon? _detachIcon;

	private static readonly Dictionary<DependencyProperty, object?> FloatingLook = new();

	private static bool _attached;

	// The empty room between the tool's groups and the view's controls; ToolbarWrap sizes it when attached.
	public static readonly Border Spacer = new() { Width = 0, Background = null, IsHitTestVisible = false };

	public static bool Attached => _attached;

	// The row that holds the toolbar when attached; ToolbarWrap measures its room from it.
	public static FrameworkElement? Row => _row;

	public static event Action? Changed;

	private static readonly string FilePath = StudioState.Setting($"studio-header.{System.IO.Path.GetFileName(AppContext.BaseDirectory.TrimEnd('\\', '/'))}.json");

	// Called from RenderMenu.Attach once the toolbar holds the render menu, the snap chevron and the compact
	// controls, and before ToolbarWrap is built. It checks every control it moves before it moves one.
	public static void Attach(StudioBridge studio)
	{
		_studio = studio;
		_items = studio.Window.ToolbarItems;
		_card = studio.Window.FloatingToolbar;
		_canvas = studio.Window.ToolbarCanvas;
		_area = studio.Window.ViewportArea;
		_grip = studio.Window.ToolbarGrip;
		if (_area.RowDefinitions.Count > 0 || _card.Parent != _canvas)
		{
			throw new InvalidOperationException("ViewportArea already has rows, or the toolbar is not on its Canvas");
		}
		Reorder();
		BuildRow();
		foreach (ToggleButton? tool in ToolButtonsOf(studio.Window))
		{
			if (tool is ToggleButton button)
			{
				button.RegisterPropertyChangedCallback(ToggleButton.IsCheckedProperty, (_, _) => ShowTool());
			}
		}
		// Studio's vertical form (grip menu, Window menu) exists only for the floating card.
		_items.RegisterPropertyChangedCallback(StackPanel.OrientationProperty, (_, _) =>
		{
			if (_attached && _items.Orientation == Orientation.Vertical)
			{
				RenderMenu.Later(() => Guard("detach for the vertical toolbar", () => SetAttached(false, save: true)));
			}
			Spacer.Visibility = _items.Orientation == Orientation.Vertical ? Visibility.Collapsed : Visibility.Visible;
		});
		ShowTool();
	}

	// Called once ToolbarWrap holds the card (it finds the Canvas through the card's parent): the saved state.
	public static void Start()
	{
		if (_studio == null)
		{
			return;
		}
		Guard("restore the header's state", () => SetAttached(Load(), save: false));
		StudioLog.Info(Part, $"tool header ready, {(_attached ? "attached above the view" : "floating")}");
		// NCWE_HEADER_CHECK="<tool>[,float][,<width>x<height>]": a check by capture. Once the 3D view exists,
		// the window takes that size, Studio's SetTool picks the tool, and "float" detaches the header without saving.
		if (Environment.GetEnvironmentVariable("NCWE_HEADER_CHECK") is { Length: > 0 } check)
		{
			RunCheck(check.Split(','), 0);
		}
	}

	private static void RunCheck(string[] parts, int tries)
	{
		RenderMenu.Later(() => Guard("header check", () =>
		{
			if (_studio!.Renderer == null && tries < 120)
			{
				RunCheck(parts, tries + 1);
				return;
			}
			if (parts.FirstOrDefault(p => p.Contains('x')) is { } size && size.Split('x') is [var w, var h] && int.TryParse(w, out int width) && int.TryParse(h, out int height))
			{
				_studio.Window.AppWindow?.Resize(new Windows.Graphics.SizeInt32(width, height));
			}
			_studio.Window.SetTool(Enum.Parse<EditorTool>(parts[0], ignoreCase: true));
			if (parts.Contains("float"))
			{
				SetAttached(false, save: false);
			}
			RenderMenu.Later(() => StudioLog.Info(Part, $"header check ready: {string.Join(",", parts)}, {(_attached ? "attached" : "floating")}, spacer {Spacer.Width:0}"), TimeSpan.FromSeconds(3));
		}), TimeSpan.FromSeconds(tries == 0 ? 3 : 1));
	}

	// Tool name first, then the transform groups (axes, pivot, snapping), then the spacer; the rest keeps its order.
	private static void Reorder()
	{
		StackPanel items = _items!;
		FrameworkElement local = _studio!.Window.LocalSpaceButton;
		FrameworkElement snap = _studio.Window.SnapButton;
		_snapObjects = _studio.Window.SnapObjectsButton;
		_pivot = _studio.Window.PivotButton;
		if (local.Parent != items || snap.Parent != items || _snapObjects.Parent != items || _pivot.Parent != items)
		{
			throw new InvalidOperationException("the axes, snap and pivot controls are not direct children of ToolbarItems");
		}
		int first = items.Children.IndexOf(local);
		// The snap group runs from Studio's Snap button through the snap to objects, the step chevron
		// between them included (SnapMenu.cs inserts it right after Snap).
		int snapAt = items.Children.IndexOf(snap), snapEnd = items.Children.IndexOf(_snapObjects);
		var snapGroup = items.Children.Skip(snapAt).Take(snapEnd - snapAt + 1).OfType<FrameworkElement>().ToList();
		var moved = new List<FrameworkElement> { local, _pivot };
		moved.AddRange(snapGroup);
		// The separator Studio put before the axes would stand next to the one after the pivot once they leave.
		if (first > 0 && items.Children[first - 1] is Rectangle before)
		{
			items.Children.Remove(before);
		}
		foreach (FrameworkElement e in moved)
		{
			items.Children.Remove(e);
		}
		int at = items.Children.IndexOf(_grip!) + 1;
		_pivotSep = Separator();
		// The Select tool's own modes follow its name (SelectionTools: Decals, X-ray), shown with that tool only.
		_selectModes = SelectionTools.HeaderToggles();
		var head = new List<UIElement> { ToolChip() };
		head.AddRange(_selectModes);
		head.AddRange(new UIElement[] { Separator(), local, _pivotSep, _pivot, Separator() });
		head.AddRange(snapGroup);
		head.Add(Spacer);
		if (items.Children.Count > at && items.Children[at] is not Rectangle)
		{
			head.Add(Separator());
		}
		foreach (UIElement e in head)
		{
			items.Children.Insert(at++, e);
		}
		items.Children.Add(_detach = DetachButton());
	}

	private static ToggleButton[] _selectModes = Array.Empty<ToggleButton>();

	private static Border ToolChip()
	{
		_toolIcon = new FontIcon { FontSize = 14, Glyph = "\uE7C9" };
		_toolText = new TextBlock { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
		var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
		panel.Children.Add(_toolIcon);
		panel.Children.Add(_toolText);
		return new Border
		{
			Child = panel,
			Padding = new Thickness(9, 4, 9, 4),
			CornerRadius = new CornerRadius(4),
			Background = Brush("AccentSoftBrush", "#253246"),
			VerticalAlignment = VerticalAlignment.Center,
		};
	}

	private static Rectangle Separator() => new()
	{
		Width = 1,
		Height = 20,
		Margin = new Thickness(4, 0, 4, 0),
		VerticalAlignment = VerticalAlignment.Center,
		Fill = Brush("HairlineBrush", "#34363C"),
	};

	private static Button DetachButton()
	{
		_detachIcon = new FontIcon { FontSize = 14, Glyph = "\uE8A7" };
		var button = new Button
		{
			Content = _detachIcon,
			Padding = new Thickness(7, 5, 7, 5),
			Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
			BorderThickness = new Thickness(0),
			VerticalAlignment = VerticalAlignment.Center,
		};
		button.Click += (_, _) => Guard("detach or attach the toolbar", () => SetAttached(!_attached, save: true));
		return button;
	}

	// ViewportArea gets a header row on top; its children all move to the row under it.
	private static void BuildRow()
	{
		Grid area = _area!;
		if (area.RowDefinitions.Count > 0)
		{
			throw new InvalidOperationException("ViewportArea already has rows");
		}
		area.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		area.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		foreach (FrameworkElement child in area.Children.OfType<FrameworkElement>())
		{
			Grid.SetRow(child, 1);
		}
		_row = new Border
		{
			Background = Brush("PaneHeaderBrush", "#2A2C31"),
			BorderBrush = Brush("HairlineBrush", "#34363C"),
			BorderThickness = new Thickness(0, 0, 0, 1),
			Padding = new Thickness(6, 4, 6, 4),
			Visibility = Visibility.Collapsed,
		};
		Grid.SetRow(_row, 0);
		area.Children.Add(_row);
		_row.SizeChanged += (_, _) => Changed?.Invoke();
	}

	public static void SetAttached(bool attached, bool save)
	{
		Border card = _card!;
		if (attached && _items!.Orientation == Orientation.Vertical)
		{
			// Studio's own switch back to horizontal; it saves the choice and restyles the controls.
			_studio!.Window.SetToolbarVertical(false);
		}
		if (attached && !_attached)
		{
			Keep(card, Border.BackgroundProperty, Border.BorderThicknessProperty, Border.CornerRadiusProperty, Border.PaddingProperty, FrameworkElement.HorizontalAlignmentProperty);
			_canvas!.Children.Remove(card);
			card.Background = null;
			card.BorderThickness = new Thickness(0);
			card.CornerRadius = new CornerRadius(0);
			card.Padding = new Thickness(0);
			card.HorizontalAlignment = HorizontalAlignment.Stretch;
			_row!.Child = card;
			_row.Visibility = Visibility.Visible;
			_grip!.Visibility = Visibility.Collapsed;
		}
		else if (!attached && _attached)
		{
			_row!.Child = null;
			_row.Visibility = Visibility.Collapsed;
			foreach (var (property, value) in FloatingLook)
			{
				card.SetValue(property, value);
			}
			_canvas!.Children.Add(card);
			_grip!.Visibility = Visibility.Visible;
			Spacer.Width = 0;
		}
		_attached = attached;
		_detachIcon!.Glyph = attached ? "\uE8A7" : "\uE73F";
		ToolTipService.SetToolTip(_detach, attached ? L.T("Detach: the toolbar floats over the view") : L.T("Attach the toolbar above the view"));
		if (save)
		{
			Save();
		}
		Changed?.Invoke();
	}

	private static void Keep(DependencyObject o, params DependencyProperty[] properties)
	{
		FloatingLook.Clear();
		foreach (DependencyProperty p in properties)
		{
			FloatingLook[p] = o.ReadLocalValue(p);
		}
	}

	// The chip names the tool whose button is checked; the groups the tool does not use are hidden.
	private static void ShowTool()
	{
		Guard("show the active tool", () =>
		{
			ToggleButton? on = ToolButtonsOf(_studio!.Window).FirstOrDefault(b => b?.IsChecked == true);
			string tag = on?.Tag as string ?? (on?.Name == "MeshEditToolButton" ? "MeshEdit" : "Select");
			_toolIcon!.Glyph = on?.Content as string ?? "\uE7C9";
			_toolText!.Text = ToolName(on);
			bool pivot = tag != "Move";
			_pivot!.Visibility = _pivotSep!.Visibility = pivot ? Visibility.Visible : Visibility.Collapsed;
			_snapObjects!.Visibility = tag is "Rotate" or "Scale" ? Visibility.Collapsed : Visibility.Visible;
			foreach (ToggleButton mode in _selectModes)
			{
				mode.Visibility = tag == "Select" ? Visibility.Visible : Visibility.Collapsed;
			}
			RenderMenu.ShowStepFor(tag);
			Changed?.Invoke();
		});
	}

	// The tool's name as its button's tooltip gives it, in Studio's language, without its key ("Move  (2)").
	private static string ToolName(ToggleButton? button)
	{
		string tip = (button == null ? null : ToolTipService.GetToolTip(button) as string) ?? L.T("Select");
		int cut = tip.IndexOfAny(new[] { ':', '(' });
		return (cut > 0 ? tip[..cut] : tip).Trim();
	}

	private static bool Load()
	{
		try
		{
			if (File.Exists(FilePath))
			{
				using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(FilePath));
				if (doc.RootElement.TryGetProperty("attached", out JsonElement a))
				{
					return a.GetBoolean();
				}
			}
		}
		catch (Exception ex)
		{
			StudioLog.Warn(Part, "header settings unreadable, the header is attached: " + ex.Message);
		}
		return true;
	}

	private static void Save()
	{
		try
		{
			Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath)!);
			string tmp = FilePath + ".tmp";
			File.WriteAllText(tmp, JsonSerializer.Serialize(new { attached = _attached }));
			File.Move(tmp, FilePath, overwrite: true);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "header settings not saved", ex);
		}
	}

	private static Brush Brush(string key, string fallback) =>
		Application.Current.Resources.TryGetValue(key, out object? b) && b is Brush brush ? brush
		: new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, Convert.ToByte(fallback[1..3], 16), Convert.ToByte(fallback[3..5], 16), Convert.ToByte(fallback[5..7], 16)));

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

public static partial class RenderMenu
{
	// A header that cannot be built leaves Studio's floating toolbar as it was, with the render menu in it.
	private static void AttachHeader()
	{
		try
		{
			ToolHeader.Attach(_studio!);
		}
		catch (Exception ex)
		{
			StudioLog.Error("header", "tool header not built: the toolbar floats as before", ex);
		}
	}
}
