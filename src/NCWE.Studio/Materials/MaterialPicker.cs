// SPDX-License-Identifier: GPL-3.0-only
// The slot picker of the material sheet.
// A 540 px flyout beside the slot row: four tabs (Project, Bank, This mesh, Game), a search field, one row per
// material (sphere 36, name, where it comes from, Read). Pointing at a row or focusing it tries the material on the
// slot; a click or Enter puts it on and closes; Space or Read shows it in the sheet without wearing it.
// The lists are Studio's own (MainWindow.PickerSections, GameChoices) and a choice is put on by Studio's ApplyChoice,
// so a pick is one undo step as in Studio's picker. The tab is Studio's _pickerFilter, kept between pickers.
// The MCP picker (MainWindow.OpenMaterialPicker) still opens Studio's own picker from its hidden rows and chooses
// through _openPicker: this flyout does not replace it.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NCWE.Core;
using NCWE.Formats;
using Windows.System;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

// A MainWindow.MaterialChoice read by reflection.
internal sealed class PickerChoice
{
	public required object Raw;

	public required string Name, Detail;

	public string? ProjectId, BankId, GamePath;

	public (ulong Mesh, string Slot)? OwnSlot;

	public required Func<SurfaceMaterial?> Surface;

	public bool IsRestore => ProjectId == null && BankId == null && GamePath == null && OwnSlot == null;

	public static PickerChoice Of(object raw)
	{
		var c = (MainWindow.MaterialChoice)raw;
		return new PickerChoice
		{
			Raw = raw,
			Name = c.Name,
			Detail = c.Detail,
			ProjectId = c.ProjectId,
			BankId = c.BankId,
			GamePath = c.GamePath,
			OwnSlot = c.OwnSlot,
			Surface = c.Surface,
		};
	}
}

internal static partial class MaterialSheet
{
	// The picker's tabs, with Studio's PickerFilter values (All 0, Project 1, Bank 2,
	// Mesh 3, Game 4).
	private static readonly (int Filter, string Glyph, Func<string> Label)[] PickerTabs =
	{
		(1, Glyphs.Project, () => L.T("Project")),
		(2, Glyphs.Bank, () => L.T("Bank")),
		(3, Glyphs.Mesh, () => L.T("This mesh")),
		(4, Glyphs.Game, () => L.T("Game")),
	};

	private static Flyout? _picker;

	// For the check steps (MaterialChecks.cs): choose a tab and a search, read the n-th listed material.
	private static Action<int, string>? _pickerDrive;

	private static Action<int>? _pickerRead;

	private static void OpenPicker(StudioSession s, SlotRowView v)
	{
		if (!_editable || _mesh == null)
		{
			return;
		}
		_picker?.Hide();
		_picker = PickerFlyout(s, v);
		_picker.ShowAt(v.Root);
	}

