// SPDX-License-Identifier: GPL-3.0-only
// The material preview's view, shared by the floating preview
// window and the details column of the Library's Materials tab. Pills over the view as in Unreal's material editor:
// a menu, the lighting, the background and what to show at the top left, the shapes at the bottom, the UV scale at the
// bottom right, frame and copy at the top right. Drag turns the shape, the wheel zooms, L + drag turns the light,
// F or a double-click frames it again. The stage is the Assets mode's: Gris background, Studio lighting,
// Neutre and Jour, drawn by MaterialSpheres. Draws are coalesced to one per 16 ms tick, at half size while the shape
// turns. The stage choices are kept in studio-material-stage.json in the state folder.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using NCWE.Core;
using Windows.UI;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal sealed class MaterialStage
{
	private const string Part = "materials";

	private const float DefaultYaw = .6f, DefaultPitch = .35f;

	// The Assets mode's backgrounds: id, label, top, bottom.
	internal static readonly (string Id, Func<string> Label, string Top, string Bottom)[] Backgrounds =
	{
		("grey", () => L.T("Grey"), "#3d3d3d", "#3d3d3d"),
		("black", () => L.T("Black"), "#080809", "#080809"),
		("blue", () => L.T("Blue"), "#70829a", "#262c36"),
		("dark", () => L.T("Dark"), "#0c0e12", "#0c0e12"),
		("green", () => L.T("Green"), "#00b140", "#00b140"),
		("magenta", () => L.T("Magenta"), "#ff00ff", "#ff00ff"),
	};

	private sealed class Prefs
	{
		public string Shape { get; set; } = nameof(StageShape.Sphere);

		public string Lighting { get; set; } = nameof(StageLight.Studio);

		public string Background { get; set; } = "grey";

		public bool FloorShadow { get; set; } = true;

		public bool Grid { get; set; }

		public float UvScale { get; set; } = 1;
	}

	private static readonly string PrefsPath = StudioState.Setting("studio-material-stage.json");

	private static Prefs? _prefs;

	private readonly MaterialStudio _m;

	private readonly object _owner = new();

	private readonly Image _image = new() { Stretch = Stretch.Uniform };

	private readonly TextBlock _empty = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24) };

	private readonly StackPanel _topLeft = new() { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10) };

	private readonly StackPanel _topRight = new() { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10) };

	private readonly StackPanel _shapes = new() { Orientation = Orientation.Horizontal, Spacing = 2, Padding = new Thickness(3) };

	private readonly Border _shapeBar;

	private readonly Button _uv;

	private readonly TextBlock _hint = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(12, 0, 0, 16) };

	private Button? _light, _background, _show;

	private SurfaceMaterial? _material;

	private string _name = "";

	private bool _mesh;

	private MaterialPreviewMesh? _meshRequest;

	private StageView _view;

	private bool _dragging, _lightDrag;

	private double _lastX, _lastY;

	private WriteableBitmap? _shown;

	public Grid Root { get; } = new() { Background = Hex("#1B1C1F"), IsTabStop = true, AllowFocusOnInteraction = true };

	// Called when a shape, layer or UV choice changes what the details beside the view say.
	public event Action? Changed;

	public MaterialStage(MaterialStudio m)
	{
		_m = m;
		_prefs ??= Load();
		_view = new StageView
		{
			Shape = Enum.TryParse(_prefs.Shape, out StageShape shape) && shape != StageShape.Mesh ? shape : StageShape.Sphere,
			Lighting = Enum.TryParse(_prefs.Lighting, out StageLight light) ? light : StageLight.Studio,
			FloorShadow = _prefs.FloorShadow,
			Grid = _prefs.Grid,
			UvScale = _prefs.UvScale,
		};
		_view = WithBackground(_view, _prefs.Background);
		_shapeBar = Overlay(_shapes, 5);
		_shapeBar.HorizontalAlignment = HorizontalAlignment.Center;
		_shapeBar.VerticalAlignment = VerticalAlignment.Bottom;
		_shapeBar.Margin = new Thickness(0, 0, 0, 10);
		_uv = Pill("", "", L.T("UV scale: how many times the textures repeat over the shape"));
		_uv.HorizontalAlignment = HorizontalAlignment.Right;
		_uv.VerticalAlignment = VerticalAlignment.Bottom;
		_uv.Margin = new Thickness(0, 0, 10, 12);
		_shownDone = (bitmap, _) => { _image.Source = bitmap; _shown = bitmap; };
		_tick.Tick += (_, _) => Guard("stage draw", Draw);
		Build();
		PreviewMeshes.Ready += () => Guard("mesh read", Redraw);
		Root.Unloaded += (_, _) => Guard("stage unloaded", () =>
		{
			_tick.Stop();
			if (Session() is { } s)
			{
				MaterialSpheres.Shared(_m, s).Cancel(_owner);
			}
		});
	}

	public StageView View => _view;

	public string MaterialName => _name;

	// The material shown, or none (the view then says how to choose one).
	public void Show(SurfaceMaterial? material, string name, bool onMesh = false, MaterialPreviewMesh? mesh = null)
	{
		bool same = material != null && _material != null && material.Key == _material.Key;
		_material = material;
		_name = name;
		_mesh = onMesh && mesh != null;
		_meshRequest = mesh;
		if (!same)
		{
			// Without the mesh to draw it on, a whole multilayer paints its mask's patches on the shape: its base layer shows instead.
			bool multilayer = material?.Kind == SurfaceKind.Multilayer;
			int layer = multilayer && !_mesh ? 0 : -1;
			_view = _view with { Mesh = _meshRequest, Layer = layer, Yaw = DefaultYaw, Pitch = DefaultPitch, Distance = 0, Shape = multilayer && _mesh ? StageShape.Mesh : _view.Shape == StageShape.Mesh ? StageShape.Sphere : _view.Shape };
		}
		else
		{
			_view = _view with { Mesh = _meshRequest };
		}
		Refresh();
	}

	public SurfaceMaterial? Material => _material;

	// A multilayer's layer alone on the shape (0 based), or -1 for all of them.
	public void ShowLayer(int layer)
	{
		_view = _view with { Layer = layer, Shape = layer < 0 && _mesh && MaterialSpheres.FullStage ? StageShape.Mesh : (_view.Shape == StageShape.Mesh ? StageShape.Sphere : _view.Shape) };
		Refresh();
	}

	private void Refresh()
	{
		// All of a multilayer's layers only mean something on its mesh, through its mask: on another shape the
		// base layer shows instead.
		if (_material?.Kind == SurfaceKind.Multilayer && _view.Shape != StageShape.Mesh && _view.Layer < 0)
		{
			_view = _view with { Layer = 0 };
		}
		_empty.Text = L.T("Choose a material in the Library or the Inspector");
		_empty.Visibility = _material == null ? Visibility.Visible : Visibility.Collapsed;
		_image.Visibility = _material == null ? Visibility.Collapsed : Visibility.Visible;
		FillPills();
		Redraw();
		Changed?.Invoke();
	}

	// Asks for a draw. Pointer moves, wheel steps and resizes come faster than frames: they mark the view dirty, and one
	// draw per 16 ms tick runs while something is dirty. The timer stops when nothing is.
	private void Redraw()
	{
		_dirty = true;
		if (!_tick.IsEnabled)
		{
			_tick.Start();
		}
	}

	private void Draw()
	{
		if (!_dirty)
		{
			_tick.Stop();
			return;
		}
		_dirty = false;
		if (_material == null || Session() is not { } s)
		{
			return;
		}
		double side = Math.Min(Root.ActualWidth, Root.ActualHeight);
		if (side < 32)
		{
			return;
		}
		double scale = Root.XamlRoot?.RasterizationScale ?? 1;
		int size = Math.Clamp((int)Math.Round(side * scale / 8) * 8, 128, 1024);
		// While the shape turns, half the pixels; the full size is drawn when the button is released.
		if (_dragging)
		{
			size = Math.Max(128, size / 2 / 8 * 8);
		}
		MaterialSpheres.Shared(_m, s).Now(_owner, _material, size, _view, _shownDone);
	}

	private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(16) };

	private bool _dirty;

	private readonly Action<Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap, bool> _shownDone;

	private StudioSession? Session() => _m.Session;

	// ---- Building -----------------------------------------------------------------------------------

	private void Build()
	{
		_empty.Foreground = Brush("TextSecondaryBrush");
		_hint.Foreground = Brush("TextSecondaryBrush");
		_hint.Text = L.T("Drag: turn · Wheel: zoom · L + drag: light · F: frame");
		Root.Children.Add(_image);
		Root.Children.Add(_empty);
		Root.Children.Add(_topLeft);
		Root.Children.Add(_topRight);
		Root.Children.Add(_shapeBar);
		Root.Children.Add(_uv);
		Root.Children.Add(_hint);

		Button menu = Pill("", "", L.T("Preview menu"));
		var flyout = new MenuFlyout();
		_uvMenu.Text = L.T("UV scale");
		flyout.Items.Add(_uvMenu);
		flyout.Items.Add(Item("", L.T("Frame the shape again (F)"), Reframe));
		flyout.Items.Add(Item("", L.T("Copy the image"), CopyImage));
		flyout.Items.Add(Item("", L.T("Reset the view and the light"), () => { _view = _view with { Yaw = DefaultYaw, Pitch = DefaultPitch, Distance = 0, LightYaw = 0 }; Redraw(); }));
		menu.Flyout = flyout;
		_topLeft.Children.Add(menu);
		_light = Pill("", "", "");
		_background = Pill("", "", "");
		_show = Pill("", L.T("Show"), "");
		_topLeft.Children.Add(_light);
		_topLeft.Children.Add(_background);
		_topLeft.Children.Add(_show);
		Button frame = Pill("", "", L.T("Frame the shape again (F)"));
		frame.Click += (_, _) => Guard("frame", Reframe);
		Button copy = Pill("", "", L.T("Copy the image"));
		copy.Click += (_, _) => Guard("copy image", CopyImage);
		_topRight.Children.Add(frame);
		_topRight.Children.Add(copy);

		Root.SizeChanged += (_, e) => Guard("stage size", () =>
		{
			bool narrow = e.NewSize.Width < 480;
			_hint.Visibility = e.NewSize.Width > 760 ? Visibility.Visible : Visibility.Collapsed;
			if (narrow != _narrow)
			{
				_narrow = narrow;
				FillPills();
			}
			Redraw();
		});
		Root.PointerPressed += (_, e) => Guard("stage press", () =>
		{
			Root.Focus(FocusState.Pointer);
			(_lastX, _lastY) = Position(e);
			_dragging = Root.CapturePointer(e.Pointer);
			_lightDrag = (GetKeyState(0x4C) & 0x8000) != 0;
		});
		Root.PointerMoved += (_, e) => Guard("stage drag", () =>
		{
			if (!_dragging || _material == null)
			{
				return;
			}
			(double x, double y) = Position(e);
			double dx = x - _lastX, dy = y - _lastY;
			(_lastX, _lastY) = (x, y);
			_view = _lightDrag || (GetKeyState(0x4C) & 0x8000) != 0
				? _view with { LightYaw = _view.LightYaw + (float)dx * .012f }
				: _view with { Yaw = _view.Yaw - (float)dx * .01f, Pitch = Math.Clamp(_view.Pitch + (float)dy * .01f, -1.4f, 1.4f) };
			Redraw();
		});
		Root.PointerReleased += (_, e) => Guard("stage release", () => { _dragging = false; Root.ReleasePointerCapture(e.Pointer); Redraw(); });
		Root.PointerCaptureLost += (_, _) => { _dragging = false; Redraw(); };
		Root.PointerWheelChanged += (_, e) => Guard("stage zoom", () =>
		{
			if (_material == null)
			{
				return;
			}
			int delta = WheelDelta(e);
			float d = _view.Distance > 0 ? _view.Distance : MaterialSpheres.LastDistance;
			_view = _view with { Distance = Math.Clamp(d * MathF.Pow(1.1f, -Math.Sign(delta)), .3f, 400f) };
			Redraw();
			e.Handled = true;
		});
		Root.DoubleTapped += (_, _) => Guard("stage double-click", Reframe);
		Root.KeyDown += (_, e) => Guard("stage key", () =>
		{
			if (e.Key == Windows.System.VirtualKey.F)
			{
				Reframe();
				e.Handled = true;
			}
		});
		FillPills();
		Refresh();
	}

	private bool _narrow;

	private readonly MenuFlyoutSubItem _uvMenu = new();

	// The pills' texts and menus, and the shape buttons, for the current view and room.
	private void FillPills()
	{
		bool full = MaterialSpheres.FullStage;
		string waits = L.T("Needs the material preview engine");
		var (bgId, bgLabel, bgTop, _) = Backgrounds.FirstOrDefault(b => b.Top == _view.BackgroundTop && b.Bottom == _view.BackgroundBottom, Backgrounds[0]);

		SetPill(_light!, _narrow ? "" : LightLabel(_view.Lighting), full ? L.T("Lighting of the preview") : waits, full);
		var lights = new MenuFlyout();
		foreach (StageLight l in Enum.GetValues<StageLight>())
		{
			var item = new RadioMenuFlyoutItem { Text = LightLabel(l), GroupName = "stage-light", IsChecked = l == _view.Lighting };
			ToolTipService.SetToolTip(item, LightTip(l));
			item.Click += (_, _) => Guard("lighting", () => { _view = _view with { Lighting = l }; Save(p => p.Lighting = l.ToString()); Refresh(); });
			lights.Items.Add(item);
		}
		lights.Items.Add(new MenuFlyoutSeparator());
		lights.Items.Add(new MenuFlyoutItem { Text = L.T("Turn the light: L + drag"), IsEnabled = false });
		lights.Items.Add(Item("", L.T("Reset the light"), () => { _view = _view with { LightYaw = 0 }; Redraw(); }));
		_light!.Flyout = full ? lights : null;

		SetPill(_background!, _narrow ? "" : L.F("Background: {0}", bgLabel().ToLowerInvariant()), full ? L.T("Background of the preview") : waits, full);
		var bgs = new MenuFlyout();
		foreach (var b in Backgrounds)
		{
			var item = new RadioMenuFlyoutItem { Text = b.Label(), GroupName = "stage-bg", IsChecked = b.Id == bgId, Icon = new PathIcon { Data = new EllipseGeometry { Center = new Windows.Foundation.Point(8, 8), RadiusX = 7, RadiusY = 7 }, Foreground = Hex(b.Top) } };
			item.Click += (_, _) => Guard("background", () => { _view = WithBackground(_view, b.Id); Save(p => p.Background = b.Id); Refresh(); });
			bgs.Items.Add(item);
		}
		_background!.Flyout = full ? bgs : null;

		SetPill(_show!, _narrow ? "" : L.T("Show"), full ? L.T("What the preview shows besides the material") : waits, full);
		var show = new MenuFlyout();
		var floor = new ToggleMenuFlyoutItem { Text = L.T("Floor shadow"), IsChecked = _view.FloorShadow };
		floor.Click += (_, _) => Guard("floor shadow", () => { _view = _view with { FloorShadow = floor.IsChecked }; Save(p => p.FloorShadow = floor.IsChecked); Redraw(); });
		var grid = new ToggleMenuFlyoutItem { Text = L.T("Grid, 1 m and 10 cm"), IsChecked = _view.Grid };
		grid.Click += (_, _) => Guard("grid", () => { _view = _view with { Grid = grid.IsChecked }; Save(p => p.Grid = grid.IsChecked); Redraw(); });
		show.Items.Add(floor);
		show.Items.Add(grid);
		_show!.Flyout = full ? show : null;

		_shapes.Children.Clear();
		foreach (StageShape shape in Enum.GetValues<StageShape>())
		{
			if (shape == StageShape.Mesh && !_mesh)
			{
				continue;
			}
			bool can = shape == StageShape.Sphere || full;
			var button = new ToggleButton
			{
				IsChecked = shape == _view.Shape,
				IsEnabled = can,
				Height = 32,
				MinWidth = 34,
				Padding = new Thickness(8, 0, 8, 0),
				CornerRadius = new CornerRadius(3),
				Content = ShapeContent(shape, !_narrow && Root.ActualWidth > 700),
			};
			Tip(button, can ? ShapeLabel(shape) : ShapeLabel(shape) + " · " + waits);
			StageShape chosen = shape;
			button.Click += (_, _) => Guard("shape", () =>
			{
				_view = _view with { Shape = chosen, Distance = 0, Layer = chosen == StageShape.Mesh ? -1 : _view.Layer };
				if (chosen != StageShape.Mesh)
				{
					Save(p => p.Shape = chosen.ToString());
				}
				Refresh();
			});
			_shapes.Children.Add(button);
		}

		SetPill(_uv, _view.UvScale > 0 ? L.F("UV × {0}", _view.UvScale.ToString("0.##", L.Culture)) : L.T("UV: the material's"), L.T("UV scale: how many times the textures repeat over the shape"), true);
		var uv = new MenuFlyout();
		foreach (MenuFlyoutItemBase item in UvItems("stage-uv"))
		{
			uv.Items.Add(item);
		}
		_uv.Flyout = uv;
		// A narrow view keeps its UV scale in the menu only.
		_uv.Visibility = Root.ActualWidth >= 360 ? Visibility.Visible : Visibility.Collapsed;
		_uvMenu.Items.Clear();
		foreach (MenuFlyoutItemBase item in UvItems("stage-uv-menu"))
		{
			_uvMenu.Items.Add(item);
		}
	}

	private IEnumerable<MenuFlyoutItemBase> UvItems(string group)
	{
		foreach (float u in new[] { .5f, 1f, 2f, 4f })
		{
			var item = new RadioMenuFlyoutItem { Text = L.F("× {0}", u.ToString("0.##", L.Culture)), GroupName = group, IsChecked = Math.Abs(_view.UvScale - u) < .001f };
			item.Click += (_, _) => Guard("uv scale", () => { _view = _view with { UvScale = u }; Save(p => p.UvScale = u); Refresh(); });
			yield return item;
		}
		var own = new RadioMenuFlyoutItem { Text = L.T("The material's own (its tiling on the mesh)"), GroupName = group, IsChecked = _view.UvScale <= 0 };
		own.Click += (_, _) => Guard("uv scale", () => { _view = _view with { UvScale = 0 }; Save(p => p.UvScale = 0); Refresh(); });
		yield return own;
	}

	private static StageView WithBackground(StageView v, string id)
	{
		var b = Backgrounds.FirstOrDefault(x => x.Id == id, Backgrounds[0]);
		return v with { BackgroundTop = b.Top, BackgroundBottom = b.Bottom };
	}

	internal static string LightLabel(StageLight l) => l switch
	{
		StageLight.Neutral => L.T("Neutral"),
		StageLight.Day => L.T("Day"),
		_ => L.T("Studio"),
	};

	private static string LightTip(StageLight l) => l switch
	{
		StageLight.Neutral => L.T("An even white light: the material's own colours"),
		StageLight.Day => L.T("The game's sun, at 38°"),
		_ => L.T("Three lights: key, fill and rim"),
	};

	internal static string ShapeLabel(StageShape s) => s switch
	{
		StageShape.Cube => L.T("Cube"),
		StageShape.Plane => L.T("Plane"),
		StageShape.Face => L.T("Face"),
		StageShape.Mesh => L.T("This mesh: every layer through its mask"),
		_ => L.T("Sphere"),
	};

	// The shape icons, 18 x 18 vector drawings in the button's foreground.
	private static readonly Dictionary<StageShape, string> ShapeXaml = new()
	{
		[StageShape.Sphere] = "<Ellipse Width='14.4' Height='14.4' Canvas.Left='1.8' Canvas.Top='1.8' StrokeThickness='1.4' Stroke='{0}'/><Ellipse Width='14.4' Height='5.2' Canvas.Left='1.8' Canvas.Top='6.4' StrokeThickness='1' Opacity='.6' Stroke='{0}'/>",
		[StageShape.Cube] = "<Path Data='M9,1.8 L15.6,5.4 L15.6,12.6 L9,16.2 L2.4,12.6 L2.4,5.4 Z' StrokeThickness='1.4' StrokeLineJoin='Round' Stroke='{0}'/><Path Data='M2.4,5.4 L9,9 L15.6,5.4 M9,9 L9,16.2' StrokeThickness='1.1' Opacity='.75' Stroke='{0}'/>",
		[StageShape.Plane] = "<Path Data='M1.5,11.5 L7,5.5 L16.5,5.5 L11,12.5 Z' StrokeThickness='1.4' StrokeLineJoin='Round' Stroke='{0}'/>",
		[StageShape.Face] = "<Rectangle Width='12' Height='12' Canvas.Left='3' Canvas.Top='3' StrokeThickness='1.4' Stroke='{0}'/>",
		[StageShape.Mesh] = "<Path Data='M4,15.5 L14,15.5 M6,15.5 L7,11.5 L11,11.5 L12,15.5 M7,11.5 L5.5,4 L12.5,4 L11,11.5' StrokeThickness='1.3' StrokeLineJoin='Round' Stroke='{0}'/>",
	};

	private FrameworkElement ShapeContent(StageShape shape, bool label)
	{
		var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
		var canvas = (Canvas)XamlReader.Load("<Canvas xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Width='18' Height='18'>" + ShapeXaml[shape].Replace("{0}", "#FFDADCE0") + "</Canvas>");
		// The drawing takes the button's ink: light on the dark pill, dark on the accent of the chosen shape.
		bool on = shape == _view.Shape;
		foreach (Microsoft.UI.Xaml.Shapes.Shape part in canvas.Children.OfType<Microsoft.UI.Xaml.Shapes.Shape>())
		{
			part.Stroke = on ? Hex("#0A1220") : Brush("TextPrimaryBrush");
		}
		panel.Children.Add(canvas);
		if (label)
		{
			panel.Children.Add(new TextBlock { Text = shape == StageShape.Mesh ? L.T("This mesh") : ShapeLabel(shape), FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
		}
		return panel;
	}

	internal void CheckView(Func<StageView, StageView> change)
	{
		_view = change(_view);
		Refresh();
	}

	internal void CheckUv(float uv)
	{
		_view = _view with { UvScale = uv };
		Refresh();
	}

	private void Reframe()
	{
		_view = _view with { Yaw = DefaultYaw, Pitch = DefaultPitch, Distance = 0 };
		Redraw();
	}

	// The image as shown, to the clipboard (PNG).
	private async void CopyImage()
	{
		try
		{
			if (_shown is not { } bitmap)
			{
				return;
			}
			byte[] pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
			using (Stream source = bitmap.PixelBuffer.AsStream())
			{
				source.ReadExactly(pixels);
			}
			var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
			var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
			encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Ignore, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
			await encoder.FlushAsync();
			var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
			data.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromStream(stream));
			Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
			StudioLog.Info(Part, $"preview image copied: {_name}, {bitmap.PixelWidth} px");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "preview image not copied", ex);
		}
	}

	// ---- Building blocks ----------------------------------------------------------------------------

	private static Border Overlay(UIElement child, double radius) => new()
	{
		Child = child,
		Background = Hex("#D91B1C1F"),
		BorderBrush = Hex("#1FFFFFFF"),
		BorderThickness = new Thickness(1),
		CornerRadius = new CornerRadius(radius),
	};

	private static Button Pill(string glyph, string text, string tip)
	{
		var b = new Button
		{
			Height = 28,
			MinWidth = 28,
			Padding = new Thickness(8, 0, 8, 0),
			CornerRadius = new CornerRadius(4),
			Background = Hex("#D91B1C1F"),
			BorderBrush = Hex("#1FFFFFFF"),
			BorderThickness = new Thickness(1),
			Tag = glyph,
		};
		SetPill(b, text, tip, true);
		return b;
	}

	private static void SetPill(Button b, string text, string tip, bool enabled)
	{
		var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
		panel.Children.Add(new FontIcon { Glyph = (string)b.Tag, FontSize = 12, Foreground = Brush("TextSecondaryBrush") });
		if (text.Length > 0)
		{
			panel.Children.Add(new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
		}
		b.Content = panel;
		b.IsEnabled = enabled;
		if (tip.Length > 0)
		{
			Tip(b, tip);
		}
	}

	private static MenuFlyoutItem Item(string glyph, string text, Action act)
	{
		var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
		item.Click += (_, _) => Guard(text, act);
		return item;
	}

	private static (double X, double Y) Position(PointerRoutedEventArgs e)
	{
		Windows.Foundation.Point p = e.GetCurrentPoint(null).Position;
		return (p.X, p.Y);
	}

	private static int WheelDelta(PointerRoutedEventArgs e)
	{
		return e.GetCurrentPoint(null).Properties.MouseWheelDelta;
	}

	[DllImport("user32.dll")]
	private static extern short GetKeyState(int key);

	private static void Tip(FrameworkElement e, string tip)
	{
		ToolTipService.SetToolTip(e, tip);
		Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(e, tip);
	}

	private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

	private static SolidColorBrush Hex(string hex) => MaterialSheet.Hex(hex);

	private static Prefs Load()
	{
		try
		{
			if (File.Exists(PrefsPath))
			{
				return JsonSerializer.Deserialize<Prefs>(File.ReadAllText(PrefsPath)) ?? new Prefs();
			}
		}
		catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
		{
			StudioLog.Warn(Part, "stage choices not read, defaults used: " + ex.Message);
		}
		return new Prefs();
	}

	private static void Save(Action<Prefs> change)
	{
		_prefs ??= Load();
		change(_prefs);
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(PrefsPath)!);
			string tmp = PrefsPath + ".tmp";
			File.WriteAllText(tmp, JsonSerializer.Serialize(_prefs));
			File.Move(tmp, PrefsPath, overwrite: true);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			StudioLog.Warn(Part, "stage choices not saved: " + ex.Message);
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
			StudioLog.Error(Part, "stage " + what + " failed", ex);
		}
	}
}
