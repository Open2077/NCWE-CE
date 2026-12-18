// SPDX-License-Identifier: GPL-3.0-only
// The toolbar's pivot button speaks Blender's terms and shows one icon per mode,
// filled grey shapes with the pivot point in orange.
// Studio's button (MainWindow.PivotButton) holds three RadioMenuFlyoutItem, PivotActive, PivotCenter and
// PivotIndividual, and a TextBlock, PivotLabel, that MainWindow.ShowPivot rewrites on each change. Their texts and
// icons are set here; PivotLabel is rewritten after Studio from the session's mode (StudioSession.Pivot), with the
// GizmoPivot); the median point and a single object's box centre need a change to Studio's pivot computation.
using System;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	// Each mode: Studio's enum name, its item field, its menu text, its toolbar label, what turns around it, its icon.
	// The texts are literal L.T calls, read when shown: the catalog generator finds only literal texts.
	private static readonly (string Mode, string Item, Func<string> Text, Func<string> Label, Func<string> Tip, string Svg)[] PivotModes =
	{
		("Active", "PivotActive", () => L.T("Active element"), () => L.T("Active"), () => L.T("The selection turns and scales around the last selected object."),
			"<rect x='1.5' y='9' width='6' height='6' rx='1' fill='#6e6e6e'/><rect x='9' y='3' width='7.5' height='7.5' rx='1' fill='#e8a23a'/><circle cx='12.75' cy='6.75' r='1.6' fill='#fff'/>"),
		("Center", "PivotCenter", () => L.T("Bounding box centre"), () => L.T("Box"), () => L.T("The selection turns and scales around the middle of the space it takes."),
			"<rect x='1.5' y='2.5' width='15' height='13' rx='1' fill='none' stroke='#8a8a8a' stroke-width='1.4' stroke-dasharray='2.5 2'/><circle cx='9' cy='9' r='2.2' fill='#e8a23a'/>"),
		("Individual", "PivotIndividual", () => L.T("Individual origins"), () => L.T("Origins"), () => L.T("Each object turns and scales around its own origin."),
			"<rect x='1' y='2' width='7' height='7' rx='1' fill='#6e6e6e'/><rect x='10' y='9' width='7' height='7' rx='1' fill='#6e6e6e'/><circle cx='4.5' cy='5.5' r='1.7' fill='#e8a23a'/><circle cx='13.5' cy='12.5' r='1.7' fill='#e8a23a'/>"),
	};

	// The median point: Studio's pivot on Center plus PivotPoint.Median, which moves the gizmo to the mean of the
	// selected origins (PivotPoint.cs). Studio has no such mode, so the choice is kept in the menu state.
	private static readonly (Func<string> Text, Func<string> Label, Func<string> Tip, string Svg) MedianMode =
		(() => L.T("Median point"), () => L.T("Median"), () => L.T("The selection turns and scales around the mean of its objects' origins."),
			"<circle cx='3.5' cy='13.5' r='2.2' fill='#8a8a8a'/><circle cx='14.5' cy='12' r='2.2' fill='#8a8a8a'/><circle cx='9' cy='3.5' r='2.2' fill='#8a8a8a'/><circle cx='9' cy='9.7' r='2' fill='#e8a23a'/>");

	private static RadioMenuFlyoutItem? _medianItem;

	private static bool _pivotWriting;

	// Studio's pivot item the PivotModes table names.
	private static RadioMenuFlyoutItem PivotItem(string name) => name switch
	{
		"PivotActive" => _studio!.Window.PivotActive,
		"PivotCenter" => _studio!.Window.PivotCenter,
		"PivotIndividual" => _studio!.Window.PivotIndividual,
		_ => throw new ArgumentException("not a pivot item: " + name, nameof(name)),
	};

	private static void AttachPivotMenu()
	{
		var label = _studio!.Window.PivotLabel;
		foreach (var m in PivotModes)
		{
			RadioMenuFlyoutItem item = PivotItem(m.Item);
			item.Text = m.Text();
			item.Icon = PivotIcon(m.Svg);
			ToolTipService.SetToolTip(item, m.Tip());
		}
		// Studio's own modes turn the median point off.
		foreach (var m in PivotModes)
		{
			PivotItem(m.Item).Click += (_, _) => Change("pivot " + m.Mode, () => { _s.PivotMedian = PivotPoint.Median = false; ShowPivotMode(); });
		}
		var active = _studio.Window.PivotActive;
		if (_studio.Window.PivotButton.Flyout is MenuFlyout flyout)
		{
			_medianItem = new RadioMenuFlyoutItem { Text = MedianMode.Text(), Icon = PivotIcon(MedianMode.Svg), GroupName = active.GroupName };
			ToolTipService.SetToolTip(_medianItem, MedianMode.Tip());
			_medianItem.Click += (_, _) => Change("pivot median", () =>
			{
				_s.PivotMedian = PivotPoint.Median = true;
				// Studio's own handler puts its pivot on Center, saves it and shows it; the label then reads Median.
				_studio.Window.OnPivotMode(_studio.Window.PivotCenter, null);
				if (ViewportSession() is { } session)
				{
					session.Status = L.T("Several objects turn and scale around the mean of their origins.");
				}
				ShowPivotMode();
			});
			flyout.Items.Insert(flyout.Items.IndexOf(active) + 1, _medianItem);
		}
		else
		{
			StudioLog.Warn(Part, "pivot button's menu not found: no median point");
		}
		PivotPoint.Median = _s.PivotMedian;
		label.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => Guard("pivot label", ShowPivotMode));
		ShowPivotMode();
		StudioLog.Info(Part, "pivot button: Blender's terms and one icon per mode");
	}

	// After MainWindow.ShowPivot: the label and the button's icon of the session's mode.
	private static void ShowPivotMode()
	{
		if (_pivotWriting)
		{
			return;
		}
		string mode = ViewportSession()?.Pivot.ToString() ?? "Active";
		var studioMode = PivotModes.FirstOrDefault(x => x.Mode == mode);
		if (studioMode.Mode == null)
		{
			return;
		}
		bool median = mode == "Center" && PivotPoint.Median;
		var m = median ? (Label: MedianMode.Label, Svg: MedianMode.Svg) : (Label: studioMode.Label, Svg: studioMode.Svg);
		var label = _studio!.Window.PivotLabel;
		_pivotWriting = true;
		try
		{
			label.Text = L.F("Pivot: {0}", m.Label());
			if (_medianItem != null)
			{
				_medianItem.IsChecked = median;
				_studio.Window.PivotCenter.IsChecked = mode == "Center" && !median;
			}
		}
		finally
		{
			_pivotWriting = false;
		}
		// The button's own glyph, a sibling of the label, becomes the mode's icon.
		if (label.Parent is Panel row)
		{
			int at = row.Children.IndexOf(label);
			if (at > 0 && row.Children[at - 1] is FontIcon or ImageIcon)
			{
				row.Children[at - 1] = PivotIcon(m.Svg);
			}
		}
	}

	private static ImageIcon PivotIcon(string shapes)
	{
		var source = new SvgImageSource { RasterizePixelWidth = 32, RasterizePixelHeight = 32 };
		_ = LoadSvgAsync(source, $"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 18 18'>{shapes}</svg>");
		return new ImageIcon { Source = source, Width = 16, Height = 16 };
	}

	private static async Task LoadSvgAsync(SvgImageSource source, string svg)
	{
		try
		{
			var stream = new InMemoryRandomAccessStream();
			await stream.WriteAsync(Encoding.UTF8.GetBytes(svg).AsBuffer());
			stream.Seek(0);
			SvgImageSourceLoadStatus status = await source.SetSourceAsync(stream);
			if (status != SvgImageSourceLoadStatus.Success)
			{
				StudioLog.Warn(Part, "pivot icon not drawn: " + status);
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "pivot icon not drawn", ex);
		}
	}
}
