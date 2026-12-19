// SPDX-License-Identifier: GPL-3.0-only
// The size panel of the Assets mode, at the bottom right of the 3D view.
// For the selection, while the mode is open: its name (or how many objects), its size along its own axes, where its
// pivot sits from the centre of its box's bottom face, and its scale for one object. Fields take the inspector's
// look: an icon per row and the axis colours of the view gizmo on each value. The numbers come from
// AssetsOverlay.cs (Last); its MeasureChanged event queues one refresh on the UI thread, so nothing polls.
using System;
using System.Globalization;
using System.Numerics;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	internal static partial class AssetsMode
	{
		private static Border? _panel;

		private static TextBlock? _panelName;

		private static readonly TextBlock[] _sizeCells = new TextBlock[3], _pivotCells = new TextBlock[3], _scaleCells = new TextBlock[3];

		private static Grid? _scaleRow;

		private static StackPanel? _layoutRow;

		private static Button? _assembledButton, _rowButton;

		private static bool? _layoutShown, _layoutInRow;

		private static System.Threading.SynchronizationContext? _panelQueue;

		private static bool _panelOn, _panelQueued;

		private static AssetsOverlay.Measure? _shown;

		private static readonly Color[] PanelAxisColours = { Color.FromArgb(255, 0xE5, 0x48, 0x4D), Color.FromArgb(255, 0x46, 0xA7, 0x58), Color.FromArgb(255, 0x3E, 0x86, 0xE5) };

		private static void AddPanel()
		{
			Grid area = _studio!.Window.ViewportArea;
			_panelName = new TextBlock { FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 260, VerticalAlignment = VerticalAlignment.Center };
			_scaleRow = PanelRow("", L.T("Scale"), _scaleCells);
			_assembledButton = LightChoice(L.T("Assembled"), L.T("The pieces where the prefab or kit puts them"));
			_rowButton = LightChoice(L.T("In a row"), L.T("Each piece on the floor, side by side, with its name and size"));
			_assembledButton.Click += (_, _) => Guard("assets assembled", () => { SetRow(false); RefreshLayout(); });
			_rowButton.Click += (_, _) => Guard("assets row", () => { SetRow(true); RefreshLayout(); });
			_layoutRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 4, 0, 0), Children = { _assembledButton, _rowButton } };
			var body = new StackPanel
			{
				Spacing = 6,
				Children =
				{
					new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new FontIcon { Glyph = Glyph, FontSize = 14, Foreground = Brush("TextSecondaryBrush") }, _panelName } },
					PanelRow("", L.T("Size"), _sizeCells),
					PanelRow("", L.T("Pivot"), _pivotCells, L.T("From the centre of the box's bottom")),
					_scaleRow,
					_layoutRow,
				},
			};
			_panel = new Border
			{
				Child = body,
				Padding = new Thickness(12, 10, 12, 12),
				Margin = new Thickness(0, 0, 14, 40),
				CornerRadius = new CornerRadius(6),
				BorderThickness = new Thickness(1),
				BorderBrush = Brush("HairlineBrush"),
				Background = new SolidColorBrush(Color.FromArgb(235, 0x1C, 0x1E, 0x22)),
				HorizontalAlignment = HorizontalAlignment.Right,
				VerticalAlignment = VerticalAlignment.Bottom,
				Visibility = Visibility.Collapsed,
			};
			// Under the toolbar's Canvas as the view gizmo does: the swap chain sits deeper than the view's Grid.
			var toolbarCanvas = _studio.Window.ToolbarCanvas;
			int at = toolbarCanvas.Parent == area ? area.Children.IndexOf(toolbarCanvas) : area.Children.Count;
			area.Children.Insert(at, _panel);
			Grid.SetRow(_panel, area.RowDefinitions.Count > 1 ? 1 : 0);
			AssetsOverlay.MeasureChanged += QueuePanel;
		}

		private static Grid PanelRow(string glyph, string label, TextBlock[] cells, string? tip = null)
		{
			var row = new Grid
			{
				ColumnSpacing = 6,
				ColumnDefinitions =
				{
					new ColumnDefinition { Width = new GridLength(18) }, new ColumnDefinition { Width = new GridLength(58) },
					new ColumnDefinition { Width = new GridLength(70) }, new ColumnDefinition { Width = new GridLength(70) }, new ColumnDefinition { Width = new GridLength(70) },
				},
			};
			row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 13, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
			var name = new TextBlock { Text = label, FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
			Grid.SetColumn(name, 1);
			row.Children.Add(name);
			for (int i = 0; i < 3; i++)
			{
				cells[i] = new TextBlock { FontSize = 12, FontFamily = new FontFamily("Cascadia Mono, Consolas"), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
				var cell = new Border
				{
					Child = cells[i],
					Height = 24,
					Padding = new Thickness(6, 0, 6, 0),
					CornerRadius = new CornerRadius(3),
					BorderThickness = new Thickness(2, 0, 0, 0),
					BorderBrush = new SolidColorBrush(PanelAxisColours[i]),
					Background = new SolidColorBrush(Color.FromArgb(255, 0x2A, 0x2C, 0x31)),
				};
				Grid.SetColumn(cell, 2 + i);
				row.Children.Add(cell);
			}
			if (tip != null)
			{
				ToolTipService.SetToolTip(row, tip);
			}
			return row;
		}

		private static void StartPanel()
		{
			AssetsOverlay.Active = true;
			_panelOn = true;
			QueuePanel();
		}

		private static void StopPanel()
		{
			AssetsOverlay.Active = false;
			_panelOn = false;
			ForgetRow();
			_shown = null;
			if (_panel != null)
			{
				_panel.Visibility = Visibility.Collapsed;
			}
		}

		// From the overlay's draw (any thread): one refresh queued at a time.
		private static void QueuePanel()
		{
			if (!_panelOn || _panelQueued)
			{
				return;
			}
			// The UI thread's context: none yet when the render menu attaches, so it is taken on first use.
			_panelQueue ??= LightChecks.Ui ?? System.Threading.SynchronizationContext.Current;
			if (_panelQueue == null)
			{
				StudioLog.Warn(Part, "no UI thread context yet: the size panel waits for the next measure");
				return;
			}
			_panelQueued = true;
			_panelQueue.Post(_ =>
			{
				_panelQueued = false;
				Guard("assets panel", RefreshPanel);
			}, null);
		}

		private static void RefreshPanel()
		{
			CheckRowSelection();
			AssetsOverlay.Measure? m = AssetsOverlay.Last;
			RefreshLayout();
			if (_panel == null || Equals(m, _shown))
			{
				return;
			}
			_shown = m;
			if (m == null)
			{
				_panel.Visibility = Visibility.Collapsed;
				return;
			}
			_panelName!.Text = m.Count == 1 ? m.Name : L.F("{0} objects", m.Count);
			Fill(_sizeCells, m.Size, "0.00");
			Fill(_pivotCells, m.PivotFromBottom, "0.00");
			_scaleRow!.Visibility = m.Scale is null ? Visibility.Collapsed : Visibility.Visible;
			if (m.Scale is { } scale)
			{
				Fill(_scaleCells, scale, "0.###");
			}
			_panel.Visibility = Visibility.Visible;
		}

		private static void RefreshLayout()
		{
			if (_layoutRow == null || _assembledButton == null || _rowButton == null)
			{
				return;
			}
			// Only on a change: a refresh also comes for a measure that leaves the layout as it was.
			bool shown = AssetsOverlay.Last is { Count: > 1 } || InRow;
			if (_layoutShown == shown && _layoutInRow == InRow)
			{
				return;
			}
			_layoutShown = shown;
			_layoutInRow = InRow;
			_layoutRow.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
			Chosen(_assembledButton, !InRow);
			Chosen(_rowButton, InRow);
		}

		private static void Fill(TextBlock[] cells, Vector3 v, string format)
		{
			cells[0].Text = v.X.ToString(format, L.Culture);
			cells[1].Text = v.Y.ToString(format, L.Culture);
			cells[2].Text = v.Z.ToString(format, L.Culture);
		}

		private static string DescribePanel() => _shown is { } m
			? string.Create(CultureInfo.InvariantCulture, $"panel {(_panel?.Visibility == Visibility.Visible ? "shown" : "hidden")} row {InRow} count {m.Count} size {m.Size:0.00} pivot {m.PivotFromBottom:0.00} scale {(m.Scale is { } s ? s.ToString("0.###", CultureInfo.InvariantCulture) : "none")}")
			: $"panel {(_panel?.Visibility == Visibility.Visible ? "shown" : "hidden")}, no measure";
	}
}
