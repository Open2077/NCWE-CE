// SPDX-License-Identifier: GPL-3.0-only
// The Library's card size. Studio lays its cards at a fixed 194 x 200 (Large) or
// 150 x 164 (Small) slot, so a narrow dock shows one card and an empty strip, and a card without a picture shrinks to
// its content.
// Here, as in Unreal's Content Browser: a size slider beside Studio's Small and Large buttons, which become two of its
// stops, and Ctrl+wheel over the cards. The columns follow the width: the slider sets the wanted card width, the grid
// takes as many columns as fit and widens them to fill the row, every card keeping one proportion (picture 0.78 of the
// width, then the 46 px name lines). Every card fills its slot. Same for Assets and My prefabs (LibraryPrefabs.cs).
// The size is kept in studio-library-cards.json in Studio's state folder (StudioState: %LOCALAPPDATA%\NCWE, or the
// copy's --state-dir).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.System;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

internal static class LibraryCards
{
	private const string Part = "library-cards";

	// Studio's own stops (LibraryWindow.ApplyCardSize): Small 150, Large 194 px slots.
	internal const double Small = 150, Large = 194;

	private const double Min = 110, Max = 300, Gap = 10, Names = 46, Picture = 0.78;

	private sealed class CardState
	{
		public double Size { get; set; } = Large;
	}

	private static string StatePath => StudioState.Setting("studio-library-cards.json");

	private static CardState? _s;

	private static readonly List<(GridView Cards, Slider Slider, ToggleButton? Small, ToggleButton? Large)> Grids = new();

	private static bool _setting;

	internal static double Size => (_s ??= Load()).Size;

	// One card grid: its slider goes after its Small and Large buttons, in the panel that holds them.
	internal static void Wire(GridView cards, Panel? sizes, ToggleButton? small, ToggleButton? large)
	{
		try
		{
			Grids.RemoveAll(g => g.Cards == cards);
			var slider = new Slider { Minimum = Min, Maximum = Max, StepFrequency = 4, SmallChange = 8, LargeChange = 32, Width = 110, Value = Size, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 4, 0), IsThumbToolTipEnabled = false };
			string tip = L.T("Card size (Ctrl+wheel over the cards)");
			ToolTipService.SetToolTip(slider, tip);
			Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(slider, tip);
			slider.ValueChanged += (_, e) => Guard("card size", () => Set(e.NewValue));
			sizes?.Children.Insert(0, slider);
			if (small != null)
			{
				small.Click += (_, _) => Guard("small cards", () => Set(Small));
			}
			if (large != null)
			{
				large.Click += (_, _) => Guard("large cards", () => Set(Large));
			}
			// Every card fills its slot: a card without a picture no longer shrinks to its text.
			var style = new Style(typeof(GridViewItem)) { BasedOn = cards.ItemContainerStyle };
			style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
			style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Stretch));
			cards.ItemContainerStyle = style;
			cards.SizeChanged += (_, _) => Guard("card fit", () => Fit(cards));
			cards.Loaded += (_, _) => Guard("card fit", () => Fit(cards));
			cards.AddHandler(UIElement.PointerWheelChangedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, e) => Guard("card wheel", () =>
			{
				if ((e.KeyModifiers & VirtualKeyModifiers.Control) != 0)
				{
					int delta = e.GetCurrentPoint(cards).Properties.MouseWheelDelta;
					Set(Size + Math.Sign(delta) * 16);
					e.Handled = true;
				}
			})), true);
			Grids.Add((cards, slider, small, large));
			Fit(cards);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "card size not wired: the cards keep Studio's sizes", ex);
		}
	}

	// LibraryDock's check step cards:<size>.
	internal static void CheckSize(double size) => Set(size);

	private static void Set(double size)
	{
		if (_setting)
		{
			return;
		}
		size = Math.Clamp(Math.Round(size), Min, Max);
		_setting = true;
		try
		{
			_s ??= Load();
			_s.Size = size;
			foreach ((GridView cards, Slider slider, ToggleButton? small, ToggleButton? large) in Grids)
			{
				slider.Value = size;
				if (small != null)
				{
					small.IsChecked = Math.Abs(size - Small) < 1;
				}
				if (large != null)
				{
					large.IsChecked = Math.Abs(size - Large) < 1;
				}
				Fit(cards);
			}
		}
		finally
		{
			_setting = false;
		}
		Save();
	}

	// As many columns as the wanted size fits, widened to fill the row; one proportion for every card.
	internal static void Fit(GridView cards)
	{
		if (cards.ItemsPanelRoot is not ItemsWrapGrid wrap || cards.ActualWidth < 1)
		{
			return;
		}
		// The room for the slots: the grid less its padding and the vertical scroll bar's lane.
		double room = cards.ActualWidth - cards.Padding.Left - cards.Padding.Right - 12;
		int columns = Math.Max(1, (int)Math.Floor(room / Size));
		double slot = Math.Floor(room / columns);
		double card = slot - Gap;
		wrap.ItemWidth = slot;
		wrap.ItemHeight = Math.Round(card * Picture) + Names + Gap;
	}

	private static CardState Load()
	{
		try
		{
			if (File.Exists(StatePath))
			{
				return JsonSerializer.Deserialize<CardState>(File.ReadAllText(StatePath)) ?? new CardState();
			}
		}
		catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
		{
			StudioLog.Warn(Part, "card size not read, Large used: " + ex.Message);
		}
		return new CardState();
	}

	private static void Save()
	{
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
			string tmp = StatePath + ".tmp";
			File.WriteAllText(tmp, JsonSerializer.Serialize(_s));
			File.Move(tmp, StatePath, overwrite: true);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			StudioLog.Warn(Part, "card size not saved: " + ex.Message);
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
