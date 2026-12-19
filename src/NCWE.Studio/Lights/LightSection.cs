// SPDX-License-Identifier: GPL-3.0-only
// The Inspector's Light section.
// Studio's own light rows (MainWindow.LightEditor) stay built and out of sight; ours go in the same PanelSection
// (MainWindow.LightSection), so the section keeps Studio's place, header and fold. From the top:
// - a game light's note and "Edit as a project copy";
// - the type (Point · Spot · Area), the area's shape (Sphere · Capsule) and the falloff (Inverse square · Linear);
// - the diagrams: the shape at scale with handles, the falloff curve, the temperature strip;
// - five tabs, Light · Shadows · Affects · Flicker · Advanced, each with its count of values changed from the look,
//   and their groups of rows. Every value a handle drives also has a slider and a typed field, for precise values.
// Several lights: a typed value sets all, a slider or a handle scales each by the same factor, a mixed value shows "—"
// and its range. Game lights are read-only: "Edit as a project copy" makes the copy Studio's own edit would make.
// The section follows the selection, the document and Studio's ElementVersion, on change events (LightEvents), never a poll.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	private static void AttachLights()
	{
		StudioBridge studio = _studio!;
		LightChecks.Ui = SynchronizationContext.Current;
		LightChecks.UiThread = Environment.CurrentManagedThreadId;
		LightChecks.Session = () => studio.Window.Session;
		LightSection.Attach(studio);
		// The table goes in the bottom dock, attached after this (AttachLibraryDock): the next turn of the UI thread.
		Window window = _window!;
		if (LightSection.On)
		{
			Later(() => LightTable.Attach(studio, window));
		}
	}
}

internal static class LightSection
{
	private const string Part = "lights";

	private static readonly string[] TabNames = { "Light", "Shadows", "Affects", "Flicker", "Advanced" };

	private static StudioBridge? _studio;

	private static FrameworkElement? _section;

	private static readonly StackPanel Host = new() { Spacing = 8 };

	private static readonly StackPanel GameNote = new() { Spacing = 6, Visibility = Visibility.Collapsed };

	private static readonly TextBlock GameText = new() { FontSize = 12, TextWrapping = TextWrapping.WrapWholeWords };

	private static readonly TextBlock MultiText = new() { FontSize = 12, TextWrapping = TextWrapping.WrapWholeWords, Visibility = Visibility.Collapsed };

	private static Segments? _type, _shape, _falloff;

	private static readonly LookBar Looks = new();

	// The type, then the area's shape: a flow, so the shape goes under the type in a narrow sidebar.
	private static readonly FlowPanel ShapeLine = new() { Spacing = 8, RowSpacing = 4 };

	private static ShapeDiagram? _shapeDiagram;

	private static FalloffDiagram? _falloffDiagram;

	private static TemperatureStrip? _strip;

	private static readonly List<(Button Button, TextBlock Text, Border Underline)> Tabs = new();

	private static LightTab _tab = LightTab.Light;

	private static readonly StackPanel Rows = new() { Spacing = 2 };

	private static readonly FlowPanel Legend = new() { Spacing = 14, RowSpacing = 4, Margin = new Thickness(0, 6, 0, 0) };

	private static readonly Dictionary<string, LightRow> RowByKey = new(StringComparer.Ordinal);

	private static readonly List<(LightTab Tab, string Group, FrameworkElement Title, List<LightRow> Rows)> Groups = new();

	// The selection as shown: id, its placement, its values, whether it is a game light.
	private sealed record Light(string Id, ScenePlacement Placement, ElementProperties Props, bool Game, bool Editable);

	private static List<Light> _lights = new();

	// What the section last read: the selection, the document's revision and Studio's element version. Compared
	// at each change event without building anything; the ids are copied only when they change.
	private readonly record struct Seen(string[]? Ids, long Revision, long Version)
	{
		public bool Matches(IReadOnlyList<string> ids, long revision, long version)
		{
			if (Ids == null || Revision != revision || Version != version || Ids.Length != ids.Count)
			{
				return false;
			}
			for (int i = 0; i < Ids.Length; i++)
			{
				if (!string.Equals(Ids[i], ids[i], StringComparison.Ordinal))
				{
					return false;
				}
			}
			return true;
		}
	}

	private static Seen _seen, _shown;

