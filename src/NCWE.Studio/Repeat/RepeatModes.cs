// SPDX-License-Identifier: GPL-3.0-only
// The Grid and Circle modes of the Repeat section, and its frame.
// - The mode bar: Line · Grid · Circle. Line keeps its rows (RepeatSection); Grid and Circle show theirs.
// - Grid: columns and rows (a notched slider with a typed value each, the source in cell 0, 0), spacing
// - Circle: items on the ring (the source included), radius, sweep, facing Same · Follow · To centre. The centre
//   lies at the radius along the frame's +Y from the selection: a chair facing a table rings the table.
// - Aligned on: World (yaw 0), Selection (the primary object's yaw) or Pick… (the next left click in the 3D view
//   names the object whose yaw is the frame; the selection does not change, ViewportMenus.Pointer).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static partial class RepeatModes
{
	private const string Part = "repeat";
	internal enum Kind
	{
		Line,
		Grid,
		Circle,
		Path,
		Zone,
	}

	internal enum FrameKind
	{
		World,
		Selection,
		Pick,
	}

	internal static Kind Mode { get; private set; } = Kind.Line;

	internal static FrameKind Frame { get; private set; } = FrameKind.World;

	internal static string? PickedId { get; private set; }

	internal static bool Picking { get; private set; }

	internal static bool Footprint { get; private set; } = true;

	internal static RepeatPatterns.Facing Facing { get; private set; } = RepeatPatterns.Facing.Follow;

	internal static readonly CountPair Columns = new(3, 50);

	internal static readonly CountPair Rows = new(1, 50);

	internal static readonly CountPair Items = new(6, 50);

	internal static readonly NumberBox GapX = NewBox(-1000, 1000, 0.1, 0.5);

	internal static readonly NumberBox GapY = NewBox(-1000, 1000, 0.1, 0.5);

	internal static readonly NumberBox Radius = NewBox(0.01, 1000, 0.5, 3);

	internal static readonly NumberBox Sweep = NewBox(-360, 360, 15, 360);

	internal static readonly StackPanel GridPanel = new() { Spacing = 8, Visibility = Visibility.Collapsed };

	internal static readonly StackPanel CirclePanel = new() { Spacing = 8, Visibility = Visibility.Collapsed };

	internal static readonly StackPanel AlignedPanel = new() { Spacing = 4, Visibility = Visibility.Collapsed };

	private static readonly TextBlock FrameNote = new() { FontSize = 11.5, TextWrapping = TextWrapping.WrapWholeWords };

	private static readonly TextBlock GapLabel = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };

	private static Segments? _modes, _spacing, _aligned, _facing;

	private static Action? _touched;

	private static Action<Kind>? _modeChanged;

	// A notched slider (1 to max) beside a typed value (1 to 500); a typed value above max pins the slider at its end.
	internal sealed class CountPair
	{
		public readonly Slider Slider;

		public readonly NumberBox Box;

		private readonly int _max;

		private bool _setting;

		public event Action? Changed;

		public CountPair(int value, int max)
		{
			_max = max;
			Slider = new Slider
			{
				Minimum = 1, Maximum = max, StepFrequency = 1, TickFrequency = 5, TickPlacement = TickPlacement.Outside,
				SnapsTo = SliderSnapsTo.StepValues, VerticalAlignment = VerticalAlignment.Center, MinWidth = 60, Value = value,
			};
			Box = NewBox(1, RepeatPatterns.MaxCopies, 1, value);
			Slider.ValueChanged += (_, e) =>
			{
				if (_setting || (e.NewValue >= _max && Value > _max))
				{
					return;
				}
				_setting = true;
				Box.Value = Math.Round(e.NewValue);
				_setting = false;
				Changed?.Invoke();
			};
			Box.ValueChanged += (_, e) =>
			{
				if (_setting)
				{
					return;
				}
				_setting = true;
				if (!double.IsFinite(e.NewValue))
				{
					Box.Value = double.IsFinite(e.OldValue) ? e.OldValue : 1;
				}
				Slider.Value = Math.Min(Value, _max);
				_setting = false;
				Changed?.Invoke();
			};
		}

		public int Value => (int)Math.Clamp(double.IsFinite(Box.Value) ? Box.Value : 1, 1, RepeatPatterns.MaxCopies);

		public Grid Control()
		{
			var g = new Grid { ColumnSpacing = 8 };
			g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
			Grid.SetColumn(Box, 1);
			g.Children.Add(Slider);
			g.Children.Add(Box);
			return g;
		}
	}

	// A row of buttons, one on: Studio's look for a choice among a few.
	private sealed class Segments
	{
		public readonly Grid Root = new() { ColumnSpacing = 2 };

		private readonly List<Button> _buttons = new();

		private Style? _accent;

		public Segments(string[] labels, Action<int> chosen)
		{
			_accent = Application.Current.Resources.TryGetValue("AccentButtonStyle", out object? s) ? s as Style : null;
			for (int i = 0; i < labels.Length; i++)
			{
				int index = i;
				Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
				var b = new Button { Content = labels[i], HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12, Padding = new Thickness(4, 4, 4, 5) };
				b.Click += (_, _) => Guard("choice", () => { Set(index); chosen(index); });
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

	internal static FrameworkElement Build(Action touched, Action<Kind> modeChanged, Func<string, FrameworkElement, Grid> row)
	{
		_touched = touched;
		_modeChanged = modeChanged;
		_modes = new Segments(new[] { L.T("Line"), L.T("Grid"), L.T("Circle"), L.T("Path"), L.T("Zone") }, i => SetMode((Kind)i));
		BuildPathZone(row);
		BuildFinish(row);
		_modes.Set(0);

		GridPanel.Children.Add(row(L.T("Columns"), Columns.Control()));
		GridPanel.Children.Add(row(L.T("Rows"), Rows.Control()));
		_spacing = new Segments(new[] { L.T("Footprint + gap"), L.T("Fixed") }, i => { Footprint = i == 0; UpdateGapLabel(); _touched?.Invoke(); });
		_spacing.Set(0);
		GridPanel.Children.Add(row(L.T("Spacing"), _spacing.Root));
		var gap = new Grid { ColumnSpacing = 4 };
		gap.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		gap.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		Grid.SetColumn(GapY, 1);
		gap.Children.Add(GapX);
		gap.Children.Add(GapY);
		UpdateGapLabel();
		Grid gapRow = row("", gap);
		gapRow.Children.Remove(gapRow.Children.OfType<TextBlock>().First());
		gapRow.Children.Add(GapLabel);
		GridPanel.Children.Add(gapRow);

		CirclePanel.Children.Add(row(L.T("Count"), Items.Control()));
		CirclePanel.Children.Add(row(L.T("Radius (m)"), Radius));
		CirclePanel.Children.Add(row(L.T("Sweep (°)"), Sweep));
		_facing = new Segments(new[] { L.T("Unchanged"), L.T("Follow"), L.T("To centre") }, i => { Facing = (RepeatPatterns.Facing)i; _touched?.Invoke(); });
		_facing.Set(1);
		CirclePanel.Children.Add(row(L.T("Facing"), _facing.Root));

		_aligned = new Segments(new[] { L.T("World"), L.T("Selection"), L.T("Pick…") }, i => SetFrame((FrameKind)i));
		_aligned.Set(0);
		AlignedPanel.Children.Add(row(L.T("Axes"), _aligned.Root));
		FrameNote.Foreground = (Brush)(Application.Current.Resources.TryGetValue("TextSecondaryBrush", out object? b) ? b : FrameNote.Foreground);
		FrameNote.Margin = new Thickness(62, 0, 0, 0);
		AlignedPanel.Children.Add(FrameNote);

		foreach (CountPair pair in new[] { Columns, Rows, Items })
		{
			pair.Changed += () => _touched?.Invoke();
		}
		foreach (NumberBox box in new[] { GapX, GapY, Radius, Sweep })
		{
			box.ValueChanged += (_, _) => Guard("field", () => _touched?.Invoke());
		}
		return _modes.Root;
	}

	internal static void SetMode(Kind mode)
	{
		Mode = mode;
		_modes?.Set((int)mode);
		GridPanel.Visibility = mode == Kind.Grid ? Visibility.Visible : Visibility.Collapsed;
		CirclePanel.Visibility = mode == Kind.Circle ? Visibility.Visible : Visibility.Collapsed;
		PathPanel.Visibility = mode == Kind.Path ? Visibility.Visible : Visibility.Collapsed;
		ZonePanel.Visibility = mode == Kind.Zone ? Visibility.Visible : Visibility.Collapsed;
		if (mode != Kind.Path)
		{
			SetAdding(false);
		}
		UpdateZoneRows();
		_modeChanged?.Invoke(mode);
		_touched?.Invoke();
	}

	internal static void SetFrame(FrameKind frame, string? picked = null)
	{
		Frame = frame;
		_aligned?.Set((int)frame);
		Picking = frame == FrameKind.Pick && picked == null;
		if (picked != null)
		{
			PickedId = picked;
		}
		UpdateFrameNote();
		_touched?.Invoke();
	}

	internal static void SetSpacing(bool footprint)
	{
		Footprint = footprint;
		_spacing?.Set(footprint ? 0 : 1);
		UpdateGapLabel();
	}

	internal static void SetFacing(RepeatPatterns.Facing facing)
	{
		Facing = facing;
		_facing?.Set((int)facing);
	}

	// ViewportMenus.Pointer, a left press while Pick… waits: the object under the cursor becomes the frame.
	internal static bool PickFrom(StudioSession session)
	{
		if (!Picking)
		{
			return false;
		}
		string? hover = session.HoverId as string;
		if (hover == null)
		{
			session.Status = L.T("Pick: click an object of the scene, Esc to stop.");
			return true;
		}
		SetFrame(FrameKind.Pick, hover);
		return true;
	}

	internal static void StopPicking()
	{
		if (Picking)
		{
			Picking = false;
			SetFrame(PickedId != null ? FrameKind.Pick : FrameKind.World, PickedId);
		}
	}

	// The frame's yaw: 0 on the world, the primary object's yaw on the selection, the picked object's yaw.
	internal static float FrameYaw(StudioSession session)
	{
		string? id = Frame switch
		{
			FrameKind.Selection => session.SelectedId as string,
			FrameKind.Pick => PickedId,
			_ => null,
		};
		return id != null && Document(session)?.TryGetObject(id) is ScenePlacement o ? RepeatPatterns.YawOf(o.Transform.Rotation) : 0f;
	}

	// New copies, and objects counted per selected object (copies plus the source).
	internal static (int New, int Total) Counts(int lineCount) => Mode switch
	{
		Kind.Grid => (Columns.Value * Rows.Value - 1, Columns.Value * Rows.Value),
		Kind.Circle => (Math.Max(Items.Value, 2) - 1, Math.Max(Items.Value, 2)),
		Kind.Path or Kind.Zone => (LastCount, LastCount + 1),
		_ => (lineCount, lineCount + 1),
	};

	internal static List<PlacementTransform> Copies(StudioSession session, Vector3 pivot, IReadOnlyList<ScenePlacement> objects, Func<List<PlacementTransform>> line)
	{
		float yaw = FrameYaw(session);
		switch (Mode)
		{
			case Kind.Grid:
				(float sx, float sy) = Footprint ? FootprintStep(session, objects, yaw) : (Gap(GapX), Gap(GapY));
				return RepeatPatterns.Grid(pivot, Columns.Value, Rows.Value, sx, sy, yaw);
			case Kind.Circle:
				string? primaryId = session.SelectedId as string;
				ScenePlacement primary = objects.FirstOrDefault(o => o.Id == primaryId) ?? objects[0];
				return RepeatPatterns.Circle(pivot, Items.Value, (float)Finite(Radius.Value, 3), (float)Finite(Sweep.Value, 360), yaw, Facing,
					primary.Transform.Position, RepeatPatterns.YawOf(primary.Transform.Rotation));
			case Kind.Path:
				return PathCopies(pivot);
			case Kind.Zone:
				return ZoneCopies(pivot, yaw);
			default:
				return line();
		}
	}

	// The selection's box measured along the frame's axes, plus the gap.
	private static (float X, float Y) FootprintStep(StudioSession session, IReadOnlyList<ScenePlacement> objects, float yaw)
	{
		Vector3 ax = RepeatPatterns.Rotate(Vector3.UnitX, yaw), ay = RepeatPatterns.Rotate(Vector3.UnitY, yaw);
		float loX = float.PositiveInfinity, hiX = float.NegativeInfinity, loY = float.PositiveInfinity, hiY = float.NegativeInfinity;
		foreach (ScenePlacement o in objects)
		{
			foreach (Vector3 c in AnnotateMarks.ObjectCorners(session, o.Id) ?? new[] { o.Transform.Position })
			{
				float x = Vector3.Dot(c, ax), y = Vector3.Dot(c, ay);
				loX = MathF.Min(loX, x);
				hiX = MathF.Max(hiX, x);
				loY = MathF.Min(loY, y);
				hiY = MathF.Max(hiY, y);
			}
		}
		return (hiX - loX + Gap(GapX), hiY - loY + Gap(GapY));
	}

	internal static string FrameText(StudioSession? session)
	{
		if (session == null || Frame == FrameKind.World)
		{
			return "";
		}
		if (Picking)
		{
			return L.T("Click an object in the 3D view: its axes become the frame.");
		}
		string? id = Frame == FrameKind.Selection ? session.SelectedId as string : PickedId;
		return id != null && Document(session)?.TryGetObject(id) is ScenePlacement o
			? L.F("{0} · yaw {1}°", o.Name, RepeatPatterns.YawOf(o.Transform.Rotation).ToString("0.#", L.Culture))
			: "";
	}

	internal static Func<StudioSession?>? Session;

	private static void UpdateFrameNote() => FrameNote.Text = FrameText(Session?.Invoke());

	internal static void Refresh() => UpdateFrameNote();

	private static void UpdateGapLabel() => GapLabel.Text = Footprint ? L.T("Gap (m)") : L.T("Spacing (m)");

	private static float Gap(NumberBox box) => (float)Finite(box.Value, 0);

	private static double Finite(double v, double fallback) => double.IsFinite(v) ? v : fallback;

	private static EditorDocument? Document(StudioSession session) => session.Document as EditorDocument;

	private static NumberBox NewBox(double min, double max, double small, double value) => new()
	{
		Minimum = min, Maximum = max, SmallChange = small, LargeChange = small * 10, FontSize = 12, Value = value,
		SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden,
		ValidationMode = NumberBoxValidationMode.InvalidInputOverwritten,
	};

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
