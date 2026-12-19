// SPDX-License-Identifier: GPL-3.0-only
// The material sheet in the Inspector.
// The Inspector's Materials section shows one row per slot ("Wears …", Change…, More); the slots no appearance
// part draws fold under one row. A click on a row opens that slot's sheet under the rows, in the Inspector's own
// scroll: the Materials head and the rows then stay pinned at the top while the sheet scrolls under them.
// Studio's own rows (MaterialTiles) and hint are hidden; Studio still builds them for the MCP picker. Its
// trials, dialogs and material calls are reached by reflection (MaterialStudio), so undo stays Studio's.
// The pin: when the Inspector scrolls past the Materials head, the row block moves into an opaque overlay over the
// top of the Inspector and a placeholder of its height keeps its place; it moves back when the scroll returns. The
// rows move, they are never cloned. Log part: materials.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using NCWE.Core;
using NCWE.Studio.Session;
using NCWE.Formats;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using NCWE.Render;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	private static void AttachMaterials()
	{
		MaterialSheet.Attach(_studio!);
	}
}

internal static partial class MaterialSheet
{
	private const string Part = "materials";

	private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

	// 52 px per slot row; from 6 rows on, 4 stay in view and the rest scroll inside, so the sheet keeps its height.
	private const double RowHeight = 52, KeptRows = 4;

	private static MaterialStudio? _m;

	private static StackPanel? _section;

	private static TextBlock? _studioHint;

	private static ScrollViewer? _scroll;

	private static Grid? _overlay;

	private static readonly StackPanel Host = new() { Margin = new Thickness(0, 0, 0, 2) };

