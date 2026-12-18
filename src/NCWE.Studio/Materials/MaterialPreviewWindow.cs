// SPDX-License-Identifier: GPL-3.0-only
// The material preview window. A window of its own, not modal:
// owned by Studio's (it stays above it and closes with it), the view on the left (MaterialStage), the material on the
// (MaterialDetails), so both read alike.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

// What the preview shows and what it can do with it.
internal sealed record PreviewSubject(SurfaceMaterial Surface, string Name, string Kind, string? Path)
{
	// The material can go on what the Inspector shows: its put-on text and action, or null.
	public string? ApplyText { get; init; }

	public Action? Apply { get; init; }

	public string? ApplyWhyNot { get; init; }

	public bool OnMesh { get; init; }

	// The layers' names when the sheet read them (from the base up), else numbered.
	public IReadOnlyList<string>? LayerNames { get; init; }

	// The favourite key (MaterialLibrary), or null when it cannot be one.
	public string? FavoriteKey { get; init; }

	public MaterialPreviewMesh? Mesh { get; init; }
}

internal static class MaterialDetails
{
	// The details beside or under a view: identity, actions, layers, values.
	public static StackPanel Build(MaterialStudio m, PreviewSubject p, MaterialStage stage, bool compact)
	{
		var root = new StackPanel { Spacing = 0 };
		var head = new StackPanel { Padding = new Thickness(14, 14, 14, 12), Spacing = 4, Background = Brush("PaneHeaderBrush") };
		head.Children.Add(new TextBlock { Text = p.Name, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = compact ? 13 : 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.WrapWholeWords, IsTextSelectionEnabled = true });
		head.Children.Add(Line(Glyphs.Layers, p.Kind));
		if (p.Path != null)
		{
			var path = new Grid { ColumnSpacing = 6 };
			path.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			path.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
			var text = new TextBlock { Text = p.Path, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 11, Foreground = Brush("TextSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
			ToolTipService.SetToolTip(text, p.Path);
			path.Children.Add(text);
			var copy = new Button { Content = new FontIcon { Glyph = Glyphs.Copy, FontSize = 12 }, Padding = new Thickness(6, 4, 6, 4), Background = Transparent(), BorderThickness = new Thickness(0) };
			ToolTipService.SetToolTip(copy, L.T("Copy the path"));
			copy.Click += (_, _) => Guard("copy path", () =>
			{
				var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
				data.SetText(p.Path);
				Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
			});
			Grid.SetColumn(copy, 1);
			path.Children.Add(copy);
			head.Children.Add(path);
		}
		root.Children.Add(head);

		var acts = new StackPanel { Padding = new Thickness(14, 12, 14, 12), Spacing = 6, BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(0, 1, 0, 1) };
		if (p.Apply != null || p.ApplyWhyNot != null)
		{
			var apply = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Height = 32, IsEnabled = p.Apply != null };
			if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out object? accent) && accent is Style style)
			{
				apply.Style = style;
			}
			var content = new Grid { ColumnSpacing = 8 };
			content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
			content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			content.Children.Add(new FontIcon { Glyph = Glyphs.Change, FontSize = 13 });
			var label = new TextBlock { Text = p.ApplyText ?? L.T("Put it on"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
			Grid.SetColumn(label, 1);
			content.Children.Add(label);
			apply.Content = content;
			ToolTipService.SetToolTip(apply, p.Apply != null ? p.ApplyText : p.ApplyWhyNot);
			apply.Click += (_, _) => Guard("put on", () => p.Apply?.Invoke());
			acts.Children.Add(apply);
		}
		if (p.FavoriteKey != null)
		{
			bool on = MaterialLibrary.IsFavorite(p.FavoriteKey);
			var fav = new ToggleButton { IsChecked = on, HorizontalAlignment = HorizontalAlignment.Stretch, Height = 32 };
			void Label() => fav.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new FontIcon { Glyph = fav.IsChecked == true ? "" : "", FontSize = 13 }, new TextBlock { Text = fav.IsChecked == true ? L.T("In your favourites") : L.T("Add to favourites") } } };
			Label();
			fav.Click += (_, _) => Guard("favourite", () => { MaterialLibrary.SetFavorite(p.FavoriteKey, fav.IsChecked == true); Label(); });
			acts.Children.Add(fav);
		}
		if (acts.Children.Count > 0)
		{
			root.Children.Add(acts);
		}

