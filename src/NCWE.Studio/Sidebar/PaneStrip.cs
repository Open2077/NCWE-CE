// SPDX-License-Identifier: GPL-3.0-only
// The icon column of the right pane. Studio's page drop-down
// (SidebarTabs: Inspector, Add, NIF, Population, World, Project, Live) is hidden, and a column of icons on the
// pane's left takes its place. Above a line, one icon per page, taken from the drop-down's own items (glyph and
// A part icon isolates its section; the Inspector's Transform stays on top whatever is isolated. Add has no
// parts: its big category tiles stay in its page. The page's name, and the part's, is the title above the content.
// Page switches go through Studio's ShowTab, so OnSidebarTab and every other caller keep working.
// A section is isolated by its MaxHeight, never its Visibility: Studio shows and hides sections by selection.
// The column sits inside the pane's own Grid (the parent of InspectorPanel): that Grid stays Sidebar's row 2 child,
// which LibraryDock.cs moves between rows when the Outliner goes to the dock zone.
// A right-click on the column, or Preferences, shows or hides a word under each icon: StudioPrefs.InspectorLabels.
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

internal static class PaneStrip
{
	private const string Part = "pane";

	// Studio's pages: the drop-down item, the ShowTab tag and the panel it shows. Live stays out of the column:
	// the title bar's Collaborate button opens it.
	private static readonly (string Item, string Tag, string Panel)[] Pages =
	{
		("InspectorTab", "Inspector", "InspectorPanel"), ("AddTab", "Add", "AddPanel"), ("NifTab", "NIF", "NifPanel"),
		("PopulationTab", "Population", "PopulationPanel"), ("WorldTab", "World", "WorldPanel"), ("ProjectTab", "Project", "ProjectPanel"),
	};

	// The MainWindow control the Pages table names.
	private static object? Named(string name)
	{
		MainWindow w = _studio!.Window;
		return name switch
		{
			"InspectorTab" => w.InspectorTab, "AddTab" => w.AddTab, "NifTab" => w.NifTab,
			"PopulationTab" => w.PopulationTab, "WorldTab" => w.WorldTab, "ProjectTab" => w.ProjectTab,
			"InspectorPanel" => w.InspectorPanel, "AddPanel" => w.AddPanel, "NifPanel" => w.NifPanel,
			"PopulationPanel" => w.PopulationPanel, "WorldPanel" => w.WorldPanel, "ProjectPanel" => w.ProjectPanel,
			_ => throw new ArgumentException("not a page of the Pages table: " + name, nameof(name)),
		};
	}

	// Section icons by x:Name, from the glyphs Studio gives the same things in its Add tiles; others get a page glyph.
	private static readonly Dictionary<string, string> SectionGlyphs = new()
	{
		["ArrangeSection"] = "\uE8A9", ["StreamingSection"] = "\uE896", ["LightSection"] = "\uE781", ["DoorSection"] = "\uE8A1",
		["ResourceSection"] = "\uE8B5", ["DecalSection"] = "\uE790", ["SoundSection"] = "\uE767", ["CustomSoundSection"] = "\uE767",
		["CollisionSection"] = "\uE81E", ["RoadSection"] = "\uE804", ["ElevatorSection"] = "\uE8CB", ["InfoSection"] = "\uE946",
		["MaterialsSection"] = "\uE771", ["LayerSection"] = "\uE81E",
		["WorldMap"] = "\uE707", ["WorldGoTo"] = "\uE724", ["WorldBookmarks"] = "\uE718", ["WorldDisplay"] = "\uE7B3", ["WorldStreaming"] = "\uE896",
		["ProjectRecent"] = "\uE81C", ["ProjectExport"] = "\uEDE1", ["ProjectGame"] = "\uE7FC", ["InspectorRepeat"] = "\uE8EE",
		["NodeReferenceSection"] = "\uE71B", ["NifEditSettings"] = "\uE713", ["NifEditPreview"] = "\uE7B3",
		["PopulationLibrary"] = "\uE8F1", ["PopulationScene"] = "\uE80F", ["PopulationSelection"] = "\uE8B3", ["PopulationProfiles"] = "\uE77B",
	};

