// SPDX-License-Identifier: GPL-3.0-only
// Repeat, modes Line, Grid, Circle, Path and Zone (RepeatModes), in the Adjust
// Inspector ▸ Arrange:
// - five modes of the Adjust panel, available while Arrange is (an editable selection, no road);
// - the count: a notched slider 1 to 50 and a typed value up to 500 (Studio's limit), 1 copy by default; a typed
//   value above 50 pins the slider at its end and keeps the typed one;
//   sets X to the selection's width (Studio's OnSeriesFit) and a new selection resets the step as Studio's
//   ShowArrange does; the turn in degrees about Z;
// - a row's label dragged sideways changes its number, as in Blender;
// - cyan ghosts once a field is touched or Repeat is opened by the menu, the radial or F9 (RepeatGhosts); they go
//   away on Apply, Cancel, Esc, a new selection, or a selection Repeat cannot take;
// - Apply (or Enter) makes the copies through Studio's own CapturePrefab and PlacePrefabs, as
//   inside the source's folder (PrefabGroup.ArmGroup).
// - After Apply the panel stays open, as Blender's panel of the last operation: changing a value or a mode undoes
//   that placement and places again with the new values. Apply again closes it; Cancel undoes the placement.
//   Another edit or another selection ends it.
// Studio's series rows stay built and out of sight. Arrange keeps its align and distribute rows and gains a
// “Repeat…” button under them, which opens the Adjust panel on Repeat; with one object the rows hide and the button
// stays.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;
using NCWE.Studio.Viewport;

namespace NCWE.Studio;

public static class RepeatSection
{
	private const string Part = "repeat";
	private const int SliderMax = 50;

	internal static bool On => Environment.GetEnvironmentVariable("NCWE_REPEAT") != "0";

	private static MainWindow? _window;

	private static StackPanel? _section;

	private static FrameworkElement? _arrange;

	private static FrameworkElement? _alignPanel;

	private static FrameworkElement? _seriesPanel;

	private static MenuFlyoutItem? _menuItem;

	private static bool _menuSearched;

	private static readonly Slider CountSlider = new()
	{
		Minimum = 1, Maximum = SliderMax, StepFrequency = 1, TickFrequency = 5, TickPlacement = TickPlacement.Outside,
		SnapsTo = SliderSnapsTo.StepValues, IsThumbToolTipEnabled = true, VerticalAlignment = VerticalAlignment.Center, MinWidth = 80,
	};

	internal static readonly NumberBox CountBox = Number(1, RepeatPatterns.MaxCopies, 1, 0);

	internal static readonly NumberBox StepX = Number(-10000, 10000, 0.1, 3);

	internal static readonly NumberBox StepY = Number(-10000, 10000, 0.1, 3);

	internal static readonly NumberBox StepZ = Number(-10000, 10000, 0.1, 3);

	internal static readonly NumberBox Turn = Number(-3600, 3600, 5, 2);

	private static readonly TextBlock PlaceText = new() { FontSize = 12 };

	private static readonly StackPanel LinePanel = new() { Spacing = 8 };

	private static Button FitButton = new();