		SurfaceMaterial s = p.Surface;
		if (s.Kind == SurfaceKind.Multilayer && s.Layers.Length > 0)
		{
			var layers = Section(Glyphs.Layers, L.T("Layers"), s.Layers.Length.ToString(L.Culture));
			if (p.OnMesh)
			{
				FrameworkElement all = LayerRow(m, stage, -1, L.T("On the mesh"), MaterialSpheres.FullStage ? L.T("every layer, through its mask") : L.T("Needs the material preview engine"), null);
				if (!MaterialSpheres.FullStage)
				{
					all.IsHitTestVisible = false;
					all.Opacity = .5;
				}
				layers.Children.Add(all);
			}
			for (int i = 0; i < s.Layers.Length; i++)
			{
				MaterialLayer layer = s.Layers[i];
				string name = p.LayerNames != null && i < p.LayerNames.Count ? p.LayerNames[i] : (i == 0 ? L.T("Layer 1 · base") : L.F("Layer {0}", i + 1));
				string detail = L.F("× {0} · ({1})", layer.Tile.ToString("0.##", L.Culture), string.Join(" ; ", new[] { layer.ColorScale.X, layer.ColorScale.Y, layer.ColorScale.Z }.Select(c => c.ToString("0.00", L.Culture))));
				layers.Children.Add(LayerRow(m, stage, i, name, detail, MaterialSpheres.Shown(s, new StageView { Layer = i })));
			}
			root.Children.Add(layers);
		}

