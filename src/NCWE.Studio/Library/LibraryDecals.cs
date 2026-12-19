// SPDX-License-Identifier: GPL-3.0-only
// The Library's Decals filter: beside Studio's All / Props / Entities in Assets, a page of the game's decals (every
// .mi whose path holds "decal", the list of Add ▸ Decals) and the user's own decals (Studio's custom decal bank), searchable.
// Double-click or Enter lays the chosen decal on the surface in front of the camera; a drag lays it where it is dropped,
// both through Studio's own placement (StudioSession.PlaceDecalAt for the user's, its SurfaceUnder and AddElementAt for
// the game's). A game decal's card shows its picture: the diffuse of its DecalMaterial (NCWE.Formats ReadDecal), cut to
// its UV rect, tinted by its colour, its alpha from the mask when it has one. Pictures are read for the cards on screen
// only, newest request first, by one below-normal thread that sleeps on a semaphore when it has nothing to do, and the
// last 200 are kept.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using BCnEncoder.Decoder;
using BCnEncoder.Shared;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using NCWE.Core;
using NCWE.Formats;
using NCWE.Formats.CustomDecals;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using NCWE.Render;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

internal static class LibraryDecals
{
	private const string Part = "library-decals";
	private const int Picture = 96;
	private const int Kept = 200;

	private sealed class Decal
	{
		public required string Name;
		public required string Detail;
		public string? Path; // a game decal's .mi
		public CustomDecalInfo? Custom; // a user's decal
		public string? Thumbnail; // a user's decal's picture file
		public string Search = "";
		public Image? Shown; // the card's Image while the card is realised
		public int Asked; // 1 while a read is queued or running
		public Action? OnShown; // another page's card: what to do once the picture is in
	}

	private static StudioBridge? _studio;
	private static LibraryWindow? _lib;
	private static Grid? _body;
	private static readonly Grid Page = new() { Visibility = Visibility.Collapsed };
	private static readonly TextBox Search = new() { MinWidth = 180 };
	private static readonly StackPanel Kinds = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
	private static readonly TextBlock Title = new() { FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
	private static readonly TextBlock Count = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
	private static readonly GridView Cards = new() { Padding = new Thickness(16, 0, 8, 16), SelectionMode = ListViewSelectionMode.Single, CanDragItems = true, IsItemClickEnabled = false };
	private static ToggleButton? _studioDecals;
	private static readonly List<ToggleButton> PageKinds = new();
	private static Decal[] _game = Array.Empty<Decal>();
	private static object? _gameIndex;
	private static List<Decal> _all = new();
	private static bool _built, _shown, _dropHooked;
	private static Decal? _dragged;
	private static CancellationTokenSource? _searchDelay;
	private static GameArchiveIndex? _index;
	private static SynchronizationContext? _ui;

	// The reader: requests newest first, one thread, a semaphore it waits on (no polling).
	private static readonly ConcurrentStack<Decal> Wanted = new();
	private static readonly SemaphoreSlim Signal = new(0);
	private static Thread? _reader;
	private static readonly object CacheLock = new();
	private static readonly Dictionary<string, LinkedListNode<(string Path, byte[]? Pixels)>> CacheIndex = new(StringComparer.OrdinalIgnoreCase);
	private static readonly LinkedList<(string Path, byte[]? Pixels)> CacheOrder = new();
	private static long _reads, _readTicks, _hits, _readBytes;

	private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

	// A decal is mostly transparent and either dark (dirt, blood, soot) or light (graffiti, paint, signs): on the
	// Library's near-black thumbnail ground the dark ones vanish. A game decal's picture is laid over a checkerboard of a
	// light and a mid grey baked into its square, so both kinds read and the transparency shows; the rest of the card is
	// the mid grey.
	private static readonly Windows.UI.Color Ground = Windows.UI.Color.FromArgb(255, 0x6E, 0x72, 0x7A);
	private const byte CheckLight = 0x8E, CheckMid = 0x6E;
	private const int CheckCell = 8;
	private static SolidColorBrush? _ground;

	private static void Guard(string what, Action action)
	{
		try
		{
			action();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, what + " failed", ex is TargetInvocationException { InnerException: { } inner } ? inner : ex);
		}
	}

