// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using NCWE.Core;
using NCWE.Core.MeshEditing;
using NCWE.Studio.Session;
using Windows.System;

namespace NCWE.Studio.UvEditor;

public enum UvBackground { Material, Checker, Image, None }
public enum UvStretchView { Off, Area, Angle }

// The UV editor, beside the 3D view, in the manner of Blender's (UV Editing workspace): the UVs of
// the mesh being edited over its texture (or a checker, or a picture of yours), selected by UV
// vertex, edge, face or island; moved, turned and scaled with G, R, S (X or Y to keep to one
// axis, a number typed for an exact value, Ctrl in steps); unwrapped, projected, packed, welded,
// stitched, aligned and relaxed from its menus. Every change is one undo step of the mesh edit,
// and a drag shows on the mesh in the 3D view while it lasts.
public sealed partial class UvEditorPane : Grid
{
    internal Func<StudioSession?>? Session { get; set; }
    internal Action? Closed { get; set; }
    // Asks the window for a picture file (the Image background).
    internal Func<Task<string?>>? PickImage { get; set; }

    private readonly Image _image = new() { Stretch = Stretch.None, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly Border _surface = new() { Background = new SolidColorBrush(Colors.Transparent) };
    private readonly Grid _view = new() { Background = new SolidColorBrush(ColorHelper.FromArgb(255, 0x1b, 0x1c, 0x20)) };
    private readonly TextBlock _title = new() { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _status = new() { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Opacity = .85 };
    private readonly TextBlock _modalText = new() { FontSize = 12, Margin = new Thickness(8, 6, 8, 6), Foreground = new SolidColorBrush(Colors.White) };
    private readonly Border _modalBadge;
    private readonly ToggleButton[] _modes = new ToggleButton[4];
    private readonly ToggleButton _sync = new();
    private readonly ComboBox _pivot = new(), _channel = new(), _background = new(), _stretch = new(), _textureSize = new(), _material = new();
    private string _materialsShown = "";
    private readonly NumberBox _centerU = new(), _centerV = new(), _density = new();
    private WriteableBitmap? _bitmap;
    private readonly UvRaster _raster = new();
    private float _scale = 300;           // pixels per UV unit
    private Vector2 _origin = new(40, 40); // pixel of UV (0, 0)
    private bool _framed, _syncing;
    private long _drawnVersion = -1;
    private bool _redrawQueued;
    private object? _drawnMap;
    private UvBackground _backgroundMode = UvBackground.Material;
    private UvStretchView _stretchMode = UvStretchView.Off;
    private SurfaceTexture? _image2;
    private string? _imagePath;

    // Pointer state.
    private enum Drag { None, Box, Pan, Tweak }
    private Drag _drag;
    private Vector2 _pressAt, _pointer;
    private bool _pressShift, _pressCtrl;
    // Modal transform (G, R, S).
    private enum Modal { None, Grab, Rotate, Scale }
    private Modal _modal;
    private int _axis;            // 0 free, 1 U only, 2 V only
    private string _typed = "";
    private Vector2 _modalStart, _modalPivot;
    private List<int> _modalCorners = [];
    private Vector2[] _modalBase = [];
    private Vector2[] _modalResult = [];
    private bool _modalFromDrag;

    public bool IsOpen => Visibility == Visibility.Visible;

    public UvEditorPane()
    {
        Background = (Brush)Application.Current.Resources["SidebarBackgroundBrush"];
        RowDefinitions.Add(new() { Height = GridLength.Auto }); RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) }); RowDefinitions.Add(new() { Height = GridLength.Auto });
        IsTabStop = true; UseSystemFocusVisuals = false;