		var values = Section(Glyphs.Values, L.T("Values"), "");
		var grid = new Grid { ColumnSpacing = 12, RowSpacing = 5, Margin = new Thickness(14, 0, 14, 12) };
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		void Row(string k, string v)
		{
			int r = grid.RowDefinitions.Count;
			grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			var key = new TextBlock { Text = k, FontSize = 12, Foreground = Brush("TextSecondaryBrush") };
			var val = new TextBlock { Text = v, FontSize = 12, FontFamily = new FontFamily("Cascadia Mono, Consolas"), TextTrimming = TextTrimming.CharacterEllipsis };
			ToolTipService.SetToolTip(val, v);
			Grid.SetRow(key, r);
			Grid.SetRow(val, r);
			Grid.SetColumn(val, 1);
			grid.Children.Add(key);
			grid.Children.Add(val);
		}
		string F(float f) => f.ToString("0.##", L.Culture);
		Row(L.T("Tiling"), s.Kind == SurfaceKind.Multilayer ? L.T("per layer") : L.F("× {0} × {1}", F(s.UvTransform.X), F(s.UvTransform.Y)));
		if (s.Kind != SurfaceKind.Multilayer)
		{
			Row(L.T("Roughness"), $"{F(s.RoughnessBias)} – {F(s.RoughnessBias + s.RoughnessScale)}");
			Row(L.T("Metalness"), $"{F(s.MetalnessBias)} – {F(s.MetalnessBias + s.MetalnessScale)}");
			Row(L.T("Normal"), L.F("strength {0}", F(s.NormalStrength)));
		}
		if (s.Transparent)
		{
			Row(L.T("Opacity"), F(s.Opacity));
		}
		if (s.EmissiveIntensity > 0)
		{
			Row(L.T("Emissive"), F(s.EmissiveIntensity));
		}
		values.Children.Add(grid);
		root.Children.Add(values);
		return root;
	}

	private static FrameworkElement LayerRow(MaterialStudio m, MaterialStage stage, int layer, string name, string detail, SurfaceMaterial? sphere)
	{
		bool on = stage.View.Layer == layer;
		var row = new Grid { Height = 42, ColumnSpacing = 10, Padding = new Thickness(14, 0, 10, 0), Background = on ? MaterialSheet.Hex("#283648") : Transparent() };
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		if (sphere != null && m.Session is { } s)
		{
			var image = new Image { Width = 30, Height = 30 };
			MaterialSpheres.Shared(m, s).Card(row, sphere, 64, b => image.Source = b);
			row.Children.Add(image);
		}
		else
		{
			row.Children.Add(new FontIcon { Glyph = Glyphs.Mesh, FontSize = 15, Foreground = Brush("TextSecondaryBrush") });
		}
		var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
		var title = new TextBlock { Text = name, FontSize = 12.5, FontFamily = sphere != null ? new FontFamily("Cascadia Mono, Consolas") : FontFamily.XamlAutoFontFamily, TextTrimming = TextTrimming.CharacterEllipsis };
		var sub = new TextBlock { Text = detail, FontSize = 11, Foreground = Brush("TextSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis };
		ToolTipService.SetToolTip(row, name + "\n" + detail);
		lines.Children.Add(title);
		lines.Children.Add(sub);
		Grid.SetColumn(lines, 1);
		row.Children.Add(lines);
		row.Tapped += (_, _) => Guard("layer", () => stage.ShowLayer(layer));
		row.PointerEntered += (_, _) => { if (stage.View.Layer != layer) row.Background = Brush("CardHoverBrush"); };
		row.PointerExited += (_, _) => row.Background = stage.View.Layer == layer ? MaterialSheet.Hex("#283648") : Transparent();
		return row;
	}

	private static StackPanel Section(string glyph, string title, string count)
	{
		var section = new StackPanel { BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(0, 0, 0, 1) };
		var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Height = 32, Padding = new Thickness(14, 0, 14, 0) };
		head.Children.Add(new FontIcon { Glyph = glyph, FontSize = 12, Foreground = Brush("TextSecondaryBrush") });
		head.Children.Add(new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
		if (count.Length > 0)
		{
			head.Children.Add(new TextBlock { Text = count, FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
		}
		section.Children.Add(head);
		return section;
	}

	private static FrameworkElement Line(string glyph, string text)
	{
		var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
		panel.Children.Add(new FontIcon { Glyph = glyph, FontSize = 12, Foreground = Brush("TextSecondaryBrush") });
		panel.Children.Add(new TextBlock { Text = text, FontSize = 12, Foreground = Brush("TextSecondaryBrush"), TextWrapping = TextWrapping.Wrap });
		return panel;
	}

	internal static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

	internal static SolidColorBrush Transparent() => new(Windows.UI.Color.FromArgb(0, 0, 0, 0));

	internal static void Guard(string what, Action action)
	{
		try
		{
			action();
		}
		catch (Exception ex)
		{
			StudioLog.Error("materials", "preview " + what + " failed", ex);
		}
	}
}

internal static class MaterialPreviewWindow
{
	private const string Part = "materials";

	private static Window? _win;

	private static MaterialStage? _stage;

	private static ScrollViewer? _details;

	private static TextBlock? _title;

	private static CheckBox? _follow;

	private static PreviewSubject? _subject;

	private static MaterialStudio? _m;

	public static bool IsOpen => _win != null;

	// Check steps (MaterialChecks).
	internal static UIElement? CheckRoot => _win?.Content;

	internal static void CheckLayer(int layer) => _stage?.ShowLayer(layer);

	internal static void CheckUv(float uv) => _stage?.CheckUv(uv);

	internal static void CheckClose()
	{
		Window? win = _win;
		_win = null;
		_stage = null;
		_details = null;
		win?.Close();
	}

	internal static void CheckShape(string shape) => _stage?.CheckView(v => v with { Shape = Enum.Parse<StageShape>(shape, true), Distance = 0 });

	internal static void CheckLight(string light) => _stage?.CheckView(v => v with { Lighting = Enum.Parse<StageLight>(light, true) });

	// Opens the window on that material, or brings it forward showing it.
	public static void Show(MaterialStudio m, PreviewSubject subject)
	{
		try
		{
			_m = m;
			if (_win == null)
			{
				Create(m);
			}
			Set(subject);
			_win!.Activate();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "preview window not opened", ex);
		}
	}

	// What the Library or the sheet now shows: the open window takes it, unless it keeps its material.
	public static void Follow(PreviewSubject subject)
	{
		if (_win != null && _follow?.IsChecked == true)
		{
			MaterialDetails.Guard("follow", () => Set(subject));
		}
	}

	private static void Set(PreviewSubject subject)
	{
		_subject = subject;
		_title!.Text = subject.Name;
		_win!.Title = L.F("Preview · {0}", subject.Name);
		_stage!.Show(subject.Surface, subject.Name, subject.OnMesh, subject.Mesh);
		Details();
	}

	private static void Details()
	{
		if (_subject != null && _m != null && _stage != null && _details != null)
		{
			_details.Content = MaterialDetails.Build(_m, _subject, _stage, compact: false);
		}
	}

	private static void Create(MaterialStudio m)
	{
		_stage = new MaterialStage(m);
		_stage.Changed += () => MaterialDetails.Guard("details", Details);
		var root = new Grid { Background = MaterialDetails.Brush("SidebarBackgroundBrush") };
		root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(34) });
		root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		var bar = new Grid { Background = MaterialDetails.Brush("PaneHeaderBrush"), Padding = new Thickness(12, 0, 150, 0), ColumnSpacing = 8 };
		bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		bar.Children.Add(new FontIcon { Glyph = "", FontSize = 12, Foreground = MaterialDetails.Brush("TextSecondaryBrush") });
		var caption = new TextBlock { Text = L.T("Preview ·"), FontSize = 12.5, Foreground = MaterialDetails.Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
		Grid.SetColumn(caption, 1);
		bar.Children.Add(caption);
		_title = new TextBlock { FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
		Grid.SetColumn(_title, 2);
		bar.Children.Add(_title);
		_follow = new CheckBox { Content = L.T("Follows the selection"), IsChecked = true, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
		ToolTipService.SetToolTip(_follow, L.T("Unchecked: the preview keeps this material"));
		Grid.SetColumn(_follow, 3);
		bar.Children.Add(_follow);
		root.Children.Add(bar);
		var body = new Grid();
		body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
		body.Children.Add(_stage.Root);
		_details = new ScrollViewer { HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, BorderBrush = MaterialDetails.Brush("HairlineBrush"), BorderThickness = new Thickness(1, 0, 0, 0) };
		Grid.SetColumn(_details, 1);
		body.Children.Add(_details);
		Grid.SetRow(body, 1);
		root.Children.Add(body);

		_win = new Window { Title = L.T("Preview"), Content = root, ExtendsContentIntoTitleBar = true };
		_win.SetTitleBar(bar);
		Chrome(_win, (Window)m.Bridge.Window);
		Window created = _win;
		_win.Closed += (_, _) => MaterialDetails.Guard("preview closed", () =>
		{
			if (!ReferenceEquals(_win, created))
			{
				return;
			}
			_win = null;
			_stage = null;
			_details = null;
			StudioLog.Info(Part, "preview window closed");
		});
		StudioLog.Info(Part, "preview window opened");
	}

	// Owned by Studio's window, 900 x 560 on a 1280 x 720 Studio and at most 1400 x 940, near Studio's top left.
	private static void Chrome(Window win, Window main)
	{
		IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(win);
		IntPtr owner = WinRT.Interop.WindowNative.GetWindowHandle(main);
		SetWindowLongPtr(hwnd, -8, owner);
		double scale = GetDpiForWindow(owner) / 96.0;
		GetWindowRect(owner, out Rect32 studio);
		double sw = (studio.Right - studio.Left) / scale, sh = (studio.Bottom - studio.Top) / scale;
		double w = Math.Clamp(sw * 0.72, 640, 1400), h = Math.Clamp(sh * 0.78, 440, 940);
		SetWindowPos(hwnd, IntPtr.Zero, studio.Left + (int)(sw * 0.05 * scale), studio.Top + (int)(70 * scale), (int)(w * scale), (int)(h * scale), 0x0014);
		try
		{
			Brand.SetIcon(win);
		}
		catch (Exception ex)
		{
			StudioLog.Warn(Part, "preview window keeps Windows' icon: " + ex.Message);
		}
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct Rect32
	{
		public int Left, Top, Right, Bottom;
	}

	[DllImport("user32.dll")]
	private static extern bool GetWindowRect(IntPtr hwnd, out Rect32 rect);

	[DllImport("user32.dll")]
	private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

	[DllImport("user32.dll")]
	private static extern uint GetDpiForWindow(IntPtr hwnd);

	[DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
	private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
}