	// ---- Attaching to a LibraryWindow --------------------------------------------------------------------------------------

	internal static void Attach(StudioBridge studio, LibraryWindow lib, Grid body)
	{
		try
		{
			_body?.Children.Remove(Page);
			_studio = studio;
			_lib = lib;
			_body = body;
			_ui = SynchronizationContext.Current;
			Build();
			Grid.SetColumn(Page, 0);
			Grid.SetColumnSpan(Page, Math.Max(1, body.ColumnDefinitions.Count));
			Canvas.SetZIndex(Page, 12);
			body.Children.Add(Page);
			AddStudioButton();
			HookDrop();
			Hide();
			StudioLog.Info(Part, "decals filter attached to the Library's Assets");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "decals filter not attached: Assets keeps Studio's filters", ex);
		}
	}

	// The Library's kind filter buttons, by name.
	private static ToggleButton? StudioKind(string name) => name switch
	{
		"KindAll" => _lib?.KindAll,
		"KindProps" => _lib?.KindProps,
		"KindEntities" => _lib?.KindEntities,
		_ => null,
	};

	private static void AddStudioButton()
	{
		// Parent reads null in a window never shown: the row is found from the window's content down.
		if (StudioKind("KindEntities") is not { } entities || PanelOf(_lib!.Content, entities) is not { } row)
		{
			StudioLog.Warn(Part, "Studio's Entities filter not found: no Decals button in Assets");
			return;
		}
		if (_studioDecals != null)
		{
			(_studioDecals.Parent as Panel)?.Children.Remove(_studioDecals);
		}
		_studioDecals = new ToggleButton { Content = L.T("Decals"), Style = entities.Style, Padding = entities.Padding, MinWidth = entities.MinWidth, Height = entities.Height, VerticalAlignment = entities.VerticalAlignment };
		ToolTipService.SetToolTip(_studioDecals, L.T("The game's decals and yours: double-click lays one on the surface in front of you, a drag lays it in the 3D view"));
		_studioDecals.Click += (_, _) => Guard("decals filter", Show);
		row.Children.Insert(row.Children.IndexOf(entities) + 1, _studioDecals);
		foreach (string name in new[] { "KindAll", "KindProps", "KindEntities" })
		{
			if (StudioKind(name) is { } b)
			{
				b.Click += (_, _) => Guard("studio filter", Hide);
			}
		}
	}

	private static Panel? PanelOf(DependencyObject? node, UIElement target)
	{
		IEnumerable<UIElement> children = node switch
		{
			Panel panel => panel.Children,
			Border { Child: { } child } => new[] { child },
			ScrollViewer { Content: UIElement content } => new[] { content },
			ContentControl { Content: UIElement content } => new[] { content },
			_ => Array.Empty<UIElement>(),
		};
		foreach (UIElement child in children)
		{
			if (child == target)
			{
				return node as Panel;
			}
			if (PanelOf(child, target) is { } found)
			{
				return found;
			}
		}
		return null;
	}

	private static void Build()
	{
		if (_built)
		{
			return;
		}
		_built = true;
		Page.Background = Brush("ShellBackgroundBrush");
		Page.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		Page.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		Page.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		var top = new Grid { Padding = new Thickness(16, 12, 16, 8), ColumnSpacing = 10 };
		top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Search.PlaceholderText = L.T("Search decals: name, folder");
		Search.TextChanged += (_, _) => Guard("decal search", SearchLater);
		top.Children.Add(Search);
		Grid.SetColumn(Kinds, 1);
		top.Children.Add(Kinds);
		Page.Children.Add(top);
		var head = new StackPanel { Orientation = Orientation.Horizontal, Padding = new Thickness(24, 4, 16, 10) };
		head.Children.Add(Title);
		head.Children.Add(Count);
		Grid.SetRow(head, 1);
		Page.Children.Add(head);
		Title.Text = L.T("Decals");
		var style = new Style(typeof(GridViewItem));
		if (Application.Current.Resources.TryGetValue("DefaultGridViewItemStyle", out object? baseStyle) && baseStyle is Style b)
		{
			style.BasedOn = b;
		}
		style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0, 0, 10, 10)));
		style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
		style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(0)));
		style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
		style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Stretch));
		Cards.ItemContainerStyle = style;
		Cards.ItemTemplate = (DataTemplate)XamlReader.Load(CardTemplate);
		Cards.ItemsPanel = (ItemsPanelTemplate)XamlReader.Load("<ItemsPanelTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><ItemsWrapGrid Orientation=\"Horizontal\" ItemWidth=\"194\" ItemHeight=\"200\"/></ItemsPanelTemplate>");
		Cards.ContainerContentChanging += (_, e) => Guard("decal card", () => Fill(e));
		Cards.DoubleTapped += (_, e) => Guard("decal double-click", () =>
		{
			if ((e.OriginalSource as FrameworkElement)?.DataContext is Decal d)
			{
				Place(d, null);
			}
		});
		Cards.KeyDown += (_, e) => Guard("decal key", () =>
		{
			if (e.Key == VirtualKey.Enter && Cards.SelectedItem is Decal d)
			{
				Place(d, null);
				e.Handled = true;
			}
		});
		// A decal card's menu: lay it, or file it in a collection.
		Cards.RightTapped += (_, e) => Guard("decal menu", () =>
		{
			if ((e.OriginalSource as FrameworkElement)?.DataContext is not Decal d)
			{
				return;
			}
			Cards.SelectedItem = d;
			var anchor = e.OriginalSource as FrameworkElement ?? Cards;
			var menu = new MenuFlyout();
			var lay = new MenuFlyoutItem { Text = L.T("Place in front of the camera"), Icon = new FontIcon { Glyph = "\uE768" } };
			lay.Click += (_, _) => Guard("decal lay", () => Place(d, null));
			menu.Items.Add(lay);
			var file = new MenuFlyoutItem { Text = L.T("File in a collection…"), Icon = new FontIcon { Glyph = "\uE8B7" } };
			file.Click += (_, _) => Guard("decal file", () => LibraryCollections.ShowFileFlyout(new[] { new LibraryDrag.Ref("decal", Key(d), d.Name) }, anchor));
			menu.Items.Add(file);
			menu.ShowAt(anchor, e.GetPosition(anchor));
			e.Handled = true;
		});
		Cards.DragItemsStarting += (_, e) => Guard("decal drag", () =>
		{
			_dragged = e.Items.OfType<Decal>().FirstOrDefault();
			if (_dragged == null)
			{
				e.Cancel = true;
				return;
			}
			e.Data.SetText(_dragged.Name);
			e.Data.RequestedOperation = DataPackageOperation.Copy;
			LibraryDrag.Begin("decal", Key(_dragged), _dragged.Name);
		});
		Cards.DragItemsCompleted += (_, _) =>
		{
			_dragged = null;
			LibraryDrag.End();
		};
		Grid.SetRow(Cards, 2);
		Page.Children.Add(Cards);
		LibraryCards.Wire(Cards, null, null, null);
	}

	private const string CardTemplate =
		"<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">" +
		"<Grid><Grid.RowDefinitions><RowDefinition Height=\"*\"/><RowDefinition Height=\"46\"/></Grid.RowDefinitions>" +
		"<Grid><FontIcon FontSize=\"26\" Glyph=\"&#xE7C3;\" HorizontalAlignment=\"Center\" VerticalAlignment=\"Center\"/><Image Stretch=\"Uniform\" Margin=\"10\"/></Grid>" +
		"<StackPanel Grid.Row=\"1\" Padding=\"9,6,9,6\" Spacing=\"1\"><TextBlock FontSize=\"12\" TextTrimming=\"CharacterEllipsis\"/><TextBlock FontSize=\"11\" TextTrimming=\"CharacterEllipsis\"/></StackPanel>" +
		"</Grid></DataTemplate>";

	// ---- Showing the page ---------------------------------------------------------------------------------------------------

	private static void Show()
	{
		if (_body == null)
		{
			return;
		}
		_shown = true;
		Page.Visibility = Visibility.Visible;
		FillKinds();
		if (_studioDecals != null)
		{
			_studioDecals.IsChecked = true;
		}
		Load();
		StatusLine(L.T("Double-click or Enter lays a decal on the surface in front of you · drag it into the 3D view to lay it there"));
		Search.Focus(FocusState.Programmatic);
	}

	internal static void Hide()
	{
		if (!_shown && Page.Visibility == Visibility.Collapsed)
		{
			return;
		}
		_shown = false;
		Page.Visibility = Visibility.Collapsed;
		if (_studioDecals != null)
		{
			_studioDecals.IsChecked = false;
		}
		Cards.ItemsSource = null;
		Wanted.Clear();
	}

	internal static bool Shown => _shown;

	private static void StatusLine(string text)
	{
		if (_lib?.StatusText is TextBlock status)
		{
			status.Text = text;
		}
	}

	// The page's own All / Props / Entities / Decals, labelled as Studio's buttons; the first three hand back to Studio's.
	private static void FillKinds()
	{
		Kinds.Children.Clear();
		PageKinds.Clear();
		foreach ((string name, string tag) in new[] { ("KindAll", "All"), ("KindProps", "Props"), ("KindEntities", "Entities") })
		{
			if (StudioKind(name) is not { } studio)
			{
				continue;
			}
			var b = new ToggleButton { Content = studio.Content, Style = studio.Style, Padding = studio.Padding, MinWidth = studio.MinWidth, Height = studio.Height, IsChecked = false };
			b.Click += (_, _) => Guard("studio filter " + tag, () =>
			{
				Hide();
				_lib!.OnKindFilter(studio, new RoutedEventArgs());
			});
			Kinds.Children.Add(b);
			PageKinds.Add(b);
		}
		var decals = new ToggleButton { Content = L.T("Decals"), Style = _studioDecals?.Style, Padding = _studioDecals?.Padding ?? new Thickness(8, 4, 8, 4), MinWidth = _studioDecals?.MinWidth ?? 0, IsChecked = true };
		decals.Click += (_, _) => decals.IsChecked = true;
		Kinds.Children.Add(decals);
	}

	// ---- The list -----------------------------------------------------------------------------------------------------------

	private static StudioSession? Session() => _studio?.Window.Session;

	// The user's decals at once; the game's (a scan of every archive entry, about 1.6 s) once per game index, off the UI
	// thread, the page saying so meanwhile.
	private static void Load()
	{
		StudioSession? session = Session();
		_index = session?.Index;
		var own = new List<Decal>();
		if (session?.CustomDecals is CustomDecalLibrary bank)
		{
			own.AddRange(bank.List().Select(i => new Decal { Name = i.Name, Detail = L.T("Your decal"), Custom = i, Thumbnail = bank.ThumbnailPath(i.Id), Search = i.Name }));
		}
		if (_index == null || ReferenceEquals(_index, _gameIndex))
		{
			_all = own.Concat(_game).ToList();
			Refresh();
			return;
		}
		GameArchiveIndex index = _index;
		_gameIndex = index;
		_all = own;
		Refresh();
		Count.Text = L.T("Reading the game's decals…");
		long started = Stopwatch.GetTimestamp();
		System.Threading.Tasks.Task.Run(() => index.ResourcesWithExtension(".mi")
				.Where(r => r.Path.Contains("decal", StringComparison.OrdinalIgnoreCase))
				.Select(r => new Decal
				{
					Name = System.IO.Path.GetFileNameWithoutExtension(r.Path),
					Detail = System.IO.Path.GetDirectoryName(r.Path) ?? "",
					Path = r.Path,
					Search = r.Path,
				})
				.ToArray())
			.ContinueWith(t => _ui?.Post(_ => Guard("decal list", () =>
			{
				if (t.IsFaulted)
				{
					StudioLog.Error(Part, "the game's decals were not listed", t.Exception!.GetBaseException());
					return;
				}
				_game = t.Result;
				_all = _all.Where(d => d.Custom != null).Concat(_game).ToList();
				if (_shown)
				{
					Refresh();
				}
				StudioLog.Info(Part, $"decals listed: {_game.Length} of the game in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms, off the UI thread");
			}), null));
	}

	private static async void SearchLater()
	{
		_searchDelay?.Cancel();
		var delay = _searchDelay = new CancellationTokenSource();
		try
		{
			await System.Threading.Tasks.Task.Delay(140, delay.Token);
		}
		catch (OperationCanceledException)
		{
			return;
		}
		Guard("decal search", Refresh);
	}

	private static void Refresh()
	{
		string[] terms = Search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
		List<Decal> shown = _all.Where(d => terms.All(t => d.Search.Contains(t, StringComparison.OrdinalIgnoreCase))).ToList();
		Wanted.Clear();
		Cards.ItemsSource = shown;
		Count.Text = shown.Count == _all.Count ? L.F("{0} decals", _all.Count) : L.F("{0} of {1} decals", shown.Count, _all.Count);
		Count.Foreground = Brush("TextTertiaryBrush");
	}

	private static void Fill(ContainerContentChangingEventArgs e)
	{
		if (e.Item is not Decal d || e.ItemContainer.ContentTemplateRoot is not Grid card)
		{
			return;
		}
		var thumb = (Grid)card.Children[0];
		var image = (Image)thumb.Children[1];
		if (e.InRecycleQueue)
		{
			// Off screen: the card lets go of its picture (the pixels stay in the cache).
			if (d.Shown == image)
			{
				d.Shown = null;
			}
			image.Source = null;
			return;
		}
		card.DataContext = d;
		card.Background = Brush("CardBackgroundBrush");
		thumb.Background = _ground ??= new SolidColorBrush(Ground);
		((FontIcon)thumb.Children[0]).Foreground = Brush("TextPrimaryBrush");
		var lines = (StackPanel)card.Children[1];
		((TextBlock)lines.Children[0]).Text = d.Name;
		((TextBlock)lines.Children[0]).Foreground = Brush("TextPrimaryBrush");
		((TextBlock)lines.Children[1]).Text = d.Detail;
		((TextBlock)lines.Children[1]).Foreground = Brush("TextTertiaryBrush");
		ToolTipService.SetToolTip(card, d.Path ?? d.Name);
		d.Shown = image;
		image.Source = null;
		if (d.Thumbnail != null)
		{
			image.Source = new BitmapImage { UriSource = new Uri(d.Thumbnail), CreateOptions = BitmapCreateOptions.IgnoreImageCache, DecodePixelWidth = 160 };
		}
		else if (d.Path != null && Cached(d.Path, out byte[]? pixels))
		{
			Interlocked.Increment(ref _hits);
			image.Source = pixels == null ? null : Bitmap(pixels);
		}
		else if (d.Path != null)
		{
			Want(d);
		}
	}

	// ---- Pictures: the reader thread, the cache ------------------------------------------------------------------------------

	private static void Want(Decal d)
	{
		if (Interlocked.Exchange(ref d.Asked, 1) == 1)
		{
			return;
		}
		Wanted.Push(d);
		Signal.Release();
		if (_reader == null)
		{
			_reader = new Thread(ReadLoop) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Library decal pictures" };
			_reader.Start();
		}
	}

	private static void ReadLoop()
	{
		while (true)
		{
			Signal.Wait();
			if (!Wanted.TryPop(out Decal? d))
			{
				continue;
			}
			Interlocked.Exchange(ref d.Asked, 0);
			// A card scrolled away before its turn: nothing to read for it now.
			if (d.Shown == null || d.Path == null || _index is not { } index)
			{
				continue;
			}
			if (!Cached(d.Path, out byte[]? pixels))
			{
				long started = Stopwatch.GetTimestamp();
				long allocated = GC.GetAllocatedBytesForCurrentThread();
				pixels = Read(index, d.Path);
				Interlocked.Add(ref _readBytes, GC.GetAllocatedBytesForCurrentThread() - allocated);
				Interlocked.Increment(ref _reads);
				Interlocked.Add(ref _readTicks, Stopwatch.GetTimestamp() - started);
				Keep(d.Path, pixels);
			}
			byte[]? ready = pixels;
			// d.Shown is cleared when its card is recycled: a picture that arrives late finds no Image and is dropped.
			_ui?.Post(_ => Guard("decal picture", () =>
			{
				if (d.Shown is { } image)
				{
					image.Source = ready == null ? null : Bitmap(ready);
					if (ready != null)
					{
						d.OnShown?.Invoke();
					}
				}
			}), null);
		}
	}

	private static bool Cached(string path, out byte[]? pixels)
	{
		lock (CacheLock)
		{
			if (CacheIndex.TryGetValue(path, out LinkedListNode<(string Path, byte[]? Pixels)>? node))
			{
				CacheOrder.Remove(node);
				CacheOrder.AddFirst(node);
				pixels = node.Value.Pixels;
				return true;
			}
		}
		pixels = null;
		return false;
	}

	private static void Keep(string path, byte[]? pixels)
	{
		lock (CacheLock)
		{
			if (CacheIndex.ContainsKey(path))
			{
				return;
			}
			CacheIndex[path] = CacheOrder.AddFirst((path, pixels));
			if (CacheOrder.Count > Kept && CacheOrder.Last is { } oldest)
			{
				CacheOrder.RemoveLast();
				CacheIndex.Remove(oldest.Value.Path);
			}
		}
	}

	private static WriteableBitmap Bitmap(byte[] bgra)
	{
		var bitmap = new WriteableBitmap(Picture, Picture);
		using (Stream stream = bitmap.PixelBuffer.AsStream())
		{
			stream.Write(bgra, 0, bgra.Length);
		}
		bitmap.Invalidate();
		return bitmap;
	}

	// The decal's picture, Picture x Picture opaque BGRA over the checkerboard, the diffuse's UV rect fitted in the square; null when
	// the material or its texture cannot be read.
	private static byte[]? Read(GameArchiveIndex index, string path)
	{
		try
		{
			if (index.ReadDecal(GameArchiveIndex.ResourceHash(path)) is not { Diffuse: not 0 } material)
			{
				return null;
			}
			ColorRgba32[]? diffuse = Decode(index, material.Diffuse, out int w, out int h);
			if (diffuse == null)
			{
				return null;
			}
			ColorRgba32[]? mask = material.Mask != 0 ? Decode(index, material.Mask, out int mw, out int mh) is { } m && mw == w && mh == h ? m : null : null;
			// UvRect: scale (x, y) and offset (z, w) of the decal's part of its texture.
			Vector4 uv = material.UvRect;
			float u0 = Math.Clamp(uv.Z, 0f, 1f), v0 = Math.Clamp(uv.W, 0f, 1f);
			float us = Math.Clamp(uv.X, 0.001f, 1f - u0), vs = Math.Clamp(uv.Y, 0.001f, 1f - v0);
			float aspect = us * w / (vs * h);
			int pw = aspect >= 1 ? Picture : Math.Max(1, (int)(Picture * aspect));
			int ph = aspect >= 1 ? Math.Max(1, (int)(Picture / aspect)) : Picture;
			int ox = (Picture - pw) / 2, oy = (Picture - ph) / 2;
			var bgra = new byte[Picture * Picture * 4];
			for (int i = 0; i < Picture * Picture; i++)
			{
				int cx = i % Picture / CheckCell, cy = i / Picture / CheckCell;
				byte g = ((cx + cy) & 1) == 0 ? CheckLight : CheckMid;
				bgra[i * 4] = bgra[i * 4 + 1] = bgra[i * 4 + 2] = g;
				bgra[i * 4 + 3] = 255;
			}
			Vector3 tint = material.Color;
			for (int y = 0; y < ph; y++)
			{
				int sy = Math.Min(h - 1, (int)((v0 + vs * (y + 0.5f) / ph) * h));
				for (int x = 0; x < pw; x++)
				{
					int sx = Math.Min(w - 1, (int)((u0 + us * (x + 0.5f) / pw) * w));
					ColorRgba32 p = diffuse[sy * w + sx];
					float a = material.DiffuseAsMask ? p.r / 255f : p.a / 255f;
					if (mask != null)
					{
						a *= mask[sy * w + sx].r / 255f;
					}
					a *= material.Alpha;
					Vector3 rgb = material.DiffuseAsMask ? tint : new Vector3(p.r, p.g, p.b) / 255f * tint;
					int o = ((oy + y) * Picture + ox + x) * 4;
					// Over the checkerboard: decal colour times its alpha, plus the cell behind times what it lets through.
					bgra[o] = (byte)Math.Clamp(rgb.Z * a * 255f + bgra[o] * (1f - a), 0f, 255f);
					bgra[o + 1] = (byte)Math.Clamp(rgb.Y * a * 255f + bgra[o + 1] * (1f - a), 0f, 255f);
					bgra[o + 2] = (byte)Math.Clamp(rgb.X * a * 255f + bgra[o + 2] * (1f - a), 0f, 255f);
				}
			}
			return bgra;
		}
		catch (Exception ex)
		{
			StudioLog.Warn(Part, $"decal {path}: picture not read ({ex.GetType().Name}: {ex.Message})");
			return null;
		}
	}

	// A texture's largest mip up to 128 px, as RGBA (Studio's TextureCache keeps each read under its size, so a card read again costs less).
	private static ColorRgba32[]? Decode(GameArchiveIndex index, ulong hash, out int w, out int h)
	{
		w = h = 0;
		TextureData? data = index.ReadTextureAsync(hash, 128).GetAwaiter().GetResult();
		if (data == null || data.Mips.Length == 0)
		{
			return null;
		}
		w = Math.Max(1, data.Width);
		h = Math.Max(1, data.Height);
		byte[] bytes = data.Mips[0];
		CompressionFormat? block = data.Encoding switch
		{
			TextureEncoding.BC1 => CompressionFormat.Bc1,
			TextureEncoding.BC2 => CompressionFormat.Bc2,
			TextureEncoding.BC3 => CompressionFormat.Bc3,
			TextureEncoding.BC4 => CompressionFormat.Bc4,
			TextureEncoding.BC5 => CompressionFormat.Bc5,
			TextureEncoding.BC7 => CompressionFormat.Bc7,
			_ => null,
		};
		if (block.HasValue)
		{
			ColorRgba32[] decoded = new BcDecoder().DecodeRaw(new MemoryStream(bytes), Math.Max(w, 4), Math.Max(h, 4), block.Value);
			if (block.Value == CompressionFormat.Bc4)
			{
				for (int i = 0; i < decoded.Length; i++)
				{
					decoded[i] = new ColorRgba32(decoded[i].r, decoded[i].r, decoded[i].r, 255);
				}
			}
			w = Math.Max(w, 4);
			h = Math.Max(h, 4);
			return decoded;
		}
		var pixels = new ColorRgba32[w * h];
		if (data.Encoding == TextureEncoding.R8)
		{
			for (int i = 0; i < pixels.Length && i < bytes.Length; i++)
			{
				pixels[i] = new ColorRgba32(bytes[i], bytes[i], bytes[i], 255);
			}
			return pixels;
		}
		for (int i = 0; i < pixels.Length && i * 4 + 3 < bytes.Length; i++)
		{
			pixels[i] = new ColorRgba32(bytes[i * 4], bytes[i * 4 + 1], bytes[i * 4 + 2], bytes[i * 4 + 3]);
		}
		return pixels;
	}

	// ---- Placing ----------------------------------------------------------------------------------------------------------

	private static void HookDrop()
	{
		if (_dropHooked || _studio!.Window.Viewport is not UIElement viewport)
		{
			return;
		}
		_dropHooked = true;
		viewport.AllowDrop = true;
		viewport.DragOver += (_, e) => Guard("decal drag over", () =>
		{
			if (_dragged != null)
			{
				e.AcceptedOperation = DataPackageOperation.Copy;
				e.DragUIOverride.Caption = L.F("Lay {0} here", _dragged.Name);
				e.DragUIOverride.IsGlyphVisible = false;
			}
		});
		viewport.Drop += (_, e) => Guard("decal drop", () =>
		{
			if (_dragged is not { } d)
			{
				return;
			}
			_dragged = null;
			Place(d, e.GetPosition(viewport));
		});
	}

	// ---- For the Collections tab (LibraryCollections.cs) ---------------------------------------------------------------

	// A decal's key in a collection: a game decal's .mi path, or "own:<id>" for the user's own decal.
	private static string Key(Decal d) => d.Custom is { } c ? "own:" + c.Id : d.Path ?? d.Name;

	private static Decal? FromKey(string key)
	{
		if (_all.FirstOrDefault(d => Key(d) == key) is { } listed)
		{
			return listed;
		}
		if (key.StartsWith("own:", StringComparison.Ordinal))
		{
			if (Session()?.CustomDecals is CustomDecalLibrary bank && bank.List().FirstOrDefault(i => "own:" + i.Id == key) is { } info)
			{
				return new Decal { Name = info.Name, Detail = L.T("Your decal"), Custom = info, Thumbnail = bank.ThumbnailPath(info.Id), Search = info.Name };
			}
			return null;
		}
		return new Decal { Name = System.IO.Path.GetFileNameWithoutExtension(key), Detail = System.IO.Path.GetDirectoryName(key) ?? "", Path = key, Search = key };
	}

	internal static (string Name, string Detail, string? Picture)? DecalInfo(string key) =>
		FromKey(key) is { } d ? (d.Name, d.Detail, d.Thumbnail) : null;

	// A game decal's picture into another page's Image, read and cached as this page's are; the handle lets go of it.
	internal static object? PictureInto(string key, Image image, Action shown)
	{
		if (FromKey(key) is not { Path: { } path } d)
		{
			return null;
		}
		_index ??= Session()?.Index;
		d = new Decal { Name = d.Name, Detail = d.Detail, Path = path, Search = path, Shown = image, OnShown = shown };
		if (Cached(path, out byte[]? pixels))
		{
			image.Source = pixels == null ? null : Bitmap(pixels);
			if (pixels != null)
			{
				shown();
			}
			return null;
		}
		Want(d);
		return d;
	}

	internal static void Forget(object? handle)
	{
		if (handle is Decal d)
		{
			d.Shown = null;
		}
	}

	internal static void PlaceDecal(string key)
	{
		if (FromKey(key) is { } d)
		{
			Place(d, null);
		}
		else
		{
			StudioLog.Warn(Part, $"decal {key} not laid: it is no longer found");
		}
	}

	// A decal card of another tab dragged towards the 3D view: its drop there lays the decal, as from this page.
	internal static void DragDecal(string? key) => _dragged = key == null ? null : FromKey(key);

	// The check step colldecals: the first n decals of the list (the game's once they are read).
	internal static IEnumerable<(string Key, string Name)> FirstKeys(int n) => _all.Take(n).Select(d => (Key(d), d.Name));

	// Lays a decal on the surface under a point of the 3D view (its own coordinates), or at its centre when at is null.
	private static void Place(Decal d, Windows.Foundation.Point? at)
	{
		ViewportController? controller = _studio!.Window._viewport;
		if (controller == null)
		{
			StudioLog.Warn(Part, $"decal {d.Name} not laid: the 3D view is not ready");
			return;
		}
		StudioSession session = controller.Session!;
		Type st = session.GetType();
		var size = (Vector2)controller.ViewportPixels!;
		Vector2 pixel = at is { } p ? (Vector2)controller.ToPixels(p)! : size / 2;
		string? id;
		if (d.Custom is { } info)
		{
			id = session.PlaceDecalAt(info, pixel, size) as string;
		}
		else
		{
			ElementProperties properties = ElementProperties.Preset(ElementKind.Decal) with { Resource = d.Path! };
			var stamp = new StudioSession.ElementStamp(d.Name, properties, null);
			id = session.SurfaceUnder(pixel, size) is { } hit
				? session.AddElementAt(stamp, hit.Point, hit.Normal)
				: session.AddElementAt(stamp, session.PlacementPoint(pixel, size), null);
		}
		if (id == null)
		{
			string why = session.Error is { Length: > 0 } error ? error : "no surface or no project";
			StudioLog.Warn(Part, $"decal {d.Name} not laid: {why}");
			return;
		}
		StudioLog.Info(Part, $"decal {d.Name} laid ({(at == null ? "in front" : "dropped")}): {id}");
		(_studio.Window.ViewportFocus as Control)?.Focus(FocusState.Programmatic);
	}

	// ---- Check steps ------------------------------------------------------------------------------------------------------

	internal static void CheckShow() => Show();

	internal static void CheckSearch(string text) => Search.Text = text;

	internal static void CheckPlace(int index)
	{
		if (Cards.ItemsSource is not List<Decal> shown || index < 0 || index >= shown.Count)
		{
			StudioLog.Warn(Part, "check place: no decal card " + index);
			return;
		}
		Place(shown[index], null);
	}

	internal static void CheckStats() =>
		StudioLog.Info(Part, $"decal pictures: {_reads} read in {Stopwatch.GetElapsedTime(0, _readTicks).TotalMilliseconds:0} ms, {_hits} from the cache, {CacheOrder.Count} kept ({CacheOrder.Count * Picture * Picture * 4 / 1024} KB), {_readBytes / 1048576} MB allocated by the reads (garbage once read), {_all.Count} decals listed");
}
