// SPDX-License-Identifier: GPL-3.0-only
// The Spline tool's panel in the Adjust panel, while a spline is selected.
// the field loses the focus or on Enter in the name. The header's tag gives the point count and the length.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

internal static class SplinePanel
{
	private static readonly TextBox NameBox = new() { MinHeight = 28 };

	private static readonly CheckBox ClosedBox = new() { MinHeight = 28 };

	private static readonly TextBox PointsBox = new()
	{
		AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, MinHeight = 96, MaxHeight = 160, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"), FontSize = 12,
	};

	private static readonly Button AddButton = new(), DeleteButton = new(), AlongButton = new();

	private static StackPanel? _body;

	private static bool _registered;

	internal static Func<string, bool>? RepeatAlong { get; set; }

	internal static void Register()
	{
		if (_registered)
		{
			return;
		}
		_registered = true;
		AdjustPanel.AddMode(SplineTool.ModeId, "", () => L.T("Spline") + (Current() is { } s ? " · " + s.Name : ""), Body,
			() => SplineTool.Guard("done with the spline", () => SplineTool.Select(null)),
			() => SplineTool.Guard("cancel the spline edits", SplineTool.CancelEdits),
			() => SplineTool.Active && SplineTool.SelectedId != null, () => L.T("Done"));
	}

	private static FrameworkElement Body()
	{
		if (_body != null)
		{
			return _body;
		}
		_body = new StackPanel { Spacing = 8 };
		_body.Children.Add(Row(L.T("Name"), NameBox));
		ClosedBox.Content = L.T("Closed: the last point joins the first");
		_body.Children.Add(Row("", ClosedBox));
		_body.Children.Add(Row(L.T("Points (x y z)"), PointsBox));
		// Three equal columns: the buttons share the panel's width at any text size.
		var buttons = new Grid { ColumnSpacing = 6 };
		int column = 0;
		foreach ((Button button, string text) in new[] { (AddButton, L.T("Add points (A)")), (DeleteButton, L.T("Delete (Del)")), (AlongButton, L.T("Repeat along…")) })
		{
			buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			button.Content = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
			button.HorizontalAlignment = HorizontalAlignment.Stretch;
			button.Padding = new Thickness(6, 4, 6, 4);
			ToolTipService.SetToolTip(button, text);
			Grid.SetColumn(button, column++);
			buttons.Children.Add(button);
		}
		_body.Children.Add(buttons);
		NameBox.LostFocus += (_, _) => SplineTool.Guard("rename the spline", Rename);
		NameBox.KeyDown += (_, e) =>
		{
			if (e.Key == Windows.System.VirtualKey.Enter)
			{
				SplineTool.Guard("rename the spline", Rename);
				e.Handled = true;
			}
		};
		ClosedBox.Click += (_, _) => SplineTool.Guard("close the spline", () =>
		{
			if (Current() is { } s && (ClosedBox.IsChecked == true) != s.Closed)
			{
				SplineTool.ToggleClosed();
			}
		});
		PointsBox.LostFocus += (_, _) => SplineTool.Guard("type the spline points", TypePoints);
		AddButton.Click += (_, _) => SplineTool.Guard("add spline points", SplineTool.StartAdding);
		DeleteButton.Click += (_, _) => SplineTool.Guard("delete the spline", () =>
		{
			SplineTool.Select(SplineTool.SelectedId);
			SplineTool.DeleteSelected();
		});
		AlongButton.Click += (_, _) => SplineTool.Guard("repeat along the spline", () =>
		{
			if (SplineTool.SelectedId is { } id && RepeatAlong?.Invoke(id) == true)
			{
				SplineTool.LeaveTool();
			}
		});
		Update();
		return _body;
	}

	private static Grid Row(string label, FrameworkElement field)
	{
		var row = new Grid { ColumnSpacing = 8 };
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5, TextWrapping = TextWrapping.Wrap });
		Grid.SetColumn(field, 1);
		row.Children.Add(field);
		return row;
	}

	internal static void Open()
	{
		Register();
		if (AdjustPanel.Current != SplineTool.ModeId)
		{
			AdjustPanel.Open(SplineTool.ModeId);
		}
		Update();
	}

	internal static void Close()
	{
		if (AdjustPanel.Current == SplineTool.ModeId)
		{
			AdjustPanel.Close();
		}
	}

	// The fields from the selected spline; a field being typed in keeps its text.
	internal static void Update()
	{
		if (AdjustPanel.Current != SplineTool.ModeId || Current() is not { } s)
		{
			return;
		}
		if (NameBox.FocusState == FocusState.Unfocused)
		{
			NameBox.Text = s.Name;
		}
		ClosedBox.IsChecked = s.Closed;
		if (PointsBox.FocusState == FocusState.Unfocused)
		{
			PointsBox.Text = string.Join("\r", s.Points.Select(SplineTool.Format));
		}
		AlongButton.Visibility = RepeatAlong != null ? Visibility.Visible : Visibility.Collapsed;
		AdjustPanel.SetTag(L.F("{0} points · {1} m", s.Points.Length, Splines.Length(s).ToString("0.#", CultureInfo.CurrentCulture)));
		AdjustPanel.Refresh();
	}

	private static Spline? Current() => SplineTool.Session is { } session ? Splines.Get(session, SplineTool.SelectedId) : null;

	private static void Rename()
	{
		if (Current() is { } s && NameBox.Text.Trim() is { Length: > 0 } name && name != s.Name)
		{
			SplineTool.Edit(s.Id, L.T("Rename a spline"), x => x with { Name = name });
		}
	}

	private static void TypePoints()
	{
		if (Current() is not { } s)
		{
			return;
		}
		var points = new List<Vector3>();
		foreach (string line in PointsBox.Text.Split('\r', '\n'))
		{
			string[] parts = line.Split(new[] { ' ', '\t', ';' }, StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length >= 2
				&& float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
				&& float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y))
			{
				float z = parts.Length >= 3 && float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float zz) ? zz : points.LastOrDefault().Z;
				points.Add(new Vector3(x, y, z));
			}
		}
		if (points.Count < 2)
		{
			PointsBox.Text = string.Join("\r", s.Points.Select(SplineTool.Format));
			SplineTool.Guard("say why", () =>
			{
				if (SplineTool.Session is { } session)
				{
					session.Status = L.T("A spline needs two points: the typed points were not taken.");
				}
			});
			return;
		}
		if (!points.SequenceEqual(s.Points))
		{
			SplineTool.Edit(s.Id, L.T("Type the spline points"), x => x with { Points = points.ToImmutableArray() });
		}
	}
}