	// StudioSession.ElementVersion, compiled once: each refresh reads it without boxing.
	// The values when a drag began, by id: a slider or a handle scales each light from these.
	private static Dictionary<string, ElementProperties>? _dragStart;

	private static string? _dragKey;

	// NCWE_LIGHTS=0 keeps Studio's own light rows, for a comparison or if the section misbehaves.
	internal static bool On => Environment.GetEnvironmentVariable("NCWE_LIGHTS") != "0";

	public static void Attach(StudioBridge studio)
	{
		try
		{
			if (!On)
			{
				StudioLog.Info(Part, "light settings off (NCWE_LIGHTS=0): Studio keeps its own light rows");
				return;
			}
			_studio = studio;
			var section = studio.Window.LightSection;
			var studioRows = studio.Window.LightEditor;
			_section = section;
			// Studio's rows stay built, out of sight: PanelSection.UpdateState shows every child again on unfold.
			studioRows.Visibility = Visibility.Collapsed;
			studioRows.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
			{
				if (studioRows.Visibility != Visibility.Collapsed)
				{
					studioRows.Visibility = Visibility.Collapsed;
				}
			});
			Build();
			section.Children.Add(Host);
			SetHeaderKey(section);
			// No poll: the section looks again on the change events (LightEvents), and when Studio
			// shows it again for a light.
			LightEvents.Attach();
			LightEvents.Changed += () => Guard("refresh", Refresh);
			section.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => Guard("refresh", Refresh));
			Refresh();
			StudioLog.Info(Part, "light settings attached: Studio's light rows hidden, the diagrams and five tabs in the Inspector");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "light settings not attached: Studio keeps its own light rows", ex);
		}
	}

	private static StudioSession? Session => _studio?.Window.Session;

	// ---- Building ----

	private static void Build()
	{
		var copy = new Button
		{
			FontSize = 12,
			Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = "", FontSize = 12 }, new TextBlock { Text = L.T("Edit as a project copy") } } },
		};
		copy.Click += (_, _) => Guard("copy", EditAsCopy);
		GameText.Foreground = LightUi.Brush("TextSecondaryBrush");
		GameNote.Children.Add(GameText);
		GameNote.Children.Add(copy);
		Host.Children.Add(GameNote);
		MultiText.Foreground = LightUi.Brush("TextSecondaryBrush");
		Host.Children.Add(MultiText);
		Looks.Chosen = look => Guard("look", () => ApplyLook(look));
		Looks.SaveAsLook = name => Guard("save look", () => SaveAsLook(name));
		Looks.SaveToMine = () => Guard("my looks", SaveToMine);
		Looks.EditToggled = _ => Guard("edit look", () => { _seen = default; Refresh(); });
		Host.Children.Add(Looks.Panel);

		_type = new Segments(new[] { "LT_Point", "LT_Spot", "LT_Area" }, v => Edited("type", v, true, false), glyph: LightStore.TypeGlyph);
		_shape = new Segments(new[] { "ALS_Sphere", "ALS_Capsule" }, v => Edited("areaShape", v, true, false));
		ShapeLine.Children.Add(_type.Panel);
		ShapeLine.Children.Add(_shape.Panel);
		Host.Children.Add(ShapeLine);
		_falloff = new Segments(new[] { "LA_InverseSquare", "LA_Linear" }, v => Edited("attenuation", v, true, false));
		Host.Children.Add(new StackPanel
		{
			Orientation = Orientation.Horizontal, Spacing = 8,
			Children = { new TextBlock { Text = L.T("Falloff"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = LightUi.Brush("TextSecondaryBrush") }, _falloff.Panel },
		});

		// The diagrams: two side by side, the strip under them.
		_shapeDiagram = new ShapeDiagram((k, v, f) => Edited(k, v, f, true));
		_falloffDiagram = new FalloffDiagram((k, v, f) => Edited(k, v, f, true));
		_strip = new TemperatureStrip((k, v, f) => Edited(k, v, f, false));
		var diagrams = new Grid { ColumnSpacing = 6, Height = 132 };
		diagrams.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		diagrams.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		Grid.SetColumn(_falloffDiagram.Host, 1);
		diagrams.Children.Add(_shapeDiagram.Host);
		diagrams.Children.Add(_falloffDiagram.Host);
		Host.Children.Add(diagrams);
		_strip.Host.Height = 50;
		Host.Children.Add(_strip.Host);

		// The tabs.
		// The tabs wrap to a second line in a narrow sidebar: none hides behind a scroll.
		var tabs = new FlowPanel { Spacing = 2, RowSpacing = 0, Margin = new Thickness(0, 4, 0, 0) };
		foreach (LightTab tab in Enum.GetValues<LightTab>())
		{
			var text = new TextBlock { FontSize = 12 };
			var underline = new Border { Height = 2, Background = LightUi.Brush("AccentBrush"), CornerRadius = new CornerRadius(1), Margin = new Thickness(4, 2, 4, 0) };
			var b = new Button
			{
				Content = new StackPanel { Children = { text, underline } }, Padding = new Thickness(6, 4, 6, 2), BorderThickness = new Thickness(0), Background = LightUi.Clear,
			};
			LightTab t = tab;
			b.Click += (_, _) => Guard("tab", () => { _tab = t; ShowTab(); });
			Tabs.Add((b, text, underline));
			tabs.Children.Add(b);
		}
		Host.Children.Add(tabs);
		Host.Children.Add(new Border { Height = 1, Background = LightUi.Brush("HairlineBrush") });

		// The rows, grouped, every tab built once.
		foreach (LightField f in LightStore.Fields)
		{
			if (f.Key is "type" or "areaShape" or "attenuation" or "unit")
			{
				continue;
			}
			LightRow row = f.Key switch
			{
				"intensity" => new IntensityRow(f, Edited, Reset),
				"temperature" => new TemperatureRow(f, Edited, Reset),
				_ => LightRow.Create(f, Edited, Reset),
			};
			RowByKey[f.Key] = row;
			var group = Groups.FirstOrDefault(g => g.Tab == f.Tab && g.Group == f.Group);
			if (group.Rows == null)
			{
				var title = new StackPanel
				{
					Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 8, 0, 2),
					Children =
					{
						new FontIcon { Glyph = LightStore.GroupGlyph(f.Group), FontSize = 12, Foreground = LightUi.Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center },
						new TextBlock { Text = LightStore.GroupTitle(f.Group), FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = LightUi.Brush("TextPrimaryBrush") },
					},
				};
				group = (f.Tab, f.Group, title, new List<LightRow>());
				Groups.Add(group);
				Rows.Children.Add(title);
			}
			group.Rows.Add(row);
			Rows.Children.Add(row.Element);
		}
		Host.Children.Add(Rows);
		// The legend: each mark with its icon, as the rows show it.
		Brush ink = LightUi.Brush("TextTertiaryBrush");
		FrameworkElement Mark(UIElement icon, string text) => new StackPanel
		{
			Orientation = Orientation.Horizontal, Spacing = 5,
			Children = { icon, new TextBlock { Text = text, FontSize = 11, Foreground = ink, TextWrapping = TextWrapping.WrapWholeWords, MaxWidth = 260 } },
		};
		Legend.Children.Add(Mark(new FontIcon { Glyph = "", FontSize = 11, Foreground = ink }, L.T("Not drawn in the 3D view: judge it in game.")));
		Legend.Children.Add(Mark(new TextBlock { Text = "?", FontSize = 11, FontWeight = FontWeights.Bold, Foreground = LightUi.Amber }, L.T("Stored in the node; no source explains how the game uses it. Not drawn.")));
		Legend.Children.Add(Mark(new FontIcon { Glyph = "", FontSize = 11, Foreground = ink }, L.T("Back to the preset")));
		Host.Children.Add(Legend);
		if (RowByKey["intensity"] is IntensityRow intensity)
		{
			intensity.InUnit = u => _lights.Count > 0 ? LightStore.InUnit(_lights[0].Props, u) : double.NaN;
			intensity.Readout = _ => _lights.Count > 0 ? LightStore.Candela(_lights[0].Props, LightStore.Peek(_lights[0].Props)) : double.NaN;
		}
		ShowTab();
	}

	// ---- Following Studio ----

	// True while a refresh writes the section: a WinUI call that pumps messages (a flyout, a NumberBox commit) can run
	// a queued refresh again inside it, and the section is never written by two refreshes at once.
	private static bool _refreshing;

	private static void Refresh()
	{
		if (_refreshing)
		{
			return;
		}
		_refreshing = true;
		try
		{
			RefreshOnce();
		}
		finally
		{
			_refreshing = false;
		}
	}

	private static void RefreshOnce()
	{
		if (_section == null || _section.Visibility != Visibility.Visible || Session is not { } s || _dragStart != null)
		{
			return;
		}
		EditorDocument doc = MaterialStudio.Document(s);
		long version = VersionOf(s);
		IReadOnlyList<string> ids = MaterialStudio.SelectedIds(s);
		if (_seen.Matches(ids, doc.Revision, version))
		{
			return;
		}
		var seen = new Seen(ids.ToArray(), doc.Revision, version);
		_seen = seen;
		_reading = false;
		_lights = LightEdit.SelectedLights(s).Select(p => new Light(p.Id, p, WithGameValues(p), p.Element == null, p.CanEdit && !p.Deleted)).ToList();
		if (_reading)
		{
			// A game node is still being read: StudioEvents.NodesRead brings the next refresh; the loading state shows once.
			_seen = default;
			if (_shown.Matches(ids, doc.Revision, version))
			{
				return;
			}
		}
		ShowAll();
		_shown = seen;
	}

	private static long VersionOf(StudioSession session)
	{
		return session.ElementVersion;
	}

	private static bool _reading;

	// A game light, or a project copy of one with no base yet, takes its node's values (LightNodeFeed.ReadNode):
	// the game light shows them, the copy keeps them at its next edit (they are part of the values it writes).
	private static ElementProperties WithGameValues(ScenePlacement p)
	{
		ElementProperties props = p.ElementProperties!;
		SourceAnchor? anchor = p.Element == null ? p.Original?.Source : p.Element.Template;
		if (anchor == null || LightStore.HasBase(props))
		{
			return props;
		}
		if (LightNodeFeed.ReadNode(anchor) is { } node)
		{
			return LightStore.WithNode(props, node);
		}
		_reading = true;
		return props;
	}

	private static void ShowAll()
	{
		if (_lights.Count == 0)
		{
			Host.Visibility = Visibility.Collapsed;
			return;
		}
		Host.Visibility = Visibility.Visible;
		Light first = _lights[0];
		int games = _lights.Count(l => l.Game);
		GameNote.Visibility = games > 0 && _lights.Count == 1 ? Visibility.Visible : Visibility.Collapsed;
		GameText.Text = first.Editable
			? L.T("Game light: its values are read-only here. Edit it as a project copy, which replaces it (Ctrl+Z restores the original).")
			: L.T("Game light, read-only (quest content).");
		if (_reading)
		{
			GameText.Text += " " + L.T("Reading the game node: its other values show in a moment.");
		}
		MultiText.Visibility = _lights.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
		MultiText.Text = games > 0
			? L.F("{0} lights selected, {1} from the game: a change applies to the {2} project lights.", _lights.Count, games, _lights.Count - games)
			: L.F("{0} lights selected: a typed value sets all, a slider or a handle scales each.", _lights.Count);

		ShowLooks();
		string type = Common("type") as string ?? "";
		_type!.Select(type);
		_shape!.Panel.Visibility = _lights.Any(l => l.Props.LightType == LightKind.Area) ? Visibility.Visible : Visibility.Collapsed;
		_shape.Select(Common("areaShape") as string);
		_falloff!.Select(Common("attenuation") as string);
		bool editable = Editable;
		ShapeLine.IsHitTestVisible = editable;
		ShapeLine.Opacity = editable ? 1 : 0.6;

		LightShape shape = ShapeOf(first.Props, editable);
		_shapeDiagram!.Show(shape);
		_falloffDiagram!.Show(shape);
		_strip!.Show(shape);
		ShowRows();
	}

	private static bool Editable => _lights.Count == 1 ? _lights[0].Editable && !_lights[0].Game : _lights.Any(l => l.Editable && !l.Game);

	private static LightShape ShapeOf(ElementProperties p, bool editable)
	{
		LightCarrier c = LightStore.Peek(p);
		return new LightShape(LightStore.Text(p, c, "type"), LightStore.Text(p, c, "areaShape"), p.Radius, p.OuterAngle, p.InnerAngle,
			LightStore.Number(p, c, "sourceRadius"), LightStore.Number(p, c, "capsuleLength"), LightStore.Text(p, c, "attenuation"), p.Temperature, LightStore.Hex(p.Color), editable);
	}

	// The value all selected lights share, or null when they differ.
	private static object? Common(string key)
	{
		object? first = null;
		bool any = false;
		foreach (Light l in _lights)
		{
			object v = LightStore.Get(l.Props, key);
			if (!any)
			{
				first = v;
				any = true;
			}
			else if (!LightStore.Same(first, v))
			{
				return null;
			}
		}
		return first;
	}

	private static void ShowRows()
	{
		bool editable = Editable;
		var changed = _lights.SelectMany(l => LightStore.Changed(l.Props)).ToHashSet(StringComparer.Ordinal);
		foreach (var (row, key) in RowByKey.Select(kv => (kv.Value, kv.Key)))
		{
			int fit = _lights.Count(l => (row.Field.Fits & LightStore.FitsOf(l.Props, LightStore.Peek(l.Props))) != 0);
			row.Element.Visibility = fit > 0 && row.Field.Tab == _tab ? Visibility.Visible : Visibility.Collapsed;
			if (fit == 0)
			{
				continue;
			}
			object? value = Common(key);
			double lo = 0, hi = 0;
			string? note = fit < _lights.Count ? L.F("{0} of {1}", fit, _lights.Count) : null;
			if (value == null)
			{
				var nums = _lights.Select(l => LightStore.Get(l.Props, key)).OfType<double>().ToList();
				// −1 means off (temperature) or auto: out of the range, said in the note.
				if ((key == "temperature" || row.Field.Auto) && nums.Any(n => n < 0))
				{
					nums = nums.Where(n => n >= 0).ToList();
					string some = key == "temperature" ? L.T("off for some lights") : L.T("auto for some lights");
					note = note == null ? some : note + " · " + some;
				}
				lo = nums.Count > 0 ? nums.Min() : 0;
				hi = nums.Count > 0 ? nums.Max() : 0;
			}
			LightLook? look = LightStore.LookOf(_lights[0].Props);
			object? lookValue = look != null && look.Values.TryGetValue(key, out object? lv) ? lv : null;
			if (key == "intensity" && row is IntensityRow ir)
			{
				string? unit = Common("unit") as string;
				ir.ShowUnit(unit ?? LightStore.Lumen);
				if (unit == null)
				{
					value = null;
					note = L.T("The lights use different units: compare them in the light table.");
				}
			}
			row.Show(new RowState(value, lo, hi, changed.Contains(key), lookValue, editable, note));
		}
		foreach (var (tab, _, title, rows) in Groups)
		{
			title.Visibility = tab == _tab && rows.Any(r => r.Element.Visibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
		}
		for (int i = 0; i < Tabs.Count; i++)
		{
			var tab = (LightTab)i;
			int n = changed.Count(k => LightStore.Has(k) && LightStore.Field(k).Tab == tab);
			string name = tab switch
			{
				LightTab.Light => L.T("Light"),
				LightTab.Shadows => L.T("Shadows"),
				LightTab.Affects => L.T("Affects"),
				LightTab.Flicker => L.T("Flicker"),
				_ => L.T("Advanced"),
			};
			Tabs[i].Text.Text = n > 0 ? name + " " + n : name;
		}
	}

	private static void ShowTab()
	{
		for (int i = 0; i < Tabs.Count; i++)
		{
			bool on = (LightTab)i == _tab;
			Tabs[i].Underline.Opacity = on ? 1 : 0;
			Tabs[i].Text.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
			Tabs[i].Text.Foreground = LightUi.Brush(on ? "TextPrimaryBrush" : "TextSecondaryBrush");
		}
		if (_lights.Count > 0)
		{
			ShowRows();
		}
		else
		{
			foreach (LightRow r in RowByKey.Values)
			{
				r.Element.Visibility = r.Field.Tab == _tab ? Visibility.Visible : Visibility.Collapsed;
			}
		}
	}

	// ---- Editing ----

	// A row, a diagram or a header reports an edit. relative: a slider or handle on several lights scales each light by
	// the factor the first light's value moved (for the unit, Alt held: keep the number).
	private static void Edited(string key, object value, bool final, bool relative)
	{
		Guard("edit " + key, () =>
		{
			if (Session is not { } s || _lights.Count == 0 || !Editable)
			{
				return;
			}
			List<Light> targets = _lights.Count == 1 ? _lights : _lights.Where(l => !l.Game && l.Editable).ToList();
			if (_dragStart == null || _dragKey != key)
			{
				_dragStart = targets.ToDictionary(l => l.Id, l => l.Props, StringComparer.Ordinal);
				_dragKey = key;
			}
			Dictionary<string, ElementProperties> start = _dragStart;
			double anchor = LightStore.Get(start[targets[0].Id], key) is double a ? a : double.NaN;
			var next = new Dictionary<string, ElementProperties>(StringComparer.Ordinal);
			foreach (Light l in targets)
			{
				ElementProperties p = start[l.Id];
				object v = value;
				if (relative && targets.Count > 1 && value is double d && double.IsFinite(anchor) && Math.Abs(anchor) > 1e-9 && LightStore.Get(p, key) is double own)
				{
					LightField f = LightStore.Field(key);
					v = Math.Clamp(own * d / anchor, f.Min, f.Max);
				}
				p = key == "unit" ? LightStore.Set(p, key, v, keepNumber: relative) : LightStore.Set(p, key, v);
				next[l.Id] = Consistent(p, key);
			}
			if (!final)
			{
				foreach (var (id, p) in next)
				{
					LightDraft.Set(id, p);
				}
				Follow(key, next[targets[0].Id]);
				return;
			}
			_dragStart = null;
			_dragKey = null;
			string name = L.F("Light: {0}", LightStore.Has(key) ? LightStore.Field(key).Label : key);
			if (Looks.Editing && LightStore.LookOf(targets[0].Props) is { } look && LightStore.Has(key))
			{
				// Edit look: the look takes the first light's new value; every light that follows it takes it too,
				// unless that light changes this field itself. One undo step for all.
				ElementProperties edited = next[targets[0].Id];
				LightLook newer = LightLookStore.With(look, key, LightStore.Get(edited, key));
				if (key is "intensity" or "unit")
				{
					newer = LightLookStore.With(LightLookStore.With(newer, "unit", LightStore.Get(edited, "unit")), "intensity", LightStore.Get(edited, "intensity"));
				}
				EditorDocument doc = MaterialStudio.Document(s);
				var all = LightLookStore.Followers(doc, look.Id).ToDictionary(id => id, id => LightStore.FollowLook(doc.Project.Changes.Elements[id].Properties, newer), StringComparer.Ordinal);
				int n = LightEdit.CommitMany(s, all, L.F("Preset {0}: {1}", look.Name, LightStore.Field(key).Label));
				LightEdit.Status(s, L.F("Preset saved: {0} lights follow it", n));
			}
			else if (targets.Count == 1)
			{
				LightEdit.Commit(s, next[targets[0].Id], name);
			}
			else
			{
				int n = LightEdit.CommitMany(s, next, name);
				LightEdit.Status(s, L.F("{0} on {1} lights (one undo step)", name, n));
			}
			LightDraft.Clear();
			_seen = default;
			Refresh();
		});
	}

	// ---- For the 3D view's handles (LightHandles) ----

	// The section shows a light: the handles draw.
	internal static bool Shown => _section?.Visibility == Visibility.Visible && Host.Visibility == Visibility.Visible && _lights.Count > 0;

	// The light the handles sit on: the first selected project light that can be edited.
	internal static ScenePlacement? Primary
	{
		get
		{
			// Read at each frame by the 3D view's handles: a plain loop, no enumerator or closure.
			foreach (Light l in _lights)
			{
				if (!l.Game && l.Editable)
				{
					return l.Placement;
				}
			}
			return null;
		}
	}

	// A handle drag step or its release: as a slider's, several lights scaled by the same factor.
	internal static void HandleEdit(string key, double value, bool final) => Edited(key, value, final, true);

	// ---- Looks ----

	private static void ShowLooks()
	{
		if (Session is not { } s || _studio == null)
		{
			return;
		}
		EditorDocument doc = MaterialStudio.Document(s);
		var project = LightLookStore.InProject(doc);
		var ids = _lights.Select(l => LightStore.LookOf(l.Props)?.Id).Distinct().ToList();
		bool mixed = ids.Count > 1;
		LightLook? current = mixed ? null : LightStore.LookOf(_lights[0].Props);
		string line;
		if (mixed)
		{
			line = L.F("The {0} lights follow {1} different presets (or none).", _lights.Count, ids.Count);
		}
		else if (current != null)
		{
			int follow = project.FirstOrDefault(p => p.Look.Id == current.Id).Lights;
			int changed = _lights.Count == 1 ? LightStore.Changed(_lights[0].Props).Count : 0;
			line = _lights.Count == 1
				? L.F("Preset followed by {0} lights. This light changes {1} value(s): marked with a bar.", follow, changed)
				: L.F("Preset followed by {0} lights.", follow);
			if (Looks.Editing)
			{
				line = L.F("Editing the preset: each change goes to the {0} lights that follow it (one undo step).", follow);
			}
		}
		else
		{
			line = L.T("No preset: this light keeps its own values. Save it as a preset to tune several lights at once.");
		}
		Looks.Show(project, LightLookStore.Mine(), LightLookStore.BuiltIn(_studio.Window), current, mixed, line, Editable);
	}

	// A look chosen in the bar: applied to the selected project lights (a game light becomes a project copy), or none.
	private static void ApplyLook(LightLook? look)
	{
		if (Session is not { } s)
		{
			return;
		}
		var targets = _lights.Count == 1 ? _lights : _lights.Where(l => !l.Game && l.Editable).ToList();
		var next = targets.ToDictionary(l => l.Id, l => look == null ? LightStore.Detach(l.Props) : LightStore.ApplyLook(l.Props, look), StringComparer.Ordinal);
		string name = look == null ? L.T("Light: no preset") : L.F("Light: preset {0}", look.Name);
		Commit(s, next, name);
	}

	private static void SaveAsLook(string name)
	{
		if (Session is not { } s || _lights.Count == 0)
		{
			return;
		}
		LightLook look = LightLookStore.New(name, _lights[0].Props);
		var targets = _lights.Where(l => !l.Game && l.Editable).ToList();
		Commit(s, targets.ToDictionary(l => l.Id, l => LightStore.ApplyLook(l.Props, look), StringComparer.Ordinal), L.F("Light: new preset {0}", name));
		LightEdit.Status(s, L.F("Preset saved: {0} lights follow it", targets.Count));
	}

	private static void SaveToMine()
	{
		if (Session is not { } s || _lights.Count == 0)
		{
			return;
		}
		LightLook look = LightStore.LookOf(_lights[0].Props) ?? LightLookStore.New(_lights[0].Placement.Name, _lights[0].Props);
		LightLookStore.SaveMine(look);
		LightEdit.Status(s, L.F("\"{0}\" is in My presets, for every project.", look.Name));
		_seen = default;
		LightEvents.Queue();
	}

	private static void Commit(StudioSession s, Dictionary<string, ElementProperties> next, string name)
	{
		if (next.Count == 1 && _lights.Count == 1)
		{
			LightEdit.Commit(s, next.Values.First(), name);
		}
		else if (next.Count > 0)
		{
			LightEdit.CommitMany(s, next, name);
		}
		_seen = default;
		LightEvents.Queue();
	}

	// The cone stays a cone: the inner angle never passes the outer.
	private static ElementProperties Consistent(ElementProperties p, string key) => key switch
	{
		"outerAngle" when p.InnerAngle > p.OuterAngle => p with { InnerAngle = p.OuterAngle },
		"innerAngle" when p.InnerAngle > p.OuterAngle => p with { OuterAngle = p.InnerAngle },
		_ => p,
	};

	// During a drag: the diagrams and the rows show the draft of the first light.
	private static void Follow(string key, ElementProperties p)
	{
		LightShape shape = ShapeOf(p, true);
		_shapeDiagram!.Follow(shape);
		_falloffDiagram!.Follow(shape);
		_strip!.Follow(shape);
		if (RowByKey.TryGetValue(key, out LightRow? row) && row is NumberRow n && LightStore.Get(p, key) is double v)
		{
			n.Follow(v);
		}
	}

	private static void Reset(string key)
	{
		Guard("reset " + key, () =>
		{
			if (Session is not { } s)
			{
				return;
			}
			var next = _lights.Where(l => !l.Game && l.Editable).ToDictionary(l => l.Id, l => LightStore.ResetToLook(l.Props, key), StringComparer.Ordinal);
			string name = L.F("Light: {0} back to the preset", LightStore.Field(key).Label);
			if (next.Count == 1)
			{
				LightEdit.Commit(s, next.Values.First(), name);
			}
			else
			{
				LightEdit.CommitMany(s, next, name);
			}
			_seen = default;
			LightEvents.Queue();
		});
	}

	// A game light becomes a project element that replaces it: Studio's own path for an edited game light.
	private static void EditAsCopy()
	{
		if (Session is { } s && _lights.Count == 1 && _lights[0].Game && _lights[0].Editable)
		{
			LightEdit.Commit(s, _lights[0].Props, L.T("Edit as a project copy"));
			_seen = default;
			LightEvents.Queue();
		}
	}

	// For the checks: the section on a tab, rendered to a raw BGRA file (as CheckCapture.cs does for the menu).
	// width: the section laid out at that width for the capture (a narrow sidebar), then given back to its column.
	internal static async System.Threading.Tasks.Task Capture(string file, string tab, double width = double.NaN)
	{
		try
		{
			if (Enum.TryParse(tab, true, out LightTab t))
			{
				_tab = t;
				ShowTab();
			}
			_seen = default;
			Refresh();
			if (_section != null)
			{
				_section.Width = width;
			}
			await System.Threading.Tasks.Task.Delay(400);
			var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
			await bitmap.RenderAsync((UIElement?)_section ?? Host);
			if (_section != null)
			{
				_section.Width = double.NaN;
			}
			byte[] pixels = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(await bitmap.GetPixelsAsync());
			await using var stream = System.IO.File.Create(file);
			stream.Write(BitConverter.GetBytes(bitmap.PixelWidth));
			stream.Write(BitConverter.GetBytes(bitmap.PixelHeight));
			stream.Write(pixels);
			StudioLog.Info(Part, $"check capture: {file} ({bitmap.PixelWidth} x {bitmap.PixelHeight})");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "check capture failed", ex);
		}
	}

	// The section's header: the key of the light table, a button that opens it (PanelSection.HeaderActions, by
	// reflection: PanelSection is Studio's own type).
	private static void SetHeaderKey(StackPanel section)
	{
		var key = new Button
		{
			Content = new TextBlock { Text = "Ctrl+Shift+L", FontSize = 11, Foreground = LightUi.Brush("TextSecondaryBrush") },
			Padding = new Thickness(6, 1, 6, 2), MinHeight = 0, BorderThickness = new Thickness(1), BorderBrush = LightUi.Brush("HairlineBrush"),
			Background = LightUi.Clear, CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center,
		};
		ToolTipService.SetToolTip(key, L.T("Light table: every light of the project, several edited at once"));
		key.Click += (_, _) => Guard("open table", LightTable.Open);
		if (section is PanelSection panel)
		{
			panel.HeaderActions = key;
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
			_dragStart = null;
			LightDraft.Clear();
			StudioLog.Error(Part, $"light settings: {what} failed", ex);
		}
	}
}