	private static Flyout PickerFlyout(StudioSession s, SlotRowView row)
	{
		SlotFact f = row.Fact;
		MeshReference mesh = _mesh!;
		string[] ids = _ids;
		IReadOnlyList<MeshMaterialInfo> own = _m!.MaterialInfos;
		object owner = new();
		object previews = new();
		var shown = new List<PickerChoice>();
		int fills = 0;

		var panel = new Grid { Width = 540, RowSpacing = 10 };
		for (int i = 0; i < 5; i++)
		{
			panel.RowDefinitions.Add(new RowDefinition { Height = i == 3 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
		}
		var title = new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextPrimaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis };
		title.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = L.T("Material of slot ") });
		title.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = MaterialNames.Short(f.Name), FontFamily = Font("MonoFont") });
		ToolTipService.SetToolTip(title, f.Real != null ? MaterialFacts.Line1(f.Real, false) : f.Name);
		panel.Children.Add(title);

		var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
		Grid.SetRow(tabs, 1);
		panel.Children.Add(tabs);
		var search = new TextBox { FontSize = 13, Height = 32, MinHeight = 32 };
		AutomationProperties.SetName(search, L.T("Search"));
		Grid.SetRow(search, 2);
		panel.Children.Add(search);
		var list = new StackPanel();
		var scroll = new ScrollViewer { Content = list, Height = 432, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Disabled };
		Grid.SetRow(scroll, 3);
		panel.Children.Add(scroll);
		var footer = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
		Grid.SetRow(footer, 4);
		panel.Children.Add(footer);

		var style = new Style(typeof(FlyoutPresenter));
		style.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, 600.0));
		style.Setters.Add(new Setter(FrameworkElement.MaxHeightProperty, double.PositiveInfinity));
		style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(14, 12, 14, 12)));
		style.Setters.Add(new Setter(Control.BackgroundProperty, Hex("#2B2D31")));
		var flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.LeftEdgeAlignedTop, FlyoutPresenterStyle = style, ShouldConstrainToRootBounds = true };

		int filter = PickerFilter();
		if (!PickerTabs.Any(t => t.Filter == filter))
		{
			filter = 1;
		}
		foreach ((int tabFilter, string glyph, Func<string> label) in PickerTabs)
		{
			Button tab = Choice(label(), tabFilter == filter);
			tab.Tag = tabFilter;
			tab.Click += (_, _) => Guard("picker tab", () =>
			{
				filter = tabFilter;
				SetPickerFilter(tabFilter);
				foreach (Button b in tabs.Children.OfType<Button>())
				{
					Chosen(b, (int)b.Tag == tabFilter);
				}
				Fill();
			});
			tabs.Children.Add(tab);
		}

		Button Foot(string glyph, string text, string tip, Action action)
		{
			Button b = TextButton(glyph, text, tip);
			b.Click += (_, _) => Guard(text, () => { flyout.Hide(); action(); });
			footer.Children.Add(b);
			return b;
		}
		Foot(Glyphs.Reset, L.T("Mesh's own"), L.T("Back to the mesh's own material"), () => _m.Applied(s, MaterialStudio.ApplyMaterial(s, ids, f.Name, null))).IsEnabled = f.Worn != null;
		Foot(Glyphs.Add, L.T("New material…"), L.T("A new material for this slot, in Studio's dialog"), () => _ = _m.Bridge.Window.NewMaterialForSlotAsync(s, ids, f.Name));
		Foot("", L.T("Add ▸ Materials"), L.T("Studio's material panel: drag one onto the mesh or a slot"), () => _m.Bridge.Window.ShowAddCategory("Materials"));

		var debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
		debounce.Tick += (_, _) => { debounce.Stop(); Guard("picker search", Fill); };
		search.TextChanged += (_, _) => { debounce.Stop(); debounce.Start(); };
		search.KeyDown += (_, e) => Guard("picker search key", () =>
		{
			if (e.Key == VirtualKey.Down && list.Children.OfType<ContentControl>().FirstOrDefault() is { } first)
			{
				first.Focus(FocusState.Keyboard);
				e.Handled = true;
			}
		});

		flyout.Opened += (_, _) => Guard("picker opened", () =>
		{
			MaterialStudio.TryMaterial(s, _m.Trying(ids, null, null), owner);
			search.Focus(FocusState.Programmatic);
			StudioLog.Info(Part, $"picker open on slot {f.Index} {f.Name}, tab {filter}");
		});
		flyout.Closed += (_, _) => Guard("picker closed", () =>
		{
			MaterialStudio.EndTrial(s, owner);
			_m.CancelPreviews(previews);
			debounce.Stop();
			if (_picker == flyout)
			{
				_picker = null;
			}
			row.Root.Focus(FocusState.Programmatic);
		});
		_pickerDrive = (tab, query) =>
		{
			filter = tab;
			SetPickerFilter(tab);
			foreach (Button b in tabs.Children.OfType<Button>())
			{
				Chosen(b, (int)b.Tag == tab);
			}
			search.Text = query;
			debounce.Stop();
			Fill();
		};
		_pickerRead = n =>
		{
			if (n >= 0 && n < shown.Count)
			{
				ReadChoice(s, shown[n], f);
			}
		};
		Fill();
		return flyout;

		void Fill()
		{
			_m.CancelPreviews(previews);
			previews = new object();
			int fill = ++fills;
			list.Children.Clear();
			shown.Clear();
			string query = search.Text.Trim();
			search.PlaceholderText = filter == 4 ? L.T("A game material: 2 letters or more (concrete, metal, neon, glass…)") : L.T("Search by name, category or file");
			if (filter != 4)
			{
				foreach ((string section, List<PickerChoice> items) in Sections(s, mesh, own, query, filter))
				{
					Section(section, items);
				}
				if (list.Children.Count == 0)
				{
					list.Children.Add(Hint(query.Length > 0 ? L.F("Nothing matches “{0}”.", query) : L.T("Nothing here yet.")));
				}
				return;
			}
			if (query.Length < 2)
			{
				list.Children.Add(Hint(L.T("Type 2 letters or more: the game holds thousands of materials.")));
				return;
			}
			TextBlock searching = Hint(L.T("Searching the game's materials…"));
			list.Children.Add(searching);
			Studio(s, query, fill);
		}

		async void Studio(StudioSession session, string query, int fill)
		{
			try
			{
				List<PickerChoice> found = await System.Threading.Tasks.Task.Run(() => GameChoices(session, query));
				if (fill != fills)
				{
					return;
				}
				list.Children.Clear();
				if (found.Count == 0)
				{
					list.Children.Add(Hint(L.F("Nothing matches “{0}”.", query)));
					return;
				}
				Section(L.F("The game · {0}", found.Count), found);
				StudioLog.Info(Part, $"picker game search \"{query}\": {found.Count} material(s)");
			}
			catch (Exception ex)
			{
				list.Children.Clear();
				list.Children.Add(Hint(L.F("The game's materials were not searched: {0}", ex.Message)));
				StudioLog.Error(Part, "picker game search failed", ex);
			}
		}

		void Section(string text, IEnumerable<PickerChoice> items)
		{
			list.Children.Add(new TextBlock { Text = text, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextSecondaryBrush"), Margin = new Thickness(4, 8, 0, 4) });
			foreach (PickerChoice c in items)
			{
				list.Children.Add(PickerRow(s, c, f, ids, owner, previews, flyout, list));
				shown.Add(c);
			}
		}
	}

	private static TextBlock Hint(string text) => new() { Text = text, FontSize = 12, Foreground = Brush("TextSecondaryBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 8, 4, 0) };

	private static FrameworkElement PickerRow(StudioSession s, PickerChoice c, SlotFact f, string[] ids, object owner, object previews, Flyout flyout, StackPanel list)
	{
		bool current = c.IsRestore ? f.Worn == null && f.Origin != SlotOrigin.Project : c.ProjectId != null && c.ProjectId == f.Worn?.Id;
		var grid = new Grid { Height = 52, Padding = new Thickness(8, 0, 4, 0), ColumnSpacing = 10, Background = current ? Hex("#283648") : Transparent() };
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		var image = new Image { Stretch = Stretch.UniformToFill };
		var sphere = new Border { Width = 36, Height = 36, CornerRadius = new CornerRadius(18), Background = Brush("PaneHeaderBrush"), Child = image, VerticalAlignment = VerticalAlignment.Center };
		if (c.IsRestore)
		{
			sphere.Child = Icon(Glyphs.Reset, 15, "TextSecondaryBrush");
		}
		grid.Children.Add(sphere);
		SurfaceMaterial? surface = null;
		bool ready = false;
		void Load()
		{
			if (ready)
			{
				return;
			}
			ready = true;
			try
			{
				surface = c.Surface();
			}
			catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or FileNotFoundException)
			{
				StudioLog.Warn(Part, $"picker: {c.Name} not drawn: {ex.Message}");
			}
			if (surface != null)
			{
				_m!.Preview(s, previews, surface, 160, bitmap => image.Source = bitmap);
			}
		}
		if (!c.IsRestore)
		{
			RenderMenu.Later(() => Guard("picker preview", Load));
		}
		string where = c.GamePath != null ? Path.GetDirectoryName(c.GamePath) ?? "" : c.Detail;
		var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
		text.Children.Add(new TextBlock { Text = c.Name, FontSize = 13, FontFamily = Font("MonoFont"), FontWeight = current ? FontWeights.SemiBold : FontWeights.SemiLight, Foreground = Brush("TextPrimaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
		text.Children.Add(new TextBlock { Text = where, FontSize = 12, Foreground = Brush("TextSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
		ToolTipService.SetToolTip(text, (c.GamePath ?? c.Name) + (c.Detail.Length > 0 && c.GamePath == null ? "\n" + c.Detail : ""));
		Grid.SetColumn(text, 1);
		grid.Children.Add(text);
		Button read = TextButton(Glyphs.Info, L.T("Show in sheet"), L.T("Shows this material in the sheet without putting it on (Space)"));
		read.IsEnabled = !c.IsRestore;
		read.VerticalAlignment = VerticalAlignment.Center;
		Grid.SetColumn(read, 2);
		grid.Children.Add(read);

		var root = new ContentControl { Content = grid, IsTabStop = true, UseSystemFocusVisuals = true, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
		AutomationProperties.SetName(root, c.Name + ", " + where);
		void TryIt()
		{
			Load();
			if (c.IsRestore)
			{
				MaterialStudio.TryMaterial(s, _m!.Trying(ids, null, null), owner);
			}
			else if (surface != null)
			{
				MaterialStudio.TryMaterial(s, _m!.Trying(ids, f.Name, surface), owner);
			}
		}
		void PutOn()
		{
			flyout.Hide();
			_reading = null;
			_m!.Applied(s, _m.ApplyChoice(s, ids, f.Name, c.Raw));
			StudioLog.Info(Part, $"picker: {c.Name} put on slot {f.Name}");
		}
		grid.PointerEntered += (_, _) => Guard("picker try", () => { if (!current) grid.Background = Hex("#2C2E33"); TryIt(); });
		grid.PointerExited += (_, _) => Guard("picker untry", () => { if (!current) grid.Background = Transparent(); MaterialStudio.TryMaterial(s, _m!.Trying(ids, null, null), owner); });
		root.GotFocus += (_, _) => Guard("picker focus try", TryIt);
		root.Tapped += (_, e) => Guard("picker put on", () =>
		{
			if (e.OriginalSource is DependencyObject source && InsideButton(source, root))
			{
				return;
			}
			PutOn();
		});
		read.Click += (_, _) => Guard("picker read", () => ReadChoice(s, c, f));
		root.KeyDown += (_, e) => Guard("picker key", () =>
		{
			int i = list.Children.IndexOf(root);
			switch (e.Key)
			{
				case VirtualKey.Enter:
					PutOn();
					break;
				case VirtualKey.Space when !c.IsRestore:
					ReadChoice(s, c, f);
					break;
				case VirtualKey.Down or VirtualKey.Up:
					int step = e.Key == VirtualKey.Down ? 1 : -1;
					for (int j = i + step; j >= 0 && j < list.Children.Count; j += step)
					{
						if (list.Children[j] is ContentControl next)
						{
							next.Focus(FocusState.Keyboard);
							next.StartBringIntoView();
							break;
						}
					}
					break;
				default:
					return;
			}
			e.Handled = true;
		});
		return root;
	}

	// ---- Studio's lists -----------------------------------------------------------------------------

	private static int PickerFilter() => (int)_m!.Bridge.Window._pickerFilter;

	private static void SetPickerFilter(int value)
	{
		_m!.Bridge.Window._pickerFilter = (MainWindow.PickerFilter)value;
	}

	// MainWindow.PickerSections: the project's, the bank's and this mesh's materials, by section.
	private static IEnumerable<(string Section, List<PickerChoice> Items)> Sections(StudioSession s, MeshReference mesh, IReadOnlyList<MeshMaterialInfo> own, string query, int filter)
	{
		foreach ((string section, List<MainWindow.MaterialChoice> items) in _m!.Bridge.Window.PickerSections(s, mesh, own, query, (MainWindow.PickerFilter)filter))
		{
			yield return (section, items.Select(i => PickerChoice.Of(i)).ToList());
		}
	}

	// MainWindow.GameChoices: game material files whose path holds the query, 48 at most.
	private static List<PickerChoice> GameChoices(StudioSession s, string query)
	{
		IEnumerable found = MainWindow.GameChoices(s, query);
		return found.Cast<object>().Select(PickerChoice.Of).ToList();
	}

	// ---- Read: a picker material in the sheet, not worn ----------------------------------------------

	private static ShownSheet? _reading;

	private static void ReadChoice(StudioSession s, PickerChoice c, SlotFact slot)
	{
		if (_openSlot != slot.Name)
		{
			Open(slot.Name);
		}
		int generation = ++_readGeneration;
		ReadAsync(s, c, slot, generation);
	}

	private static int _readGeneration;

	private static async void ReadAsync(StudioSession s, PickerChoice c, SlotFact slot, int generation)
	{
		try
		{
			SurfaceMaterial? surface = c.Surface();
			GameArchiveIndex? index = MaterialStudio.Index(s);
			EditorDocument doc = MaterialStudio.Document(s);
			ShownSheet read = await System.Threading.Tasks.Task.Run(() =>
			{
				CustomMaterial? definition = null;
				string? path = c.GamePath;
				SlotOrigin origin = SlotOrigin.External;
				if (c.ProjectId != null && doc.Materials.TryGetValue(c.ProjectId, out ProjectMaterial? pm))
				{
					(definition, origin) = (pm.Material, SlotOrigin.Project);
				}
				else if (c.BankId != null)
				{
					(definition, origin) = (MaterialStudio.Bank(s)?.Get(c.BankId)?.Material, SlotOrigin.Project);
				}
				else if (c.OwnSlot is { } own && index != null)
				{
					(definition, origin) = (index.ImportSlotMaterial(own.Mesh, own.Slot, true).Material, SlotOrigin.Local);
				}
				else if (path != null && index != null)
				{
					definition = path.EndsWith(".mi", StringComparison.OrdinalIgnoreCase)
						? index.ImportMaterialFile(path, true).Material
						: new CustomMaterial(Path.GetFileNameWithoutExtension(path)) { Kind = CustomMaterialKind.Game, GameMaterial = path };
				}
				var names = new List<NameRow> { new(Glyphs.Rename, L.T("Material"), c.Name, c.Name, c.Name) };
				if (path != null)
				{
					names.Add(new NameRow(Glyphs.Document, L.T("Material file"), Path.GetFileName(path), path, path));
				}
				var info = new GameArchiveIndex.SlotInfo(c.Name, path ?? "", path == null, 0);
				var fact = new SlotFact(slot.Index, info, origin, null, definition, null, surface, c.Name, c.Detail);
				string template = definition?.Kind == CustomMaterialKind.Instance && definition.BaseMaterial != null ? L.T("Instance of {0}") : "{0}";
				string? link = definition?.Kind == CustomMaterialKind.Instance ? Path.GetFileName(definition.BaseMaterial) : path != null ? Path.GetFileName(path) : null;
				var sheet = new SheetFacts(c.Name, Glyphs.Info, template, link, Glyphs.Info, L.F("Shown, not worn: {0} keeps its material. Click its row in the picker to put it on.", slot.Name), true, false, names, definition, 0);
				return new ShownSheet(fact, sheet, MaterialValues.Read(s, fact, sheet));
			});
			if (generation != _readGeneration || _openSlot != slot.Name)
			{
				return;
			}
			_reading = read;
			_level = 0;
			_allValues = false;
			BuildSheet(s);
			StudioLog.Info(Part, $"picker read: {c.Name} ({read.Chain.Levels.Count} levels) in the sheet of slot {slot.Name}");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "picker read of " + c.Name + " failed", ex);
		}
	}

	// The head of a read material: what it is, that it is not worn, and the way back.
	private static FrameworkElement ReadingIdentity(StudioSession s, ShownSheet read)
	{
		var grid = new Grid { Background = Brush("PaneHeaderBrush"), Padding = new Thickness(16, 12, 16, 14), ColumnSpacing = 16, RowSpacing = 10 };
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		Button back = TextButton("", L.F("Back to {0}", _shown?.Sheet.Title ?? read.Fact.Name), L.T("The slot's own sheet again (Alt+Left)"));
		back.HorizontalAlignment = HorizontalAlignment.Left;
		back.Margin = new Thickness(-8, 0, 0, 0);
		back.Click += (_, _) => Guard("back from read", () => { _reading = null; BuildSheet(s); });
		Grid.SetColumnSpan(back, 2);
		grid.Children.Add(back);
		var image = new Image { Stretch = Stretch.UniformToFill };
		var sphere = new Border { Width = 88, Height = 88, CornerRadius = new CornerRadius(44), Background = Brush("SidebarBackgroundBrush"), Child = image, VerticalAlignment = VerticalAlignment.Top };
		if (read.Fact.Surface != null)
		{
			_m!.Preview(s, _previewOwner, read.Fact.Surface, 160, bitmap => image.Source = bitmap);
		}
		Grid.SetRow(sphere, 1);
		grid.Children.Add(sphere);
		var title = new TextBlock { Text = read.Sheet.Title, FontSize = 20, LineHeight = 28, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextPrimaryBrush"), TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis };
		var kind = new TextBlock { FontSize = 14, LineHeight = 20, Foreground = Brush("TextPrimaryBrush"), TextWrapping = TextWrapping.Wrap };
		int hole = read.Sheet.KindTemplate.IndexOf("{0}", StringComparison.Ordinal);
		if (hole >= 0 && read.Sheet.KindLink != null)
		{
			kind.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = read.Sheet.KindTemplate[..hole] });
			kind.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = read.Sheet.KindLink, FontFamily = Font("MonoFont"), Foreground = Hex("#74A9E6") });
			kind.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = read.Sheet.KindTemplate[(hole + 3)..] });
		}
		var right = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Children = { title } };
		if (kind.Inlines.Count > 0)
		{
			right.Children.Add(Fact(Glyphs.Chain, kind));
		}
		right.Children.Add(Fact(Glyphs.Info, new TextBlock { Text = read.Sheet.Status, FontSize = 13, Foreground = Brush("TextSecondaryBrush"), TextWrapping = TextWrapping.Wrap }));
		Grid.SetRow(right, 1);
		Grid.SetColumn(right, 1);
		grid.Children.Add(right);
		return grid;
	}
}