	private static readonly TextBlock Tag = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };

	private static readonly TextBlock StepLabel = new();

	private static StackPanel? _stepModes;

	private static bool _sizeMode = true;

	// The selection's size along the world's axes, measured on a change of the fields or of the selection.
	private static Vector3 _extent = Vector3.One;

	private static bool _setting;

	private static bool _armed;

	private static long _shownFor = long.MinValue;

	// The last placement while the panel stays open on it: the document's revision and the selection right after it.
	private static (long Revision, long Selection)? _placed;

	private static long _ghostRevision = long.MinValue;

	internal static SynchronizationContext? Ui;

	internal static int UiThread = -1;

	// The last placement, for the checks.
	internal static (IReadOnlyList<string> Ids, string Folder, string Undo)? LastPlaced;

	public static bool Armed => _armed;

	internal static int Count => (int)Math.Clamp(Finite(CountBox.Value, 1), 1, RepeatPatterns.MaxCopies);

	// In metres, whichever the step mode.
	internal static Vector3 Step => Fields * (_sizeMode ? _extent : Vector3.One);

	internal static bool SizeMode => _sizeMode;

	private static Vector3 Fields => new((float)Finite(StepX.Value, 0), (float)Finite(StepY.Value, 0), (float)Finite(StepZ.Value, 0));

	// A step in metres (a handle dragged in the view), written in the fields' unit.
	internal static void SetStepMetres(Vector3 metres)
	{
		Vector3 v = _sizeMode ? new Vector3(Per(metres.X, _extent.X), Per(metres.Y, _extent.Y), Per(metres.Z, _extent.Z)) : metres;
		StepX.Value = Math.Round(v.X, 3);
		StepY.Value = Math.Round(v.Y, 3);
		StepZ.Value = Math.Round(v.Z, 3);
	}

	private static float Per(float metres, float size) => size > 1e-4f ? metres / size : 0f;

	internal static float TurnDegrees => (float)Finite(Turn.Value, 0);

	internal static StackPanel? Section => _section;

	internal static FrameworkElement? SeriesPanel => _seriesPanel;

	internal static FrameworkElement? Arrange => _arrange;

	internal static MenuFlyoutItem? MenuItem => _menuItem;

	internal static double SliderValue => CountSlider.Value;

	internal static string PlaceLabel => PlaceText.Text;

	internal static string TagText => Tag.Text;

	private static bool _waitedForTree;

	// From OutlinerFix.Attach, at the end of MainWindow's constructor.
	public static void Attach(MainWindow window)
	{
		try
		{
			if (!On)
			{
				StudioLog.Info(Part, "repeat off (NCWE_REPEAT=0): Studio keeps its own “Duplicate in series”");
				return;
			}
			_window = window;
			Ui = SynchronizationContext.Current;
			RepeatModes.Session = () => Session;
			UiThread = Environment.CurrentManagedThreadId;
			// At some starts the controls exist but are not in the tree yet at the end of MainWindow's constructor:
			if (!_waitedForTree && window.SeriesCount is FrameworkElement count
				&& (count.Parent == null || (count.Parent as FrameworkElement)?.Parent == null))
			{
				_waitedForTree = true;
				RoutedEventHandler? once = null;
				once = (_, _) =>
				{
					count.Loaded -= once;
					Attach(window);
				};
				count.Loaded += once;
				StudioLog.Info(Part, "“Duplicate in series” not in the tree yet: Repeat attaches when it is loaded");
				return;
			}
			_arrange = window.ArrangeSection;
			_alignPanel = window.AlignPanel;
			_seriesPanel = (window.SeriesCount.Parent as FrameworkElement)?.Parent as FrameworkElement
				?? throw new InvalidOperationException("the “Duplicate in series” panel was not found above SeriesCount");
			if (_arrange.Parent is not Panel host)
			{
				throw new InvalidOperationException("ArrangeSection has no panel parent");
			}
			FrameworkElement series = _seriesPanel;
			series.Visibility = Visibility.Collapsed;
			series.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
			{
				if (series.Visibility != Visibility.Collapsed)
				{
					series.Visibility = Visibility.Collapsed;
				}
			});
			_ = host;
			_section = (StackPanel)Build();
			OpenButton(_alignPanel);
			AdjustPanel.Attach(window);
			foreach (RepeatModes.Kind kind in Enum.GetValues<RepeatModes.Kind>())
			{
				RepeatModes.Kind k = kind;
				AdjustPanel.AddMode(ModeId(k), ModeGlyphs[(int)k], () => L.T("Repeat") + " · " + ModeName(k), () =>
				{
					if (RepeatModes.Mode != k)
					{
						RepeatModes.SetMode(k);
					}
					return _section!;
				}, Apply, Cancel, () => _arrange?.Visibility == Visibility.Visible);
			}
			var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
			timer.Tick += (_, _) => Guard("refresh", Refresh);
			timer.Start();
			StudioLog.Info(Part, "repeat attached in the Adjust panel: Studio's “Duplicate in series” hidden");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "repeat section not attached: Studio keeps its own “Duplicate in series”", ex);
			_section = null;
			if (_seriesPanel != null)
			{
				_seriesPanel.Visibility = Visibility.Visible;
			}
		}
	}

	private static FrameworkElement Build()
	{
		var root = new StackPanel { Spacing = 8 };
		Tag.Foreground = Brush("AccentTextFillColorPrimaryBrush", "TextSecondaryBrush");
		// The Adjust panel's tiles choose the mode: RepeatModes' own mode bar stays out of the panel.
		_ = RepeatModes.Build(Touched, ModeChanged, Row);
		root.Children.Add(LinePanel);

		var count = new Grid { ColumnSpacing = 8 };
		count.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		count.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
		Grid.SetColumn(CountBox, 1);
		count.Children.Add(CountSlider);
		count.Children.Add(CountBox);
		ToolTipService.SetToolTip(CountSlider, StudioText("How many copies"));
		ToolTipService.SetToolTip(CountBox, StudioText("How many copies"));
		CountBox.SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden;
		LinePanel.Children.Add(Row(StudioText("Copies"), count));

		var step = new Grid { ColumnSpacing = 4 };
		foreach ((NumberBox box, string brush, string tip, int column) in new[]
		{
			(StepX, "AxisXBrush", "Each copy moves this far east (m) from the previous", 0),
			(StepY, "AxisYBrush", "North (m)", 1),
			(StepZ, "AxisZBrush", "Up (m)", 2),
		})
		{
			step.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			var cell = new Grid();
			cell.Children.Add(box);
			cell.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle { Width = 2, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 4), Fill = Brush(brush, "TextSecondaryBrush") });
			ToolTipService.SetToolTip(box, StudioText(tip));
			Grid.SetColumn(cell, column);
			step.Children.Add(cell);
		}
		_stepModes = StepModes();
		LinePanel.Children.Add(Row(L.T("Step"), _stepModes));
		Grid stepRow = Row(L.T("Multiples"), step);
		var stepText = stepRow.Children.OfType<TextBlock>().First();
		StepLabel.Style = stepText.Style;
		StepLabel.FontSize = stepText.FontSize;
		StepLabel.VerticalAlignment = VerticalAlignment.Center;
		StepLabel.Text = stepText.Text;
		stepRow.Children.Remove(stepText);
		stepRow.Children.Add(StepLabel);
		AdjustPanel.Scrub(StepLabel, StepX);
		LinePanel.Children.Add(stepRow);

		var turn = new Grid { ColumnSpacing = 8 };
		turn.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		turn.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		var each = new TextBlock { Text = L.T("° each"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("TextSecondaryBrush", "TextSecondaryBrush") };
		Grid.SetColumn(each, 1);
		turn.Children.Add(Turn);
		turn.Children.Add(each);
		ToolTipService.SetToolTip(Turn, StudioText("Each copy turns this many degrees (about Z, around the selection) from the previous"));
		LinePanel.Children.Add(Row(L.T("Turn"), turn));
		root.Children.Add(RepeatModes.GridPanel);
		root.Children.Add(RepeatModes.CirclePanel);
		root.Children.Add(RepeatModes.PathPanel);
		root.Children.Add(RepeatModes.ZonePanel);
		root.Children.Add(RepeatModes.AlignedPanel);
		root.Children.Add(RepeatModes.FinishPanel);

		// Apply and Cancel are the Adjust panel's.
		CountBox.Value = 1;
		CountSlider.Value = 1;
		StepX.Value = 1;
		StepY.Value = 0;
		StepZ.Value = 0;
		Turn.Value = 0;
		CountSlider.ValueChanged += (_, e) => Guard("count", () =>
		{
			if (_setting)
			{
				return;
			}
			// The slider's end keeps a typed value above it.
			if (e.NewValue >= SliderMax && Finite(CountBox.Value, 0) > SliderMax)
			{
				return;
			}
			_setting = true;
			CountBox.Value = Math.Round(e.NewValue);
			_setting = false;
			Touched();
		});
		CountBox.ValueChanged += (_, e) => Guard("count", () =>
		{
			if (_setting)
			{
				return;
			}
			_setting = true;
			if (!double.IsFinite(e.NewValue))
			{
				CountBox.Value = double.IsFinite(e.OldValue) ? e.OldValue : 3;
			}
			CountSlider.Value = Math.Min(Count, SliderMax);
			_setting = false;
			Touched();
		});
		foreach (NumberBox box in new[] { StepX, StepY, StepZ, Turn })
		{
			box.ValueChanged += (_, _) => Guard("field", () =>
			{
				if (!_setting)
				{
					Touched();
				}
			});
		}
		UpdateTexts();
		return root;
	}

	private static StackPanel StepModes()
	{
		var size = new ToggleButton { Content = L.T("Object size"), HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12, IsChecked = true };
		var free = new ToggleButton { Content = L.T("Free (m)"), HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12 };
		FitButton = new Button { Content = new FontIcon { Glyph = "\uE9A6", FontSize = 12 }, Visibility = Visibility.Collapsed };
		ToolTipService.SetToolTip(FitButton, StudioText("Offset = the selection's width along X (copies touch)"));
		FitButton.Click += (_, _) => Guard("fit", Fit);
		ToolTipService.SetToolTip(size, L.T("X, Y and Z count sizes of the selection: ×1 east, the copies touch"));
		ToolTipService.SetToolTip(free, L.T("X, Y and Z in metres"));
		size.Click += (_, _) => Guard("step mode", () => SetSizeMode(true, size, free));
		free.Click += (_, _) => Guard("step mode", () => SetSizeMode(false, size, free));
		var both = new Grid { ColumnSpacing = 2 };
		both.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		both.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		both.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Grid.SetColumn(free, 1);
		Grid.SetColumn(FitButton, 2);
		both.Children.Add(size);
		both.Children.Add(free);
		both.Children.Add(FitButton);
		var panel = new StackPanel();
		panel.Children.Add(both);
		return panel;
	}

	// The fields keep the same step in metres across the switch.
	private static void SetSizeMode(bool size, ToggleButton sizeButton, ToggleButton freeButton)
	{
		sizeButton.IsChecked = size;
		freeButton.IsChecked = !size;
		if (size == _sizeMode)
		{
			return;
		}
		Vector3 metres = Step;
		_sizeMode = size;
		_setting = true;
		SetStepMetres(metres);
		_setting = false;
		StepLabel.Text = size ? L.T("Multiples") : L.T("Step (m)");
		FitButton.Visibility = size ? Visibility.Collapsed : Visibility.Visible;
		foreach (NumberBox box in new[] { StepX, StepY, StepZ })
		{
			box.SmallChange = size ? 1 : 0.1;
			box.LargeChange = size ? 5 : 1;
		}
		Touched();
	}

	private static Grid Row(string label, FrameworkElement control)
	{
		var row = new Grid { ColumnSpacing = 4 };
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		var text = new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.WrapWholeWords };
		if (Application.Current.Resources.TryGetValue("PropLabelStyle", out object? s) && s is Style style && style.TargetType == typeof(TextBlock))
		{
			text.Style = style;
		}
		Grid.SetColumn(control, 1);
		row.Children.Add(text);
		row.Children.Add(control);
		if ((control as NumberBox ?? Descendant<NumberBox>(control)) is { } number)
		{
			AdjustPanel.Scrub(text, number);
		}
		return row;
	}

	// The first NumberBox among a row's controls, read through their children (they are not loaded yet).
	private static T? Descendant<T>(FrameworkElement root) where T : class
	{
		if (root is T found)
		{
			return found;
		}
		IEnumerable<UIElement> children = root switch
		{
			Panel p => p.Children,
			Border b when b.Child != null => new[] { b.Child },
			_ => Array.Empty<UIElement>(),
		};
		return children.OfType<FrameworkElement>().Select(Descendant<T>).FirstOrDefault(x => x != null);
	}

	private static string ModeId(RepeatModes.Kind kind) => "repeat." + kind.ToString().ToLowerInvariant();

	private static string ModeName(RepeatModes.Kind kind) => kind switch
	{
		RepeatModes.Kind.Grid => L.T("Grid"),
		RepeatModes.Kind.Circle => L.T("Circle"),
		RepeatModes.Kind.Path => L.T("Path"),
		RepeatModes.Kind.Zone => L.T("Zone"),
		_ => L.T("Line"),
	};

	// Line: dots in a row; Grid: a grid; Circle: a ring; Path: a route; Zone: a scatter of dots in an area.
	private static readonly string[] ModeGlyphs = { "\uE712", "\uF0E2", "\uEA3A", "\uE7AD", "\uE81E" };

	private static NumberBox Number(double min, double max, double small, int decimals) => new()
	{
		Minimum = min, Maximum = max, SmallChange = small, LargeChange = small * 10, FontSize = 12,
		SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden,
		ValidationMode = NumberBoxValidationMode.InvalidInputOverwritten,
		NumberFormatter = new Windows.Globalization.NumberFormatting.DecimalFormatter
		{
			FractionDigits = 0, IntegerDigits = 1, IsDecimalPointAlwaysDisplayed = false,
			NumberRounder = new Windows.Globalization.NumberFormatting.IncrementNumberRounder { Increment = Math.Pow(10, -Math.Max(decimals, 0)) },
		},
	};

	// ---- State ----

	private static void ModeChanged(RepeatModes.Kind mode)
	{
		LinePanel.Visibility = mode == RepeatModes.Kind.Line ? Visibility.Visible : Visibility.Collapsed;
		FitButton.Visibility = LinePanel.Visibility;
	}

	private static void Touched()
	{
		if (_placed is { } placed && Session is { } session)
		{
			_placed = null;
			if (DocumentOf(session)?.Revision == placed.Revision)
			{
				// The placement is still the last edit: undo it (the sources come back selected), place again.
				session.Undo();
				_shownFor = SelectionVersion(session);
				_armed = true;
				Place();
				return;
			}
		}
		_armed = true;
		OpenPanel();
		Rebuild();
	}

	// Apply: places, or closes the panel on a placement already made.
	private static void Apply()
	{
		if (_placed != null)
		{
			Disarm();
			return;
		}
		Place();
	}

	// Cancel: undoes a placement the panel is open on, then closes.
	private static void Cancel()
	{
		if (_placed is { } placed && Session is { } session && DocumentOf(session)?.Revision == placed.Revision)
		{
			session.Undo();
			_shownFor = SelectionVersion(session);
			StudioLog.Info(Part, "repeat placement undone from the panel");
		}
		Disarm();
	}

	// “Repeat…” under the align grid: opens the Adjust panel on Repeat, as F9 and the Edit menu do. A second click
	// while Repeat is open brings its panel back.
	private static void OpenButton(FrameworkElement alignPanel)
	{
		if (alignPanel.Parent is not Panel column)
		{
			StudioLog.Warn(Part, "AlignPanel has no panel parent: no Repeat button in Arrange");
			return;
		}
		var label = new Grid { ColumnSpacing = 8 };
		label.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		label.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		label.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		label.Children.Add(new FontIcon { Glyph = "\uE8EE", FontSize = 14 });
		var text = new TextBlock { Text = L.T("Repeat…"), VerticalAlignment = VerticalAlignment.Center };
		Grid.SetColumn(text, 1);
		label.Children.Add(text);
		var key = new TextBlock { Text = "F9", Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
		Grid.SetColumn(key, 2);
		label.Children.Add(key);
		var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
		ToolTipService.SetToolTip(button, L.T("Repeat the selection: line, grid, circle, path or zone (F9)"));
		button.Click += (_, _) => Guard("open", () =>
		{
			if (_armed)
			{
				OpenPanel();
			}
			else
			{
				Arm();
			}
		});
		column.Children.Insert(column.Children.IndexOf(alignPanel) + 1, button);
		RepeatButton = button;
	}

	internal static Button? RepeatButton { get; private set; }

	private static long SelectionVersion(StudioSession session) => session.SelectionVersion;

	internal static void Arm()
	{
		_armed = true;
		OpenPanel();
		Rebuild();
	}

	internal static void Disarm()
	{
		_armed = false;
		_placed = null;
		RepeatModes.StopPicking();
		RepeatModes.SetAdding(false);
		RepeatGhosts.Clear();
		if (AdjustPanel.Current?.StartsWith("repeat.", StringComparison.Ordinal) == true)
		{
			AdjustPanel.Close();
		}
		UpdateTexts();
	}

	// The Adjust panel on the current mode; Repeat's own mode changes open its tile.
	private static void OpenPanel()
	{
		string id = ModeId(RepeatModes.Mode);
		if (!AdjustPanel.IsOpen || AdjustPanel.Current != id)
		{
			AdjustPanel.Open(id);
		}
		else
		{
			AdjustPanel.Refresh();
		}
	}

	private static void Refresh()
	{
		if (_section == null || _arrange == null || _alignPanel == null || Session is not { } session)
		{
			return;
		}
		if (!_menuSearched)
		{
			FindMenuItem();
		}
		// Arrange shows whenever Studio shows it: with one object its align rows are hidden and Repeat's button stays.
		long version = SelectionVersion(session);
		if (_placed is { } placed && (version != placed.Selection || DocumentOf(session)?.Revision != placed.Revision))
		{
			_shownFor = version;
			Disarm();
			return;
		}
		if (_placed != null)
		{
			return;
		}
		if (version != _shownFor)
		{
			_shownFor = version;
			ResetStep(session);
			RepeatModes.Refresh();
			Disarm();
			return;
		}
		if (_armed && _arrange.Visibility != Visibility.Visible)
		{
			Disarm();
			return;
		}
		if (_armed && DocumentOf(session) is { } document && document.Revision != _ghostRevision)
		{
			Rebuild();
		}
		else if (_armed && _sizeMode && _extent.X <= 1e-3f && _extent.Y <= 1e-3f)
		{
			Rebuild();
		}
	}

	// Studio's ShowArrange: on a new selection, X = the selection's width, Y and Z = 0; count and turn kept. In
	private static void ResetStep(StudioSession session)
	{
		Measure(session);
		if (_sizeMode)
		{
			return;
		}
		if (session.SelectionSize() is Vector3 size)
		{
			_setting = true;
			StepX.Value = Math.Round(Math.Max(size.X, 0.1f), 3);
			StepY.Value = 0;
			StepZ.Value = 0;
			_setting = false;
		}
	}

	internal static void Fit()
	{
		if (Session is { } session)
		{
			ResetStep(session);
			Touched();
		}
	}

	private static void Measure(StudioSession session)
	{
		IReadOnlyList<ScenePlacement> objects = Editable(session);
		if (objects.Count == 0)
		{
			return;
		}
		Vector3 lo = new(float.PositiveInfinity), hi = new(float.NegativeInfinity);
		foreach (ScenePlacement o in objects)
		{
			foreach (Vector3 c in AnnotateMarks.ObjectCorners(session, o.Id) ?? new[] { o.Transform.Position })
			{
				lo = Vector3.Min(lo, c);
				hi = Vector3.Max(hi, c);
			}
		}
		_extent = hi - lo;
		// Along the frame's axes when Repeat has one (the top bar's Local switch, Selection or Pick…).
		float yaw = RepeatModes.FrameYaw(session);
		if (yaw != 0f)
		{
			lo = new(float.PositiveInfinity);
			hi = new(float.NegativeInfinity);
			foreach (ScenePlacement o in objects)
			{
				foreach (Vector3 c in AnnotateMarks.ObjectCorners(session, o.Id) ?? new[] { o.Transform.Position })
				{
					Vector3 f = RepeatPatterns.Rotate(c, -yaw);
					lo = Vector3.Min(lo, f);
					hi = Vector3.Max(hi, f);
				}
			}
			_extent = hi - lo;
		}
		// No corners read yet: Studio's own size of the selection, when it has one.
		if (_extent.X <= 1e-3f && _extent.Y <= 1e-3f && session.SelectionSize() is Vector3 size)
		{
			_extent = Vector3.Max(size, Vector3.Zero);
		}
	}

	// The ghosts of the current fields, rebuilt on a change (never per frame).
	private static void Rebuild()
	{
		UpdateTexts();
		if (!_armed || Session is not { } session)
		{
			RepeatGhosts.Clear();
			return;
		}
		IReadOnlyList<ScenePlacement> objects = Editable(session);
		if (objects.Count == 0)
		{
			RepeatGhosts.Clear();
			return;
		}
		Vector3 pivot = RepeatPatterns.Pivot(objects.Select(o => o.Transform.Position).ToList());
		var boxes = objects.Select(o => AnnotateMarks.ObjectCorners(session, o.Id)).OfType<Vector3[]>().ToList();
		Measure(session);
		LastPivot = pivot;
		LastCopies = Copies(pivot);
		RepeatGhosts.Build(pivot, boxes, LastCopies);
		RepeatHandles.Recompute(session, pivot, LastCopies);
		_ghostRevision = DocumentOf(session)?.Revision ?? long.MinValue;
		UpdateTexts();
	}

	internal static List<PlacementTransform> Copies(Vector3 pivot) =>
		Session is { } session && Editable(session) is { Count: > 0 } objects
			? RepeatModes.Finish(session, pivot, objects, RepeatModes.Copies(session, pivot, objects,
				() => RepeatPatterns.Line(pivot, Count, RepeatPatterns.Rotate(Step, RepeatModes.FrameYaw(session)), TurnDegrees)))
			: RepeatPatterns.Line(pivot, Count, Step, TurnDegrees);

	internal static int NewCopies => RepeatModes.Counts(Count).New;

	// The last ghosts' pivot and copies, for what is drawn every frame (RepeatHandles): never recomputed per frame.
	internal static Vector3 LastPivot;

	internal static List<PlacementTransform> LastCopies = new();

	private static void UpdateTexts()
	{
		(int n, int total) = RepeatModes.Counts(Count);
		PlaceText.Text = n == 1 ? L.T("Place 1 copy") : L.F("Place {0} copies", n);
		int objects = Session is { } session ? Editable(session).Count : 0;
		_ = total;
		Tag.Text = !_armed || objects == 0 ? ""
			: RepeatModes.Mode == RepeatModes.Kind.Zone && RepeatModes.NoRoom is { } short_ ? L.F("placed {0} of {1}: no room", short_.Placed, short_.Wanted)
			: (n == 1 ? L.T("1 copy") : L.F("{0} copies", n))
				+ (objects > 1 ? " · " + L.F("{0} objects", objects) : "")
				+ (RepeatModes.DropGround && RepeatModes.DropMisses > 0 ? " · " + L.F("{0} with no ground below", RepeatModes.DropMisses) : "");
		AdjustPanel.SetTag(_placed != null ? L.T("placed · change a value to place again") : Tag.Text);
		AdjustPanel.SetApplyText(_placed != null ? L.T("Done") : L.T("Apply"));
		AdjustPanel.Refresh();
	}

	// ---- Placing ----

	// Studio's DuplicateSeries with the Repeat fields: CapturePrefab about the pivot, one PlacePrefabs, so one
	// undo step and the copies selected; the copies in a new folder inside the source's folder.
	internal static IReadOnlyList<string>? Place()
	{
		if (Session is not { } session)
		{
			return null;
		}
		IReadOnlyList<ScenePlacement> objects = session.EditableSelection(StudioText("copied"));
		if (objects.Count == 0)
		{
			session.Status = StudioText("Select what to repeat first.");
			return null;
		}
		Vector3 pivot = RepeatPatterns.Pivot(objects.Select(o => o.Transform.Position).ToList());
		List<PlacementTransform> places = Copies(pivot);
		int count = places.Count;
		if (count == 0)
		{
			// A Zone with no room, a Path without a point: no history step.
			session.Status = RepeatModes.NoRoom is { } nr ? L.F("placed {0} of {1}: no room", nr.Placed, nr.Wanted) : L.T("Nothing to place.");
			return null;
		}
		EditorDocument document = session.Document;
		string? selectedId = session.SelectedId;
		ScenePlacement primary = objects.FirstOrDefault(o => o.Id == selectedId) ?? objects[0];
		string folderName = $"{primary.Name} ×{count}";
		string undo = L.F("Repeat ×{0}", count);
		ProjectOutliner? outliner = session.Outliner;
		string? sourceFolder = outliner?.FolderOf(primary.Id);
		// A source inside a linked group: the copies go beside the group, never into it.
		if (outliner != null && LinkedGroups.OuterGroup(outliner, sourceFolder) is { } group)
		{
			sourceFolder = outliner.Folders.TryGetValue(group, out OutlinerFolder? g) ? g.Parent : null;
		}
		int depth = LinkedGroups.UndoDepth(document);
		string? before = document.DefaultFolder;
		IReadOnlyList<string>? created;
		// Only a refusal of Studio's own capture or placement is reported in the status bar; anything else goes on.
		bool studioCall = false;
		try
		{
			studioCall = true;
			(StudioSession.Prefab prefab, List<string> skipped) = session.CapturePrefab(objects.Select(o => o.Id).ToList(), "Series", pivot);
			studioCall = false;
			document.DefaultFolder = sourceFolder;
			PrefabGroup.ArmGroup(folderName);
			studioCall = true;
			created = session.PlacePrefabs(prefab, places, undo, true);
			studioCall = false;
			if (created != null && LinkedGroups.RegroupCopies(session, document, objects.Select(o => o.Id).ToList(), skipped.Count == 0 ? created : null, count))
			{
				LinkedGroups.MergeDown(document, depth + 1);
			}
			// Copy k's object i is created[k·sources + i] when nothing was left out: each copy takes its source's texture mode.
			if (created != null && skipped.Count == 0 && created.Count == count * objects.Count)
			{
				TextureScaleModes.CopyFlags(document, created.Select((id, i) => (objects[i % objects.Count].Id, id)).ToList());
			}
			if (created != null)
			{
				session.Status = L.F("{0} copies placed ({1} objects).", count, created.Count)
					+ (skipped.Count == 0 ? "" : " " + L.F("{0} left out.", skipped.Count))
					+ (RepeatModes.Mode == RepeatModes.Kind.Zone && RepeatModes.NoRoom is { } nr2 ? " " + L.F("placed {0} of {1}: no room", nr2.Placed, nr2.Wanted) : "");
				LastPlaced = (created, folderName, undo);
				StudioLog.Info(Part, $"{count} copies of {objects.Count} object(s) placed in “{folderName}”, step {Step}, turn {TurnDegrees}°");
			}
		}
		catch (InvalidOperationException inner) when (studioCall)
		{
			session.Error = inner.Message;
			StudioLog.Warn(Part, $"repeat not placed: {inner.Message}");
			created = null;
		}
		finally
		{
			document.DefaultFolder = before;
			PrefabGroup.ArmGroup(null);
			PrefabGroup.End();
		}
		if (created == null)
		{
			Disarm();
			return null;
		}
		// The panel stays on this placement: a change of value places again (Touched).
		_armed = false;
		RepeatModes.StopPicking();
		RepeatModes.SetAdding(false);
		RepeatGhosts.Clear();
		_shownFor = SelectionVersion(session);
		_placed = (document.Revision, _shownFor);
		UpdateTexts();
		return created;
	}

	// ---- Entry points (RepeatHooks) ----

	// MainWindow.OnShowArrange (the Edit menu item and the radial entry): Repeat opened and armed in the Adjust panel.
	internal static bool Show(MainWindow window)
	{
		if (_section == null || !On)
		{
			return false;
		}
		_ = window;
		if (Session is { } session)
		{
			if (session.Selected == null)
			{
				session.Status = StudioText("Select what to repeat first.");
			}
			else
			{
				Arm();
			}
		}
		return true;
	}

	// Enter places and Esc cancels while the ghosts show, unless a field has the focus or a G/R/S modal runs. F9 folds
	// the open panel, or opens Repeat again on an editable selection.
	internal static bool Key(MainWindow window, Windows.System.VirtualKey key, bool fromKeyboard)
	{
		if (fromKeyboard && KeysBusy(window))
		{
			return false;
		}
		if (key == Windows.System.VirtualKey.F9)
		{
			if (AdjustPanel.Key(key))
			{
				return true;
			}
			if (!_armed && _arrange?.Visibility == Visibility.Visible)
			{
				Arm();
				return true;
			}
			return false;
		}
		if (!_armed)
		{
			return false;
		}
		if (key is Windows.System.VirtualKey.Add or Windows.System.VirtualKey.Subtract || (int)key is 187 or 189)
		{
			// + and − (keypad or main keys) change the count, as the chip does.
			RepeatHandles.Step(key == Windows.System.VirtualKey.Add || (int)key == 187 ? 1 : -1);
			return true;
		}
		if (key != Windows.System.VirtualKey.Enter && key != Windows.System.VirtualKey.Escape)
		{
			return false;
		}
		if (RepeatModes.AddingPoints || RepeatModes.Picking)
		{
			RepeatModes.SetAdding(false);
			RepeatModes.StopPicking();
			return true;
		}
		if (key == Windows.System.VirtualKey.Enter)
		{
			Place();
		}
		else
		{
			Disarm();
		}
		return true;
	}

	// ---- Helpers ----

	internal static StudioSession? Session => _window?.Session;

	private static EditorDocument? DocumentOf(StudioSession session) => session.Document;

	internal static IReadOnlyList<ScenePlacement> Editable(StudioSession session) =>
		session.SelectedObjects().Where(o => o.CanEdit && !o.Deleted).ToList();

	private static bool ModalRunning(MainWindow window) =>
		window._viewport is { } viewport && ControllerBusy(viewport);

	// Studio's own exits of MainWindow.OnPreviewKeyDown: a focused text field (and the panels' sliders and number
	// boxes), Home, the VFX and animation editors, the UV editor with the focus, then the AI lock and a G/R/S modal.
	private static bool KeysBusy(MainWindow window)
	{
		if (window.IsTextInputFocused() || window.HomeOpen || window.VfxOpen || window.AnimationOpen)
		{
			return true;
		}
		if (window is Window win && win.Content?.XamlRoot is { } root
			&& Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) is DependencyObject focused
			&& (focused is TextBox || focused is NumberBox || focused is Slider || Ancestor<NumberBox>(focused) != null))
		{
			return true;
		}
		return ModalRunning(window);
	}

	// The 3D view is taken by Studio: the AI holds it (lock_view) or a G/R/S modal runs.
	internal static bool ControllerBusy(ViewportController controller)
	{
		return controller.Ai.Locked || controller.Modal != null;
	}

	private static T? Ancestor<T>(DependencyObject? node) where T : class
	{
		while (node != null)
		{
			if (node is T found)
			{
				return found;
			}
			node = VisualTreeHelper.GetParent(node);
		}
		return null;
	}

	private static void FindMenuItem()
	{
		if (_window is not Window w || w.Content is not DependencyObject content || !((FrameworkElement)content).IsLoaded)
		{
			return;
		}
		_menuSearched = true;
		string studio = StudioText("Duplicate in series… (Inspector ▸ Arrange)");
		_menuItem = Descendants(content).OfType<MenuBar>().SelectMany(b => b.Items).SelectMany(i => Items(i.Items))
			.FirstOrDefault(i => i.Text == studio || i.Text == "Duplicate in series… (Inspector ▸ Arrange)");
		if (_menuItem == null)
		{
			StudioLog.Warn(Part, "the “Duplicate in series…” menu item was not found: its text stays Studio's");
			return;
		}
		_menuItem.Text = L.T("Repeat… (F9)");
	}

	private static IEnumerable<MenuFlyoutItem> Items(IEnumerable<MenuFlyoutItemBase> items)
	{
		foreach (MenuFlyoutItemBase item in items)
		{
			if (item is MenuFlyoutItem leaf)
			{
				yield return leaf;
			}
			else if (item is MenuFlyoutSubItem sub)
			{
				foreach (MenuFlyoutItem inner in Items(sub.Items))
				{
					yield return inner;
				}
			}
		}
	}

	private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
	{
		var stack = new Stack<DependencyObject>();
		stack.Push(root);
		while (stack.Count > 0)
		{
			DependencyObject node = stack.Pop();
			yield return node;
			int n = VisualTreeHelper.GetChildrenCount(node);
			for (int i = 0; i < n; i++)
			{
				stack.Push(VisualTreeHelper.GetChild(node, i));
			}
		}
	}

	// Studio's own translation of one of its texts.
	internal static string StudioText(string english) => Loc.T(english);

	private static Brush Brush(string key, string fallback) =>
		(Brush)(Application.Current.Resources.TryGetValue(key, out object? b) ? b : Application.Current.Resources[fallback]);

	private static double Finite(double value, double fallback) => double.IsFinite(value) ? value : fallback;

	private static void Guard(string what, Action action)
	{
		try
		{
			action();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"{what} failed", ex);
		}
	}
}