// Temperature: a tick turns it on or off (off stores −1: the colour filter alone), then slider and typed field.
internal sealed class TemperatureRow : NumberRow
{
	private readonly CheckBox _on = new() { MinWidth = 0, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };

	private bool _setting;

	public TemperatureRow(LightField f, RowEdit edit, Action<string> reset) : base(f, edit, reset)
	{
		Control.ColumnDefinitions.Insert(0, new ColumnDefinition { Width = GridLength.Auto });
		foreach (FrameworkElement child in Control.Children.OfType<FrameworkElement>())
		{
			Grid.SetColumn(child, Grid.GetColumn(child) + 1);
		}
		Control.Children.Add(_on);
		Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_on, L.T("Use a temperature"));
		ToolTipService.SetToolTip(_on, L.T("Use a temperature: off, the colour filter alone gives the colour"));
		_on.Click += (_, _) =>
		{
			if (!_setting)
			{
				Edit(Field.Key, _on.IsChecked == true ? 4000d : -1d, true, false);
			}
		};
	}

	protected override void ShowValue(RowState s)
	{
		_setting = true;
		bool on = s.Value is not double d || d > 0;
		_on.IsChecked = on;
		Slider.IsEnabled = Box.IsEnabled = on;
		_setting = false;
		base.ShowValue(on ? s : s with { Value = 4000d, Note = L.T("Off: the colour filter alone gives the colour.") });
	}
}
