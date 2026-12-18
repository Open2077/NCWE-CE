// SPDX-License-Identifier: GPL-3.0-only
// A panel that lays its children in a row and starts a new row when the
// next child does not fit, so no control of a narrow popup or dock is cut off at an edge. WinUI has no
// wrap panel for children of different sizes (VariableSizedWrapGrid sizes every cell the same).
// A child wider than the panel gets its own row, measured at the panel's width: a nested FlowPanel then
// wraps its own children, which keeps a group of controls together while it fits.
using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

internal sealed class FlowPanel : Panel
{
	public double Spacing { get; set; } = 6;

	public double RowSpacing { get; set; } = 6;

	// Each row's children pushed to the right edge, as a toolbar beside a title.
	public bool AlignRight { get; set; }

	protected override Size MeasureOverride(Size available)
	{
		double limit = double.IsInfinity(available.Width) ? double.PositiveInfinity : available.Width;
		double x = 0, rowHeight = 0, height = 0, width = 0;
		foreach (UIElement child in Children)
		{
			if (child.Visibility == Visibility.Collapsed)
			{
				continue;
			}
			child.Measure(new Size(limit, available.Height));
			Size d = child.DesiredSize;
			if (x > 0 && x + Spacing + d.Width > limit)
			{
				width = Math.Max(width, x);
				height += rowHeight + RowSpacing;
				x = 0;
				rowHeight = 0;
			}
			x += (x > 0 ? Spacing : 0) + d.Width;
			rowHeight = Math.Max(rowHeight, d.Height);
		}
		width = Math.Max(width, x);
		return new Size(double.IsInfinity(limit) ? width : Math.Min(width, limit), height + rowHeight);
	}

	protected override Size ArrangeOverride(Size final)
	{
		var row = new List<UIElement>();
		double x = 0, y = 0, rowHeight = 0;
		void Place()
		{
			double used = 0;
			foreach (UIElement c in row)
			{
				used += (used > 0 ? Spacing : 0) + c.DesiredSize.Width;
			}
			double left = AlignRight ? Math.Max(0, final.Width - used) : 0;
			foreach (UIElement c in row)
			{
				double w = Math.Min(c.DesiredSize.Width, final.Width);
				c.Arrange(new Rect(left, y + (rowHeight - c.DesiredSize.Height) / 2, w, c.DesiredSize.Height));
				left += w + Spacing;
			}
		}
		foreach (UIElement child in Children)
		{
			if (child.Visibility == Visibility.Collapsed)
			{
				continue;
			}
			Size d = child.DesiredSize;
			if (x > 0 && x + Spacing + d.Width > final.Width)
			{
				Place();
				y += rowHeight + RowSpacing;
				row.Clear();
				x = 0;
				rowHeight = 0;
			}
			row.Add(child);
			x += (x > 0 ? Spacing : 0) + d.Width;
			rowHeight = Math.Max(rowHeight, d.Height);
		}
		Place();
		return final;
	}
}
