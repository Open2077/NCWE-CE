// SPDX-License-Identifier: GPL-3.0-only
// The Fill mode of the Adjust panel.
// With two pieces or more selected, the panel lists every gap found between them, each with a tick box, and shows
// the fill of the ticked gaps as ghosts. Apply places the ticked gaps in one undo step through GapFill.Apply.
// Settings: the copies (whole copies plus one adjusted, an even stretch, one stretched), where the adjusted copy
// goes, flush to A, to B or sloped, B moved closer under a small gap, and the asset to copy (side A, side B, or a
// A pair of pieces that do not line up is listed as refused with the angle between them.
// Opening: the Fill tile of the Adjust panel, Shift+E, or the route action "panel" (GapFillChecks.cs).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class GapFillPanel
{
	private const string Part = "gap-fill";

	internal const string Id = "fill";

	private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

	private const int ShownRows = 100;

	private const int MaxGhostPieces = 400;

	private enum PickKind
	{
		None,
		Source,
		First,
		Second,
	}

	private sealed class Row
	{
		public string Key = "";

		public GapFill.Found? Found;

		public string A = "", B = "";

		public string Title = "", Summary = "", Detail = "";

		public string? Refusal;

		public bool Ticked, CanTick;

		public float Length;

		public Vector3 From, To;

		public List<string> Warnings = new();
	}

	// ---- Settings ----

	internal static FillStyle Style { get; private set; } = FillStyle.Fit;

	internal static StretchAt StretchedAt { get; private set; } = StretchAt.B;

	internal static FillFlush Flush { get; private set; } = FillFlush.A;

	internal static bool MoveCloser { get; private set; } = true;

	// The adjusted copy is cropped to length instead of stretched.
	internal static bool Trim { get; private set; }

	// A hole wider than the piece is filled in rows of copies.
	internal static bool Region { get; private set; } = true;

	internal static double CloseMm => double.IsFinite(CloseBox.Value) ? CloseBox.Value : 10;

	// "a", "b", or the id of a picked piece.
	internal static string Source { get; private set; } = "a";

	private static (string A, string B)? _pair;

	private static PickKind _pick;

	private static string? _first;

	// ---- State ----

	private static readonly List<Row> Rows = new();

	private static readonly List<string> Notes = new();

	private static readonly Dictionary<string, bool> Ticks = new();

	private static int _pieces;

	private static long _selection = long.MinValue, _revision = long.MinValue;

	private static bool _registered, _setting;

	// While the panel is on Fill: listening to the document, the selection, mesh arrivals and the gesture's end.
	private static bool _listening;

	// ---- Controls ----

	private static readonly NumberBox CloseBox = NewBox(0, 1000, 1, 10);

	private static readonly StackPanel Root = new() { Spacing = 8 };

	private static readonly StackPanel ListHost = new() { Spacing = 3 };

	private static readonly TextBlock Empty = new() { FontSize = 12, TextWrapping = TextWrapping.WrapWholeWords };

	private static readonly TextBlock Tally = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };

	private static readonly TextBlock NoteText = new() { FontSize = 11.5, TextWrapping = TextWrapping.WrapWholeWords };

	private static readonly TextBlock SourceNote = new() { FontSize = 11.5, TextWrapping = TextWrapping.WrapWholeWords, Visibility = Visibility.Collapsed };

	private static readonly TextBlock PairNote = new() { FontSize = 11.5, TextWrapping = TextWrapping.WrapWholeWords, Visibility = Visibility.Collapsed };

	private static readonly TextBlock TextureNote = new() { FontSize = 11.5, TextWrapping = TextWrapping.WrapWholeWords };

	private static Choice? _style, _at, _flush, _source, _span, _cut;

	private static Grid? _atRow, _cutRow;

	private static CheckBox? _closer, _region;

	private static StackPanel? _settings;

	// A row of buttons, one on: Studio's look for a choice among a few.
	private sealed class Choice
	{
		public readonly Grid Root = new() { ColumnSpacing = 2 };

		private readonly List<Button> _buttons = new();

		private readonly Style? _accent;

		public Choice(string[] labels, string[] tips, Action<int> chosen)
		{
			_accent = Application.Current.Resources.TryGetValue("AccentButtonStyle", out object? s) ? s as Style : null;
			for (int i = 0; i < labels.Length; i++)
			{
				int index = i;
				Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
				var b = new Button { Content = labels[i], HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12, Padding = new Thickness(4, 4, 4, 5) };
				ToolTipService.SetToolTip(b, tips[i]);
				b.Click += (_, _) => Guard("choice", () => chosen(index));
				Grid.SetColumn(b, i);
				Root.Children.Add(b);
				_buttons.Add(b);
			}
		}

		public void Set(int index)
		{
			for (int i = 0; i < _buttons.Count; i++)
			{
				_buttons[i].Style = i == index ? _accent : null;
			}
		}
	}

	// ---- Registration ----

	// Once, on the UI thread, when the Adjust panel exists: the Fill tile after Repeat's.
	internal static void Ensure()
	{
		if (_registered || RepeatSection.Ui == null || RepeatSection.Section == null)
		{
			return;
		}
		_registered = true;
		RepeatSection.Ui.Post(_ => Guard("register", Register), null);
	}

	private static void Register()
	{
		BuildBody();
		AdjustPanel.AddMode(Id, "", () => L.T("Fill"), () =>
		{
			Opened();
			return Root;
		}, Apply, Cancel, () => SelectedCount() >= 2 || _pair != null || AdjustPanel.Current == Id);
		AdjustPanel.ModeChanged += id => Guard("mode", () =>
		{
			if (id == Id)
			{
				RepeatSection.Disarm();
			}
			else
			{
				Leave();
			}
		});
		StudioLog.Info(Part, "fill mode added to the Adjust panel");
	}

	internal static bool IsOpen => AdjustPanel.IsOpen && AdjustPanel.Current == Id;

	// Shift+E, the route, or the tile: the panel on Fill.
	internal static bool Open(StudioSession session)
	{
		if (!_registered)
		{
			return false;
		}
		if (SelectedCount() < 2 && _pair == null)
		{
			Say(session, L.T("Fill: select two pieces or more, and the gaps between them are listed."));
			return true;
		}
		RepeatSection.Disarm();
		AdjustPanel.Open(Id);
		return true;
	}

	private static void Opened()
	{
		_selection = _revision = long.MinValue;
		Rescan();
		Listen(true);
	}

	// Another mode took the panel, or it closed: no ghosts, no picking.
	private static void Leave()
	{
		_pick = PickKind.None;
		_first = null;
		_pair = null;
		if (Source is not ("a" or "b"))
		{
			Source = "a";
		}
		ClearGhosts();
		Listen(false);
	}

	private static void Listen(bool on)
	{
		if (on == _listening)
		{
			return;
		}
		_listening = on;
		if (on)
		{
			StudioEvents.DocumentChanged += OnDocument;
			StudioEvents.SelectionChanged += OnChange;
			StudioEvents.MeshAssetsChanged += OnChange;
			GapFillGesture.Ended += OnGestureEnded;
		}
		else
		{
			StudioEvents.DocumentChanged -= OnDocument;
			StudioEvents.SelectionChanged -= OnChange;
			StudioEvents.MeshAssetsChanged -= OnChange;
			GapFillGesture.Ended -= OnGestureEnded;
		}
	}

	private static void OnDocument(bool remote) => Guard("refresh", Tick);

	private static void OnChange() => Guard("refresh", Tick);

	// A gesture that ended gives the panel its ghosts back.
	private static void OnGestureEnded() => Guard("refresh", Tick);

	private static void ClearGhosts()
	{
		if (GapFillDraw.PanelOwned)
		{
			GapFillDraw.Clear();
		}
	}

	private static void Tick()
	{
		if (AdjustPanel.Current != Id)
		{
			Leave();
			return;
		}
		if (RepeatSection.Session is not { } session || Doc(session) is not { } document)
		{
			return;
		}
		long selection = session.SelectionVersion;
		if (selection != _selection || document.Revision != _revision)
		{
			Rescan();
		}
		else if (!GapFillDraw.PanelOwned && !GapFillGesture.Active)
		{
			Ghosts();
		}
	}

	// ---- The body ----

	private static void BuildBody()
	{
		Brush secondary = Res("TextSecondaryBrush", "TextFillColorSecondaryBrush");
		foreach (TextBlock t in new[] { Empty, NoteText, SourceNote, PairNote, TextureNote })
		{
			t.Foreground = secondary;
		}
		TextureNote.Text = L.T("A stretched or cut copy keeps its texture scale: its mesh is edited.");

		var all = new Button { Content = L.T("All"), FontSize = 12, Padding = new Thickness(8, 2, 8, 3) };
		var none = new Button { Content = L.T("None"), FontSize = 12, Padding = new Thickness(8, 2, 8, 3) };
		all.Click += (_, _) => Guard("tick all", () => TickAll(true));
		none.Click += (_, _) => Guard("untick all", () => TickAll(false));
		var head = new Grid { ColumnSpacing = 4 };
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Grid.SetColumn(all, 1);
		Grid.SetColumn(none, 2);
		head.Children.Add(Tally);
		head.Children.Add(all);
		head.Children.Add(none);
		Root.Children.Add(head);
		Root.Children.Add(Empty);
		Root.Children.Add(ListHost);
		Root.Children.Add(NoteText);

		_settings = new StackPanel { Spacing = 8 };
		_style = new Choice(new[] { L.T("Whole + 1"), L.T("Even"), L.T("One"), L.T("Family") }, new[]
		{
			L.T("Whole copies at their own size and one adjusted copy"),
			L.T("Every copy stretched by the same amount"),
			L.T("One copy stretched over the whole gap"),
			L.T("Whole copies of the kit's own lengths, as few adjusted as possible"),
		}, i => SetStyle(i == 0 ? FillStyle.WholePlusStretched : i == 1 ? FillStyle.Fit : i == 2 ? FillStyle.OneStretched : FillStyle.Family));
		_settings.Children.Add(Line(L.T("Copies"), _style.Root));
		_at = new Choice(new[] { L.T("Next to B"), L.T("Next to A"), L.T("Middle") }, new[]
		{
			L.T("The adjusted copy sits against B"),
			L.T("The adjusted copy sits against A"),
			L.T("The adjusted copy sits in the middle"),
		}, i => SetStretchedAt(i == 0 ? StretchAt.B : i == 1 ? StretchAt.A : StretchAt.Middle));
		_atRow = Line(L.T("Adjusted"), _at.Root);
		_settings.Children.Add(_atRow);
		_cut = new Choice(new[] { L.T("Stretch"), L.T("Trim") }, new[]
		{
			L.T("The adjusted copy is stretched to the length"),
			L.T("The adjusted copy keeps its size and is cut to the length"),
		}, i => SetTrim(i == 1));
		_cutRow = Line(L.T("Cut by"), _cut.Root);
		_settings.Children.Add(_cutRow);
		_flush = new Choice(new[] { L.T("On A"), L.T("On B"), L.T("Sloped") }, new[]
		{
			L.T("The fill follows A's line"),
			L.T("The fill follows B's line"),
			L.T("The fill turns to join A's face to B's face"),
		}, i => SetFlush(i == 0 ? FillFlush.A : i == 1 ? FillFlush.B : FillFlush.Aim));
		_settings.Children.Add(Line(L.T("Flush"), _flush.Root));

		_region = new CheckBox { Content = L.T("Fill the hole's width too"), IsChecked = Region, FontSize = 12, MinWidth = 0 };
		_region.Click += (_, _) => Guard("region", () => SetRegion(_region.IsChecked == true));
		ToolTipService.SetToolTip(_region, L.T("A hole wider than the piece gets rows of copies, not one row"));
		_settings.Children.Add(_region);

		_closer = new CheckBox { Content = L.T("Move B closer under"), IsChecked = true, FontSize = 12, MinWidth = 0 };
		_closer.Click += (_, _) => Guard("move closer", () => SetMoveCloser(_closer.IsChecked == true));
		ToolTipService.SetToolTip(_closer, L.T("A gap this small is closed by moving B, not by a copy"));
		var closer = new Grid { ColumnSpacing = 8 };
		closer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		closer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
		closer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Grid.SetColumn(CloseBox, 1);
		var mm = new TextBlock { Text = "mm", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = secondary };
		Grid.SetColumn(mm, 2);
		closer.Children.Add(_closer);
		closer.Children.Add(CloseBox);
		closer.Children.Add(mm);
		CloseBox.ValueChanged += (_, _) => Guard("close below", () =>
		{
			if (!_setting)
			{
				Rescan();
			}
		});
		_settings.Children.Add(closer);

		_source = new Choice(new[] { L.T("Side A"), L.T("Side B"), L.T("Pick…") }, new[]
		{
			L.T("Copy the piece before the gap"),
			L.T("Copy the piece after the gap"),
			L.T("Copy any piece of the scene: click it"),
		}, i =>
		{
			if (i == 2)
			{
				StartPick(PickKind.Source);
			}
			else
			{
				_pick = PickKind.None;
				SetSource(i == 0 ? "a" : "b");
			}
		});
		_settings.Children.Add(Line(L.T("Copy of"), _source.Root));
		_settings.Children.Add(SourceNote);
		_span = new Choice(new[] { L.T("Selection"), L.T("Click two pieces…") }, new[]
		{
			L.T("The gaps between the selected pieces"),
			L.T("The gap between two pieces you click, whatever is selected"),
		}, i =>
		{
			if (i == 0)
			{
				_pick = PickKind.None;
				_first = null;
				SetPair(null);
			}
			else
			{
				StartPick(PickKind.First);
			}
		});
		_settings.Children.Add(Line(L.T("Span"), _span.Root));
		_settings.Children.Add(PairNote);
		_settings.Children.Add(TextureNote);
		Root.Children.Add(_settings);
		SyncControls();
	}

	// A labelled row, as Repeat's: the label scrubs a number when the control holds one.
	private static Grid Line(string label, FrameworkElement control)
	{
		var row = new Grid { ColumnSpacing = 4 };
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		var text = new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.WrapWholeWords };
		if (Application.Current.Resources.TryGetValue("PropLabelStyle", out object? s) && s is Style style && style.TargetType == typeof(TextBlock))
		{
			text.Style = style;
		}
		Grid.SetColumn(control, 1);
		row.Children.Add(text);
		row.Children.Add(control);
		return row;
	}

	private static void SyncControls()
	{
		_setting = true;
		_style?.Set(Style == FillStyle.WholePlusStretched ? 0 : Style == FillStyle.Fit ? 1 : Style == FillStyle.OneStretched ? 2 : 3);
		_at?.Set(StretchedAt == StretchAt.B ? 0 : StretchedAt == StretchAt.A ? 1 : 2);
		bool adjusted = Style is FillStyle.WholePlusStretched or FillStyle.Family;
		if (_atRow != null)
		{
			_atRow.Visibility = adjusted ? Visibility.Visible : Visibility.Collapsed;
		}
		_cut?.Set(Trim ? 1 : 0);
		if (_cutRow != null)
		{
			_cutRow.Visibility = adjusted ? Visibility.Visible : Visibility.Collapsed;
		}
		if (_region != null)
		{
			_region.IsChecked = Region;
		}
		_flush?.Set(Flush == FillFlush.A ? 0 : Flush == FillFlush.B ? 1 : 2);
		if (_closer != null)
		{
			_closer.IsChecked = MoveCloser;
		}
		CloseBox.IsEnabled = MoveCloser;
		_source?.Set(_pick == PickKind.Source ? 2 : Source == "a" ? 0 : Source == "b" ? 1 : 2);
		_span?.Set(_pair != null || _pick is PickKind.First or PickKind.Second ? 1 : 0);
		SourceNote.Visibility = Source is not ("a" or "b") || _pick == PickKind.Source ? Visibility.Visible : Visibility.Collapsed;
		SourceNote.Text = _pick == PickKind.Source ? L.T("Pick: click an object of the scene, Esc to stop.") : Source is "a" or "b" ? "" : NameOf(Source);
		PairNote.Visibility = _pair != null || _pick is PickKind.First or PickKind.Second ? Visibility.Visible : Visibility.Collapsed;
		PairNote.Text = _pick == PickKind.First ? L.T("Click the first piece. Esc to stop.")
			: _pick == PickKind.Second ? L.T("Click the second piece. Esc to stop.")
			: _pair is { } p ? NameOf(p.A) + " ↔ " + NameOf(p.B) : "";
		_setting = false;
	}

	private static NumberBox NewBox(double min, double max, double small, double value) => new()
	{
		Minimum = min, Maximum = max, SmallChange = small, LargeChange = small * 10, FontSize = 12, Value = value,
		SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden,
		ValidationMode = NumberBoxValidationMode.InvalidInputOverwritten,
	};

	// ---- Setters (the controls, the keys and the route all end here) ----

	internal static void SetStyle(FillStyle style)
	{
		Style = style == FillStyle.Auto ? FillStyle.Fit : style;
		SyncControls();
		Rescan();
	}

	internal static void SetTrim(bool on)
	{
		Trim = on;
		SyncControls();
		Rescan();
	}

	internal static void SetRegion(bool on)
	{
		Region = on;
		SyncControls();
		Rescan();
	}

	internal static void SetStretchedAt(StretchAt at)
	{
		StretchedAt = at;
		SyncControls();
		Rescan();
	}

	internal static void SetFlush(FillFlush flush)
	{
		Flush = flush;
		SyncControls();
		Rescan();
	}

	internal static void SetMoveCloser(bool on)
	{
		MoveCloser = on;
		SyncControls();
		Rescan();
	}

	internal static void SetCloseMm(double mm)
	{
		CloseBox.Value = mm;
	}

	internal static void SetSource(string source)
	{
		Source = source;
		SyncControls();
		Rescan();
	}

	internal static void SetPair((string A, string B)? pair)
	{
		_pair = pair;
		SyncControls();
		Rescan();
	}

	private static void TickAll(bool on)
	{
		foreach (Row row in Rows.Where(r => r.CanTick))
		{
			Ticks[row.Key] = on;
			row.Ticked = on;
		}
		Render();
	}

	internal static void Tickle(int index, bool on)
	{
		if (index >= 0 && index < Rows.Count && Rows[index].CanTick)
		{
			Ticks[Rows[index].Key] = on;
			Rows[index].Ticked = on;
			Render();
		}
	}

	// ---- Picking (GapFillHooks.Pointer, Esc in GapFillHooks.Key) ----

	internal static bool Picking => _pick != PickKind.None;

	private static void StartPick(PickKind kind)
	{
		_pick = kind;
		_first = null;
		SyncControls();
		if (RepeatSection.Session is { } session)
		{
			Say(session, kind == PickKind.Source ? L.T("Pick: click an object of the scene, Esc to stop.") : L.T("Click the first piece. Esc to stop."));
		}
	}

	internal static void StopPicking()
	{
		_pick = PickKind.None;
		_first = null;
		SyncControls();
	}

	// A left press while a pick waits: the piece under the cursor.
	internal static bool PickFrom(StudioSession session)
	{
		if (_pick == PickKind.None)
		{
			return false;
		}
		string? hover = session.HoverId;
		PickId(session, hover);
		return true;
	}

	internal static void PickId(StudioSession session, string? id)
	{
		if (id == null)
		{
			Say(session, L.T("Pick: click an object of the scene, Esc to stop."));
			return;
		}
		if (GapFill.EntryOf(session, id) == null)
		{
			Say(session, L.T("Fill: that object is not a loaded mesh."));
			return;
		}
		switch (_pick)
		{
			case PickKind.Source:
				_pick = PickKind.None;
				SetSource(id);
				break;
			case PickKind.First:
				_first = id;
				_pick = PickKind.Second;
				SyncControls();
				Say(session, L.T("Click the second piece. Esc to stop."));
				break;
			case PickKind.Second:
				if (id == _first)
				{
					Say(session, L.T("Click the second piece. Esc to stop."));
					break;
				}
				string first = _first!;
				_pick = PickKind.None;
				_first = null;
				SetPair((first, id));
				// The first piece's asset is the one copied, as with a selection.
				if (Source is "a" or "b" && Rows.FirstOrDefault(r => r.Found != null) is { Found: { } f })
				{
					SetSource(f.A.Id == first ? "a" : "b");
				}
				break;
		}
	}

	// ---- Scan ----

	internal static void Rescan()
	{
		try
		{
			Rows.Clear();
			Notes.Clear();
			if (RepeatSection.Session is not { } session || Doc(session) is not { } document)
			{
				Render();
				return;
			}
			_selection = session.SelectionVersion;
			_revision = document.Revision;
			List<string> ids = _pair is { } pair ? new List<string> { pair.A, pair.B } : Selected(session);
			_pieces = ids.Count;
			if (ids.Count >= 2)
			{
				Scan(session, ids);
			}
			Render();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "the gap list could not be read", ex);
			Rows.Clear();
			Render();
		}
	}

	private static void Scan(StudioSession session, List<string> ids)
	{
		var notes = new List<string>();
		var settings = new GapFill.Settings { Source = Source };
		FillOptions o = settings.Options;
		o.Style = Style;
		o.Flush = Flush;
		o.StretchedAt = StretchedAt;
		o.Trim = Trim;
		o.Region = Region;
		List<GapFill.Entry> entries = GapFill.Collect(session, ids, notes);
		List<GapFill.Found> found = GapFill.Analyse(session, entries, settings, notes, _pair is { } pair ? (pair.A, pair.B) : null);
		var close = new FillOptions { Style = FillStyle.Close };
		foreach (GapFill.Found f in found)
		{
			if (MoveCloser && f.Gap.Length <= CloseMm / 1000.0)
			{
				f.Plan = GapSolver.MakePlan(f.Gap, f.A.Box, f.B.Box, f.Source?.Box ?? f.A.Box, close);
			}
			Rows.Add(FoundRow(Rows.Count, f));
		}
		AddMisaligned(entries, settings.MaxGap);
		if (Rows.Count == 0 && _pair != null && entries.Count == 2)
		{
			Rows.Add(PairRefusal(entries[0], entries[1], notes));
		}
		foreach (string note in notes)
		{
			string text = note.Contains("not loaded") ? L.T("Some pieces are not loaded: move the camera closer.")
				: note.Contains("overlap") ? L.T("Some pieces overlap: there is no gap between them.")
				: note.Contains("over the") ? L.T("A gap is over the 60 m limit: left out.")
				: note.Contains("not a mesh") || note.Contains("no such object") ? L.T("Some of the selection are not meshes: left out.")
				: "";
			if (text.Length > 0 && !Notes.Contains(text))
			{
				Notes.Add(text);
			}
		}
		if (_notesRaw != null)
		{
			_notesRaw.Clear();
			_notesRaw.AddRange(notes);
		}
	}

	private static List<string>? _notesRaw = new();

	private static Row FoundRow(int index, GapFill.Found f)
	{
		FillPlan p = f.Plan;
		string key = f.A.Id + "|" + f.B.Id;
		var row = new Row
		{
			Key = key, Found = f, A = f.A.Id, B = f.B.Id, Length = f.Gap.Length,
			Title = f.Plan.SecondAxis >= 0 || f.Gap.Merged > 1
				? L.F("Hole {0} · {1} × {2} m", index + 1, f.Gap.Length.ToString("0.###", L.Culture), (f.Plan.SecondAxis >= 0 ? f.Plan.SecondSpan : f.Gap.RangeU.Y - f.Gap.RangeU.X).ToString("0.###", L.Culture))
				: L.F("Gap {0} · {1} m", index + 1, f.Gap.Length.ToString("0.###", L.Culture)),
			Detail = f.A.Item.Name + " → " + f.B.Item.Name + (f.Gap.Merged > 1 ? " · " + L.F("{0} gaps in one hole", f.Gap.Merged) : "")
				+ (p.Mix.Length > 0 ? " · " + L.F("Mix: {0}", p.Mix) : ""),
			From = f.Gap.FaceA, To = f.Gap.FaceB,
		};
		if (p.Action == "refused")
		{
			row.Refusal = p.Refused != null && p.Refused.StartsWith("source ", StringComparison.Ordinal) ? L.T("The piece to copy is not a loaded mesh") : Reason(p.Refused ?? "refused");
			row.Summary = L.T("refused");
		}
		else if (p.Action == "move_b")
		{
			row.Summary = L.F("B moves {0} mm", (f.Gap.Length * 1000f).ToString("0.#", L.Culture));
		}
		else
		{
			float kmin = p.Pieces.Min(x => x.K), kmax = p.Pieces.Max(x => x.K);
			int n = p.Pieces.Count;
			string stretch = kmax - kmin < 0.002f ? (MathF.Abs(kmax - 1f) < 0.002f ? "" : " ×" + kmax.ToString("0.###", L.Culture))
				: " ×" + kmin.ToString("0.###", L.Culture) + "–" + kmax.ToString("0.###", L.Culture);
			string count = p.SecondAxis >= 0 ? L.F("{0} × {1} copies", p.Along, p.Across) : n == 1 ? L.T("1 copy") : L.F("{0} copies", n);
			row.Summary = count + stretch + (p.Cropped ? " · " + L.T("cut") : "") + (p.SlopeDegrees > 0.05f ? " · " + L.F("slope {0}°", p.SlopeDegrees.ToString("0.#", L.Culture)) : "");
			float k2min = p.Pieces.Min(x => x.K2), k2max = p.Pieces.Max(x => x.K2);
			if (kmax > 2f || kmin < 0.5f || k2max > 2f || k2min < 0.5f)
			{
				row.Warnings.Add(L.T("stretch out of range"));
			}
			foreach (string w in p.Warnings)
			{
				if (w == "the kit has no other length")
				{
					row.Warnings.Add(L.T("The kit has no other length: whole copies of this one"));
				}
				else if (w == "no mix of the kit's lengths fits")
				{
					row.Warnings.Add(L.T("No mix of the kit's lengths fits: whole copies of this one"));
				}
			}
		}
		if (f.Gap.AngleDegrees > 0.2f)
		{
			row.Warnings.Add(L.F("not parallel {0}°", f.Gap.AngleDegrees.ToString("0.#", L.Culture)));
		}
		if (f.Gap.Lateral.Length() > 0.005f)
		{
			row.Warnings.Add(L.F("offset {0} mm", (f.Gap.Lateral.Length() * 1000f).ToString("0", L.Culture)));
		}
		row.CanTick = p.Action is "fill" or "move_b";
		row.Ticked = row.CanTick && (!Ticks.TryGetValue(key, out bool on) || on);
		return row;
	}

	// The odd piece of a pair that does not line up lists its nearest partner: one refused row per such piece.
	private static void AddMisaligned(List<GapFill.Entry> entries, float maxGap)
	{
		int n = entries.Count;
		var aligned = new int[n];
		for (int i = 0; i < n; i++)
		{
			for (int j = i + 1; j < n; j++)
			{
				if (GapSolver.Parallel(entries[i].Box, entries[j].Box, out _))
				{
					aligned[i]++;
					aligned[j]++;
				}
			}
		}
		var listed = new HashSet<string>();
		for (int i = 0; i < n; i++)
		{
			int best = -1;
			float bestDistance = float.MaxValue;
			for (int j = 0; j < n; j++)
			{
				if (j == i || GapSolver.Parallel(entries[i].Box, entries[j].Box, out _))
				{
					continue;
				}
				float d = Vector3.Distance(entries[i].Box.Center, entries[j].Box.Center);
				if (d < bestDistance && d <= maxGap)
				{
					bestDistance = d;
					best = j;
				}
			}
			if (best < 0 || aligned[i] > aligned[best] || (aligned[i] == aligned[best] && i > best))
			{
				continue;
			}
			string key = entries[Math.Min(i, best)].Id + "|" + entries[Math.Max(i, best)].Id;
			if (listed.Add(key))
			{
				Rows.Add(MisalignedRow(entries[i], entries[best]));
			}
		}
	}

	private static Row MisalignedRow(GapFill.Entry a, GapFill.Entry b)
	{
		float angle = GapSolver.MisalignDegrees(a.Box, b.Box);
		string reason = angle < 0.5f ? L.T("Not aligned: their axes do not match one to one") : L.F("Not aligned: the sides turn by {0}°", angle.ToString("0.#", L.Culture));
		return new Row
		{
			Key = a.Id + "|" + b.Id, A = a.Id, B = b.Id, Refusal = reason, Summary = L.T("refused"), Warnings = { reason },
			Title = L.T("Pair"), Detail = a.Item.Name + " ↔ " + b.Item.Name, From = a.Box.Center, To = b.Box.Center,
		};
	}

	private static Row PairRefusal(GapFill.Entry a, GapFill.Entry b, List<string> notes)
	{
		if (!GapSolver.Parallel(a.Box, b.Box, out _))
		{
			return MisalignedRow(a, b);
		}
		string reason = notes.Any(x => x.Contains("overlap")) ? L.T("The two pieces overlap: there is no gap")
			: notes.Any(x => x.Contains("over the")) ? L.T("The gap is over the 60 m limit")
			: L.T("No gap: the pieces touch, or their faces do not look at each other");
		return new Row
		{
			Key = a.Id + "|" + b.Id, A = a.Id, B = b.Id, Refusal = reason, Summary = L.T("refused"), Warnings = { reason },
			Title = L.T("Pair"), Detail = a.Item.Name + " ↔ " + b.Item.Name, From = a.Box.Center, To = b.Box.Center,
		};
	}

	// ---- The list ----

	private static void Render()
	{
		Brush secondary = Res("TextSecondaryBrush", "TextFillColorSecondaryBrush");
		Brush caution = Res("SystemFillColorCautionBrush", "TextSecondaryBrush");
		Brush card = Res("CardBackgroundFillColorDefaultBrush", "ControlFillColorDefaultBrush");
		ListHost.Children.Clear();
		int shown = 0;
		for (int i = 0; i < Rows.Count && shown < ShownRows; i++, shown++)
		{
			ListHost.Children.Add(RowView(i, Rows[i], secondary, caution, card));
		}
		if (Rows.Count > shown)
		{
			ListHost.Children.Add(new TextBlock { Text = L.F("{0} more not shown", Rows.Count - shown), FontSize = 11.5, Foreground = secondary });
		}
		int gaps = Rows.Count(r => r.CanTick), ticked = Rows.Count(r => r.CanTick && r.Ticked);
		Empty.Visibility = Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
		Empty.Text = _pieces < 2 ? L.T("Select two pieces or more: every gap between them is listed here.")
			: L.F("No gap among the {0} pieces.", _pieces);
		Tally.Text = gaps == 0 ? "" : L.F("{0} of {1} gaps ticked", ticked, gaps);
		NoteText.Text = string.Join("\n", Notes);
		NoteText.Visibility = Notes.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
		TextureNote.Visibility = Rows.Any(r => r.Ticked && r.Found?.Plan.Pieces.Any(p => MathF.Abs(p.K - 1f) > 1e-3f || MathF.Abs(p.K2 - 1f) > 1e-3f || p.Trim || p.TrimG) == true) ? Visibility.Visible : Visibility.Collapsed;
		int copies = Rows.Where(r => r.Ticked && r.Found?.Plan.Action == "fill").Sum(r => r.Found!.Plan.Pieces.Count);
		AdjustPanel.SetTag(ticked == 0 ? "" : copies == 0 ? "" : copies == 1 ? L.T("1 copy") : L.F("{0} copies", copies));
		AdjustPanel.SetApplyText(ticked == 0 ? L.T("Fill") : ticked == 1 ? L.T("Fill 1 gap") : L.F("Fill {0} gaps", ticked));
		SyncControls();
		AdjustPanel.Refresh();
		Ghosts();
	}

	private static Grid RowView(int index, Row row, Brush secondary, Brush caution, Brush card)
	{
		var grid = new Grid { ColumnSpacing = 6, Padding = new Thickness(6, 4, 8, 4), CornerRadius = new CornerRadius(4), Background = card };
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		var box = new CheckBox { IsChecked = row.Ticked, IsEnabled = row.CanTick, MinWidth = 0, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, -2, 0, 0) };
		ToolTipService.SetToolTip(box, row.CanTick ? L.T("Fill this gap") : row.Refusal ?? "");
		box.Click += (_, _) => Guard("tick", () => Tickle(index, box.IsChecked == true));
		var title = new Grid { ColumnSpacing = 8 };
		title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		title.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		var name = new TextBlock { Text = row.Title, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
		var summary = new TextBlock
		{
			Text = row.Summary, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right, TextAlignment = TextAlignment.Right, TextWrapping = TextWrapping.WrapWholeWords,
			Foreground = row.Refusal != null ? caution : Res("AccentTextFillColorPrimaryBrush", "TextSecondaryBrush"),
		};
		Grid.SetColumn(summary, 1);
		title.Children.Add(name);
		title.Children.Add(summary);
		var stack = new StackPanel { Spacing = 1 };
		stack.Children.Add(title);
		stack.Children.Add(new TextBlock { Text = row.Detail, FontSize = 11.5, Foreground = secondary, TextTrimming = TextTrimming.CharacterEllipsis });
		if (row.Refusal != null)
		{
			stack.Children.Add(new TextBlock { Text = "⚠ " + row.Refusal, FontSize = 11.5, Foreground = caution, TextWrapping = TextWrapping.WrapWholeWords });
		}
		foreach (string warning in row.Warnings.Where(w => w != row.Refusal))
		{
			stack.Children.Add(new TextBlock { Text = "⚠ " + warning, FontSize = 11.5, Foreground = caution, TextWrapping = TextWrapping.WrapWholeWords });
		}
		Grid.SetColumn(stack, 1);
		grid.Children.Add(box);
		grid.Children.Add(stack);
		grid.Opacity = row.CanTick ? 1 : 0.8;
		return grid;
	}

	// ---- Ghosts ----

	// The ticked gaps' copies in cyan (whole) or amber (stretched), B's new place for a closed gap; every other gap a
	// grey line across it, a refused pair a red one.
	private static void Ghosts()
	{
		if (AdjustPanel.Current != Id || GapFillGesture.Active)
		{
			return;
		}
		var lines = new List<DebugLine>();
		var fills = new List<DebugTriangle>();
		var red = new Vector4(0.95f, 0.30f, 0.30f, 1f);
		int budget = MaxGhostPieces;
		foreach (Row row in Rows)
		{
			GapFill.Found? f = row.Found;
			if (row.Ticked && f != null && f.Plan.Action == "fill" && f.Source != null)
			{
				foreach (FillPiece piece in f.Plan.Pieces)
				{
					if (budget-- <= 0)
					{
						break;
					}
					bool adjusted = MathF.Abs(piece.K - 1f) > 0.005f || MathF.Abs(piece.K2 - 1f) > 0.005f || piece.Trim || piece.TrimG;
					Vector4 color = adjusted ? GapFillDraw.AmberColor : GapFillDraw.CyanColor;
					OBox box = f.Plan.Members != null && piece.Member > 0 ? f.Plan.Members[piece.Member].Box : f.Source.Box;
					GapFillDraw.AddBox(lines, fills, piece.Center, box, f.Plan.FillAxis, piece.Length / 2f, color, f.Plan.SecondAxis, piece.LengthG / 2f);
				}
			}
			else if (row.Ticked && f != null && f.Plan.Action == "move_b")
			{
				GapFillDraw.AddBox(lines, fills, f.B.Box.Center + f.Plan.MoveB, f.B.Box, 0, f.B.Box.HalfOf(0), GapFillDraw.AmberColor);
			}
			else
			{
				GapFillDraw.AddLine(lines, row.From, row.To, row.Refusal != null ? red : GapFillDraw.GreyColor);
			}
		}
		GapFillDraw.Publish(lines, fills);
	}

	// ---- Apply, cancel ----

	internal static void Apply()
	{
		if (RepeatSection.Session is not { } session || Doc(session) is not { } document)
		{
			return;
		}
		Rescan();
		List<GapFill.Found> chosen = Rows.Where(r => r.Ticked && r.Found != null).Select(r => r.Found!).ToList();
		if (chosen.Count == 0)
		{
			Say(session, L.T("Nothing ticked: tick a gap to fill."));
			return;
		}
		int steps = GapFill.Apply(session, document, chosen);
		LastCreated = chosen.SelectMany(f => f.Created).ToList();
		int placed = chosen.Where(f => f.Applied).Sum(f => f.Created.Count);
		int skipped = chosen.Count(f => !f.Applied);
		Say(session, steps == 0 ? L.T("Nothing placed: the gaps were skipped.")
			: L.F("{0} gaps filled, {1} copies placed.", chosen.Count - skipped, placed) + (skipped > 0 ? " " + L.F("{0} left out.", skipped) : ""));
		StudioLog.Info(Part, $"fill panel applied: {chosen.Count - skipped} gaps, {placed} copies, {skipped} skipped");
		Close();
	}

	// The copies of the last Apply, for the checks.
	internal static List<string> LastCreated = new();

	internal static void Cancel() => Close();

	private static void Close()
	{
		Leave();
		if (AdjustPanel.Current == Id)
		{
			AdjustPanel.Close();
		}
	}

	// ---- Keys (GapFillHooks.Key) ----

	// Enter fills, Esc stops a pick or closes the panel. True when taken.
	internal static bool Key(Windows.System.VirtualKey key)
	{
		if (!IsOpen)
		{
			return false;
		}
		if (key == Windows.System.VirtualKey.Escape)
		{
			if (Picking)
			{
				StopPicking();
			}
			else
			{
				Cancel();
			}
			return true;
		}
		if (key == Windows.System.VirtualKey.Enter && !Picking)
		{
			Apply();
			return true;
		}
		return false;
	}

	// ---- The route (GapFillChecks.cs, action "panel") ----

	internal static JsonObject Route(StudioSession session, EditorDocument document, JsonElement r, Stopwatch watch)
	{
		string op = Str(r, "op") ?? "state";
		var answer = new JsonObject { ["op"] = op };
		int depth = LinkedGroups.UndoDepth(document);
		switch (op)
		{
			case "open":
				answer["ok"] = Open(session);
				break;
			case "close":
				Cancel();
				break;
			case "tick":
				if (Num(r, "index") is { } index)
				{
					Tickle((int)index, !(r.TryGetProperty("value", out JsonElement v) && v.ValueKind == JsonValueKind.False));
				}
				else
				{
					TickAll(!(r.TryGetProperty("value", out JsonElement all) && all.ValueKind == JsonValueKind.False));
				}
				break;
			case "set":
				Set(r);
				break;
			case "pick":
				if (Str(r, "kind") is { } kind)
				{
					StartPick(kind == "source" ? PickKind.Source : PickKind.First);
				}
				PickId(session, Str(r, "id"));
				break;
			case "apply":
				Apply();
				answer["created"] = new JsonArray(LastCreated.Select(id => (JsonNode?)id).ToArray());
				answer["undo_depth_before"] = depth;
				answer["undo_depth_after"] = LinkedGroups.UndoDepth(document);
				answer["undo_top"] = new JsonArray(GapFill.UndoNames(document, 6).Select(n => (JsonNode?)n).ToArray());
				break;
			case "rescan":
				Rescan();
				break;
		}
		answer["status"] = session.Status;
		answer["panel"] = new JsonObject
		{
			["registered"] = _registered,
			["open"] = AdjustPanel.IsOpen,
			["current"] = AdjustPanel.Current,
			["tiles_available"] = SelectedCount() >= 2 || _pair != null,
			["pieces"] = _pieces,
			["picking"] = _pick.ToString(),
			["pair"] = _pair is { } p ? new JsonArray(p.A, p.B) : null,
		};
		answer["settings"] = new JsonObject
		{
			["style"] = Style.ToString(), ["stretched_at"] = StretchedAt.ToString(), ["flush"] = Flush.ToString(), ["trim"] = Trim, ["region"] = Region,
			["move_closer"] = MoveCloser, ["close_mm"] = CloseMm, ["source"] = Source,
		};
		answer["rows"] = new JsonArray(Rows.Select((row, i) => (JsonNode?)Describe(i, row)).ToArray());
		answer["notes"] = new JsonArray(Notes.Select(n => (JsonNode?)n).ToArray());
		answer["raw_notes"] = new JsonArray((_notesRaw ?? new List<string>()).Select(n => (JsonNode?)n).ToArray());
		answer["tally"] = Tally.Text;
		answer["apply_text"] = ApplyLabel();
		answer["ghosts"] = new JsonObject { ["panel_owned"] = GapFillDraw.PanelOwned, ["lines"] = GapFillDraw.LineCount, ["fills"] = GapFillDraw.FillCount };
		answer["selection"] = new JsonArray(Selected(session).Select(id => (JsonNode?)id).ToArray());
		answer["ms"] = Math.Round(watch.Elapsed.TotalMilliseconds, 2);
		return answer;
	}

	private static string ApplyLabel()
	{
		int ticked = Rows.Count(r => r.CanTick && r.Ticked);
		return ticked == 0 ? L.T("Fill") : ticked == 1 ? L.T("Fill 1 gap") : L.F("Fill {0} gaps", ticked);
	}

	private static void Set(JsonElement r)
	{
		if (Str(r, "style") is { } style)
		{
			Style = style switch { "whole" => FillStyle.WholePlusStretched, "one" => FillStyle.OneStretched, "family" => FillStyle.Family, _ => FillStyle.Fit };
		}
		if (Str(r, "cut") is { } cut)
		{
			Trim = cut == "trim";
		}
		if (r.TryGetProperty("region", out JsonElement region) && region.ValueKind is JsonValueKind.True or JsonValueKind.False)
		{
			Region = region.ValueKind == JsonValueKind.True;
		}
		if (Str(r, "stretched_at") is { } at)
		{
			StretchedAt = at switch { "a" => StretchAt.A, "middle" => StretchAt.Middle, _ => StretchAt.B };
		}
		if (Str(r, "flush") is { } flush)
		{
			Flush = flush switch { "b" => FillFlush.B, "aim" => FillFlush.Aim, _ => FillFlush.A };
		}
		if (r.TryGetProperty("move_closer", out JsonElement closer) && closer.ValueKind is JsonValueKind.True or JsonValueKind.False)
		{
			MoveCloser = closer.ValueKind == JsonValueKind.True;
		}
		if (Num(r, "close_mm") is { } mm)
		{
			_setting = true;
			CloseBox.Value = mm;
			_setting = false;
		}
		if (Str(r, "source") is { } source)
		{
			Source = source;
		}
		if (r.TryGetProperty("pair", out JsonElement pair))
		{
			_pair = pair.ValueKind == JsonValueKind.Array && pair.GetArrayLength() == 2 ? (pair[0].GetString() ?? "", pair[1].GetString() ?? "") : null;
		}
		SyncControls();
		Rescan();
	}

	private static JsonObject Describe(int index, Row row)
	{
		var o = new JsonObject
		{
			["index"] = index, ["a"] = row.A, ["b"] = row.B, ["title"] = row.Title, ["summary"] = row.Summary, ["detail"] = row.Detail,
			["can_tick"] = row.CanTick, ["ticked"] = row.Ticked, ["length"] = Math.Round(row.Length, 4),
			["warnings"] = new JsonArray(row.Warnings.Select(w => (JsonNode?)w).ToArray()),
		};
		if (row.Refusal != null)
		{
			o["refused"] = row.Refusal;
		}
		if (row.Found is { } f)
		{
			o["action"] = f.Plan.Action;
			o["count"] = f.Plan.Pieces.Count;
			if (f.Plan.Pieces.Count > 0)
			{
				o["stretch"] = new JsonArray(f.Plan.Pieces.Select(p => (JsonNode?)Math.Round(p.K, 4)).ToArray());
			}
			o["span"] = Math.Round(f.Plan.Span, 4);
			o["along"] = f.Plan.Along;
			o["across"] = f.Plan.Across;
			o["second_span"] = Math.Round(f.Plan.SecondSpan, 4);
			o["merged"] = f.Gap.Merged;
			o["mix"] = f.Plan.Mix;
			o["cropped"] = f.Plan.Cropped;
			o["slope_deg"] = Math.Round(f.Plan.SlopeDegrees, 3);
			if (f.Skipped != null)
			{
				o["skipped"] = f.Skipped;
			}
			o["source"] = f.Source?.Id;
		}
		return o;
	}

	// ---- Helpers ----

	private static int SelectedCount() =>
		RepeatSection.Session is { } session && session.SelectedIds is IReadOnlyList<string> ids ? ids.Count : 0;

	private static List<string> Selected(StudioSession session) =>
		session.SelectedIds is IReadOnlyList<string> ids ? ids.ToList() : new List<string>();

	private static EditorDocument? Doc(StudioSession session) => session.Document;

	private static string NameOf(string id) =>
		RepeatSection.Session is { } session && Doc(session)?.TryGetObject(id) is { } item ? item.Name : id;

	private static void Say(StudioSession session, string text) => session.Status = text;

	private static string? Str(JsonElement r, string name) => r.TryGetProperty(name, out JsonElement e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;

	private static double? Num(JsonElement r, string name) => r.TryGetProperty(name, out JsonElement e) && e.ValueKind == JsonValueKind.Number ? e.GetDouble() : null;

	// The first of the keys that the resources hold, transparent when none: a missing theme key never breaks the panel.
	private static Brush Res(params string[] keys)
	{
		foreach (string key in keys)
		{
			if (Application.Current.Resources.TryGetValue(key, out object? b) && b is Brush brush)
			{
				return brush;
			}
		}
		return new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
	}

	private static void Guard(string what, Action action)
	{
		try
		{
			action();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"fill panel: {what} failed", ex);
		}
	}

	// The solver's refusal reasons, as literals so the French catalog lists them; any other reason is shown as it is.
	private static string Reason(string? reason) => reason switch
	{
		"the source's axes do not line up with the gap" => L.T("the source's axes do not line up with the gap"),
		"the source has no length along the gap" => L.T("the source has no length along the gap"),
		"the faces are too far out of line to slope" => L.T("the faces are too far out of line to slope"),
		"nothing to place" => L.T("nothing to place"),
		null => "",
		_ => L.T(reason),
	};
}