	private static readonly TextBlock Note = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(16, 2, 16, 8), Visibility = Visibility.Collapsed };

	// The slot where the row block sits when it is not pinned; it keeps the block's height while pinned.
	private static readonly Grid PinSlot = new();

	private static readonly StackPanel Block = new();

	private static readonly Grid PinnedHead = new() { Visibility = Visibility.Collapsed };

	private static readonly ScrollViewer RowsScroll = new() { HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

	private static readonly StackPanel Rows = new();

	private static readonly StackPanel Sheet = new() { Visibility = Visibility.Collapsed };

	private static TextBlock? _headCounts, _pinnedCounts;

	private static Button? _headClose, _pinnedClose;

	private static List<SlotFact> _facts = new();

	private static readonly Dictionary<string, SlotRowView> RowViews = new(StringComparer.Ordinal);

	private static MeshReference? _mesh;

	private static string[] _ids = Array.Empty<string>();

	private static bool _editable;

	private static string _reason = "";

	private static string? _key, _signature, _openSlot;

	private static double _savedOffset;

	private static bool _pinned, _foldOpen;

	private static object _previewOwner = new();

	private static int _generation, _sheetGeneration, _foldGeneration;

	private static int? _usedByOthers;

	private static string _readingText = "Reading the materials…";

	private static readonly HashSet<string> Folded = new(StringComparer.Ordinal);

	[DllImport("user32.dll")]
	private static extern short GetKeyState(int key);

	// ---- Attach -------------------------------------------------------------------------------------

	public static void Attach(StudioBridge bridge)
	{
		FrameworkElement? studioPart = null;
		try
		{
			_m = new MaterialStudio(bridge);
			MaterialLibrary.Attach(_m);
			_section = bridge.Window.MaterialsSection;
			_studioHint = bridge.Window.MaterialsHint;
			StackPanel tiles = bridge.Window.MaterialTiles;
			_scroll = bridge.Window.InspectorPanel;
			_readingText = StudioText("Reading the materials…");

			// Studio's hint and rows stay built, out of sight: their StackPanel is kept collapsed, even when the
			// section unfolds (PanelSection.UpdateState shows every child again).
			studioPart = (FrameworkElement)_studioHint.Parent;
			_ = tiles;
			MaterialBases.CurrentDocument = () => (_m?.Session as StudioSession)?.Document;
			System.Threading.SynchronizationContext? ui = System.Threading.SynchronizationContext.Current;
			MaterialNames.Read += hash => ui?.Post(_ => Guard("material names arrived", () =>
			{
				if (_mesh?.Hash == hash && _facts != null && _facts.Any(f => f.Real == null && f.Origin is SlotOrigin.External or SlotOrigin.Local))
				{
					Refresh();
				}
			}), null);

			BuildHead();
			RowsScroll.Content = Rows;
			Block.Children.Add(PinnedHead);
			Block.Children.Add(RowsScroll);
			PinSlot.Children.Add(Block);
			Host.Children.Add(Note);
			Host.Children.Add(PinSlot);
			Host.Children.Add(Sheet);
			_section.Children.Add(Host);
			Canvas.SetZIndex(_section, 1);

			// The overlay the pinned block moves into: over the top of the Inspector, in its parent's cell.
			var parent = (Panel)_scroll.Parent;
			_overlay = new Grid
			{
				VerticalAlignment = VerticalAlignment.Top,
				HorizontalAlignment = HorizontalAlignment.Left,
				Visibility = Visibility.Collapsed,
				Background = Brush("SidebarBackgroundBrush"),
				BorderBrush = Brush("HairlineBrush"),
				BorderThickness = new Thickness(0, 0, 0, 1),
			};
			Grid.SetRow(_overlay, Grid.GetRow(_scroll));
			Grid.SetColumn(_overlay, Grid.GetColumn(_scroll));
			Grid.SetRowSpan(_overlay, 1);
			Canvas.SetZIndex(_overlay, 10);
			parent.Children.Add(_overlay);

			_studioHint.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => RenderMenu.Later(() => Guard("refresh", Refresh)));
			_section.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => Guard("section shown", () =>
			{
				if (_section.Visibility != Visibility.Visible)
				{
					Close(restore: false);
					_key = _signature = null;
				}
			}));
			_scroll.ViewChanging += (_, e) => Guard("pin", () => UpdatePin(e.NextView.VerticalOffset));
			_scroll.ViewChanged += (_, _) => Guard("pin", () => UpdatePin(_scroll.VerticalOffset));
			Block.SizeChanged += (_, _) => Guard("pin size", () =>
			{
				if (_pinned)
				{
					PinSlot.Height = Math.Max(0, Block.ActualHeight - PinnedHead.ActualHeight);
				}
			});
			// 2. The pinned block leaves when the Inspector does (another sidebar tab, Add ▸ Materials): no scroll
			// event comes then.
			_scroll.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => Guard("inspector shown", () =>
			{
				if (_scroll.Visibility != Visibility.Visible)
				{
					Unpin();
				}
			}));
			// 7. The pinned block follows the Inspector's width (sidebar sizer, window, scroll bar).
			_scroll.SizeChanged += (_, _) => Guard("pin width", PlaceOverlay);
			Steps = Environment.GetEnvironmentVariable("NCWE_MATERIALS_STEPS");
			LoadState();

			// Last: Studio's hint and rows go out of sight, kept collapsed even when the section unfolds
			// (PanelSection.UpdateState shows every child again). They stay built: the MCP picker uses them.
			studioPart.Visibility = Visibility.Collapsed;
			studioPart.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
			{
				if (studioPart.Visibility != Visibility.Collapsed)
				{
					studioPart.Visibility = Visibility.Collapsed;
				}
			});
			StudioLog.Info(Part, "material sheet attached: Studio's slot rows hidden, ours in the Inspector");
		}
		catch (Exception ex)
		{
			if (studioPart != null)
			{
				studioPart.Visibility = Visibility.Visible;
			}
			Host.Visibility = Visibility.Collapsed;
			StudioLog.Error(Part, "material sheet not attached: Studio keeps its own slot rows", ex);
		}
	}

	// A text in Studio's own language, by Studio's catalog.
	private static string StudioText(string english) => Loc.T(english);

	// The Materials head: Studio's PanelSection header keeps its chevron and fold; its title becomes the slot glyph,
	// "Materials" and the counts, and Close sits in its actions while a sheet is open.
	private static void BuildHead()
	{
		var section = (PanelSection)_section!;
		Grid header = section._header;
		TextBlock title = section._title;
		title.Visibility = Visibility.Collapsed;
		_headCounts = Counts();
		var line = HeadLine(_headCounts);
		Grid.SetColumn(line, 1);
		header.Children.Add(line);
		_headClose = CloseButton();
		_headColumn = ColumnButton();
		section.HeaderActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { _headColumn, _headClose } };

		// The pinned copy of the head: the same line, our own element.
		_pinnedCounts = Counts();
		PinnedHead.Background = Brush("SidebarBackgroundBrush");
		PinnedHead.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
		PinnedHead.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		PinnedHead.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		var pinnedLine = HeadLine(_pinnedCounts);
		pinnedLine.Height = 32;
		pinnedLine.VerticalAlignment = VerticalAlignment.Top;
		Grid.SetColumn(pinnedLine, 1);
		PinnedHead.Children.Add(pinnedLine);
		_pinnedClose = CloseButton();
		_pinnedColumn = ColumnButton();
		var pinnedActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 8, 0), Children = { _pinnedColumn, _pinnedClose } };
		Grid.SetColumn(pinnedActions, 2);
		PinnedHead.Children.Add(pinnedActions);
	}

	private static TextBlock Counts() => new() { FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

	private static StackPanel HeadLine(TextBlock counts) => new()
	{
		Orientation = Orientation.Horizontal,
		Spacing = 8,
		VerticalAlignment = VerticalAlignment.Center,
		Children =
		{
			Icon(Glyphs.Slot, 13, "TextSecondaryBrush"),
			new TextBlock { Text = L.T("Materials"), FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextPrimaryBrush"), VerticalAlignment = VerticalAlignment.Center },
			counts,
		},
	};

	private static Button CloseButton()
	{
		Button close = TextButton(Glyphs.Close, L.T("Close"), L.T("Close the sheet (Esc)"));
		close.Visibility = Visibility.Collapsed;
		close.Click += (_, _) => Guard("close", () => Close(restore: true, focusRow: true));
		return close;
	}

	// ---- Rows ---------------------------------------------------------------------------------------

	// Studio set its hint: "Reading the materials…" when it starts, its final text just before it adds its rows.
	// An exception after an await of an async void would end Studio: every one is logged here instead.
	private static async void Refresh()
	{
		try
		{
			await RefreshAsync();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "slot rows not read", ex);
		}
	}

	private static async Task RefreshAsync()
	{
		StudioSession? s = _m?.Session;
		if (s == null || _section!.Visibility != Visibility.Visible)
		{
			return;
		}
		IReadOnlyList<string> selected = MaterialStudio.SelectedIds(s);
		MeshReference? mesh = selected.Count > 0 ? MaterialStudio.Document(s).TryGetObject(selected[0])?.Mesh : null;
		if (mesh == null)
		{
			return;
		}
		string key = string.Join(",", selected) + "|" + mesh.Hash.ToString("x16") + "|" + mesh.Appearance;
		if (_studioHint!.Text == _readingText)
		{
			if (key != _key)
			{
				// The old rows would act on the old selection: they go while Studio reads the new one.
				Close(restore: false);
				_foldOpen = false;
				_m!.CancelPreviews(_previewOwner);
				Rows.Children.Clear();
				RowViews.Clear();
				_ids = Array.Empty<string>();
				_key = key;
				_signature = null;
				ShowNote(L.T("Reading the materials…"), danger: false);
			}
			return;
		}
		int generation = ++_generation;
		IReadOnlyList<MeshMaterialInfo> infos = _m!.MaterialInfos;
		string id = selected[0];
		GameArchiveIndex? index = MaterialStudio.Index(s);
		var slots = await Task.Run(() => MaterialStudio.SlotsOf(s, id));
		if (index != null && MaterialNames.TryGet(index, mesh.Hash) == null)
		{
			// One wait, at most half a second: later names come through MaterialNames.Read.
			await Task.WhenAny(MaterialNames.Of(index, mesh.Hash), Task.Delay(500));
		}
		if (generation != _generation)
		{
			return;
		}
		List<SlotFact> facts = MaterialFacts.Slots(s, slots, infos, mesh, MaterialStudio.MaterialKindText);
		string[] undrawn = facts.Where(f => !f.Drawn).Select(f => f.Name).ToArray();
		int? used = undrawn.Length == 0 || index == null ? 0 : await Task.Run(() => MaterialFacts.UsedByOthers(index, mesh, undrawn));
		if (generation != _generation)
		{
			return;
		}
		string signature = key + "#" + string.Join("|", facts.Select(f => $"{f.Name}:{f.Worn?.Id}:{f.Worn?.Material.GetHashCode()}:{f.Worn?.Name}:{f.Slot.Material}:{f.Surface?.Key}:{f.Real?.Readable}:{f.Real?.Resolved}"));
		if (signature == _signature)
		{
			// A document change that leaves the slots as they were (a move, a rename of another object): nothing
			// to redraw, the open sheet keeps its scroll and its focus.
			if (_openSlot != null)
			{
				StudioLog.Info(Part, "Studio rebuilt its materials, the slots are unchanged: the sheet stays");
			}
			return;
		}
		if (key != _key)
		{
			Close(restore: false);
			_foldOpen = false;
		}
		_key = key;
		_signature = signature;
		_mesh = mesh;
		_ids = selected.ToArray();
		_editable = MaterialStudio.CanWearMaterials(s, id, out _reason);
		_usedByOthers = used;
		_facts = facts;
		BuildRows(s);
		Guard("materials tab follows", MaterialLibrary.InspectorChanged);
		if (_openSlot != null && facts.Any(f => f.Name == _openSlot))
		{
			Open(_openSlot, keepScroll: true);
		}
		else if (_openSlot != null)
		{
			Close(restore: true);
		}
		RunStepsOnce();
	}

	private static void ShowNote(string text, bool danger)
	{
		Note.Text = text;
		Note.Foreground = danger ? Hex("#F08C8C") : Brush("TextSecondaryBrush");
		Note.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
	}

	private static void BuildRows(StudioSession s)
	{
		_m!.CancelPreviews(_previewOwner);
		_previewOwner = new object();
		Rows.Children.Clear();
		RowViews.Clear();
		SlotFact[] drawn = _facts.Where(f => f.Drawn).ToArray();
		SlotFact[] undrawn = _facts.Where(f => !f.Drawn).ToArray();
		foreach (SlotFact f in drawn)
		{
			Rows.Children.Add(Row(s, f).Root);
		}
		if (undrawn.Length > 0)
		{
			Rows.Children.Add(FoldRow(s, undrawn));
			if (_foldOpen)
			{
				AddFolded(s, undrawn, 0, ++_foldGeneration);
			}
		}
		string counts = _facts.Count == 0 ? L.T("no slot") : L.F("{0} slot(s) · {1} drawn by “{2}”", _facts.Count, drawn.Length, _mesh!.Appearance);
		_headCounts!.Text = _pinnedCounts!.Text = counts;
		ToolTipService.SetToolTip(_headCounts, counts + "\n" + _mesh!.Path);
		ToolTipService.SetToolTip(_pinnedCounts, counts + "\n" + _mesh.Path);
		string note = _facts.Count == 0 ? L.T("This mesh has no material slot.") : !_editable ? _reason : _ids.Length > 1 ? L.F("Changes apply to the {0} selected objects.", _ids.Length) : "";
		ShowNote(note, danger: false);
		KeepRowsInView();
		StudioLog.Info(Part, $"slots: {_facts.Count} ({drawn.Length} drawn, {undrawn.Length} folded{(undrawn.Length > 0 ? _usedByOthers is int n ? $", used by {n} other appearances" : ", other appearances not read" : "")}) on {_mesh.Path} appearance {_mesh.Appearance}{(_editable ? "" : ", read only: " + _reason)}");
	}

	// The folded slots, a few rows per turn: 93 rows at once would stall the Inspector.
	private static void AddFolded(StudioSession s, SlotFact[] undrawn, int from, int generation)
	{
		if (generation != _foldGeneration || !_foldOpen)
		{
			return;
		}
		int to = Math.Min(undrawn.Length, from + 12);
		for (int i = from; i < to; i++)
		{
			Rows.Children.Add(Row(s, undrawn[i]).Root);
		}
		if (to < undrawn.Length)
		{
			RenderMenu.Later(() => Guard("fold rows", () => AddFolded(s, undrawn, to, generation)));
		}
		else
		{
			KeepRowsInView();
		}
	}

	private static FrameworkElement FoldRow(StudioSession s, SlotFact[] undrawn)
	{
		var chevron = Icon(_foldOpen ? Glyphs.Down : Glyphs.Right, 10, "TextSecondaryBrush");
		var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 12, 0) };
		line.Children.Add(chevron);
		line.Children.Add(Icon(Glyphs.Hidden, 13, "TextSecondaryBrush"));
		line.Children.Add(new TextBlock { Text = L.F("{0} slot(s) not drawn by “{1}”", undrawn.Length, _mesh!.Appearance), FontSize = 12, Foreground = Brush("TextPrimaryBrush"), VerticalAlignment = VerticalAlignment.Center });
		TextBlock? used = null;
		if (_usedByOthers is int n and > 0)
		{
			used = new TextBlock { Text = L.F("used by {0} other appearance(s)", n), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
			line.Children.Add(used);
		}
		var row = new ContentControl
		{
			Content = new Grid { Height = 32, Background = Transparent(), Children = { line } },
			IsTabStop = true,
			UseSystemFocusVisuals = true,
			HorizontalContentAlignment = HorizontalAlignment.Stretch,
			Tag = "fold",
		};
		ToolTipService.SetToolTip(row, L.T("Slots no part of this appearance draws: another appearance of the mesh may draw them."));
		AutomationProperties.SetName(row, L.F("{0} slot(s) not drawn by “{1}”", undrawn.Length, _mesh.Appearance));
		Hover((Grid)row.Content, () => false);
		((Grid)row.Content).SizeChanged += (_, e) =>
		{
			if (used != null)
			{
				used.Visibility = e.NewSize.Width < 460 ? Visibility.Collapsed : Visibility.Visible;
			}
		};
		row.Tapped += (_, _) => Guard("fold", () => ToggleFold(s));
		return row;
	}

	private static void ToggleFold(StudioSession s)
	{
		_foldOpen = !_foldOpen;
		BuildRows(s);
		if (_openSlot != null)
		{
			Mark(_openSlot);
		}
		StudioLog.Info(Part, "fold " + (_foldOpen ? "opened" : "closed"));
	}

	private sealed class SlotRowView
	{
		public required ContentControl Root;

		public required Grid Ground;

		public required Rectangle Bar;

		public required TextBlock Name;

		public required StackPanel Wears;

		public Button? More;

		public required SlotFact Fact;

		public bool Open;
	}

	private static SlotRowView Row(StudioSession s, SlotFact f)
	{
		bool undrawn = !f.Drawn;
		var grid = new Grid { Height = RowHeight, Background = Transparent() };
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		var bar = new Rectangle { Fill = Hex("#74A9E6"), Visibility = Visibility.Collapsed };
		grid.Children.Add(bar);

		var image = new Image { Stretch = Stretch.UniformToFill };
		var sphere = new Border { Width = 36, Height = 36, CornerRadius = new CornerRadius(18), Background = Brush("PaneHeaderBrush"), Child = image, Margin = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
		Grid.SetColumn(sphere, 1);
		grid.Children.Add(sphere);
		if (f.Surface != null)
		{
			_m!.Preview(s, _previewOwner, f.Surface, 160, bitmap => image.Source = bitmap);
		}

		var name = new TextBlock { Text = f.Real != null ? MaterialFacts.Line1(f.Real, true) : MaterialNames.Short(f.Name), FontFamily = Font("MonoFont"), FontSize = 13, FontWeight = FontWeights.SemiLight, Foreground = Brush(undrawn ? "TextSecondaryBrush" : "TextPrimaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis };
		(string glyph, string wears) = MaterialFacts.Wears(f);
		var wearsLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Icon(glyph, 12, "TextSecondaryBrush"), new TextBlock { Text = wears, FontSize = 12, Foreground = Brush("TextSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis } } };
		var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2, Children = { name, wearsLine } };
		Grid.SetColumn(text, 2);
		grid.Children.Add(text);

		var parts = new TextBlock { Text = MaterialFacts.PartsText(f), FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 4, 0) };
		Grid.SetColumn(parts, 3);
		grid.Children.Add(parts);

		Button change = TextButton(Glyphs.Change, L.T("Change…"), _editable ? L.T("Choose its material: the project's, your bank's, this mesh's own or the game's (F2)") : _reason);
		change.IsEnabled = _editable;
		change.VerticalAlignment = VerticalAlignment.Center;
		Grid.SetColumn(change, 4);
		grid.Children.Add(change);

		string named = f.Real != null ? MaterialFacts.Line1(f.Real, false) + (MaterialFacts.Line2(f.Real) is { Length: > 0 } line2 ? "\n" + line2 : "") : f.Name;
		ToolTipService.SetToolTip(text, named + "\n" + wears + "\n" + MaterialFacts.PartsText(f));
		var changeLabel = (TextBlock)((StackPanel)change.Content).Children[1];
		grid.SizeChanged += (_, e) => Guard("row width", () =>
		{
			double w = e.NewSize.Width;
			parts.Visibility = w < 480 ? Visibility.Collapsed : Visibility.Visible;
			changeLabel.Visibility = w < 400 ? Visibility.Collapsed : Visibility.Visible;
		});
		var more = IconButton(Glyphs.More, L.T("More"));
		more.Margin = new Thickness(0, 0, 8, 0);
		var menu = new MenuFlyout();
		menu.Opening += (_, _) => Guard("slot menu", () => FillSlotMenu(s, menu, f));
		more.Flyout = menu;
		Grid.SetColumn(more, 5);
		grid.Children.Add(more);

		var root = new ContentControl
		{
			Content = grid,
			IsTabStop = true,
			UseSystemFocusVisuals = true,
			HorizontalContentAlignment = HorizontalAlignment.Stretch,
			VerticalContentAlignment = VerticalAlignment.Stretch,
			Tag = f,
		};
		AutomationProperties.SetName(root, f.Name + ", " + wears);
		var view = new SlotRowView { Root = root, Ground = grid, Bar = bar, Name = name, Wears = wearsLine, Fact = f, More = more };
		RowViews[f.Name] = view;
		change.Click += (_, _) => Guard("change", () => OpenPicker(s, view));

		Hover(grid, () => view.Open);
		grid.PointerEntered += (_, _) => Guard("try slot", () =>
		{
			if (_editable && MaterialStudio.HighlightTrial(s, _ids, f.Name) is { } trial)
			{
				MaterialStudio.TryMaterial(s, trial, _m.SectionOwner);
			}
		});
		grid.PointerExited += (_, _) => Guard("end try", () =>
		{
			if (!MaterialStudio.TrialIs(s, _m.SectionOwner))
			{
				return;
			}
			if (_pinned)
			{
				MaterialStudio.EndTrial(s, _m.SectionOwner);
			}
			else
			{
				MaterialStudio.TryMaterial(s, _m.Trying(_ids, null, null), _m.SectionOwner);
			}
		});
		root.Tapped += (_, e) => Guard("open slot", () =>
		{
			if (e.OriginalSource is DependencyObject source && InsideButton(source, root))
			{
				return;
			}
			Open(f.Name);
			root.Focus(FocusState.Pointer);
		});
		if (_editable)
		{
			grid.AllowDrop = true;
			grid.DragOver += (_, e) => Guard("drag over", () =>
			{
				if (_m.DraggedMaterial is { } dragged)
				{
					e.AcceptedOperation = DataPackageOperation.Copy;
					object choice = dragged.Choice!;
					e.DragUIOverride.Caption = L.F("Put “{0}” on slot {1}", dragged.Choice.Name, f.Name);
					e.DragUIOverride.IsGlyphVisible = false;
					grid.Background = Brush("AccentSoftBrush");
					MaterialStudio.TryMaterial(s, _m.Trying(_ids, f.Name, dragged.Surface), _m.DragOwner);
				}
			});
			grid.DragLeave += (_, _) => Guard("drag leave", () => { Paint(view); MaterialStudio.EndTrial(s, _m.DragOwner); });
			grid.Drop += (_, _) => Guard("drop", () =>
			{
				if (_m.DraggedMaterial is { } dragged)
				{
					MaterialStudio.EndTrial(s, _m.DragOwner);
					Paint(view);
					object choice = dragged.Choice!;
					_m.Applied(s, _m.ApplyChoice(s, _ids, f.Name, choice));
				}
			});
		}
		if (f.Name == _openSlot)
		{
			view.Open = true;
			Paint(view);
		}
		return view;
	}

	// The open slot's row says how many of its textures are missing.
	private static void MarkMissing(string slot, int missing)
	{
		if (!RowViews.TryGetValue(slot, out SlotRowView? v))
		{
			return;
		}
		while (v.Wears.Children.Count > 2)
		{
			v.Wears.Children.RemoveAt(2);
		}
		if (missing > 0)
		{
			((FontIcon)v.Wears.Children[0]).Glyph = Glyphs.Warning;
			((FontIcon)v.Wears.Children[0]).Foreground = Brush("DangerBrush");
			v.Wears.Children.Add(new TextBlock { Text = L.F("· {0} texture(s) missing", missing), FontSize = 12, Foreground = Hex("#F08C8C") });
		}
	}

	private static void Paint(SlotRowView v)
	{
		v.Ground.Background = v.Open ? Hex("#283648") : Transparent();
		v.Bar.Visibility = v.Open ? Visibility.Visible : Visibility.Collapsed;
		v.Name.FontWeight = v.Open ? FontWeights.SemiBold : FontWeights.SemiLight;
		AutomationProperties.SetItemStatus(v.Root, v.Open ? L.T("shown in the sheet") : "");
	}

	private static void Mark(string? slot)
	{
		foreach (SlotRowView v in RowViews.Values)
		{
			bool open = v.Fact.Name == slot;
			if (v.Open != open)
			{
				v.Open = open;
				Paint(v);
			}
		}
	}

	// From 6 rows on, with a sheet open, the rows keep 4 in view and scroll inside; the open one stays in view.
	private static void KeepRowsInView()
	{
		int shown = Rows.Children.Count;
		double kept = Math.Clamp(Math.Floor((_scroll?.ViewportHeight ?? 1000) / 3 / RowHeight), 1, KeptRows);
		RowsScroll.MaxHeight = _openSlot != null && !_state.Column && shown > kept + 1 ? kept * RowHeight : double.PositiveInfinity;
		if (_openSlot != null && RowViews.TryGetValue(_openSlot, out SlotRowView? v) && !double.IsInfinity(RowsScroll.MaxHeight))
		{
			RenderMenu.Later(() => Guard("rows in view", () =>
			{
				double top = v.Root.TransformToVisual(Rows).TransformPoint(new Point(0, 0)).Y;
				if (top < RowsScroll.VerticalOffset || top + RowHeight > RowsScroll.VerticalOffset + RowsScroll.ViewportHeight)
				{
					RowsScroll.ChangeView(null, top, null, true);
				}
			}));
		}
	}

	// ---- The sheet ----------------------------------------------------------------------------------

	private static void Open(string slot, bool keepScroll = false)
	{
		StudioSession? s = _m?.Session;
		SlotFact? f = _facts.FirstOrDefault(x => x.Name == slot);
		if (s == null || f == null || _mesh == null)
		{
			return;
		}
		bool wasOpen = _openSlot != null;
		if (_openSlot != slot)
		{
			_reading = null;
		}
		_openSlot = slot;
		Mark(slot);
		Guard("materials tab follows", MaterialLibrary.InspectorChanged);
		if (f.Surface != null)
		{
			Guard("preview follows", () => MaterialPreviewWindow.Follow(SlotSubject(f, null)));
		}
		_headClose!.Visibility = _pinnedClose!.Visibility = Visibility.Visible;
		Sheet.Visibility = Visibility.Visible;
		if (!keepScroll || Sheet.Children.Count == 0)
		{
			Sheet.Children.Clear();
			Sheet.Children.Add(Loading(f));
		}
		PlaceSheet();
		FillSheet();
		if (!wasOpen && !_state.Column)
		{
			// The Inspector scrolls so the Materials head sits at its top; Close returns here.
			_savedOffset = _scroll!.VerticalOffset;
			RenderMenu.Later(() => Guard("scroll to head", () => _scroll.ChangeView(null, Math.Min(SectionTop(), _scroll.ScrollableHeight), null, false)));
		}
		int generation = ++_sheetGeneration;
		LoadSheet(s, f, slot, _mesh, generation, keepScroll);
	}

	// The sheet's facts are read off the UI thread; the await comes back on the UI thread, where the sheet is built.
	private static async void LoadSheet(StudioSession s, SlotFact f, string slot, MeshReference mesh, int generation, bool keepScroll)
	{
		try
		{
			Func<CustomMaterialKind, string> kindText = MaterialStudio.MaterialKindText;
			(SheetFacts Sheet, ChainFacts Chain) result = await Task.Run(() =>
			{
				SheetFacts sheet = MaterialFacts.Sheet(s, f, mesh, kindText);
				return (sheet, MaterialValues.Read(s, f, sheet));
			});
			if (generation != _sheetGeneration || _openSlot != slot)
			{
				return;
			}
			if (!keepScroll || _shown?.Fact.Name != slot)
			{
				_level = 0;
			}
			_shown = new ShownSheet(f, result.Sheet, result.Chain);
			if (f.Surface != null && result.Chain.Layers.Count > 0)
			{
				Guard("preview follows", () => MaterialPreviewWindow.Follow(SlotSubject(f, result.Chain.Layers.Select(l => l.Name).ToList())));
			}
			if (FieldFocused())
			{
				// Studio rebuilt (our own commit, an undo, a peer): the sheet waits until the focus leaves its fields.
				_pendingRebuild = true;
				StudioLog.Info(Part, "sheet rebuild waits for the focus to leave its fields");
			}
			else
			{
				BuildSheet(s);
			}
			ChainFacts c = result.Chain;
			List<ValueFact> values = MaterialValues.Values(s, c.Levels, 0);
			StudioLog.Info(Part, $"sheet open: slot {f.Index} {slot} ({f.Origin}), {result.Sheet.Names.Count} names, chain {string.Join(" > ", c.Levels.Select(l => l.Name + (l.Error != null ? " (error)" : "")))}, values {values.Count(v => v.Depth == 0)} set here of {values.Count}, {values.Count(v => v.Missing)} missing, layers {c.Layers.Count}{(c.LayersError != null ? " (" + c.LayersError + ")" : "")}, {(result.Sheet.ReadOnly ? "read only" : "editable")}");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "sheet of " + slot + " not read", ex);
		}
	}

	private static void Close(bool restore, bool focusRow = false)
	{
		if (_openSlot == null)
		{
			return;
		}
		string closed = _openSlot;
		_openSlot = null;
		Guard("materials tab follows", MaterialLibrary.InspectorChanged);
		_shown = null;
		_reading = null;
		_picker?.Hide();
		_level = 0;
		++_sheetGeneration;
		Unpin();
		Mark(null);
		Sheet.Children.Clear();
		Sheet.MinHeight = 0;
		Sheet.Visibility = Visibility.Collapsed;
		_headClose!.Visibility = _pinnedClose!.Visibility = Visibility.Collapsed;
		PlaceSheet();
		if (restore && !_state.Column)
		{
			double back = _savedOffset;
			RenderMenu.Later(() => Guard("scroll back", () => _scroll!.ChangeView(null, back, null, false)));
		}
		if (focusRow && RowViews.TryGetValue(closed, out SlotRowView? v))
		{
			v.Root.Focus(FocusState.Programmatic);
		}
		StudioLog.Info(Part, "sheet closed: " + closed);
	}

	// Docked, the sheet fills at least the view under the pinned head and rows: the Inspector can then always scroll
	// the Materials head to its top, even for a short sheet.
	private static void FillSheet()
	{
		Sheet.MinHeight = _openSlot != null && !_state.Column && _scroll != null
			? Math.Max(0, _scroll.ViewportHeight - Block.ActualHeight - 32)
			: 0;
	}

	private static FrameworkElement Loading(SlotFact f)
	{
		var title = new TextBlock { Text = f.Name, FontSize = 20, LineHeight = 28, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextPrimaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis };
		var kind = new TextBlock { Text = L.T("Reading its base and its values…"), FontSize = 14, Foreground = Brush("TextSecondaryBrush") };
		return new Border { Background = Brush("PaneHeaderBrush"), Padding = new Thickness(16), MinHeight = 120, Child = new StackPanel { Spacing = 6, Margin = new Thickness(104, 0, 0, 0), Children = { title, kind } } };
	}

	// The sheet of the open slot, or of one level of its base chain (_level > 0: read only, Alt+Left comes back).
	private static void BuildSheet(StudioSession s)
	{
		if (Showing is not { } shown)
		{
			return;
		}
		string? focusKey = FocusedKey();
		// The sheet keeps its height while its sections are rebuilt: the Inspector's scroll is not clamped.
		Sheet.MinHeight = Sheet.ActualHeight;
		RenderMenu.Later(FillSheet);
		Sheet.Children.Clear();
		RestoreFocus(focusKey);
		if (_columnTitle != null)
		{
			_columnTitle.Text = shown.Sheet.Title;
		}
		_missing = MaterialValues.Values(s, shown.Chain.Levels, 0).Count(v => v.Missing);
		if (_reading == null)
		{
			MarkMissing(shown.Fact.Name, _missing);
		}
		if (_reading != null && _level == 0)
		{
			Sheet.Children.Add(ReadingIdentity(s, shown));
			Sheet.Children.Add(NamesSection(s, shown.Sheet));
		}
		else if (_level == 0)
		{
			Sheet.Children.Add(Identity(s, shown.Fact, shown.Sheet));
			Sheet.Children.Add(NamesSection(s, shown.Sheet));
		}
		else
		{
			Sheet.Children.Add(LevelIdentity(s, shown));
		}
		Sheet.Children.Add(ChainSection(s, shown));
		Sheet.Children.Add(ValuesSection(s, shown));
		if (_level == 0 && shown.Chain.Layers.Count > 0)
		{
			Sheet.Children.Add(LayersSection(shown));
		}
	}

	private static FrameworkElement Identity(StudioSession s, SlotFact f, SheetFacts facts)
	{
		var grid = new Grid { Background = Brush("PaneHeaderBrush"), Padding = new Thickness(16, 16, 16, 14), ColumnSpacing = 16, RowSpacing = 14 };
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

		var image = new Image { Stretch = Stretch.UniformToFill };
		var sphere = new Border { Width = 88, Height = 88, CornerRadius = new CornerRadius(44), Background = Brush("SidebarBackgroundBrush"), Child = image, VerticalAlignment = VerticalAlignment.Top };
		if (f.Surface != null)
		{
			_m!.Preview(s, _previewOwner, f.Surface, 160, bitmap => image.Source = bitmap);
		}
		grid.Children.Add(sphere);

		var title = new TextBlock { Text = facts.Title, FontSize = 20, LineHeight = 28, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextPrimaryBrush"), TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
		ToolTipService.SetToolTip(title, facts.Title);
		var titleLine = new Grid { ColumnSpacing = 4 };
		titleLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		titleLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		titleLine.Children.Add(title);
		if (_shown != null && Editable(s, _shown))
		{
			titleLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
			Button rename = IconButton(Glyphs.Rename, L.T("Rename this material"));
			rename.VerticalAlignment = VerticalAlignment.Top;
			rename.Margin = new Thickness(0, 1, 0, 0);
			Grid.SetColumn(rename, 2);
			titleLine.Children.Add(rename);
			rename.Click += (_, _) => Guard("rename", () =>
			{
				title.Visibility = Visibility.Collapsed;
				FrameworkElement? box = null;
				box = RenameBox(s, _shown, () => { title.Visibility = Visibility.Visible; titleLine.Children.Remove(box); });
				titleLine.Children.Add(box);
			});
		}
		Button copyTitle = CopyButton(s, () => facts.Title, L.T("Copy the name"));
		copyTitle.VerticalAlignment = VerticalAlignment.Top;
		copyTitle.Margin = new Thickness(0, 1, 0, 0);
		Grid.SetColumn(copyTitle, 1);
		titleLine.Children.Add(copyTitle);

		var kind = new TextBlock { FontSize = 14, LineHeight = 20, Foreground = Brush("TextPrimaryBrush"), TextWrapping = TextWrapping.Wrap };
		int hole = facts.KindTemplate.IndexOf("{0}", StringComparison.Ordinal);
		if (hole >= 0 && facts.KindLink != null)
		{
			kind.Inlines.Add(new Run { Text = facts.KindTemplate.Substring(0, hole) });
			kind.Inlines.Add(new Run { Text = facts.KindLink, FontFamily = Font("MonoFont"), Foreground = Hex("#74A9E6") });
			kind.Inlines.Add(new Run { Text = facts.KindTemplate.Substring(hole + 3) });
		}
		else
		{
			kind.Text = facts.KindTemplate.Replace("{0}", "");
		}
		var status = new TextBlock { Text = facts.Status, FontSize = 13, Foreground = facts.Danger ? Hex("#F08C8C") : Brush("TextSecondaryBrush"), TextWrapping = TextWrapping.Wrap };
		var right = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Children = { titleLine, Fact(facts.KindGlyph, kind), Fact(facts.StatusGlyph, status) } };
		if (_missing > 0)
		{
			var missing = new TextBlock { Text = L.F("{0} texture(s) missing: drawn grey. Values ▸ All shows which.", _missing), FontSize = 13, Foreground = Hex("#F08C8C"), TextWrapping = TextWrapping.Wrap };
			var line = Fact(Glyphs.Warning, missing);
			((FontIcon)line.Children[0]).Foreground = Brush("DangerBrush");
			right.Children.Add(line);
		}
		Grid.SetColumn(right, 1);
		grid.Children.Add(right);

		// Wraps by button when the Inspector is narrow, the primary action first.
		var actions = new FlowPanel { Spacing = 8, RowSpacing = 8 };
		Grid.SetRow(actions, 1);
		Grid.SetColumnSpan(actions, 2);
		grid.Children.Add(actions);
		bool docReadOnly = MaterialStudio.Document(s).ReadOnly;
		if (f.Origin is SlotOrigin.External or SlotOrigin.Local || (f.Origin == SlotOrigin.Project && facts.ReadOnly))
		{
			Button create = Filled(Glyphs.Add, L.T("Create an instance…"), primary: true, L.T("A project copy of this material, which you can change: it goes on this slot."));
			create.IsEnabled = !docReadOnly && _shown != null;
			if (_shown != null)
			{
				create.Flyout = CreateFlyout(s, _shown);
			}
			actions.Children.Add(create);
		}
		else if (f.Origin == SlotOrigin.Project && f.Worn!.Material.Kind != CustomMaterialKind.Instance)
		{
			// Only an instance is edited in place; a PBR, glass or multilayer material keeps Studio's dialog.
			Button edit = Filled(Glyphs.Edit, L.T("Edit…"), primary: false, L.F("Edit “{0}” (every mesh wearing it)", f.Worn!.Name));
			edit.IsEnabled = !docReadOnly;
			edit.Click += (_, _) => Guard("edit", () => _m!.EditProjectMaterial(s, f.Worn.Id));
			actions.Children.Add(edit);
		}
		if (f.Origin != SlotOrigin.Custom)
		{
			(string label, string tip) = BankText(f);
			Button bank = Filled(Glyphs.Bank, label, primary: false, tip);
			bank.Click += (_, _) => Guard("add to bank", () => AddToBank(s, f));
			actions.Children.Add(bank);
		}
		Button preview = Filled(Glyphs.Look, L.T("Preview…"), primary: false, L.T("Opens a large preview of the material that you can turn"));
		preview.IsEnabled = f.Surface != null;
		preview.Click += (_, _) => Guard("preview", () => Preview(s, f));
		actions.Children.Add(preview);
		Button more = IconButton(Glyphs.More, L.T("More"));
		more.VerticalAlignment = VerticalAlignment.Center;
		var menu = new MenuFlyout();
		menu.Opening += (_, _) => Guard("sheet menu", () => FillSheetMenu(s, menu, f));
		more.Flyout = menu;
		actions.Children.Add(more);
		return grid;
	}

	// "Add to bank" copies the slot's material into the user's bank (shared by every project); a project material
	// already there is written over its copy.
	private static (string Label, string Tip) BankText(SlotFact f) => f.Worn?.BankId != null
		? (L.T("Update in bank"), L.T("Writes this material over its copy in your bank."))
		: (L.T("Add to bank"), L.T("Adds a copy of this material to your bank, for every project."));

	private static void AddToBank(StudioSession s, SlotFact f)
	{
		if (f.Worn != null)
		{
			MaterialStudio.SaveProjectMaterialToBank(s, f.Worn.Id, f.Worn.BankId == null);
		}
		else
		{
			string meshName = System.IO.Path.GetFileNameWithoutExtension(_mesh!.Path);
			MaterialStudio.ImportSlotToBank(s, _mesh.Hash, f.Name, meshName + " · " + f.Name, meshName);
		}
	}

	// The material preview window (MaterialPreviewWindow); Studio's own viewer when the slot has nothing to draw.
	private static void Preview(StudioSession s, SlotFact f)
	{
		if (f.Surface == null)
		{
			_m!.OpenMaterialViewer(s, f.Game != null && f.Worn == null ? f.Game : new MeshMaterialInfo(f.Name, f.Surface, f.MaterialName, f.Slot.Parts));
			return;
		}
		MaterialPreviewWindow.Show(_m!, SlotSubject(f, _shown?.Fact.Name == f.Name ? _shown.Chain.Layers.Select(l => l.Name).ToList() : null));
	}

	// A slot of the selected mesh as the preview shows it: the material it wears, on its mesh.
	private static PreviewSubject SlotSubject(SlotFact f, IReadOnlyList<string>? layers) =>
		new(f.Surface!, f.MaterialName, L.F("Slot {0} · {1}", f.Name, f.Detail), null)
		{
			OnMesh = true,
			Mesh = MeshRequestFor(f.Name),
			LayerNames = layers,
			FavoriteKey = f.Worn != null ? "project:" + f.Worn.Id : null,
		};

	// The More menu of a slot row, replacing Studio's slot menu so a label is the same on the row and in the sheet.
	private static void FillSlotMenu(StudioSession s, MenuFlyout menu, SlotFact f)
	{
		menu.Items.Clear();
		menu.Items.Add(Item(Glyphs.Look, L.T("Preview…"), () => Preview(s, f), f.Surface != null));
		if (f.Origin != SlotOrigin.Custom)
		{
			menu.Items.Add(Item(Glyphs.Bank, BankText(f).Label, () => AddToBank(s, f)));
		}
		if (f.Worn is not { } worn)
		{
			return;
		}
		string[] wearing = MaterialStudio.Document(s).ObjectsWearing(worn.Id).ToArray();
		menu.Items.Add(new MenuFlyoutSeparator());
		menu.Items.Add(Item(Glyphs.Mesh, L.F("Select the {0} mesh(es) wearing it", wearing.Length), () => MaterialStudio.SelectMany(s, wearing), wearing.Length > 0));
		menu.Items.Add(Item(Glyphs.Slot, L.T("Put it on every slot"), () => _m!.Applied(s, MaterialStudio.ApplyMaterial(s, _ids, null, worn.Id)), _editable));
		menu.Items.Add(Item(Glyphs.Reset, L.T("Back to the mesh's own material"), () => _m!.Applied(s, MaterialStudio.ApplyMaterial(s, _ids, f.Name, null)), _editable));
	}

	private static void FillSheetMenu(StudioSession s, MenuFlyout menu, SlotFact f)
	{
		menu.Items.Clear();
		if (f.Worn is { } worn)
		{
			EditorDocument doc = MaterialStudio.Document(s);
			string[] wearing = doc.ObjectsWearing(worn.Id).ToArray();
			menu.Items.Add(Item(Glyphs.Copy, L.T("Duplicate"), () =>
			{
				var copy = new ProjectMaterial(ProjectMaterial.NewId(), L.F("{0} copy", worn.Name), worn.Material);
				MaterialStudio.AddProjectMaterial(s, copy);
				StudioLog.Info(Part, $"duplicated {worn.Name} as {copy.Id}");
			}, !doc.ReadOnly));
			menu.Items.Add(Item(Glyphs.Mesh, L.F("Select the {0} mesh(es) wearing it", wearing.Length), () => MaterialStudio.SelectMany(s, wearing), wearing.Length > 0));
			menu.Items.Add(Item(Glyphs.Reset, L.T("Back to the mesh's own material"), () => _m!.Applied(s, MaterialStudio.ApplyMaterial(s, _ids, f.Name, null)), _editable));
		}
		else
		{
			menu.Items.Add(Item(Glyphs.Change, L.T("Change…"), () =>
			{
				if (RowViews.TryGetValue(f.Name, out SlotRowView? v))
				{
					OpenPicker(s, v);
				}
			}, _editable));
		}
	}

	private static MenuFlyoutItem Item(string glyph, string text, Action action, bool enabled = true)
	{
		var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, IsEnabled = enabled };
		item.Click += (_, _) => Guard(text, action);
		return item;
	}

	private static Grid Fact(string glyph, TextBlock text)
	{
		var grid = new Grid { ColumnSpacing = 8 };
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		grid.Children.Add(Icon(glyph, 15, "TextSecondaryBrush", top: 2));
		Grid.SetColumn(text, 1);
		grid.Children.Add(text);
		return grid;
	}

	// ---- Names --------------------------------------------------------------------------------------

	private static FrameworkElement NamesSection(StudioSession s, SheetFacts facts)
	{
		NameRow[] copyable = facts.Names.Where(n => n.Copy != null).ToArray();
		var copyAll = TextButton(Glyphs.Copy, L.T("Copy all"), L.T("Copies every name, one per line"));
		var label = (TextBlock)((StackPanel)copyAll.Content).Children[1];
		copyAll.Click += (_, _) => Guard("copy all", () =>
		{
			Copy(s, string.Join("\r\n", copyable.Select(n => n.Label + ": " + n.Copy)));
			label.Text = L.F("Copied {0} names", copyable.Length);
			RenderMenu.Later(() => label.Text = L.T("Copy all"), TimeSpan.FromSeconds(2));
		});
		var body = new StackPanel { Padding = new Thickness(0, 0, 0, 8) };
		foreach (NameRow row in facts.Names)
		{
			body.Children.Add(NameRowView(s, row));
		}
		return Section("names", Glyphs.Names, L.T("Names"), L.F("{0} to copy", copyable.Length), copyAll, body);
	}

	private static FrameworkElement NameRowView(StudioSession s, NameRow r)
	{
		var grid = new Grid { MinHeight = 36, Padding = new Thickness(16, 4, 8, 4), ColumnSpacing = 8, Background = Transparent() };
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
		grid.Children.Add(Icon(r.Glyph, 13, "TextSecondaryBrush"));
		var label = new TextBlock { Text = r.Label, FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
		Grid.SetColumn(label, 1);
		grid.Children.Add(label);
		TextBlock value = r.Shown != null
			? new TextBlock { Text = r.Shown, FontSize = 13, Foreground = Brush("TextPrimaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center }
			: new TextBlock { Text = r.Sentence ?? "", FontSize = 12, Foreground = Brush("TextSecondaryBrush"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
		if (r.Shown != null && r.Mono)
		{
			value.FontFamily = Font("MonoFont");
			value.FontWeight = FontWeights.SemiLight;
		}
		if (r.Tip != null)
		{
			ToolTipService.SetToolTip(value, r.Tip);
		}
		Grid.SetColumn(value, 2);
		grid.Children.Add(value);
		if (r.Copy != null)
		{
			Button copy = CopyButton(s, () => r.Copy, L.F("Copy: {0}", r.Copy));
			Grid.SetColumn(copy, 3);
			grid.Children.Add(copy);
		}
		Hover(grid, () => false);
		var root = new ContentControl { Content = grid, IsTabStop = r.Copy != null, UseSystemFocusVisuals = true, HorizontalContentAlignment = HorizontalAlignment.Stretch, Tag = r };
		AutomationProperties.SetName(root, r.Label + ": " + (r.Shown ?? r.Sentence));
		return root;
	}

	// A section of the sheet: head 40 px (chevron, glyph, title, count, an action), its body folds and keeps its state.
	private static FrameworkElement Section(string key, string glyph, string title, string count, FrameworkElement? action, FrameworkElement body)
	{
		bool folded = Folded.Contains(key);
		var chevron = Icon(folded ? Glyphs.Right : Glyphs.Down, 10, "TextSecondaryBrush");
		var head = new Grid { Height = 40, Padding = new Thickness(16, 0, 8, 0), ColumnSpacing = 8, Background = Transparent() };
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		head.Children.Add(new StackPanel
		{
			Orientation = Orientation.Horizontal,
			Spacing = 8,
			VerticalAlignment = VerticalAlignment.Center,
			Children =
			{
				chevron,
				Icon(glyph, 13, "TextSecondaryBrush"),
				new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextPrimaryBrush"), VerticalAlignment = VerticalAlignment.Center },
				new TextBlock { Text = count, FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center },
			},
		});
		if (action != null)
		{
			Grid.SetColumn(action, 1);
			head.Children.Add(action);
		}
		body.Visibility = folded ? Visibility.Collapsed : Visibility.Visible;
		Hover(head, () => false);
		head.Tapped += (_, e) => Guard("section fold", () =>
		{
			if (e.OriginalSource is DependencyObject source && InsideButton(source, head))
			{
				return;
			}
			bool fold = body.Visibility == Visibility.Visible;
			body.Visibility = fold ? Visibility.Collapsed : Visibility.Visible;
			chevron.Glyph = fold ? Glyphs.Right : Glyphs.Down;
			if (fold)
			{
				Folded.Add(key);
			}
			else
			{
				Folded.Remove(key);
			}
		});
		return new StackPanel { BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(0, 1, 0, 0), Children = { head, body } };
	}

	// ---- The pin ------------------------------------------------------------------------------------

	private static double SectionTop() =>
		_section!.TransformToVisual((UIElement)_scroll!.Content).TransformPoint(new Point(0, 0)).Y;

	private static void UpdatePin(double offset)
	{
		if (_openSlot == null || _state.Column || _section!.Visibility != Visibility.Visible || _section.XamlRoot == null)
		{
			Unpin();
			return;
		}
		double top = SectionTop();
		bool want = offset > top + 0.5;
		if (want && !_pinned)
		{
			Pin(top);
		}
		else if (!want && _pinned)
		{
			Unpin();
		}
	}

	private static void Pin(double sectionTop)
	{
		var content = (UIElement)_scroll!.Content;
		double slotTop = PinSlot.TransformToVisual(content).TransformPoint(new Point(0, 0)).Y;
		double height = Block.ActualHeight;
		// The pinned head fills what lies between the section's top and the rows, so the rows do not jump.
		double head = Math.Max(32, slotTop - sectionTop);
		Control? focused = FocusedInBlock();
		PinSlot.Height = height;
		PinSlot.Children.Remove(Block);
		PinnedHead.Height = head;
		PinnedHead.Visibility = Visibility.Visible;
		_overlay!.Children.Add(Block);
		_overlay.Visibility = Visibility.Visible;
		_pinned = true;
		PlaceOverlay();
		Refocus(focused);
		StudioLog.Info(Part, $"pin on at offset {_scroll.VerticalOffset:0} (head {head:0} px, rows {height:0} px)");
	}

	// The overlay over the Inspector's top, as wide as the rows' slot and at its left.
	private static void PlaceOverlay()
	{
		if (!_pinned || _overlay == null || _scroll == null || PinSlot.XamlRoot == null)
		{
			return;
		}
		double left = PinSlot.TransformToVisual(_scroll).TransformPoint(new Point(0, 0)).X;
		_overlay.Width = PinSlot.ActualWidth;
		_overlay.Margin = new Thickness(_scroll.Margin.Left + left, _scroll.Margin.Top, 0, 0);
	}

	// A row that had the focus keeps it when the block moves between the Inspector and the overlay.
	private static Control? FocusedInBlock() =>
		Block.XamlRoot != null && FocusManager.GetFocusedElement(Block.XamlRoot) is Control c && IsIn(c, Block) ? c : null;

	private static void Refocus(Control? control)
	{
		if (control != null)
		{
			RenderMenu.Later(() => Guard("focus after pin", () => control.Focus(FocusState.Programmatic)));
		}
	}

	private static bool IsIn(DependencyObject element, DependencyObject container)
	{
		for (DependencyObject? d = element; d != null; d = VisualTreeHelper.GetParent(d))
		{
			if (d == container)
			{
				return true;
			}
		}
		return false;
	}

	private static void Unpin()
	{
		if (!_pinned)
		{
			return;
		}
		Control? focused = FocusedInBlock();
		_overlay!.Children.Clear();
		_overlay.Visibility = Visibility.Collapsed;
		PinnedHead.Visibility = Visibility.Collapsed;
		PinSlot.Children.Add(Block);
		PinSlot.ClearValue(FrameworkElement.HeightProperty);
		_pinned = false;
		Refocus(focused);
		StudioLog.Info(Part, $"pin off at offset {_scroll!.VerticalOffset:0}");
	}

	// ---- Keys (RenderMenu.HandleKey, MainWindow.OnPreviewKeyDown) -------------------------------------

	// Acts only when the focus is inside the slot rows or the sheet: Esc closes the sheet, Enter opens the focused
	// slot, Up and Down move between slot rows, F2 opens the picker, Ctrl+C copies the focused name row.
	public static bool HandleKey(Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
	{
		try
		{
			if (args is not KeyRoutedEventArgs e || _m == null || Host.XamlRoot == null)
			{
				return false;
			}
			if (FocusManager.GetFocusedElement(Host.XamlRoot) is not DependencyObject focused || !Inside(focused))
			{
				return false;
			}
			StudioSession? s = _m.Session;
			bool ctrl = (GetKeyState(0x11) & 0x8000) != 0, alt = (GetKeyState(0x12) & 0x8000) != 0;
			ContentControl? owner = Owner(focused);
			switch (e.Key)
			{
				case VirtualKey.D when ctrl && (GetKeyState(0x10) & 0x8000) != 0 && _openSlot != null:
					SetColumn(!_state.Column);
					break;
				case VirtualKey.Escape when focused is FrameworkElement { Tag: FieldKey field }:
					field.Cancel();
					break;
				case VirtualKey.Left when alt && _reading != null && _level == 0 && s != null:
					_reading = null;
					BuildSheet(s);
					break;
				case VirtualKey.Left when alt && _level > 0 && s != null:
					ShowLevel(s, 0);
					break;
				case VirtualKey.F when ctrl && _filterBox?.XamlRoot != null:
					_filterBox.Focus(FocusState.Keyboard);
					_filterBox.SelectAll();
					break;
				case VirtualKey.Enter when owner?.Tag is ChainLevel level && focused == owner && level.Error == null && s != null:
					ShowLevel(s, level.Depth);
					break;
				case VirtualKey.Escape when _openSlot != null:
					Close(restore: true, focusRow: true);
					break;
				case VirtualKey.Enter when owner?.Tag is SlotFact f && focused == owner:
					Open(f.Name);
					break;
				case VirtualKey.Enter when owner?.Tag is "fold" && focused == owner && s != null:
					ToggleFold(s);
					break;
				case VirtualKey.F2 when owner?.Tag is SlotFact f && s != null && RowViews.TryGetValue(f.Name, out SlotRowView? v):
					OpenPicker(s, v);
					break;
				case VirtualKey.Up or VirtualKey.Down when owner != null && focused == owner && owner.Tag is SlotFact or "fold":
					int i = Rows.Children.IndexOf(owner) + (e.Key == VirtualKey.Down ? 1 : -1);
					if (i >= 0 && i < Rows.Children.Count && Rows.Children[i] is Control next)
					{
						next.Focus(FocusState.Keyboard);
					}
					break;
				case VirtualKey.C when ctrl && owner?.Tag is NameRow { Copy: { } value } && s != null:
					Copy(s, value);
					break;
				default:
					return false;
			}
			e.Handled = true;
			return true;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "material sheet key not handled", ex);
			return false;
		}
	}

	private static bool Inside(DependencyObject element)
	{
		for (DependencyObject? d = element; d != null; d = VisualTreeHelper.GetParent(d))
		{
			if (d == Host || d == Block || d == _columnHost)
			{
				return true;
			}
		}
		return false;
	}

	private static ContentControl? Owner(DependencyObject element)
	{
		for (DependencyObject? d = element; d != null; d = VisualTreeHelper.GetParent(d))
		{
			if (d is ContentControl { Tag: SlotFact or NameRow or ChainLevel or "fold" } c)
			{
				return c;
			}
		}
		return null;
	}

	private static bool InsideButton(DependencyObject source, DependencyObject stop)
	{
		for (DependencyObject? d = source; d != null && d != stop; d = VisualTreeHelper.GetParent(d))
		{
			if (d is ButtonBase)
			{
				return true;
			}
		}
		return false;
	}

	// ---- Copy ---------------------------------------------------------------------------------------

	private static void Copy(StudioSession s, string value)
	{
		var package = new DataPackage();
		package.SetText(value);
		Clipboard.SetContent(package);
		MaterialStudio.SetStatus(s, L.F("Copied: {0}", value));
		StudioLog.Info(Part, "copied " + value.Length + " characters");
	}

	private static Button CopyButton(StudioSession s, Func<string?> value, string tip)
	{
		Button button = IconButton(Glyphs.Copy, tip);
		var icon = (FontIcon)button.Content;
		button.Click += (_, _) => Guard("copy", () =>
		{
			if (value() is { } text)
			{
				Copy(s, text);
				icon.Glyph = Glyphs.Check;
				icon.Foreground = Brush("SuccessBrush");
				RenderMenu.Later(() => { icon.Glyph = Glyphs.Copy; icon.Foreground = Brush("TextSecondaryBrush"); }, TimeSpan.FromSeconds(2));
			}
		});
		return button;
	}

	// ---- Building blocks ----------------------------------------------------------------------------

	private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

	private static FontFamily Font(string key) => (FontFamily)Application.Current.Resources[key];

	private static SolidColorBrush Transparent() => new(Color.FromArgb(0, 0, 0, 0));

	internal static SolidColorBrush Hex(string hex)
	{
		uint v = Convert.ToUInt32(hex.TrimStart('#'), 16);
		return hex.Length == 9
			? new SolidColorBrush(Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v))
			: new SolidColorBrush(Color.FromArgb(255, (byte)(v >> 16), (byte)(v >> 8), (byte)v));
	}

	private static FontIcon Icon(string glyph, double size, string brush, double top = 0) => new()
	{
		Glyph = glyph,
		FontSize = size,
		FontFamily = Font("IconFont"),
		Foreground = Brush(brush),
		VerticalAlignment = top > 0 ? VerticalAlignment.Top : VerticalAlignment.Center,
		Margin = new Thickness(0, top, 0, 0),
	};

	// Hover #2C2E33, press #33363C; a selected row keeps its own ground.
	private static void Hover(Panel ground, Func<bool> selected)
	{
		ground.PointerEntered += (_, _) => { if (!selected()) ground.Background = Hex("#2C2E33"); };
		ground.PointerExited += (_, _) => { if (!selected()) ground.Background = Transparent(); };
		ground.PointerPressed += (_, _) => { if (!selected()) ground.Background = Hex("#33363C"); };
		ground.PointerReleased += (_, _) => { if (!selected()) ground.Background = Hex("#2C2E33"); };
	}

	private static void Colors(Button b, Brush normal, Brush hover, Brush pressed, Brush text, Brush textPressed)
	{
		b.Background = normal;
		b.Foreground = text;
		b.Resources["ButtonBackground"] = normal;
		b.Resources["ButtonBackgroundPointerOver"] = hover;
		b.Resources["ButtonBackgroundPressed"] = pressed;
		b.Resources["ButtonForeground"] = text;
		b.Resources["ButtonForegroundPointerOver"] = text;
		b.Resources["ButtonForegroundPressed"] = textPressed;
		b.Resources["ButtonBackgroundDisabled"] = normal;
		b.Resources["ButtonForegroundDisabled"] = Brush("TextTertiaryBrush");
		b.Resources["ButtonBorderBrush"] = Transparent();
		b.Resources["ButtonBorderBrushPointerOver"] = Transparent();
		b.Resources["ButtonBorderBrushPressed"] = Transparent();
	}

	// A text button: glyph 12 in second ink, label 12, no fill (Change…, Close, Copy all).
	private static Button TextButton(string glyph, string label, string tip)
	{
		var b = new Button
		{
			Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Icon(glyph, 12, "TextSecondaryBrush"), new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center } } },
			Height = 28,
			Padding = new Thickness(8, 0, 8, 0),
			CornerRadius = new CornerRadius(3),
			BorderThickness = new Thickness(0),
		};
		Colors(b, Transparent(), Hex("#33363C"), Hex("#33363C"), Brush("TextPrimaryBrush"), new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)));
		ToolTipService.SetToolTip(b, tip);
		AutomationProperties.SetName(b, label);
		return b;
	}

	// An icon button, Studio's PaneIconButtonStyle (26 x 26), glyph 13.
	private static Button IconButton(string glyph, string tip)
	{
		var b = new Button { Style = (Style)Application.Current.Resources["PaneIconButtonStyle"], Content = Icon(glyph, 13, "TextSecondaryBrush") };
		ToolTipService.SetToolTip(b, tip);
		AutomationProperties.SetName(b, tip);
		return b;
	}

	// A filled button: the primary one (#5A97DE, dark text) or a standard one (#2A2C31).
	private static Button Filled(string glyph, string label, bool primary, string tip)
	{
		Brush text = primary ? Hex("#0A1220") : Brush("TextPrimaryBrush");
		var icon = new FontIcon { Glyph = glyph, FontSize = 13, FontFamily = Font("IconFont"), Foreground = text, VerticalAlignment = VerticalAlignment.Center };
		var b = new Button
		{
			Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { icon, new TextBlock { Text = label, FontSize = 13, FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center } } },
			Height = 32,
			Padding = new Thickness(12, 0, 12, 0),
			CornerRadius = new CornerRadius(3),
			BorderThickness = new Thickness(primary ? 0 : 1),
			BorderBrush = Hex("#12FFFFFF"),
		};
		if (primary)
		{
			Colors(b, Hex("#5A97DE"), Hex("#4F8BD0"), Hex("#4680C2"), text, text);
		}
		else
		{
			Colors(b, Hex("#2A2C31"), Hex("#33363C"), Hex("#33363C"), text, new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)));
		}
		ToolTipService.SetToolTip(b, tip);
		AutomationProperties.SetName(b, label);
		return b;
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
