// SPDX-License-Identifier: GPL-3.0-only
// The material sheet in its own column.
// "Dock as column" in the Materials head moves the open sheet into a column left of the sidebar; "Back to the Inspector"
// brings it back. Ctrl+Shift+D switches. The column exists only while a sheet is open: Close gives the 3D view its
// width back. Its width: 760 at 2560 px, 600 at 1920 px. It is an Auto column inserted before the
// sidebar's sizer in MainWindow's grid, the later columns shifted by one, restored on close (1.0.0 already has its UV
// editor column there; both keep their own ColumnDefinition objects).
// The choice is saved in studio-materials.json in the state folder, apart from the render menu's settings.
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

internal static partial class MaterialSheet
{
	private sealed class MaterialState
	{
		public bool Column { get; set; }
	}

	private static readonly string StatePath = StudioState.Setting("studio-materials.json");

	private static MaterialState _state = new();

	private static Border? _columnHost;

	private static ColumnDefinition? _columnDef;

	private static readonly ScrollViewer ColumnScroll = new() { HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

	private static TextBlock? _columnTitle;

	private static Button? _headColumn, _pinnedColumn;

	private static void LoadState()
	{
		try
		{
			if (File.Exists(StatePath))
			{
				_state = JsonSerializer.Deserialize<MaterialState>(File.ReadAllText(StatePath)) ?? new MaterialState();
			}
		}
		catch (Exception ex)
		{
			StudioLog.Warn(Part, "material sheet settings not read, defaults used: " + ex.Message);
		}
	}

	private static void SaveState()
	{
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
			string tmp = StatePath + ".tmp";
			File.WriteAllText(tmp, JsonSerializer.Serialize(_state));
			File.Move(tmp, StatePath, overwrite: true);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			StudioLog.Warn(Part, "material sheet settings not saved: " + ex.Message);
		}
	}

	// The head's "Dock as column" button (in the Inspector) and the column's "Back to the Inspector" (column mode).
	private static Button ColumnButton()
	{
		Button b = TextButton("", L.T("Dock as column"), L.T("The sheet in its own column, left of the sidebar: the slots fill the Inspector (Ctrl+Shift+D)"));
		b.Visibility = Visibility.Collapsed;
		b.Click += (_, _) => Guard("own column", () => SetColumn(true));
		return b;
	}

	private static void SetColumn(bool on)
	{
		if (_state.Column == on)
		{
			return;
		}
		_state.Column = on;
		SaveState();
		PlaceSheet();
		StudioLog.Info(Part, "sheet " + (on ? "in its own column" : "in the Inspector"));
	}

	// Puts the sheet where the mode says: in the Inspector under the rows, or in the column while a sheet is open.
	private static void PlaceSheet()
	{
		bool column = _state.Column && _openSlot != null;
		_headColumn!.Visibility = _pinnedColumn!.Visibility = _openSlot != null && !_state.Column ? Visibility.Visible : Visibility.Collapsed;
		if (column)
		{
			Unpin();
			if (Sheet.Parent == Host)
			{
				Host.Children.Remove(Sheet);
				ColumnScroll.Content = Sheet;
			}
			ShowColumn();
			if (_columnTitle != null && _shown != null)
			{
				_columnTitle.Text = _shown.Sheet.Title;
			}
		}
		else
		{
			if (Sheet.Parent == ColumnScroll)
			{
				ColumnScroll.Content = null;
				Host.Children.Add(Sheet);
			}
			HideColumn();
		}
		KeepRowsInView();
	}

	private static void ShowColumn()
	{
		if (_columnDef != null)
		{
			return;
		}
		Grid sidebar = _m!.Bridge.Window.Sidebar;
		FrameworkElement sizer = _m.Bridge.Window.SidebarSizer;
		var grid = (Grid)sidebar.Parent;
		int at = Grid.GetColumn(sizer);
		foreach (FrameworkElement child in grid.Children.OfType<FrameworkElement>().Where(c => Grid.GetColumn(c) >= at))
		{
			Grid.SetColumn(child, Grid.GetColumn(child) + 1);
		}
		double width = Math.Clamp((_m.Bridge.Window as Window)?.Bounds.Width * 0.3 ?? 600, 480, 760);
		_columnDef = new ColumnDefinition { Width = new GridLength(width) };
		grid.ColumnDefinitions.Insert(at, _columnDef);
		_columnHost ??= ColumnHost();
		Grid.SetColumn(_columnHost, at);
		Grid.SetRow(_columnHost, Grid.GetRow(sidebar));
		Grid.SetRowSpan(_columnHost, Grid.GetRowSpan(sidebar));
		grid.Children.Add(_columnHost);
		StudioLog.Info(Part, $"own column shown: {width:0} px at grid column {at}");
	}

	private static void HideColumn()
	{
		if (_columnDef == null)
		{
			return;
		}
		var grid = (Grid)_columnHost!.Parent;
		int at = grid.ColumnDefinitions.IndexOf(_columnDef);
		grid.Children.Remove(_columnHost);
		grid.ColumnDefinitions.Remove(_columnDef);
		foreach (FrameworkElement child in grid.Children.OfType<FrameworkElement>().Where(c => Grid.GetColumn(c) > at))
		{
			Grid.SetColumn(child, Grid.GetColumn(child) - 1);
		}
		_columnDef = null;
		StudioLog.Info(Part, "own column removed");
	}

	private static Border ColumnHost()
	{
		var head = new Grid { Height = 36, Padding = new Thickness(12, 0, 8, 0), ColumnSpacing = 8, BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(0, 0, 0, 1) };
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		_columnTitle = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextPrimaryBrush"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
		head.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { Icon(Glyphs.Slot, 13, "TextSecondaryBrush"), new TextBlock { Text = L.T("Material"), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center }, _columnTitle } });
		Button back = TextButton("", L.T("Back to the Inspector"), L.T("The sheet back under the slots, in the Inspector (Ctrl+Shift+D)"));
		back.Click += (_, _) => Guard("into the inspector", () => SetColumn(false));
		Grid.SetColumn(back, 1);
		head.Children.Add(back);
		Button close = TextButton(Glyphs.Close, L.T("Close"), L.T("Close the sheet (Esc)"));
		close.Click += (_, _) => Guard("close", () => Close(restore: false, focusRow: true));
		Grid.SetColumn(close, 2);
		head.Children.Add(close);
		var grid = new Grid();
		grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		grid.Children.Add(head);
		Grid.SetRow(ColumnScroll, 1);
		grid.Children.Add(ColumnScroll);
		return new Border { Child = grid, Background = Brush("SidebarBackgroundBrush"), BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(1, 1, 0, 1) };
	}
}
