// SPDX-License-Identifier: GPL-3.0-only
// What the scene is still loading, and when it is complete.
// picture waits for: textures, materials, lights from screens, probes, shadows, fog volumes... The loadings show one
// after another in that same band: while Studio's band shows, it alone shows; once Studio hides it, a band built
// from Studio's own (same border, ring and text, same place) takes over with ReadyState's next pending layer and its
// the status bar stays: amber while a layer loads, green once the scene is complete, its tooltip naming what is
// pending. It follows ReadyState's Changed event (on the UI thread, at most once a frame) and the visibility of
// Studio's band, and touches the UI only when what it shows changed. ReadyState is reached by reflection so that the
// menu builds without it; with no ReadyState, nothing shows.
using System;
using System.Collections;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	private static readonly Windows.UI.Color ReadyGreen = Windows.UI.Color.FromArgb(0xFF, 0x5F, 0xB8, 0x6B);

	private static readonly TimeSpan ReadyShown = TimeSpan.FromSeconds(3), ReadyFade = TimeSpan.FromMilliseconds(400);

	// Studio's band, and ours built from it.
	private static Border? _studioBand, _readyCard;

	private static TextBlock? _readyText;

	private static ProgressRing? _readyRing;

	private static Brush? _readyTextBrush;

	private static Ellipse? _readyDot;

	private static Storyboard? _readyFadeOut;

	private static int _readySign;

	private static readonly List<(string Id, int Remaining, int Total)> ReadyPending = new();

	// The last report read: a Changed that brings the same report does nothing else.
	private static int _readyHash = int.MinValue;

	// Null until the first state: the first one is logged too.
	private static bool? _readyWas;

	private static bool _readyNow;

	private static Feed? _feed;

	private static void AttachReady()
	{
		_feed = Feed.Find();
		if (_feed == null)
		{
			StudioLog.Info(Part, "ready indicator waits for ReadyState: the renderer has none yet");
			return;
		}
		Border studioCard = _studio!.Window.StreamingCard;
		TextBlock studioText = _studio.Window.StreamingText;
		ProgressRing studioRing = _studio.Window.StreamingRing;
		if (studioCard.Parent is not Panel parent)
		{
			StudioLog.Warn(Part, "ready indicator not built: Studio's loading band is not in a panel");
			return;
		}
		_studioBand = studioCard;
		_readyCard = new Border
		{
			Background = studioCard.Background,
			BorderBrush = studioCard.BorderBrush,
			BorderThickness = studioCard.BorderThickness,
			CornerRadius = studioCard.CornerRadius,
			Padding = studioCard.Padding,
			Margin = studioCard.Margin,
			HorizontalAlignment = studioCard.HorizontalAlignment,
			VerticalAlignment = studioCard.VerticalAlignment,
			MinWidth = studioCard.MinWidth,
			MinHeight = studioCard.MinHeight,
			Visibility = Visibility.Collapsed,
			Child = CopyBand(studioCard.Child, studioRing, studioText),
		};
		if (_readyRing == null || _readyText == null)
		{
			StudioLog.Warn(Part, "ready indicator not built: Studio's loading band has no ring and text where expected");
			return;
		}
		_readyTextBrush = _readyText.Foreground;
		Grid.SetRow(_readyCard, Grid.GetRow(studioCard));
		Grid.SetColumn(_readyCard, Grid.GetColumn(studioCard));
		Grid.SetRowSpan(_readyCard, Grid.GetRowSpan(studioCard));
		Grid.SetColumnSpan(_readyCard, Grid.GetColumnSpan(studioCard));
		Canvas.SetZIndex(_readyCard, Canvas.GetZIndex(studioCard));
		parent.Children.Insert(parent.Children.IndexOf(studioCard) + 1, _readyCard);
		_readyFadeOut = new Storyboard();
		var fade = new DoubleAnimation { From = 1, To = 0, Duration = ReadyFade };
		Storyboard.SetTarget(fade, _readyCard);
		Storyboard.SetTargetProperty(fade, "Opacity");
		_readyFadeOut.Children.Add(fade);
		_readyFadeOut.Completed += (_, _) => { _readyCard.Visibility = Visibility.Collapsed; _readyCard.Opacity = 1; };
		AttachReadyDot();
		// Studio's band hides when its sectors and meshes are in: ReadyState's layers take the band then.
		studioCard.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => Guard("ready indicator", () => ShowBand(false)));
		_feed.Subscribe(() => Guard("ready indicator", ReadyTick));
		ReadyTick();
		StudioLog.Info(Part, $"ready indicator in Studio's loading band ({parent.GetType().Name})");
	}

	// Studio's band content, rebuilt with the same panels, ring and text: the ring and text are ours to set.
	private static UIElement? CopyBand(UIElement? source, ProgressRing studioRing, TextBlock studioText)
	{
		switch (source)
		{
			case ProgressRing ring when ReferenceEquals(ring, studioRing):
				_readyRing = new ProgressRing
				{
					Style = ring.Style, Width = ring.Width, Height = ring.Height, MinWidth = ring.MinWidth, MinHeight = ring.MinHeight,
					Margin = ring.Margin, VerticalAlignment = ring.VerticalAlignment, HorizontalAlignment = ring.HorizontalAlignment,
					Foreground = ring.Foreground, Background = ring.Background, IsIndeterminate = ring.IsIndeterminate,
				};
				// The ring starts once it is in the window: started before, a WinUI ring stays blank.
				_readyRing.Loaded += (_, _) => Guard("ready ring", () =>
				{
					_readyRing.IsActive = false;
					_readyRing.IsActive = _readyRing.Visibility == Visibility.Visible;
					StudioLog.Debug(Part, $"ready ring loaded: {_readyRing.ActualWidth:0}x{_readyRing.ActualHeight:0} (Studio's {ring.ActualWidth:0}x{ring.ActualHeight:0}, active {ring.IsActive})");
				});
				CopyCell(ring, _readyRing);
				return _readyRing;
			case TextBlock text when ReferenceEquals(text, studioText):
				_readyText = new TextBlock
				{
					FontSize = text.FontSize, FontFamily = text.FontFamily, FontWeight = text.FontWeight, Foreground = text.Foreground,
					Margin = text.Margin, VerticalAlignment = text.VerticalAlignment, HorizontalAlignment = text.HorizontalAlignment,
					TextTrimming = text.TextTrimming, TextWrapping = text.TextWrapping, MaxWidth = text.MaxWidth,
				};
				CopyCell(text, _readyText);
				return _readyText;
			case StackPanel stack:
			{
				var copy = new StackPanel { Orientation = stack.Orientation, Spacing = stack.Spacing, Margin = stack.Margin, VerticalAlignment = stack.VerticalAlignment, HorizontalAlignment = stack.HorizontalAlignment };
				CopyCell(stack, copy);
				foreach (UIElement child in stack.Children)
				{
					if (CopyBand(child, studioRing, studioText) is { } c)
					{
						copy.Children.Add(c);
					}
				}
				return copy;
			}
			case Grid grid:
			{
				var copy = new Grid { ColumnSpacing = grid.ColumnSpacing, RowSpacing = grid.RowSpacing, Margin = grid.Margin, VerticalAlignment = grid.VerticalAlignment, HorizontalAlignment = grid.HorizontalAlignment };
				CopyCell(grid, copy);
				foreach (ColumnDefinition c in grid.ColumnDefinitions)
				{
					copy.ColumnDefinitions.Add(new ColumnDefinition { Width = c.Width, MinWidth = c.MinWidth, MaxWidth = c.MaxWidth });
				}
				foreach (RowDefinition r in grid.RowDefinitions)
				{
					copy.RowDefinitions.Add(new RowDefinition { Height = r.Height, MinHeight = r.MinHeight, MaxHeight = r.MaxHeight });
				}
				foreach (UIElement child in grid.Children)
				{
					if (CopyBand(child, studioRing, studioText) is { } c)
					{
						copy.Children.Add(c);
					}
				}
				return copy;
			}
			default:
				// Anything else of Studio's band (a progress bar, a detail) is Studio's alone.
				return null;
		}
	}

	private static void CopyCell(FrameworkElement from, FrameworkElement to)
	{
		Grid.SetRow(to, Grid.GetRow(from));
		Grid.SetColumn(to, Grid.GetColumn(from));
		Grid.SetRowSpan(to, Grid.GetRowSpan(from));
		Grid.SetColumnSpan(to, Grid.GetColumnSpan(from));
	}

	// The dot, in the status bar just before the log button.
	private static void AttachReadyDot()
	{
		if (_statusBar == null || ConsoleButton == null)
		{
			return;
		}
		int console = Grid.GetColumn(ConsoleButton);
		_statusBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Grid.SetColumn(ConsoleButton, console + 1);
		_readyDot = new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center, Fill = new SolidColorBrush(SessionAmber), Visibility = Visibility.Collapsed };
		Grid.SetColumn(_readyDot, console);
		_statusBar.Children.Add(_readyDot);
	}

	private static void ReadyTick()
	{
		// Studio closing: its controls are going away.
		if (DateTime.UtcNow - _closingAt < TimeSpan.FromSeconds(30))
		{
			return;
		}
		if (_feed == null || !_feed.Read(ReadyPending, out bool ready))
		{
			return;
		}
		int hash = ready ? 1 : 2;
		foreach ((string id, int remaining, int total) in ReadyPending)
		{
			hash = HashCode.Combine(hash, id, remaining, total);
		}
		if (hash == _readyHash)
		{
			return;
		}
		_readyHash = hash;
		_readyNow = ready;
		bool turnedReady = ready && _readyWas == false;
		if (turnedReady)
		{
			_readySign++;
		}
		ShowBand(turnedReady);
		if (turnedReady)
		{
			int sign = _readySign;
			Later(() => Guard("ready sign", () => HideReadySign(sign)), ReadyShown);
		}
		if (_readyDot != null)
		{
			_readyDot.Visibility = Visibility.Visible;
			((SolidColorBrush)_readyDot.Fill).Color = ready ? ReadyGreen : SessionAmber;
			string tip = ready ? L.T("Scene loaded: every layer is ready.") : L.F("Loading: {0}", string.Join(", ", ReadyPending.ConvertAll(p => LayerName(p.Id))));
			ToolTipService.SetToolTip(_readyDot, tip);
		}
		if (ready != _readyWas)
		{
			StudioLog.Info(Part, ready ? "scene ready" : "scene loading: " + string.Join(", ", ReadyPending.ConvertAll(p => $"{p.Id} {p.Remaining}/{p.Total}")));
		}
		_readyWas = ready;
	}

	// One loading at a time in the band: Studio's while it shows, then ReadyState's first pending layer, then
	private static void ShowBand(bool sign)
	{
		if (_readyCard == null || _studioBand == null)
		{
			return;
		}
		if (_studioBand.Visibility == Visibility.Visible)
		{
			SetBand(null, null);
			return;
		}
		foreach ((string id, int remaining, int total) in ReadyPending)
		{
			// Studio's own band tells the sectors and meshes.
			if (id is "sectors" or "meshes")
			{
				continue;
			}
			// A layer of one step shows its name alone: a count of one says nothing.
			SetBand(total > 1 && remaining > 1 ? L.F("Loading {0} · {1} left", LayerName(id), remaining)
				: total > 1 && remaining == 1 ? L.F("Loading {0} · 1 left", LayerName(id)) : L.F("Loading {0}", LayerName(id)), true);
			return;
		}
		if (sign)
		{
			SetBand(L.T("Loading complete"), false);
			return;
		}
		// The sign already showing stays until its delay ends.
		bool signShown = _readyNow && _readyCard.Visibility == Visibility.Visible && _readyRing!.Visibility == Visibility.Collapsed;
		if (!signShown)
		{
			SetBand(null, null);
		}
	}

	private static void SetBand(string? text, bool? spinning)
	{
		_readyFadeOut!.Stop();
		_readyCard!.Opacity = 1;
		if (text == null)
		{
			_readyCard.Visibility = Visibility.Collapsed;
			return;
		}
		if (_readyText!.Text != text)
		{
			_readyText.Text = text;
		}
		bool ring = spinning == true;
		_readyRing!.Visibility = ring ? Visibility.Visible : Visibility.Collapsed;
		if (_readyRing.IsActive != ring || (ring && _readyCard.Visibility != Visibility.Visible))
		{
			// Started again each time the band comes back, as a ring under a collapsed parent stops.
			_readyRing.IsActive = false;
			_readyRing.IsActive = ring;
		}
		_readyText.Foreground = ring ? _readyTextBrush : new SolidColorBrush(ReadyGreen);
		_readyCard.Visibility = Visibility.Visible;
	}

	private static void HideReadySign(int sign)
	{
		if (sign != _readySign || _readyRing!.Visibility == Visibility.Visible)
		{
			return;
		}
		if (new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
		{
			_readyFadeOut!.Begin();
		}
		else
		{
			_readyCard!.Visibility = Visibility.Collapsed;
		}
	}

	// The layers by their name in Studio's language; an id the menu does not know shows as itself.
	private static string LayerName(string id) => id switch
	{
		"sectors" => L.T("Sectors"),
		"meshes" => L.T("Meshes"),
		"textures" => L.T("Textures"),
		"materials" => L.T("Game materials"),
		"emissive_census" => L.T("Light from screens and signs"),
		"reflection_probes" => L.T("Game reflection probes"),
		"sun_shadow" => L.T("Sun shadow"),
		"sky_occlusion" => L.T("Sky occlusion"),
		"light_shadows" => L.T("Shadows of the lights"),
		"fog_volumes" => L.T("Game fog volumes"),
		"interior_volumes" => L.T("Interior volumes"),
		"light_channels" => L.T("Light channels"),
		"vfx" => L.T("Visual effects"),
		"gi" => L.T("Game global illumination"),
		"game_index" => L.T("Game index"),
		"decals" => L.T("Decals"),
		"entities" => L.T("Doors and devices"),
		"sector_index" => L.T("Sector index"),
		"sector_reads" => L.T("Sector reads"),
		"game_grade" => L.T("Game colour grade (LUT)"),
		"settling" => L.T("Settling"),
		"frames" => L.T("Drawing the view"),
		_ => id,
	};

	// ReadyState.Snapshot() and its Changed event: Ready, Pending (each Id, Remaining, Total).
	private sealed class Feed
	{
		public static Feed? Find() => new();

		public void Subscribe(Action changed) => ReadyState.Changed += changed;

		public bool Read(List<(string Id, int Remaining, int Total)> pending, out bool ready)
		{
			pending.Clear();
			ReadyReport report = ReadyState.Snapshot();
			ready = report.Ready;
			foreach (ReadyLayer layer in report.Pending)
			{
				pending.Add((layer.Id, layer.Remaining, layer.Total));
			}
			return true;
		}
	}
}