        // Title row.
        var head = new Grid { Padding = new Thickness(10, 6, 6, 4), ColumnSpacing = 8 };
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new()); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        head.Children.Add(new FontIcon { Glyph = "", FontSize = 14 });
        Grid.SetColumn(_title, 1); head.Children.Add(_title);
        var close = new Button { Content = new FontIcon { Glyph = "", FontSize = 11 }, Padding = new Thickness(6, 4, 6, 4), Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0) };
        ToolTipService.SetToolTip(close, Loc.T("Close the UV editor"));
        close.Click += (_, _) => Closed?.Invoke();
        Grid.SetColumn(close, 2); head.Children.Add(close);
        Children.Add(head);

        // Menus and modes.
        var bar = new StackPanel { Orientation = Orientation.Vertical, Spacing = 4, Padding = new Thickness(8, 0, 8, 6) };
        var menus = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        menus.Children.Add(MenuButton(Loc.T("View"), ViewMenu));
        menus.Children.Add(MenuButton(Loc.T("Select"), SelectMenu));
        menus.Children.Add(MenuButton(Loc.T("UV"), UvMenu));
        menus.Children.Add(MenuButton(Loc.T("Island"), IslandMenu));
        menus.Children.Add(new Border { Width = 8 });
        string[] glyphs = ["", "", "", ""];
        string[] tips = ["UV vertices (1)", "UV edges (2)", "Faces (3)", "Islands (4)"];
        for (int i = 0; i < 4; i++)
        {
            int mode = i;
            var t = _modes[i] = new ToggleButton { Content = new FontIcon { Glyph = glyphs[i], FontSize = 13 }, Padding = new Thickness(7, 4, 7, 4), MinWidth = 0 };
            ToolTipService.SetToolTip(t, Loc.T(tips[i]));
            t.Click += (_, _) => SetMode((UvSelectMode)mode);
            menus.Children.Add(t);
        }
        _sync.Content = new FontIcon { Glyph = "", FontSize = 13 }; _sync.Padding = new Thickness(7, 4, 7, 4); _sync.MinWidth = 0; _sync.Margin = new Thickness(6, 0, 0, 0);
        ToolTipService.SetToolTip(_sync, Loc.T("Sync selection: the UV editor shows every face and its face selection is the 3D view's"));
        _sync.Click += (_, _) => { if (Session?.Invoke() is { } s) { s.UvSync = _sync.IsChecked == true; Redraw(true); } };
        menus.Children.Add(_sync);
        bar.Children.Add(menus);
        var quick = new Grid { ColumnSpacing = 4 };
        for (int i = 0; i < 3; i++) quick.ColumnDefinitions.Add(new());
        void Quick(string label, int column, Action run)
        {
            var button = new Button { Content = Loc.T(label), HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(5, 4, 5, 4) };
            button.Click += (_, _) => run(); Grid.SetColumn(button, column); quick.Children.Add(button);
        }
        Quick("Fit to texture", 0, FitTexture);
        Quick("Cube projection", 1, CubeFit);
        Quick("Unwrap", 2, Unwrap);
        bar.Children.Add(quick);
        // The material whose UVs are shown (a mesh with several: one at a time, as Blender's
        // Material ▸ Select), its texture under them.
        _material.HorizontalAlignment = HorizontalAlignment.Stretch;
        ToolTipService.SetToolTip(_material, Loc.T("The material whose UVs are shown and edited: each material of the mesh has its own texture, so its UVs are laid out over that one (all materials: every face, over the biggest one's texture)"));
        _material.SelectionChanged += (_, _) =>
        {
            if (_syncing || Session?.Invoke() is not { } s || _material.SelectedItem is not ComboBoxItem item) return;
            s.UvMaterial = item.Tag as string; _framed = false; Redraw(true);
        };
        bar.Children.Add(_material);
        var options = new Grid { ColumnSpacing = 4 };
        foreach (var w in new[] { 1.4, .8, 1.1, .8 }) options.ColumnDefinitions.Add(new() { Width = new GridLength(w, GridUnitType.Star) });
        Choice(_pivot, options, 0, "Pivot", [("Bounding box", UvPivot.BoundingBox), ("Median", UvPivot.Median), ("2D cursor", UvPivot.Cursor), ("Individual", UvPivot.Individual)],
            v => { if (Session?.Invoke() is { } s) s.UvPivot = v; });
        Choice(_channel, options, 1, "UV set", [("UV 0", 0), ("UV 1", 1)], v => { if (Session?.Invoke() is { } s) { s.UvChannel = v; _framed = false; Redraw(true); } });
        Choice(_background, options, 2, "Background", [("Material", UvBackground.Material), ("Checker", UvBackground.Checker), ("Image…", UvBackground.Image), ("None", UvBackground.None)], v => _ = SetBackground(v));
        Choice(_stretch, options, 3, "Stretch", [("Off", UvStretchView.Off), ("Area", UvStretchView.Area), ("Angle", UvStretchView.Angle)], v => { _stretchMode = v; Redraw(true); });
        ToolTipService.SetToolTip(_pivot, Loc.T("What G, R, S turn and scale around: the selection's bounding box centre, its median point, the 2D cursor (Shift right click) or each island's own centre"));
        ToolTipService.SetToolTip(_channel, Loc.T("UV 0 places the textures; UV 1 is the second set some materials read (masks, details)"));
        ToolTipService.SetToolTip(_background, Loc.T("Under the UVs: the mesh's material (a multilayered one shows its layers' mask), a checker, a picture of yours or nothing"));
        ToolTipService.SetToolTip(_stretch, Loc.T("Colours each face by how much its texture is distorted: blue none, red a lot (area: its size against the mesh's average; angle: its shape)"));
        bar.Children.Add(options);
        SetRow(bar, 1); Children.Add(bar);

        // The view.
        _view.Children.Add(_image);
        _view.Children.Add(_surface);
        _modalBadge = new Border { Child = _modalText, Background = new SolidColorBrush(ColorHelper.FromArgb(200, 20, 20, 24)), CornerRadius = new CornerRadius(4), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8), Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        _view.Children.Add(_modalBadge);
        SetRow(_view, 2); Children.Add(_view);
        _view.SizeChanged += (_, _) => Redraw(true);
        _surface.PointerPressed += OnPressed;
        _surface.PointerMoved += OnMoved;
        _surface.PointerReleased += OnReleased;
        _surface.PointerWheelChanged += OnWheel;
        _surface.PointerCaptureLost += (_, _) => { if (_drag != Drag.None && _modal == Modal.None) { _drag = Drag.None; Redraw(true); } };
        PreviewKeyDown += OnKey;

        // Footer: numbers and help.
        var foot = new StackPanel { Spacing = 6, Padding = new Thickness(8, 6, 8, 8) };
        var numbers = new Grid { ColumnSpacing = 6 };
        foreach (var w in new[] { 1.0, 1.0, 1.2, 1.0 }) numbers.ColumnDefinitions.Add(new() { Width = new GridLength(w, GridUnitType.Star) });
        Number(_centerU, numbers, 0, "U", "The selection's centre along U: type a value to move it there");
        Number(_centerV, numbers, 1, "V", "The selection's centre along V: type a value to move it there");
        Number(_density, numbers, 2, "px / m", "Texel density: pixels of the texture per metre of surface. Type a value to scale the selected islands to it");
        _textureSize.Header = Loc.T("Texture"); _textureSize.HorizontalAlignment = HorizontalAlignment.Stretch;
        foreach (int size in new[] { 256, 512, 1024, 2048, 4096 }) _textureSize.Items.Add(new ComboBoxItem { Content = size.ToString(System.Globalization.CultureInfo.InvariantCulture), Tag = size });
        _textureSize.SelectedIndex = 2;
        ToolTipService.SetToolTip(_textureSize, Loc.T("The texture's size in pixels: for the texel density and for snapping to pixels"));
        _textureSize.SelectionChanged += (_, _) => Redraw(true);
        Grid.SetColumn(_textureSize, 3); numbers.Children.Add(_textureSize);
        foot.Children.Add(numbers);
        foot.Children.Add(_status);
        SetRow(foot, 3); Children.Add(foot);
        _centerU.ValueChanged += (_, e) => { if (!_syncing && !double.IsNaN(e.NewValue)) MoveCenterTo(u: (float)e.NewValue); };
        _centerV.ValueChanged += (_, e) => { if (!_syncing && !double.IsNaN(e.NewValue)) MoveCenterTo(v: (float)e.NewValue); };
        _density.ValueChanged += (_, e) => { if (!_syncing && !double.IsNaN(e.NewValue) && e.NewValue > 0) SetDensity((float)e.NewValue); };
    }

    // --- Building blocks ----------------------------------------------------------------------------------

    private static Button MenuButton(string text, Action<MenuFlyout> fill)
    {
        var button = new Button { Content = new TextBlock { Text = text, FontSize = 12 }, Padding = new Thickness(9, 4, 9, 4), Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0) };
        var flyout = new MenuFlyout();
        flyout.Opening += (_, _) => { flyout.Items.Clear(); fill(flyout); };
        button.Flyout = flyout;
        return button;
    }

    private static MenuFlyoutItem Item(string text, string glyph, Action run, string keys = "")
    {
        var item = new MenuFlyoutItem { Text = Loc.T(text), Icon = new FontIcon { Glyph = glyph } };
        if (keys.Length > 0) item.KeyboardAcceleratorTextOverride = keys;
        item.Click += (_, _) => run();
        return item;
    }

    private void Choice<T>(ComboBox box, Grid grid, int column, string header, (string Label, T Value)[] options, Action<T> chosen)
    {
        box.Header = Loc.T(header); box.HorizontalAlignment = HorizontalAlignment.Stretch;
        foreach (var (label, value) in options) box.Items.Add(new ComboBoxItem { Content = Loc.T(label), Tag = value });
        box.SelectedIndex = 0;
        box.SelectionChanged += (_, _) => { if (!_syncing && box.SelectedItem is ComboBoxItem { Tag: T value }) chosen(value); };
        Grid.SetColumn(box, column); grid.Children.Add(box);
    }

    private static void Number(NumberBox box, Grid grid, int column, string header, string tip)
    {
        box.Header = Loc.T(header); box.SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden; box.HorizontalAlignment = HorizontalAlignment.Stretch;
        ToolTipService.SetToolTip(box, Loc.T(tip));
        Grid.SetColumn(box, column); grid.Children.Add(box);
    }

    // --- Opening, refreshing --------------------------------------------------------------------------------

    public void Open() { Visibility = Visibility.Visible; _framed = false; Redraw(true); Focus(FocusState.Programmatic); }
    public void Close() { CancelModal(); Visibility = Visibility.Collapsed; }

    // From the window's interface refresh: redrawn when the mesh, the faces or the selection changed.
    public void Refresh()
    {
        if (!IsOpen || Session?.Invoke() is not { } s) return;
        // The 3D view's hover and edit-mode changes (MeshEditVersion) do not redraw: only what the
        // picture shows (the map, the UV selection and preview).
        if (s.UvVersion == _drawnVersion && ReferenceEquals(s.UvMap, _drawnMap) && _drawnMaterials == s.Document.Project.Changes.Materials && _drawnAdded == s.Document.Project.Changes.Added) return;
        _drawnMaterials = s.Document.Project.Changes.Materials; _drawnAdded = s.Document.Project.Changes.Added;
        Redraw(false);
    }

    private void SetMode(UvSelectMode mode)
    {
        if (Session?.Invoke() is not { } s) return;
        s.UvSelectMode = mode;
        // Face and island modes keep whole faces, islands whole islands.
        if (s.UvMap is { } map && s.UvSelected.Count > 0)
        {
            if (mode == UvSelectMode.Face) s.UvSelect(UvTools.Corners(s.UvTargetFaces(map).Where(f => s.UvSelected.Contains(f * 3) && s.UvSelected.Contains(f * 3 + 1) && s.UvSelected.Contains(f * 3 + 2))));
            else if (mode == UvSelectMode.Island) s.UvSelect(UvTools.Corners(map.IslandFaces(UvMap.FacesOfCorners(s.UvSelected))));
        }
        s.UvTouch(); Redraw(true);
    }

    private async Task SetBackground(UvBackground mode)
    {
        if (mode == UvBackground.Image)
        {
            string? path = PickImage is { } pick ? await pick() : null;
            if (path is null) { _syncing = true; _background.SelectedIndex = (int)_backgroundMode; _syncing = false; return; }
            try { _image2 = await LoadImage(path); _imagePath = path; }
            catch (Exception ex) { if (Session?.Invoke() is { } s) s.Error = Loc.F("The picture could not be read: {0}", ex.Message); return; }
        }
        _backgroundMode = mode; Redraw(true);
    }

    // A picture file decoded to RGBA (the background of an Image).
    internal static async Task<SurfaceTexture> LoadImage(string path)
    {
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
        using var stream = await file.OpenAsync(Windows.Storage.FileAccessMode.Read);
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
        var frame = await decoder.GetPixelDataAsync(Windows.Graphics.Imaging.BitmapPixelFormat.Rgba8, Windows.Graphics.Imaging.BitmapAlphaMode.Straight,
            new Windows.Graphics.Imaging.BitmapTransform { ScaledWidth = Math.Min(decoder.PixelWidth, 2048), ScaledHeight = Math.Min(decoder.PixelHeight, 2048) },
            Windows.Graphics.Imaging.ExifOrientationMode.RespectExifOrientation, Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage);
        return new SurfaceTexture(path, (int)Math.Min(decoder.PixelWidth, 2048), (int)Math.Min(decoder.PixelHeight, 2048), frame.DetachPixelData());
    }

    internal void SetBackgroundImage(SurfaceTexture texture) { _image2 = texture; _backgroundMode = UvBackground.Image; _syncing = true; _background.SelectedIndex = 2; _syncing = false; Redraw(true); }
    internal void SetBackgroundMode(UvBackground mode) { _backgroundMode = mode; _syncing = true; _background.SelectedIndex = (int)mode; _syncing = false; Redraw(true); }
    internal void SetStretchMode(UvStretchView mode) { _stretchMode = mode; _syncing = true; _stretch.SelectedIndex = (int)mode; _syncing = false; Redraw(true); }
    internal int TextureSize => _textureSize.SelectedItem is ComboBoxItem { Tag: int size } ? size : 1024;
    internal void SetTextureSize(int size) { for (int i = 0; i < _textureSize.Items.Count; i++) if (_textureSize.Items[i] is ComboBoxItem { Tag: int s } && s == size) _textureSize.SelectedIndex = i; }

    // --- The view: UV <-> pixels ------------------------------------------------------------------------------

    private Vector2 ToScreen(Vector2 uv) => _origin + uv * _scale;
    private Vector2 ToUv(Vector2 screen) => (screen - _origin) / _scale;

    public void FrameAll(bool selected = false)
    {
        if (Session?.Invoke() is not { } s || s.UvMap is not { } map) return;
        var uv = s.UvPreview ?? map.Uv;
        IEnumerable<int> corners = selected && s.UvSelected.Count > 0 ? s.UvSelected : Enumerable.Range(0, map.CornerCount);
        // Everything frames the texture square too; the selection only itself.
        var b = selected && s.UvSelected.Count > 0 ? UvMap.Bounds(corners.Select(c => uv[c])) : UvMap.Bounds(corners.Select(c => uv[c]).Append(Vector2.Zero).Append(Vector2.One));
        var size = Vector2.Max(b.Max - b.Min, new Vector2(1e-3f));
        float w = (float)Math.Max(50, _view.ActualWidth), h = (float)Math.Max(50, _view.ActualHeight);
        _scale = MathF.Min((w - 40) / size.X, (h - 40) / size.Y);
        _scale = Math.Clamp(_scale, 2, 1e6f);
        _origin = new Vector2(w, h) / 2 - (b.Min + b.Max) / 2 * _scale;
        _framed = true; Redraw(true);
    }

    // --- Drawing -------------------------------------------------------------------------------------------------

    private static readonly Vector4 Edge = new(.85f, .87f, .9f, .55f), EdgeSelected = new(1f, .6f, .15f, 1), Seam = new(1f, .25f, .25f, 1), VertexColor = new(.9f, .92f, .95f, .9f),
        FaceSelected = new(1f, .55f, .1f, .22f), Pin = new(1f, .2f, .2f, 1), Grid1 = new(.95f, .95f, .95f, .35f), Grid8 = new(.95f, .95f, .95f, .08f), Hover = new(1f, 1f, 1f, .5f);

    private int _hoverFace = -1;

    // The material list follows the edited mesh (rebuilt when its materials change).
    private void SyncMaterials(StudioSession? s)
    {
        var materials = s?.UvMaterials() ?? [];
        string shown = s?.MeshEditId + "|" + string.Join("|", materials.Select(m => m.Name + ":" + m.Faces)) + "|" + s?.UvMaterial;
        if (shown == _materialsShown) return;
        _materialsShown = shown;
        _syncing = true;
        _material.Items.Clear();
        _material.Items.Add(new ComboBoxItem { Content = Loc.F("All materials ({0})", materials.Count), Tag = null });
        foreach (var m in materials) _material.Items.Add(new ComboBoxItem { Content = Loc.F("{0} · {1} faces", MaterialNames.UvLabel(m.Name, s), m.Faces), Tag = m.Name });
        int at = s?.UvMaterial is { } name ? materials.ToList().FindIndex(m => m.Name == name) + 1 : 0;
        _material.SelectedIndex = Math.Max(0, at);
        _material.Visibility = materials.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _syncing = false;
    }

    // Pointer moves come faster than a picture is drawn: one redraw after the moves queued so far.
    private void RequestRedraw()
    {
        if (_redrawQueued) return;
        _redrawQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { _redrawQueued = false; Redraw(true); });
    }

    public void Redraw(bool force)
    {
        if (!IsOpen) return;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        try { DrawNow(); }
        finally { FrameProfile.Record("uv.redraw", System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds); }
    }

    // What a map's drawing needs, worked out once per map: each UV edge once (two faces sharing it
    // drew it twice), seam flags, one corner per UV vertex, pins.
    private sealed class MapDrawing
    {
        public required UvMap Map;
        public required int[] EdgeA, EdgeB;
        public required bool[] EdgeSeam;
        public required int[] VertexCorner;
        public required bool[] Pinned;
    }
    private MapDrawing? _drawing;

    private MapDrawing DrawingOf(UvMap map)
    {
        if (_drawing is { } known && ReferenceEquals(known.Map, map)) return known;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        try { return _drawing = PrepareDrawing(map); }
        finally { FrameProfile.Record("uv.prepare", System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds); }
    }

    private static MapDrawing PrepareDrawing(UvMap map)
    {
        var seen = new HashSet<long>(map.CornerCount, MixedKeys.Instance);
        List<int> a = new(map.CornerCount), b = new(map.CornerCount); var seam = new List<bool>(map.CornerCount);
        for (int f = 0; f < map.FaceCount; f++)
            for (int k = 0; k < 3; k++)
            {
                int c0 = f * 3 + k, c1 = f * 3 + (k + 1) % 3;
                int v0 = map.UvVertex[c0], v1 = map.UvVertex[c1];
                if (!seen.Add(((long)Math.Min(v0, v1) << 32) | (uint)Math.Max(v0, v1))) continue;
                a.Add(c0); b.Add(c1); seam.Add(map.IsSeam(c0, c1));
            }
        var vertexCorner = new int[map.UvVertexCount]; Array.Fill(vertexCorner, -1);
        for (int c = 0; c < map.CornerCount; c++) if (vertexCorner[map.UvVertex[c]] < 0) vertexCorner[map.UvVertex[c]] = c;
        var pinned = new bool[map.CornerCount];
        if (map.Pins.Count > 0) for (int c = 0; c < map.CornerCount; c++) pinned[c] = map.IsPinned(c);
        return new MapDrawing { Map = map, EdgeA = [.. a], EdgeB = [.. b], EdgeSeam = [.. seam], VertexCorner = vertexCorner, Pinned = pinned };
    }

    // Stretch colours per face, kept while the UVs drawn are the same.
    private (Vector2[] Uv, UvStretchView Mode, Vector4[] Colors)? _stretchColors;

    private void DrawNow()
    {
        var s = Session?.Invoke();
        int w = (int)Math.Max(1, _view.ActualWidth), h = (int)Math.Max(1, _view.ActualHeight);
        double dpi = XamlRoot?.RasterizationScale ?? 1;
        int pw = (int)(w * dpi), ph = (int)(h * dpi);
        if (pw < 4 || ph < 4) return;
        _raster.Resize(pw, ph);
        var map = s?.UvMap;
        _title.Text = s is null || !s.MeshEditing ? Loc.T("UV editor") : Loc.F("UV editor · {0}", s.Document.TryGetObject(s.MeshEditId!)?.Name ?? "");
        SyncMaterials(s);
        if (map is not null && !_framed) { FrameAll(); return; }
        var uv = s?.UvPreview ?? map?.Uv;
        float k = (float)dpi;
        // Pixels of the bitmap are dpi times the view's: the view's mapping, scaled.
        Vector2 Px(Vector2 p) => (_origin + p * _scale) * k;
        // Background: the texture of the part under most of the faces shown (the next part when that
        // one has none: a glass pane without a picture).
        SurfaceTexture? texture = null;
        if (s is not null && map is not null && _backgroundMode == UvBackground.Material && map.FaceCount > 0)
        {
            bool loading = false;
            foreach (var group in map.Faces.GroupBy(f => f.Part).OrderByDescending(g => g.Count()))
            {
                texture = s.UvTexture(group.Key, out bool reading);
                loading |= reading;
                if (texture is not null || reading) break;
            }
            if (loading) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () => { await Task.Delay(400); Redraw(true); });
        }
        else if (_backgroundMode == UvBackground.Image) texture = _image2;

        // Per face and per edge, what to draw (worked out before the bands, read by all of them).
        int selectedFaces = 0;
        MapDrawing? drawing = null;
        bool[]? selected = null;
        Vector2[]? screen = null;
        Vector4[]? stretch = null;
        var mode = s?.UvSelectMode ?? UvSelectMode.Vertex;
        bool faceMode = mode is UvSelectMode.Face or UvSelectMode.Island;
        if (s is not null && map is not null && uv is not null)
        {
            drawing = DrawingOf(map);
            if (_selectedFlags.Length < map.CornerCount) _selectedFlags = new bool[map.CornerCount + map.CornerCount / 4];
            else Array.Clear(_selectedFlags, 0, map.CornerCount);
            selected = _selectedFlags;
            foreach (int c in s.UvSelected) if (c < map.CornerCount) selected[c] = true;
            if (_screen.Length < map.CornerCount) _screen = new Vector2[map.CornerCount + map.CornerCount / 4];
            screen = _screen;
            var origin = _origin * k; float scale = _scale * k;
            for (int c = 0; c < map.CornerCount; c++) screen[c] = origin + uv[c] * scale;
            for (int f = 0; f < map.FaceCount; f++) if (selected[f * 3] && selected[f * 3 + 1] && selected[f * 3 + 2]) selectedFaces++;
            if (_stretchMode != UvStretchView.Off)
            {
                if (_stretchColors is { } known && ReferenceEquals(known.Uv, uv) && known.Mode == _stretchMode) stretch = known.Colors;
                else
                {
                    float density = map.Density(Enumerable.Range(0, map.FaceCount), uv);
                    stretch = new Vector4[map.FaceCount];
                    for (int f = 0; f < map.FaceCount; f++)
                    {
                        var (area, angle) = map.Stretch(f, density, uv);
                        float t = _stretchMode == UvStretchView.Area ? area : angle;
                        stretch[f] = new Vector4(MathF.Min(1, t * 2), MathF.Min(1, 2 - t * 2) * .55f + .2f, 1 - t, .45f);
                    }
                    _stretchColors = (uv, _stretchMode, stretch);
                }
            }
        }
        // Dense meshes far out: a vertex dot per UV vertex would cover the picture. Dots show when the
        // UV vertices are a few pixels apart on average (selected and pinned ones always).
        bool dots = drawing is not null && mode is UvSelectMode.Vertex or UvSelectMode.Edge
            && map!.UvVertexCount * 16f < (float)pw * ph;
        var lo = ToUv(Vector2.Zero); var hi = ToUv(new Vector2(w, h));
        bool fine = _scale / 8 > 12;
        var bgScale = new Vector2(1 / (_scale * k)); var bgOffset = -_origin / _scale;
        bool checker = _backgroundMode == UvBackground.Checker, none = _backgroundMode == UvBackground.None;
        int hover = _hoverFace;

        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        // Bands of rows, one per worker: each draws everything that crosses its rows.
        // Many thin bands (dealt out to the workers as they come free: the UVs crowd into a few of them),
        // and per band the edges, faces and vertices crossing it, sorted out once (a counting sort):
        // a band never looks at what lies elsewhere.
        int bands = drawing is null || map!.FaceCount < 3000 ? 1 : Math.Clamp(ph / 12, 8, 96);
        if (BenchBands > 0) bands = BenchBands;
        int rowsPer = (ph + bands - 1) / bands;
        bool drawFaces = stretch is not null || faceMode;
        int[]? edgeStart = null, edgeList = null, faceStart = null, faceList = null, vertexStart = null, vertexList = null;
        if (drawing is not null && screen is not null && selected is not null)
        {
            var flags = selected;
            (int, int) Span(float min, float max) => (Math.Clamp((int)MathF.Floor((min - 4) / rowsPer), 0, bands - 1), Math.Clamp((int)MathF.Floor((max + 4) / rowsPer), 0, bands - 1));
            bool Off(float min, float max) => max < -4 || min > ph + 4;
            _edgeBuckets.Fill(drawing.EdgeA.Length, bands, e =>
            {
                float a = screen[drawing.EdgeA[e]].Y, b = screen[drawing.EdgeB[e]].Y;
                float min = MathF.Min(a, b), max = MathF.Max(a, b);
                return Off(min, max) || !float.IsFinite(min + max) ? (1, 0) : Span(min, max);
            });
            (edgeStart, edgeList) = (_edgeBuckets.Start, _edgeBuckets.List);
            if (drawFaces)
            {
                // Only the faces that show something: stretch colours, or (face modes) the selected
                // and the hovered ones.
                _faceBuckets.Fill(drawing.Map.FaceCount, bands, f =>
                {
                    if (stretch is null && !(flags[f * 3] && flags[f * 3 + 1] && flags[f * 3 + 2]) && f != hover) return (1, 0);
                    float a = screen[f * 3].Y, b = screen[f * 3 + 1].Y, c = screen[f * 3 + 2].Y;
                    float min = MathF.Min(a, MathF.Min(b, c)), max = MathF.Max(a, MathF.Max(b, c));
                    return Off(min, max) || !float.IsFinite(min + max) ? (1, 0) : Span(min, max);
                });
                (faceStart, faceList) = (_faceBuckets.Start, _faceBuckets.List);
            }
            // Only the vertices drawn: all in vertex and edge modes when not too dense, else the
            // selected and pinned ones.
            bool vertexModes = mode is UvSelectMode.Vertex or UvSelectMode.Edge;
            _vertexBuckets.Fill(drawing.VertexCorner.Length, bands, v =>
            {
                int c = drawing.VertexCorner[v];
                if (c < 0 || !(drawing.Pinned[c] || vertexModes && (dots || flags[c]))) return (1, 0);
                float y = screen[c].Y;
                return Off(y, y) || !float.IsFinite(y) ? (1, 0) : Span(y, y);
            });
            (vertexStart, vertexList) = (_vertexBuckets.Start, _vertexBuckets.List);
        }
        float dotSmall = 1.6f * k, dotSelected = 2.6f * k, dotPin = 3.5f * k;
        UiParallel.For(bands, i =>
        {
            var band = _raster.Rows(i * rowsPer, (i + 1) * rowsPer);
            if (band.Y0 >= band.Y1) return;
            if (none) FillBand(band, new(.11f, .115f, .13f, 1));
            else _raster.Background(band, bgScale, bgOffset, texture, checker, .45f);
            // Grid: the square's lines and, close enough, eighths.
            for (float x = MathF.Floor(lo.X * 8) / 8; x <= hi.X; x += .125f)
            {
                bool unit = MathF.Abs(x - MathF.Round(x)) < 1e-4f;
                if (unit || fine) band.Line(Px(new(x, lo.Y)), Px(new(x, hi.Y)), unit ? Grid1 : Grid8);
                if (hi.X - lo.X > 400) break;
            }
            for (float y = MathF.Floor(lo.Y * 8) / 8; y <= hi.Y; y += .125f)
            {
                bool unit = MathF.Abs(y - MathF.Round(y)) < 1e-4f;
                if (unit || fine) band.Line(Px(new(lo.X, y)), Px(new(hi.X, y)), unit ? Grid1 : Grid8);
                if (hi.Y - lo.Y > 400) break;
            }
            if (drawing is null || screen is null || selected is null) return;
            // Faces: stretch colours, then the selection and the hovered one.
            if (faceStart is not null)
                for (int j = faceStart[i]; j < faceStart[i + 1]; j++)
                {
                    int f = faceList![j];
                    Vector2 a = screen[f * 3], b = screen[f * 3 + 1], c = screen[f * 3 + 2];
                    if (stretch is not null) band.Triangle(a, b, c, stretch[f]);
                    if (!faceMode) continue;
                    if (selected[f * 3] && selected[f * 3 + 1] && selected[f * 3 + 2]) band.Triangle(a, b, c, FaceSelected);
                    if (f == hover) band.Triangle(a, b, c, Hover with { W = .12f });
                }
            // Edges, each once: seams red, selected orange.
            for (int j = edgeStart![i]; j < edgeStart[i + 1]; j++)
            {
                int e = edgeList![j];
                int c0 = drawing.EdgeA[e], c1 = drawing.EdgeB[e];
                bool on = selected[c0] && selected[c1];
                if (drawing.EdgeSeam[e]) band.ThickLine(screen[c0], screen[c1], on ? EdgeSelected : Seam, 2);
                else band.Line(screen[c0], screen[c1], on ? EdgeSelected : Edge);
            }
            // Vertices: in vertex and edge modes; pins always.
            for (int j = vertexStart![i]; j < vertexStart[i + 1]; j++)
            {
                int c = drawing.VertexCorner[vertexList![j]];
                var p = screen[c];
                if (drawing.Pinned[c]) { band.Dot(p, dotPin, Pin); continue; }
                if (mode is not (UvSelectMode.Vertex or UvSelectMode.Edge)) continue;
                if (selected[c]) band.Dot(p, dots ? dotSelected : dotSmall, EdgeSelected);
                else if (dots) band.Dot(p, dotSmall, VertexColor);
            }
        }, bands);
        long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
        FrameProfile.Record("uv.bands", System.Diagnostics.Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds);

        var all = _raster.All;
        if (s is not null && map is not null && uv is not null)
        {
            // The 2D cursor.
            var cursor = Px(s.UvCursor); float r = 7 * k;
            for (int i = 0; i < 16; i++)
            {
                float a0 = i * MathF.Tau / 16, a1 = (i + 1) * MathF.Tau / 16;
                all.Line(cursor + new Vector2(MathF.Cos(a0), MathF.Sin(a0)) * r, cursor + new Vector2(MathF.Cos(a1), MathF.Sin(a1)) * r, i % 2 == 0 ? new Vector4(1, .25f, .25f, 1) : new Vector4(1, 1, 1, 1));
            }
            all.Line(cursor - new Vector2(r * 1.6f, 0), cursor - new Vector2(r * .5f, 0), new(1, 1, 1, .9f)); all.Line(cursor + new Vector2(r * .5f, 0), cursor + new Vector2(r * 1.6f, 0), new(1, 1, 1, .9f));
            all.Line(cursor - new Vector2(0, r * 1.6f), cursor - new Vector2(0, r * .5f), new(1, 1, 1, .9f)); all.Line(cursor + new Vector2(0, r * .5f), cursor + new Vector2(0, r * 1.6f), new(1, 1, 1, .9f));
            _drawnVersion = s.UvVersion; _drawnMap = map;
        }
        if (_drag == Drag.Box) all.Rectangle(_pressAt * k, _pointer * k, new(1, 1, 1, .9f), new(1, 1, 1, .07f));
        if (_bitmap is null || _bitmap.PixelWidth != pw || _bitmap.PixelHeight != ph)
        {
            _bitmap = new WriteableBitmap(pw, ph);
            _image.Source = _bitmap; _image.Width = w; _image.Height = h;
        }
        using (var stream = _bitmap.PixelBuffer.AsStream()) stream.Write(_raster.Pixels, 0, _raster.Pixels.Length);
        _bitmap.Invalidate();
        long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
        FrameProfile.Record("uv.blit", System.Diagnostics.Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds);
        UpdateStatus(s, map, uv, selectedFaces);
        FrameProfile.Record("uv.status", System.Diagnostics.Stopwatch.GetElapsedTime(t2).TotalMilliseconds);
    }

    // Items sorted into bands by the range of bands each one crosses (first > last: none): Start[b] to
    // Start[b + 1] in List are band b's. The arrays stay from one picture to the next (a dense mesh's
    // are megabytes: made anew each time, they brought blocking collections), and the sorting runs on
    // several threads, each over a run of items, keeping the items' order within a band.
    private sealed class Buckets
    {
        public int[] Start = [], List = [], First = [], Last = [], Counts = [];

        public void Fill(int count, int bands, Func<int, (int First, int Last)> span)
        {
            int chunks = count < 20_000 ? 1 : Math.Min(16, Environment.ProcessorCount);
            int per = (count + chunks - 1) / Math.Max(1, chunks);
            if (First.Length < count) { First = new int[count + count / 4]; Last = new int[First.Length]; }
            if (Counts.Length < chunks * bands) Counts = new int[chunks * bands];
            else Array.Clear(Counts, 0, chunks * bands);
            if (Start.Length < bands + 1) Start = new int[bands + 1];
            var first = First; var last = Last; var counts = Counts;
            UiParallel.For(chunks, chunk =>
            {
                int row = chunk * bands;
                for (int i = chunk * per, end = Math.Min(count, (chunk + 1) * per); i < end; i++)
                {
                    var (f, l) = span(i);
                    first[i] = f; last[i] = l;
                    for (int b = f; b <= l; b++) counts[row + b]++;
                }
            });
            // Offsets: band by band, chunk by chunk.
            int total = 0;
            for (int b = 0; b < bands; b++)
            {
                Start[b] = total;
                for (int chunk = 0; chunk < chunks; chunk++) { int n = counts[chunk * bands + b]; counts[chunk * bands + b] = total; total += n; }
            }
            Start[bands] = total;
            if (List.Length < total) List = new int[total + total / 4];
            var list = List;
            UiParallel.For(chunks, chunk =>
            {
                int row = chunk * bands;
                for (int i = chunk * per, end = Math.Min(count, (chunk + 1) * per); i < end; i++)
                    for (int b = first[i]; b <= last[i]; b++) list[counts[row + b]++] = i;
            });
        }
    }
    private readonly Buckets _edgeBuckets = new(), _faceBuckets = new(), _vertexBuckets = new();
    private Vector2[] _screen = [];
    private bool[] _selectedFlags = [];

    private void FillBand(UvRaster.Band band, Vector4 color)
    {
        byte b = (byte)(color.Z * 255), g = (byte)(color.Y * 255), r = (byte)(color.X * 255);
        var pixels = _raster.Pixels;
        for (int i = band.Y0 * _raster.Width * 4; i < band.Y1 * _raster.Width * 4; i += 4) { pixels[i] = b; pixels[i + 1] = g; pixels[i + 2] = r; pixels[i + 3] = 255; }
    }

    // The footer: the selection's centre and texel density (worked out again only when the UVs or
    // the selection change; during a G / R / S the density waits for the end), the pointer's U V.
    private (UvMap Map, Vector2[] Uv, long Version, int Texture)? _statsKey;
    private string _statsText = "";

    private void UpdateStatus(StudioSession? s, UvMap? map, Vector2[]? uv, int selectedFaces)
    {
        _syncing = true;
        try
        {
            for (int i = 0; i < 4; i++) _modes[i].IsChecked = s is not null && (int)s.UvSelectMode == i;
            _sync.IsChecked = s?.UvSync == true;
            if (s is null || map is null || uv is null)
            {
                _statsKey = null; _statsText = "";
                _status.Text = Loc.T("Edit a mesh (its Edit button, or Tab on a selected mesh): its UVs show here.");
                _centerU.Value = double.NaN; _centerV.Value = double.NaN; _density.Value = double.NaN;
                return;
            }
            var key = (map, uv, s.UvVersion, TextureSize);
            if (_statsKey is not { } known || !ReferenceEquals(known.Map, map) || !ReferenceEquals(known.Uv, uv) || known.Version != s.UvVersion || known.Texture != TextureSize)
            {
                _statsKey = key;
                var corners = s.UvSelected.Count > 0 ? (IReadOnlyCollection<int>)s.UvSelected : Enumerable.Range(0, map.CornerCount).ToList();
                var center = UvTools.Center(corners, uv);
                if (_centerU.FocusState == FocusState.Unfocused) _centerU.Value = Math.Round(center.X, 4);
                if (_centerV.FocusState == FocusState.Unfocused) _centerV.Value = Math.Round(center.Y, 4);
                if (_modal == Modal.None)
                {
                    float density = UvTools.PixelsPerMetre(map, s.UvTargetFaces(map), uv, TextureSize);
                    if (_density.FocusState == FocusState.Unfocused) _density.Value = Math.Round(density, 1);
                }
                string chosen = s.UvSelectMode is UvSelectMode.Face or UvSelectMode.Island ? Loc.F("{0} faces", selectedFaces)
                    : Loc.F("{0} UV vertices", s.UvSelected.Count == 0 ? 0 : s.UvSelected.Select(c => map.UvVertex[c]).Distinct().Count());
                _statsText = Loc.F("{0} faces · {1} islands · {2} selected · U {3:0.###} V {4:0.###}", map.FaceCount, map.IslandCount, chosen, "{U}", "{V}");
            }
        }
        finally { _syncing = false; }
        UpdatePointerText();
    }

    // The pointer's U V in the footer (every move: nothing else is worked out).
    private void UpdatePointerText()
    {
        if (_statsText.Length == 0) return;
        var at = ToUv(_pointer);
        string text = _statsText.Replace("{U}", at.X.ToString("0.###", System.Globalization.CultureInfo.CurrentCulture)).Replace("{V}", at.Y.ToString("0.###", System.Globalization.CultureInfo.CurrentCulture))
            + "\n" + Loc.T("G, R, S move, turn, scale (X / Y one axis, Ctrl steps) · click, Shift click, drag a box · L linked · U unwrap · wheel zoom, middle drag pan · Shift right click: 2D cursor");
        if (_status.Text != text) _status.Text = text;
    }

    // --- Picking ------------------------------------------------------------------------------------------------

    // The corners under a pixel in the current mode (a UV vertex, an edge's two ends, a face, an island).
    private List<int> Pick(Vector2 pixel)
    {
        if (Session?.Invoke() is not { } s || s.UvMap is not { } map) return [];
        var uv = s.UvPreview ?? map.Uv;
        switch (s.UvSelectMode)
        {
            case UvSelectMode.Vertex:
            {
                int best = -1; float bestD = 10;
                for (int c = 0; c < map.CornerCount; c++) { float d = Vector2.Distance(ToScreen(uv[c]), pixel); if (d < bestD) { bestD = d; best = c; } }
                return best < 0 ? [] : [.. map.CornersOf[map.UvVertex[best]]];
            }
            case UvSelectMode.Edge:
            {
                (int, int) best = (-1, -1); float bestD = 8;
                for (int f = 0; f < map.FaceCount; f++)
                    for (int k = 0; k < 3; k++)
                    {
                        int c0 = f * 3 + k, c1 = f * 3 + (k + 1) % 3;
                        float d = SegmentDistance(pixel, ToScreen(uv[c0]), ToScreen(uv[c1]));
                        if (d < bestD) { bestD = d; best = (c0, c1); }
                    }
                return best.Item1 < 0 ? [] : [.. map.Sticky([best.Item1, best.Item2])];
            }
            default:
            {
                int face = FaceAt(map, uv, ToUv(pixel));
                if (face < 0) return [];
                return s.UvSelectMode == UvSelectMode.Island ? [.. UvTools.Corners(map.IslandFaces([face]))] : [face * 3, face * 3 + 1, face * 3 + 2];
            }
        }
    }

    private static int FaceAt(UvMap map, Vector2[] uv, Vector2 p)
    {
        for (int f = map.FaceCount - 1; f >= 0; f--)
        {
            Vector2 a = uv[f * 3], b = uv[f * 3 + 1], c = uv[f * 3 + 2];
            float d1 = Cross(b - a, p - a), d2 = Cross(c - b, p - b), d3 = Cross(a - c, p - c);
            bool neg = d1 < 0 || d2 < 0 || d3 < 0, pos = d1 > 0 || d2 > 0 || d3 > 0;
            if (!(neg && pos)) return f;
        }
        return -1;
    }

    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    private static float SegmentDistance(Vector2 p, Vector2 a, Vector2 b)
    {
        var d = b - a; float l = d.LengthSquared();
        float t = l < 1e-9f ? 0 : Math.Clamp(Vector2.Dot(p - a, d) / l, 0, 1);
        return Vector2.Distance(p, a + d * t);
    }

    // The corners inside a rectangle of pixels, in the current mode.
    private List<int> PickBox(Vector2 a, Vector2 b)
    {
        if (Session?.Invoke() is not { } s || s.UvMap is not { } map) return [];
        var uv = s.UvPreview ?? map.Uv;
        var min = Vector2.Min(a, b); var max = Vector2.Max(a, b);
        bool Inside(Vector2 p) { var q = ToScreen(p); return q.X >= min.X && q.Y >= min.Y && q.X <= max.X && q.Y <= max.Y; }
        var found = new List<int>();
        if (s.UvSelectMode is UvSelectMode.Vertex or UvSelectMode.Edge)
        {
            for (int c = 0; c < map.CornerCount; c++) if (Inside(uv[c])) found.Add(c);
            return [.. map.Sticky(found)];
        }
        var faces = Enumerable.Range(0, map.FaceCount).Where(f => Inside((uv[f * 3] + uv[f * 3 + 1] + uv[f * 3 + 2]) / 3)).ToList();
        return s.UvSelectMode == UvSelectMode.Island ? [.. UvTools.Corners(map.IslandFaces(faces))] : [.. UvTools.Corners(faces)];
    }

    // --- Pointer ------------------------------------------------------------------------------------------------

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        Focus(FocusState.Pointer);
        var point = e.GetCurrentPoint(_surface);
        var p = new Vector2((float)point.Position.X, (float)point.Position.Y);
        var props = point.Properties;
        var keys = e.KeyModifiers;
        _pointer = p;
        if (_modal != Modal.None)
        {
            if (props.IsLeftButtonPressed) ConfirmModal(); else if (props.IsRightButtonPressed) CancelModal();
            e.Handled = true; return;
        }
        if (Session?.Invoke() is not { } s) return;
        if (props.IsMiddleButtonPressed || (props.IsLeftButtonPressed && keys.HasFlag(VirtualKeyModifiers.Menu)))
        {
            _drag = Drag.Pan; _pressAt = p; _surface.CapturePointer(e.Pointer); e.Handled = true; return;
        }
        if (props.IsRightButtonPressed)
        {
            if (keys.HasFlag(VirtualKeyModifiers.Shift)) { s.UvCursor = ToUv(p); s.UvTouch(); Redraw(true); }
            else
            {
                var menu = new MenuFlyout(); UvMenu(menu);
                menu.ShowAt(_surface, new FlyoutShowOptions { Position = point.Position });
            }
            e.Handled = true; return;
        }
        if (!props.IsLeftButtonPressed) return;
        _pressAt = p; _pressShift = keys.HasFlag(VirtualKeyModifiers.Shift); _pressCtrl = keys.HasFlag(VirtualKeyModifiers.Control);
        var under = Pick(p);
        if (under.Count > 0)
        {
            // A click on what is not selected selects it (Shift: adds or removes); a drag then moves the selection.
            bool already = under.All(s.UvSelected.Contains);
            if (_pressShift) s.UvSelect(under, additive: !already, subtract: already);
            else if (_pressCtrl) s.UvSelect(under, subtract: true);
            else if (!already) s.UvSelect(under);
            _drag = Drag.Tweak;
        }
        else _drag = Drag.Box;
        _surface.CapturePointer(e.Pointer);
        Redraw(true);
        e.Handled = true;
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(_surface).Position;
        var now = new Vector2((float)p.X, (float)p.Y);
        var before = _pointer; _pointer = now;
        if (_modal != Modal.None) { UpdateModal(e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control)); return; }
        switch (_drag)
        {
            case Drag.Pan: _origin += now - before; RequestRedraw(); return;
            case Drag.Box: RequestRedraw(); return;
            case Drag.Tweak:
                if (Vector2.Distance(now, _pressAt) > 4 && Session?.Invoke() is { } s && s.UvSelected.Count > 0)
                { _drag = Drag.None; StartModal(Modal.Grab, fromDrag: true, start: _pressAt); UpdateModal(false); }
                return;
        }
        // Hover: the face under the pointer (face and island modes), the U V under it.
        if (Session?.Invoke() is { } session && session.UvMap is { } map)
        {
            int face = session.UvSelectMode is UvSelectMode.Face or UvSelectMode.Island ? FaceAt(map, session.UvPreview ?? map.Uv, ToUv(now)) : -1;
            if (face != _hoverFace) { _hoverFace = face; RequestRedraw(); }
            else UpdatePointerText();
        }
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        // The capture goes last: losing it cancels a drag (PointerCaptureLost), the box with it.
        var released = e.GetCurrentPoint(_surface).Position;
        _pointer = new((float)released.X, (float)released.Y);
        if (_modal != Modal.None) { if (_modalFromDrag) ConfirmModal(); _surface.ReleasePointerCapture(e.Pointer); return; }
        var drag = _drag; _drag = Drag.None;
        if (drag == Drag.Box && Session?.Invoke() is { } s)
        {
            var found = Vector2.Distance(_pressAt, _pointer) < 3 ? [] : PickBox(_pressAt, _pointer);
            if (found.Count == 0 && Vector2.Distance(_pressAt, _pointer) < 3 && !_pressShift && !_pressCtrl) s.UvSelectNone();
            else s.UvSelect(found, additive: _pressShift, subtract: _pressCtrl);
        }
        _surface.ReleasePointerCapture(e.Pointer);
        Redraw(true);
    }

    private void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_surface);
        var p = new Vector2((float)point.Position.X, (float)point.Position.Y);
        var at = ToUv(p);
        float factor = MathF.Pow(1.15f, point.Properties.MouseWheelDelta / 120f);
        _scale = Math.Clamp(_scale * factor, 2, 1e6f);
        _origin = p - at * _scale;
        RequestRedraw();
        e.Handled = true;
    }

    // --- Modal transforms ----------------------------------------------------------------------------------------

    private void StartModal(Modal kind, bool fromDrag = false, Vector2? start = null)
    {
        if (Session?.Invoke() is not { } s || s.UvMap is not { } map) return;
        if (s.UvSelected.Count == 0) { s.Status = Loc.T("Select UVs first (click, or drag a box)."); return; }
        _modal = kind; _axis = 0; _typed = ""; _modalFromDrag = fromDrag;
        _modalStart = start ?? _pointer;
        _modalBase = (Vector2[])map.Uv.Clone();
        // Vertex and edge modes move what shares the UV vertex; faces and islands their corners alone.
        _modalCorners = s.UvSelectMode is UvSelectMode.Vertex or UvSelectMode.Edge ? [.. map.Sticky(s.UvSelected)] : [.. s.UvSelected];
        _modalPivot = s.UvPivotOf(map, _modalCorners, _modalBase);
        _modalResult = (Vector2[])_modalBase.Clone();
        _modalBadge.Visibility = Visibility.Visible;
        UpdateModal(false);
    }

    private void UpdateModal(bool steps)
    {
        if (_modal == Modal.None || Session?.Invoke() is not { } s || s.UvMap is not { } map) return;
        var result = (Vector2[])_modalBase.Clone();
        float? typed = _typed.Length > 0 && float.TryParse(_typed, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var t) ? t : null;
        string what;
        var pivotScreen = ToScreen(_modalPivot);
        var islands = s.UvPivot == UvPivot.Individual ? _modalCorners.GroupBy(c => map.Island[c / 3]).ToList() : null;
        switch (_modal)
        {
            case Modal.Grab:
            {
                var d = (_pointer - _modalStart) / _scale;
                if (typed is { } value) d = _axis == 2 ? new(0, value) : new(value, 0);
                if (steps) { float step = 1f / 64; d = new(MathF.Round(d.X / step) * step, MathF.Round(d.Y / step) * step); }
                if (_axis == 1) d.Y = 0; else if (_axis == 2) d.X = 0;
                foreach (int c in _modalCorners) result[c] += d;
                what = Loc.F("Move  U {0:0.####}  V {1:0.####}", d.X, d.Y);
                break;
            }
            case Modal.Rotate:
            {
                var a = _modalStart - pivotScreen; var b = _pointer - pivotScreen;
                float angle = MathF.Atan2(Cross(a, b), Vector2.Dot(a, b));
                if (typed is { } value) angle = value * MathF.PI / 180;
                if (steps) angle = MathF.Round(angle / (5 * MathF.PI / 180)) * 5 * MathF.PI / 180;
                if (islands is not null) foreach (var g in islands) { var pv = UvTools.Center(g.ToList(), _modalBase); foreach (int c in g) result[c] = Vector2.Transform(_modalBase[c], Matrix3x2.CreateRotation(angle, pv)); }
                else foreach (int c in _modalCorners) result[c] = Vector2.Transform(_modalBase[c], Matrix3x2.CreateRotation(angle, _modalPivot));
                what = Loc.F("Turn  {0:0.##}°", angle * 180 / MathF.PI);
                break;
            }
            default:
            {
                float a = Vector2.Distance(_modalStart, pivotScreen), b = Vector2.Distance(_pointer, pivotScreen);
                float k = a > 1 ? b / a : 1;
                if (typed is { } value) k = value;
                if (steps) k = MathF.Round(k * 10) / 10;
                var f = _axis == 1 ? new Vector2(k, 1) : _axis == 2 ? new Vector2(1, k) : new Vector2(k);
                if (islands is not null) foreach (var g in islands) { var pv = UvTools.Center(g.ToList(), _modalBase); foreach (int c in g) result[c] = pv + (_modalBase[c] - pv) * f; }
                else foreach (int c in _modalCorners) result[c] = _modalPivot + (_modalBase[c] - _modalPivot) * f;
                what = Loc.F("Scale  {0:0.###}", k);
                break;
            }
        }
        _modalResult = result;
        string axis = _axis == 1 ? Loc.T(" · along U") : _axis == 2 ? Loc.T(" · along V") : "";
        _modalText.Text = what + axis + (_typed.Length > 0 ? $"  [{_typed}]" : "") + "\n" + Loc.T("Click or Enter: done · right click or Esc: cancel · X / Y: one axis · type a value");
        s.UvShowPreview(result, ModalLabel());
        RequestRedraw();
    }

    private string ModalLabel() => _modal switch { Modal.Grab => "Move UVs", Modal.Rotate => "Turn UVs", _ => "Scale UVs" };

    private void ConfirmModal()
    {
        if (_modal == Modal.None || Session?.Invoke() is not { } s) return;
        var result = _modalResult; string label = ModalLabel();
        _modal = Modal.None; _modalBadge.Visibility = Visibility.Collapsed;
        s.UvCommit(result, label);
        Redraw(true);
    }

    private void CancelModal()
    {
        if (_modal == Modal.None) return;
        _modal = Modal.None; _modalBadge.Visibility = Visibility.Collapsed;
        Session?.Invoke()?.UvShowPreview(null);
        Redraw(true);
    }

    // --- Keys -------------------------------------------------------------------------------------------------

    public bool HasFocusWithin()
    {
        if (XamlRoot is null) return false;
        for (var o = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject; o is not null; o = VisualTreeHelper.GetParent(o))
            if (ReferenceEquals(o, this)) return true;
        return false;
    }

    private static bool Down(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void OnKey(object sender, KeyRoutedEventArgs e)
    {
        // A number field keeps its keys.
        if (FocusManager.GetFocusedElement(XamlRoot) is TextBox or NumberBox) return;
        if (Session?.Invoke() is not { } s) return;
        bool ctrl = Down(VirtualKey.Control), shift = Down(VirtualKey.Shift), alt = Down(VirtualKey.Menu);
        var key = e.Key;
        e.Handled = true;
        if (_modal != Modal.None)
        {
            switch (key)
            {
                case VirtualKey.Escape: CancelModal(); return;
                case VirtualKey.Enter: ConfirmModal(); return;
                case VirtualKey.X: _axis = _axis == 1 ? 0 : 1; UpdateModal(false); return;
                case VirtualKey.Y: _axis = _axis == 2 ? 0 : 2; UpdateModal(false); return;
                case VirtualKey.Back: if (_typed.Length > 0) _typed = _typed[..^1]; UpdateModal(false); return;
                case VirtualKey.G: CancelModal(); StartModal(Modal.Grab); return;
                case VirtualKey.R: CancelModal(); StartModal(Modal.Rotate); return;
                case VirtualKey.S: CancelModal(); StartModal(Modal.Scale); return;
            }
            char? ch = key switch
            {
                >= VirtualKey.Number0 and <= VirtualKey.Number9 => (char)('0' + (key - VirtualKey.Number0)),
                >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9 => (char)('0' + (key - VirtualKey.NumberPad0)),
                VirtualKey.Decimal or (VirtualKey)190 or (VirtualKey)188 => '.',
                VirtualKey.Subtract or (VirtualKey)189 => '-',
                _ => null
            };
            if (ch is { } c) { _typed += c; UpdateModal(false); }
            return;
        }
        // With Control only the editor's own (I, L, M, E) are taken: Ctrl+Z, Ctrl+S... stay the window's.
        if (ctrl && key is not (VirtualKey.I or VirtualKey.L or VirtualKey.M or VirtualKey.E)) { e.Handled = false; return; }
        if (s.UvMap is not { } map) { e.Handled = false; return; }
        switch (key)
        {
            case VirtualKey.G: StartModal(Modal.Grab); return;
            case VirtualKey.R: StartModal(Modal.Rotate); return;
            case VirtualKey.S: StartModal(Modal.Scale); return;
            case VirtualKey.A when alt: s.UvSelectNone(); Redraw(true); return;
            case VirtualKey.A: s.UvSelectAll(map); Redraw(true); return;
            case VirtualKey.I when ctrl: s.UvSelectInvert(map); Redraw(true); return;
            case VirtualKey.L when ctrl: SelectLinked(); return;
            case VirtualKey.L:
            {
                int face = FaceAt(map, s.UvPreview ?? map.Uv, ToUv(_pointer));
                if (face >= 0) s.UvSelect(UvTools.Corners(map.IslandFaces([face])), additive: true, subtract: shift);
                Redraw(true); return;
            }
            case VirtualKey.U: Unwrap(); return;
            case VirtualKey.P when alt: Pins(clear: true); return;
            case VirtualKey.P: Pins(clear: false); return;
            case VirtualKey.M when ctrl: Mirror(!shift); return;
            case VirtualKey.E when ctrl: Seams(clear: shift); return;
            case VirtualKey.V when !ctrl: Stitch(); return;
            case VirtualKey.Home: FrameAll(); return;
            case VirtualKey.F:
            case VirtualKey.Decimal: FrameAll(selected: true); return;
            case VirtualKey.Number1: SetMode(UvSelectMode.Vertex); return;
            case VirtualKey.Number2: SetMode(UvSelectMode.Edge); return;
            case VirtualKey.Number3: SetMode(UvSelectMode.Face); return;
            case VirtualKey.Number4: SetMode(UvSelectMode.Island); return;
            case VirtualKey.Escape: if (s.UvSelected.Count > 0) { s.UvSelectNone(); Redraw(true); } else e.Handled = false; return;
        }
        // Undo, redo and the window's own shortcuts with Control go on.
        e.Handled = false;
    }

    // --- Menus ------------------------------------------------------------------------------------------------

    private void ViewMenu(MenuFlyout m)
    {
        m.Items.Add(Item("Frame all", "", () => FrameAll(), "Home"));
        m.Items.Add(Item("Frame selected", "", () => FrameAll(selected: true), "F"));
        m.Items.Add(new MenuFlyoutSeparator());
        m.Items.Add(Item("Background: the material", "", () => SetBackgroundMode(UvBackground.Material)));
        m.Items.Add(Item("Background: checker", "", () => SetBackgroundMode(UvBackground.Checker)));
        m.Items.Add(Item("Background: a picture…", "", () => { _syncing = true; _background.SelectedIndex = 2; _syncing = false; _ = SetBackground(UvBackground.Image); }));
        m.Items.Add(Item("Background: none", "", () => SetBackgroundMode(UvBackground.None)));
        m.Items.Add(new MenuFlyoutSeparator());
        m.Items.Add(Item("Show stretch: area", "", () => SetStretchMode(UvStretchView.Area)));
        m.Items.Add(Item("Show stretch: angle", "", () => SetStretchMode(UvStretchView.Angle)));
        m.Items.Add(Item("Hide stretch", "", () => SetStretchMode(UvStretchView.Off)));
        m.Items.Add(new MenuFlyoutSeparator());
        m.Items.Add(Item("Put the 2D cursor at the selection", "", () => { if (Session?.Invoke() is { } s && s.UvMap is { } map) { s.UvCursor = UvTools.Center(s.UvTargetCorners(map), map.Uv); s.UvTouch(); Redraw(true); } }));
        m.Items.Add(Item("Put the 2D cursor at the origin", "", () => { if (Session?.Invoke() is { } s) { s.UvCursor = Vector2.Zero; s.UvTouch(); Redraw(true); } }));
    }

    private void SelectMenu(MenuFlyout m)
    {
        var s = Session?.Invoke(); var map = s?.UvMap;
        if (s is null || map is null) { m.Items.Add(new MenuFlyoutItem { Text = Loc.T("Edit a mesh first."), IsEnabled = false }); return; }
        m.Items.Add(Item("All", "", () => { s.UvSelectAll(map); Redraw(true); }, "A"));
        m.Items.Add(Item("None", "", () => { s.UvSelectNone(); Redraw(true); }, "Alt+A"));
        m.Items.Add(Item("Invert", "", () => { s.UvSelectInvert(map); Redraw(true); }, "Ctrl+I"));
        m.Items.Add(Item("Linked (whole islands)", "", SelectLinked, "Ctrl+L"));
        m.Items.Add(new MenuFlyoutSeparator());
        m.Items.Add(Item("Overlapping faces", "", () => { var f = UvTools.Overlapping(map, map.Uv); s.UvSelect(UvTools.Corners(f)); s.Status = Loc.F("{0} faces overlap others.", f.Count); Redraw(true); }));
        m.Items.Add(Item("Flipped faces (mirrored texture)", "", () => { var f = UvTools.Flipped(map); s.UvSelect(UvTools.Corners(f)); s.Status = Loc.F("{0} faces show their texture mirrored.", f.Count); Redraw(true); }));
        m.Items.Add(Item("Pinned", "", () => { s.UvSelect(Enumerable.Range(0, map.CornerCount).Where(map.IsPinned)); Redraw(true); }));
        m.Items.Add(Item("Faces selected in the 3D view", "", () =>
        {
            var chosen = s.MeshSelectedFaces; var set = MeshSelection.Flatten(chosen).ToHashSet();
            s.UvSelect(UvTools.Corners(Enumerable.Range(0, map.FaceCount).Where(f => set.Contains((map.Faces[f].Part, map.Faces[f].Face))))); Redraw(true);
        }));
    }

    private object? _drawnMaterials, _drawnAdded;

    private void FitTexture()
    {
        if (Session?.Invoke() is not { } s) return;
        Run("Fit to texture", (map, uv) => UvTools.FitToTile(s.UvTargetCorners(map), uv));
        FrameAll(); Redraw(true);
    }

    private void CubeFit()
    {
        if (Session?.Invoke() is not { } s) return;
        Run("Cube projection", (map, uv) =>
        {
            var faces = s.UvTargetFaces(map);
            UvTools.Cube(map, faces, uv, center: Center3(map, faces));
            UvTools.FitToTile(UvTools.Corners(faces), uv);
        });
        FrameAll(); Redraw(true);
    }

    private void UvMenu(MenuFlyout m)
    {
        var s = Session?.Invoke();
        if (s?.UvMap is null) { m.Items.Add(new MenuFlyoutItem { Text = Loc.T("Edit a mesh first."), IsEnabled = false }); return; }
        m.Items.Add(Item("Unwrap", "", Unwrap, "U"));
        m.Items.Add(Item("Fit to texture", "", FitTexture));
        m.Items.Add(Item("Fill texture (stretch)", "", () => Run("Fill texture (stretch)", (map, uv) => UvTools.FitToTile(s.UvTargetCorners(map), uv, preserveAspect: false))));
        m.Items.Add(Item("Cube projection (fit)", "", CubeFit));
        var unwrapOptions = new MenuFlyoutSubItem { Text = Loc.T("Unwrap options"), Icon = new FontIcon { Glyph = "" } };
        var cut = new ToggleMenuFlyoutItem { Text = Loc.T("Cut at the islands' borders too"), IsChecked = UnwrapCutAtIslands };
        cut.Click += (_, _) => UnwrapCutAtIslands = cut.IsChecked;
        var pack = new ToggleMenuFlyoutItem { Text = Loc.T("Pack into the texture square"), IsChecked = UnwrapPack };
        pack.Click += (_, _) => UnwrapPack = pack.IsChecked;
        unwrapOptions.Items.Add(cut); unwrapOptions.Items.Add(pack);
        m.Items.Add(unwrapOptions);
        m.Items.Add(Item("Smart UV project", "", () => Run("Smart UV project", (map, uv) => UvTools.Smart(map, s.UvTargetFaces(map), uv))));
        var project = new MenuFlyoutSubItem { Text = Loc.T("Project"), Icon = new FontIcon { Glyph = "" } };
        project.Items.Add(Item("Planar (along the faces)", "", () => Run("Planar projection", (map, uv) => UvTools.Planar(map, s.UvTargetFaces(map), uv, density: Density(map)))));
        project.Items.Add(Item("Cube", "", () => Run("Cube projection", (map, uv) => UvTools.Cube(map, s.UvTargetFaces(map), uv, 1 / MathF.Max(1e-3f, Density(map))))));
        project.Items.Add(Item("Cylinder", "", () => Run("Cylinder projection", (map, uv) => { var f = s.UvTargetFaces(map); UvTools.Cylinder(map, f, uv, Vector3.UnitY, Center3(map, f)); UvTools.ScaleToDensity(map, f, uv, Density(map)); })));
        project.Items.Add(Item("Sphere", "", () => Run("Sphere projection", (map, uv) => { var f = s.UvTargetFaces(map); UvTools.Sphere(map, f, uv, Vector3.UnitY, Center3(map, f)); })));
        project.Items.Add(Item("From the 3D view", "", () => FromView(false)));
        project.Items.Add(Item("From the 3D view, fit to the square", "", () => FromView(true)));
        m.Items.Add(project);
        m.Items.Add(Item("Reset (each quad fills the square)", "", () => Run("Reset UVs", (map, uv) => UvTools.Reset(map, s.UvTargetFaces(map), uv))));
        m.Items.Add(new MenuFlyoutSeparator());
        m.Items.Add(Item("Mark seam", "", () => Seams(false), "Ctrl+E"));
        m.Items.Add(Item("Clear seam", "", () => Seams(true), "Ctrl+Shift+E"));
        m.Items.Add(Item("Seams from islands", "", () => { if (s.UvMap is { } map) s.UvSeams(UvTools.SeamsFromIslands(map), false, "Seams from islands"); Redraw(true); }));
        m.Items.Add(Item("Pin", "", () => Pins(false), "P"));
        m.Items.Add(Item("Unpin", "", () => Pins(true), "Alt+P"));
        m.Items.Add(new MenuFlyoutSeparator());
        m.Items.Add(Item("Minimize stretch", "", () => Run("Minimize stretch", (map, uv) => UvTools.Relax(map, s.UvTargetCorners(map), uv, 40))));
        m.Items.Add(Item("Weld (to their centre)", "", () => Run("Weld UVs", (map, uv) => UvTools.Weld(s.UvTargetCorners(map), uv))));
        m.Items.Add(Item("Merge by distance", "", () => Run("Merge UVs by distance", (map, uv) => UvTools.MergeByDistance(s.UvTargetCorners(map), uv, .5f / TextureSize))));
        m.Items.Add(Item("Stitch to the other islands", "", Stitch, "V"));
        m.Items.Add(Item("Snap to pixels", "", () => Run("Snap UVs to pixels", (map, uv) => UvTools.SnapToPixels(s.UvTargetCorners(map), uv, TextureSize))));
        var align = new MenuFlyoutSubItem { Text = Loc.T("Align"), Icon = new FontIcon { Glyph = "" } };
        foreach (var (label, mode) in new[] { ("Left", UvAlign.Left), ("Right", UvAlign.Right), ("Top", UvAlign.Top), ("Bottom", UvAlign.Bottom), ("Centre on U", UvAlign.CenterU), ("Centre on V", UvAlign.CenterV) })
        {
            var chosen = mode;
            align.Items.Add(Item(label, "", () => Run("Align UVs", (map, uv) => UvTools.Align(Selected(map), uv, chosen))));
        }
        m.Items.Add(align);
        m.Items.Add(Item("Mirror along U", "", () => Mirror(true), "Ctrl+M"));
        m.Items.Add(Item("Mirror along V", "", () => Mirror(false), "Ctrl+Shift+M"));
        m.Items.Add(Item("Turn 90° left", "", () => Turn(-90)));
        m.Items.Add(Item("Turn 90° right", "", () => Turn(90)));
    }

    private void IslandMenu(MenuFlyout m)
    {
        var s = Session?.Invoke();
        if (s?.UvMap is null) { m.Items.Add(new MenuFlyoutItem { Text = Loc.T("Edit a mesh first."), IsEnabled = false }); return; }
        m.Items.Add(Item("Pack islands", "", () => Run("Pack islands", (map, uv) => UvPack.Pack(map, UvTools.Islands(map, s.UvTargetFaces(map)), uv, PackMargin, true))));
        m.Items.Add(Item("Average islands scale", "", () => Run("Average islands scale", (map, uv) => UvTools.AverageScale(map, UvTools.Islands(map, s.UvTargetFaces(map)), uv))));
        m.Items.Add(Item("Set texel density (from the box below)", "", () => SetDensity((float)(_density.Value is double d && !double.IsNaN(d) ? d : 512))));
        m.Items.Add(Item("Select linked", "", SelectLinked, "Ctrl+L"));
    }

    // --- Tools ------------------------------------------------------------------------------------------------

    internal bool UnwrapCutAtIslands { get; set; } = true;
    internal bool UnwrapPack { get; set; } = true;
    internal float PackMargin { get; set; } = .005f;

    private void Run(string label, Action<UvMap, Vector2[]> tool)
    {
        if (Session?.Invoke() is not { } s) return;
        CancelModal();
        s.UvRun(label, tool);
        Redraw(true);
    }

    // The corners of what is selected (all of them with nothing selected), whole UV vertices.
    private List<int> Selected(UvMap map) => Session?.Invoke() is { } s ? [.. map.Sticky(s.UvTargetCorners(map))] : [];

    private float Density(UvMap map)
    {
        float d = Session?.Invoke() is { } s ? map.Density(s.UvTargetFaces(map)) : 0;
        return d > 1e-6f ? d : 1;
    }

    private static Vector3 Center3(UvMap map, IEnumerable<int> faces)
    {
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        foreach (int c in UvTools.Corners(faces)) { min = Vector3.Min(min, map.Position[c]); max = Vector3.Max(max, map.Position[c]); }
        return float.IsFinite(min.X) ? (min + max) / 2 : Vector3.Zero;
    }

    private void Unwrap()
    {
        if (Session?.Invoke() is not { } s || s.UvMap is null) return;
        var options = new UnwrapOptions { CutAtIslands = UnwrapCutAtIslands, Pack = UnwrapPack, Margin = PackMargin };
        Run("Unwrap", (map, uv) =>
        {
            var faces = s.UvTargetFaces(map);
            // The faces chosen alone: a map of them, unwrapped, written back.
            if (faces.Count == map.FaceCount) { var all = UvUnwrap.Unwrap(map, options); Array.Copy(all, uv, uv.Length); return; }
            var sub = new UvMap(s.UvMesh!, faces.Select(f => (map.Faces[f].Part, map.Faces[f].Face)), map.Channel);
            var result = UvUnwrap.Unwrap(sub, options);
            var index = new Dictionary<(int, int), int>();
            for (int f = 0; f < map.FaceCount; f++) index[(map.Faces[f].Part, map.Faces[f].Face)] = f;
            for (int f = 0; f < sub.FaceCount; f++)
                if (index.TryGetValue((sub.Faces[f].Part, sub.Faces[f].Face), out int g))
                    for (int k = 0; k < 3; k++) uv[g * 3 + k] = result[f * 3 + k];
        });
    }

    private void FromView(bool fit)
    {
        if (Session?.Invoke() is not { } s || s.UvMeshToClip() is not { } matrix) { if (Session?.Invoke() is { } x) x.Status = Loc.T("The 3D view has not drawn yet."); return; }
        Run(fit ? "Project from view (fit)" : "Project from view", (map, uv) => UvTools.FromView(map, s.UvTargetFaces(map), uv, matrix, fit));
    }

    private void Mirror(bool u)
    {
        if (Session?.Invoke() is not { } s || s.UvMap is not { } map) return;
        var corners = Selected(map);
        var pivot = s.UvPivotOf(map, corners, map.Uv);
        Run(u ? "Mirror UVs along U" : "Mirror UVs along V", (_, uv) => UvTools.Mirror(corners, uv, u, pivot));
    }

    private void Turn(float degrees)
    {
        if (Session?.Invoke() is not { } s || s.UvMap is not { } map) return;
        var corners = Selected(map);
        var pivot = s.UvPivotOf(map, corners, map.Uv);
        Run("Turn UVs", (_, uv) => UvTools.Rotate(corners, uv, degrees, pivot));
    }

    private void Stitch()
    {
        if (Session?.Invoke() is not { } s || s.UvMap is null) return;
        if (s.UvSelected.Count == 0) { s.Status = Loc.T("Select the border UVs to stitch (on one island or both)."); return; }
        Run("Stitch", (map, uv) =>
        {
            // The selected border's partners on the other islands come too.
            var withPartners = new HashSet<int>(s.UvSelected);
            var positions = s.UvSelected.Select(c => map.PositionVertex[c]).ToHashSet();
            for (int c = 0; c < map.CornerCount; c++) if (positions.Contains(map.PositionVertex[c])) withPartners.Add(c);
            UvTools.Stitch(map, withPartners, uv);
        });
    }

    private void Seams(bool clear)
    {
        if (Session?.Invoke() is not { } s || s.UvMap is not { } map) return;
        s.UvSeams(UvTools.SelectedEdges(map, s.UvSelected), clear, clear ? "Clear seams" : "Mark seams");
        Redraw(true);
    }

    private void Pins(bool clear)
    {
        if (Session?.Invoke() is not { } s || s.UvMap is not { } map) return;
        s.UvPins(s.UvSelected.Select(c => map.Position[c]), clear, clear ? "Unpin UVs" : "Pin UVs");
        Redraw(true);
    }

    private void SelectLinked()
    {
        if (Session?.Invoke() is not { } s || s.UvMap is not { } map) return;
        s.UvSelect(UvTools.Corners(map.IslandFaces(UvMap.FacesOfCorners(s.UvSelected))), additive: true);
        Redraw(true);
    }

    private void MoveCenterTo(float? u = null, float? v = null)
    {
        if (Session?.Invoke() is not { } s || s.UvMap is not { } map) return;
        var corners = Selected(map);
        var center = UvTools.Center(corners, map.Uv);
        var d = new Vector2(u is { } x ? x - center.X : 0, v is { } y ? y - center.Y : 0);
        if (d.LengthSquared() < 1e-14f) return;
        Run("Move UVs", (_, uv) => { foreach (int c in corners) uv[c] += d; });
    }

    private void SetDensity(float pixelsPerMetre)
    {
        if (Session?.Invoke() is not { } s || s.UvMap is not { } map) return;
        var islands = UvTools.Islands(map, s.UvTargetFaces(map));
        float now = UvTools.PixelsPerMetre(map, islands.SelectMany(i => i), map.Uv, TextureSize);
        if (MathF.Abs(now - pixelsPerMetre) < .05f) return;
        int size = TextureSize;
        Run("Set texel density", (m, uv) => UvTools.SetDensity(m, islands, uv, pixelsPerMetre, size));
    }

    // --- Automation -------------------------------------------------------------------------------------------

    // The picture as drawn (BGRA rows), for the pipe's captures.
    internal (byte[] Pixels, int Width, int Height) Capture() => ((byte[])_raster.Pixels.Clone(), _raster.Width, _raster.Height);
    internal void StartTransform(char kind) => StartModal(kind switch { 'R' => Modal.Rotate, 'S' => Modal.Scale, _ => Modal.Grab });
    // Tests: the key pressed with the pointer at from (pixels of the view), moved to to, then a click.
    internal bool DriveTransform(char kind, Vector2 from, Vector2 to)
    {
        _pointer = from; StartTransform(kind);
        if (_modal == Modal.None) return false;
        _pointer = to; UpdateModal(false); ConfirmModal();
        return true;
    }
    internal static int BenchBands;
    internal Vector2 ViewSize => new((float)_view.ActualWidth, (float)_view.ActualHeight);
    internal string? ImagePath => _imagePath;
}