	// Studio's own page glyphs, for a page whose drop-down item is not readable (the selected one is shown in the
	// drop-down's box, its content elsewhere).
	private static readonly Dictionary<string, string> PageGlyphs = new()
	{
		["Inspector"] = "\uE90F", ["Add"] = "\uE710", ["NIF"] = "\uE768", ["Population"] = "\uE716", ["World"] = "\uE909", ["Project"] = "\uE8B7",
	};

	private static readonly Dictionary<string, (string Glyph, string Name)> PageLooks = new();

	private const string AllGlyph = "\uE8FD", OtherGlyph = "\uE7C3";

	private static StudioBridge? _studio;

	private static ComboBox? _tabs;

	private static readonly StackPanel Column = new() { Spacing = 2, Padding = new Thickness(4, 6, 4, 6) };

	private static readonly TextBlock Title = new() { FontSize = 12, CharacterSpacing = 60, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 8, 0), TextTrimming = TextTrimming.CharacterEllipsis };

	private static FrameworkElement? _transform;

	private static readonly Dictionary<string, string?> Isolated = new();

	private static bool _labels, _queued, _sizing;

	private static ColumnDefinition? _sideColumn;

	private static double _added;

	public static void Attach(StudioBridge studio)
	{
		_studio = studio;
		_tabs = studio.Window.SidebarTabs;
		FrameworkElement inspector = studio.Window.InspectorPanel;
		Grid pane = inspector.Parent as Grid ?? throw new InvalidOperationException("InspectorPanel is not in a Grid");
		if (pane.ColumnDefinitions.Count > 0)
		{
			throw new InvalidOperationException("the pane's Grid already has columns");
		}
		_transform = studio.Window.TransformSection as FrameworkElement;
		_labels = StudioPrefs.InspectorLabels;
		StudioPrefs.Consumes(nameof(StudioPrefs.InspectorLabels));
		// The column on the left of every row of the pane; the page title where the drop-down was.
		pane.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		pane.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		foreach (FrameworkElement child in pane.Children.OfType<FrameworkElement>())
		{
			Grid.SetColumn(child, 1);
		}
		var strip = new Border
		{
			Child = new ScrollViewer { Content = Column, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollMode = ScrollMode.Disabled },
			Background = Brush("PaneHeaderBrush"),
			BorderBrush = Brush("HairlineBrush"),
			BorderThickness = new Thickness(0, 0, 1, 0),
		};
		_sideColumn = studio.Window.SidebarColumn as ColumnDefinition;
		strip.SizeChanged += (_, e) => Guard("widen the sidebar", () => FitSidebar(e.NewSize.Width));
		_sideColumn?.RegisterPropertyChangedCallback(ColumnDefinition.WidthProperty, (_, _) =>
		{
			if (!_sizing)
			{
				RenderMenu.Later(() => Guard("keep the saved sidebar width", KeepSavedWidth));
			}
		});
		Grid.SetColumn(strip, 0);
		Grid.SetRowSpan(strip, Math.Max(1, pane.RowDefinitions.Count));
		pane.Children.Add(strip);
		Column.XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Enabled;
		Column.TabFocusNavigation = KeyboardNavigationMode.Once;
		strip.ContextFlyout = LabelsMenu();
		PlaceTitle();
		Guard("move the live panel under the Collaborate button", () => LiveFlyout.Attach(studio, _tabs));
		_tabs.SelectionChanged += (_, _) => Queue();
		// Studio shows and hides sections as the selection changes: the parts follow.
		foreach (StackPanel sections in Pages.Select(p => SectionsOf(p.Panel)).Where(s => s != null).Cast<StackPanel>())
		{
			foreach (FrameworkElement s in Sections(sections))
			{
				s.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => Queue());
			}
		}
		Build();
		StudioLog.Info(Part, $"icon column attached, {Pages.Length} pages, labels {(_labels ? "on" : "off")}");
	}

	// The drop-down hides; the title takes its place in the same parent.
	private static void PlaceTitle()
	{
		ComboBox tabs = _tabs!;
		Title.Foreground = Brush("TextSecondaryBrush");
		switch (tabs.Parent)
		{
			case Panel panel:
				panel.Children.Insert(panel.Children.IndexOf(tabs), Title);
				break;
			case Border border:
				var both = new Grid();
				border.Child = null;
				both.Children.Add(tabs);
				both.Children.Add(Title);
				border.Child = both;
				break;
			default:
				throw new InvalidOperationException("SidebarTabs sits in a " + tabs.Parent?.GetType().Name);
		}
		tabs.Visibility = Visibility.Collapsed;
	}

	private static void Queue()
	{
		if (_queued)
		{
			return;
		}
		_queued = true;
		RenderMenu.Later(() =>
		{
			_queued = false;
			Guard("rebuild the icon column", Build);
		});
	}

	private static string CurrentTag() => (_tabs!.SelectedItem as FrameworkElement)?.Tag as string ?? "Inspector";

	private static void Build()
	{
		string tag = CurrentTag();
		Column.Children.Clear();
		foreach (var (item, pageTag, _) in Pages)
		{
			if (Named(item) is not ComboBoxItem entry || entry.Visibility != Visibility.Visible)
			{
				continue;
			}
			var (glyph, name) = ItemLook(entry, pageTag);
			if (glyph != OtherGlyph)
			{
				PageLooks[pageTag] = (glyph, name);
			}
			else
			{
				(glyph, name) = PageLooks.TryGetValue(pageTag, out var known) ? known : (PageGlyphs.GetValueOrDefault(pageTag, OtherGlyph), name);
			}
			Column.Children.Add(Icon(glyph, name, page: true, on: pageTag == tag, () => Guard("show page " + pageTag, () => _studio.Window.ShowTab(pageTag))));
		}
		var page = Pages.FirstOrDefault(p => p.Tag == tag);
		StackPanel? sections = page.Panel == null || tag == "Add" ? null : SectionsOf(page.Panel);
		var parts = sections == null ? new List<FrameworkElement>() : Sections(sections).Where(s => s.Visibility == Visibility.Visible && s != _transform).ToList();
		Isolated.TryGetValue(tag, out string? isolated);
		if (isolated != null && !parts.Any(s => Key(s) == isolated))
		{
			isolated = Isolated[tag] = null;
		}
		string pageName = Column.Children.OfType<Button>().FirstOrDefault(b => b.Tag is true) is { } on ? ToolTipService.GetToolTip(on) as string ?? tag : tag;
		if (parts.Count > 0)
		{
			Column.Children.Add(new Rectangle { Height = 2, Width = _labels ? 48 : 24, Margin = new Thickness(0, 6, 0, 6), Fill = Brush("StrongHairlineBrush"), HorizontalAlignment = HorizontalAlignment.Center });
			Column.Children.Add(Icon(AllGlyph, L.T("All"), page: false, on: isolated == null, () => Isolate(tag, null)));
			foreach (FrameworkElement s in parts)
			{
				string key = Key(s);
				Column.Children.Add(Icon(GlyphOf(s), HeaderOf(s), page: false, on: isolated == key, () => Isolate(tag, key)));
			}
		}
		// Every section of the page is shown, but the isolated one alone when there is one.
		if (sections != null)
		{
			foreach (FrameworkElement s in Sections(sections))
			{
				s.MaxHeight = isolated == null || s == _transform || Key(s) == isolated ? double.PositiveInfinity : 0;
			}
		}
		string partName = isolated == null ? (parts.Count > 0 ? L.T("All") : "") : HeaderOf(parts.First(s => Key(s) == isolated));
		Title.Text = (partName.Length > 0 ? $"{pageName} · {partName}" : pageName).ToUpper(L.Culture);
	}

	private static void FitSidebar(double width)
	{
		if (_sideColumn == null || Math.Abs(width - _added) < 0.5 || _sideColumn.Width.GridUnitType != GridUnitType.Pixel)
		{
			return;
		}
		double content = _sideColumn.Width.Value - _added;
		_sizing = true;
		_sideColumn.Width = new GridLength(content + width);
		_sizing = false;
		_added = width;
		KeepSavedWidth();
	}

	// After Studio's sizer saved the column's width, the saved value goes back to the content's width.
	private static void KeepSavedWidth()
	{
		_studio!.Window._settings.SidebarWidth = _sideColumn!.Width.Value - _added;
	}

	private static void Isolate(string tag, string? key)
	{
		Isolated[tag] = key;
		Guard("isolate a section", Build);
	}

	private static Button Icon(string glyph, string name, bool page, bool on, Action click)
	{
		var icon = new FontIcon { Glyph = glyph, FontSize = page ? 16 : 13 };
		object content = icon;
		if (_labels)
		{
			var stack = new StackPanel { Spacing = 3, HorizontalAlignment = HorizontalAlignment.Center };
			stack.Children.Add(icon);
			stack.Children.Add(new TextBlock { Text = name, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 58, HorizontalAlignment = HorizontalAlignment.Center });
			content = stack;
		}
		double size = page ? 32 : 26;
		var button = new Button
		{
			Content = content,
			Tag = page && on,
			Width = _labels ? 62 : size,
			Height = _labels ? (page ? 48 : 42) : size,
			Padding = new Thickness(0),
			HorizontalAlignment = HorizontalAlignment.Center,
			Foreground = on ? Brush("TextPrimaryBrush") : page ? Brush("TextPrimaryBrush") : Brush("TextSecondaryBrush"),
			Background = on ? Brush("AccentSoftBrush") : new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
			BorderBrush = on ? Brush("AccentBrush") : null,
			BorderThickness = on ? new Thickness(2, 0, 0, 0) : new Thickness(0),
			CornerRadius = new CornerRadius(4),
		};
		ToolTipService.SetToolTip(button, name);
		Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, name);
		button.Click += (_, _) => click();
		return button;
	}

	// The drop-down item's own glyph and words, in Studio's language.
	private static (string Glyph, string Name) ItemLook(ComboBoxItem item, string tag)
	{
		string? glyph = Descendants(item.Content as DependencyObject).OfType<FontIcon>().FirstOrDefault()?.Glyph;
		string? name = Descendants(item.Content as DependencyObject).OfType<TextBlock>().Select(t => t.Text).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))
			?? item.Content as string;
		return (glyph ?? OtherGlyph, name ?? tag);
	}

	private static IEnumerable<DependencyObject> Descendants(DependencyObject? root)
	{
		if (root == null)
		{
			yield break;
		}
		yield return root;
		IEnumerable<DependencyObject> children = root switch
		{
			Panel p => p.Children,
			ContentControl c when c.Content is DependencyObject d => new[] { d },
			Border b when b.Child != null => new DependencyObject[] { b.Child },
			_ => Array.Empty<DependencyObject>(),
		};
		foreach (DependencyObject child in children)
		{
			foreach (DependencyObject d in Descendants(child))
			{
				yield return d;
			}
		}
	}

	// The panel that holds a page's sections: the Inspector's is the one holding Transform; another page's is the
	// first StackPanel under its root that holds sections.
	private static StackPanel? SectionsOf(string panel)
	{
		if (panel == "InspectorPanel" && _transform?.Parent is StackPanel inspector)
		{
			return inspector;
		}
		DependencyObject? root = Named(panel) as DependencyObject;
		if (root is ScrollViewer sv)
		{
			root = sv.Content as DependencyObject;
		}
		return Descendants(root).OfType<StackPanel>().FirstOrDefault(s => Sections(s).Any());
	}

	// Studio's sections are PanelSection (a StackPanel with a Header); the sections added beside them are found the same way.
	private static IEnumerable<FrameworkElement> Sections(StackPanel panel) =>
		panel.Children.OfType<PanelSection>();

	private static string? SectionKey(FrameworkElement section) => (section as PanelSection)?.Key;

	private static string GlyphOf(FrameworkElement s) =>
		SectionGlyphs.TryGetValue(s.Name ?? "", out string? g) || SectionGlyphs.TryGetValue(SectionKey(s) ?? "", out g) ? g : OtherGlyph;

	private static string HeaderOf(FrameworkElement section) => (section as PanelSection)?.Header ?? section.Name ?? "";

	private static string Key(FrameworkElement section) => !string.IsNullOrEmpty(section.Name) ? section.Name : SectionKey(section) is { Length: > 0 } key ? key : HeaderOf(section);

	// The menu and Preferences write the same preference; its Changed event rebuilds the column.
	private static MenuFlyout LabelsMenu()
	{
		var item = new ToggleMenuFlyoutItem { Text = L.T("Words under the icons"), IsChecked = _labels };
		item.Click += (_, _) => Guard("words under the icons", () => StudioPrefs.InspectorLabels = item.IsChecked);
		StudioPrefs.Changed += key =>
		{
			if (key == nameof(StudioPrefs.InspectorLabels))
			{
				_labels = item.IsChecked = StudioPrefs.InspectorLabels;
				Queue();
			}
		};
		var menu = new MenuFlyout();
		menu.Items.Add(item);
		return menu;
	}

	// NCWE_PANE_CHECK="<page>[,<part key>][,labels][,delay=<s>]": once the 3D view exists, that page opens, that section is
	// isolated and the words show, without saving: a check by capture.
	public static void Check()
	{
		if (Environment.GetEnvironmentVariable("NCWE_PANE_CHECK") is not { Length: > 0 } check)
		{
			return;
		}
		// "delay=<s>" waits longer before the check, for an object placed by MCP meanwhile.
		string[] parts = check.Split(',').Where(p => !p.StartsWith("delay=")).ToArray();
		int delay = check.Split(',').Where(p => p.StartsWith("delay=")).Select(p => int.Parse(p[6..])).FirstOrDefault(8);
		RenderMenu.Later(() => Guard("pane check", () =>
		{
			_studio!.Window.ShowTab(parts[0]);
			_labels = parts.Contains("labels");
			string? part = parts.Skip(1).FirstOrDefault(p => p != "labels");
			RenderMenu.Later(() => Guard("pane check part", () =>
			{
				_studio.Window.ShowTab(parts[0]);
				Isolated[CurrentTag()] = part;
				Build();
				foreach (var page in Pages)
				{
					if (SectionsOf(page.Panel) is { } sections)
					{
						StudioLog.Info(Part, $"sections of {page.Tag}: {string.Join(", ", Sections(sections).Select(x => $"{x.Name}/{SectionKey(x)}"))}");
					}
				}
				RenderMenu.Later(() => StudioLog.Info(Part, $"pane check ready: {check}, title “{Title.Text}”, {Column.Children.Count} icons, sidebar +{_added:0}, live flyout {(LiveFlyout.IsOpen ? "open" : "closed")}"), TimeSpan.FromSeconds(1));
			}), TimeSpan.FromSeconds(6));
		}), TimeSpan.FromSeconds(delay));
	}

	private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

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

public static partial class RenderMenu
{
	// A column that cannot be built leaves Studio's page drop-down as it was.
	private static void AttachPane()
	{
		try
		{
			PaneStrip.Attach(_studio!);
			PaneStrip.Check();
		}
		catch (Exception ex)
		{
			StudioLog.Error("pane", "icon column not built: the pane keeps Studio's page drop-down", ex);
		}
		try
		{
			PropertyRow.Attach(_studio!);
			PropertyRow.Check();
		}
		catch (Exception ex)
		{
			StudioLog.Error("rows", "transform rows not built: the fields keep Studio's behaviour", ex);
		}
	}
}
