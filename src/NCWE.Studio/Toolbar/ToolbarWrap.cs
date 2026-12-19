// SPDX-License-Identifier: GPL-3.0-only
// The viewport toolbar wraps by group instead of being cut at the
// view's edge, so every text of the menu reads in full.
// Studio's toolbar is one horizontal StackPanel, ToolbarItems, in a Border on a Canvas (draggable).
// Its groups are the runs between its separators (1 px Rectangles). When the bar is wider than the
// room left of it on the Canvas, the groups that do not fit move, whole and in order, to extra rows
// under it, in the same Border; a separator that would start a row is collapsed. ToolbarItems itself
// stays in place, because Studio's ApplyToolbarOrientation walks its children: when Studio sets its
// Orientation, every moved item goes back first, and the wrap runs again once Studio is done.
// In the vertical bar nothing wraps.
// Attached above the view (ToolHeader.cs), the room is the header row's width, the card is not placed on the
// Canvas, and when one row is enough ToolHeader.Spacer takes what is left, pushing the view's controls right.
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

internal sealed class ToolbarWrap
{
	private const double EdgeMargin = 8;

	private readonly StackPanel _items;

	private readonly Border _card;

	private readonly Canvas _canvas;

	private readonly StackPanel _rows = new() { Orientation = Orientation.Vertical };

	private readonly List<StackPanel> _extra = new();

	private readonly List<UIElement> _collapsed = new();

	private bool _queued;

	public ToolbarWrap(StackPanel items)
	{
		_items = items;
		_card = items.Parent as Border ?? throw new InvalidOperationException("ToolbarItems is not in a Border");
		_canvas = _card.Parent as Canvas ?? throw new InvalidOperationException("the toolbar Border is not on a Canvas");
		_card.Child = null;
		_rows.Children.Add(_items);
		_card.Child = _rows;
		_canvas.SizeChanged += (_, _) => Queue();
		ToolHeader.Changed += Queue;
		_card.RegisterPropertyChangedCallback(Canvas.LeftProperty, (_, _) => Queue());
		_items.RegisterPropertyChangedCallback(StackPanel.OrientationProperty, (_, _) =>
		{
			// Studio is about to style ToolbarItems' children: give them all back now, wrap after.
			Restore();
			Queue();
		});
	}

	// Runs the wrap once the current layout pass and Studio's own handler are over.
	public void Queue()
	{
		if (_queued)
		{
			return;
		}
		_queued = true;
		RenderMenu.Later(() =>
		{
			_queued = false;
			try
			{
				Wrap();
			}
			catch (Exception ex)
			{
				Restore();
				StudioLog.Error("menu", "toolbar wrap failed: the toolbar is one row again", ex);
			}
		});
	}

	// Then Studio places the bar again (MainWindow.PositionToolbar): centred, or where it was dragged, moved left
	// as far as it must to fit. Its new left edge queues no second wrap: the room does not depend on it.
	private void Wrap()
	{
		try
		{
			Fit();
		}
		finally
		{
			if (!ToolHeader.Attached)
			{
				RenderMenu.PlaceToolbar();
			}
		}
	}

	private void Fit()
	{
		Restore();
		RenderMenu.SetCompact(0);
		ToolHeader.Spacer.Width = 0;
		if (_items.Orientation == Orientation.Vertical || (ToolHeader.Attached ? ToolHeader.Row!.ActualWidth : _canvas.ActualWidth) <= 0)
		{
			return;
		}
		// First the labels shorten step by step (RenderMenu.SetCompact): the bar keeps one row.
		// Rows under it come last, only when even the last step does not fit.
		var all = new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
		for (int step = 1; step <= RenderMenu.CompactSteps; step++)
		{
			_items.Measure(all);
			if (_items.DesiredSize.Width <= Room())
			{
				FillRow();
				return;
			}
			RenderMenu.SetCompact(step);
		}
		_items.Measure(all);
		if (_items.DesiredSize.Width <= Room())
		{
			FillRow();
			return;
		}
		double room = Room();
		var children = _items.Children.ToList();
		var infinite = new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
		foreach (UIElement child in children)
		{
			child.Measure(infinite);
		}
		// Groups: each separator starts a new one. Width of a child: its desired width plus the spacing.
		var groups = new List<List<UIElement>> { new() };
		foreach (UIElement child in children)
		{
			if (IsSeparator(child) && groups[^1].Count > 0)
			{
				groups.Add(new List<UIElement>());
			}
			groups[^1].Add(child);
		}
		double Width(List<UIElement> g) => g.Where(c => c.Visibility == Visibility.Visible).Sum(c => c.DesiredSize.Width + _items.Spacing);
		int row = 0;
		double used = 0;
		foreach (List<UIElement> group in groups)
		{
			double width = Width(group);
			if (used > 0 && used + width > room)
			{
				row++;
				used = 0;
			}
			if (row > 0)
			{
				Move(group, row, startsRow: used == 0);
				width = Width(group) - (IsSeparator(group[0]) ? group[0].DesiredSize.Width + _items.Spacing : 0);
			}
			used += width;
		}
	}

	// The room from the leftmost place Studio lets the bar stand (MainWindow.ToolbarMinimumX: right of the tool
	// column when the bar is at its height) to the canvas' right edge. Measured from where the bar stands, a
	// centred bar wrapped into two rows that one row would fill once moved left, and each move queued a new wrap.
	private double Room() => ToolHeader.Attached
		? ToolHeader.Row!.ActualWidth - ((Border)ToolHeader.Row).Padding.Left - ((Border)ToolHeader.Row).Padding.Right - EdgeMargin
		: _canvas.ActualWidth - RenderMenu.ToolbarMinimumX(Canvas.GetTop(_card)) - EdgeMargin - _card.Padding.Left - _card.Padding.Right - _card.BorderThickness.Left - _card.BorderThickness.Right;

	// Attached on one row: the spacer takes the room the controls leave, so the view's controls end at the right.
	private void FillRow()
	{
		if (ToolHeader.Attached)
		{
			ToolHeader.Spacer.Width = Math.Max(0, Room() - _items.DesiredSize.Width);
		}
	}

	private void Move(List<UIElement> group, int row, bool startsRow)
	{
		while (_extra.Count < row)
		{
			var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = _items.Spacing, Margin = new Thickness(0, 4, 0, 0) };
			_extra.Add(panel);
			_rows.Children.Add(panel);
		}
		foreach (UIElement child in group)
		{
			_items.Children.Remove(child);
			_extra[row - 1].Children.Add(child);
		}
		if (startsRow && IsSeparator(group[0]) && group[0].Visibility == Visibility.Visible)
		{
			group[0].Visibility = Visibility.Collapsed;
			_collapsed.Add(group[0]);
		}
	}

	// Every moved item back at the end of ToolbarItems, in order; collapsed separators shown again.
	private void Restore()
	{
		foreach (StackPanel panel in _extra)
		{
			var moved = panel.Children.ToList();
			panel.Children.Clear();
			foreach (UIElement child in moved)
			{
				_items.Children.Add(child);
			}
			_rows.Children.Remove(panel);
		}
		_extra.Clear();
		foreach (UIElement sep in _collapsed)
		{
			sep.Visibility = Visibility.Visible;
		}
		_collapsed.Clear();
	}

	private static bool IsSeparator(UIElement e) => e is Rectangle;
}
