// SPDX-License-Identifier: GPL-3.0-only
// The Inspector's Transform rows as property rows.
// Each of the nine fields takes an operation on its own value: +X, --X (subtract, or +-X), *X, /X, and =X for an
// absolute value. A plain number, -2 included, is that value, as in any number field: the field then shows a plain
// number, so leaving it after Enter applies nothing twice. Enter or leaving the field applies an operation through
// Studio's own ValueChanged: one undo step, every selected object follows as with a typed value.
// Dragging a row's label scrubs it. Position and Rotation scrub the row's field that had focus last (X, and the
// first rotation field, by default); Scale scrubs its three fields together. The drag goes through Studio's
// PreviewTransform and commits once on release: one undo step. Shift slows the drag, Ctrl rounds to a step, Esc
// cancels it.
// A row that differs from its rest shows an amber reset arrow before its label. The rest is
// the game's own value for a game object, rotation 0 and scale 1 for an added one (an added object's position has
// none). The arrow puts the row back in one undo step.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NCWE.Core;
using Windows.System;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class PropertyRow
{
	private const string Part = "rows";
	private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

	private static readonly string[][] Rows =
	{
		new[] { "PosX", "PosY", "PosZ" },
		new[] { "RotYaw", "RotPitch", "RotRoll" },
		new[] { "ScaleX", "ScaleY", "ScaleZ" },
	};

	// An operator, then a number with a point or a comma: "+2", "- 0,5", "*1.5", "/2", "=-90".
	private static readonly Regex Operation = new(@"^\s*(--|[+*/=])\s*(-?(?:\d+(?:[.,]\d*)?|[.,]\d+))\s*$", RegexOptions.CultureInvariant);

	private static StudioBridge? _studio;
	private static readonly NumberBox[] Boxes = new NumberBox[9];
	// Per row, the field the label scrubs: the one that had focus last.
	private static readonly int[] Target = { 0, 0, 0 };

	private static Scrub? _scrub;

	private sealed record Scrub(int Row, uint Pointer, double X, double[] Start, UIElement Label, UIElement Root, KeyEventHandler Keys);

	public static void Attach(StudioBridge studio)
	{
		_studio = studio;
		MainWindow w = studio.Window;
		NumberBox Named(string name) => name switch
		{
			"PosX" => w.PosX, "PosY" => w.PosY, "PosZ" => w.PosZ,
			"RotYaw" => w.RotYaw, "RotPitch" => w.RotPitch, "RotRoll" => w.RotRoll,
			"ScaleX" => w.ScaleX, "ScaleY" => w.ScaleY, "ScaleZ" => w.ScaleZ,
			_ => throw new ArgumentException(name),
		};
		var found = new List<string>();
		for (int r = 0; r < Rows.Length; r++)
		{
			for (int a = 0; a < 3; a++)
			{
				int row = r, axis = a, index = r * 3 + a;
				NumberBox box = Boxes[index] = Named(Rows[r][a]);
				box.PreviewKeyDown += (_, e) =>
				{
					if (e.Key == VirtualKey.Enter)
					{
						Guard("typed operation", () => Typed(box));
					}
				};
				box.LosingFocus += (_, _) => Guard("typed operation", () => Typed(box));
				box.GotFocus += (_, _) => Target[row] = axis;
				ToolTipService.SetToolTip(box, L.T("Type a value, or an operation on this one: +2, --2 (subtract), *1.5, /2"));
			}
			if (Label(Boxes[r * 3]) is { } label)
			{
				MakeScrub(label, r);
				found.Add(label.Text);
				Guard("row marks", () => MakeMarks(label, r));
			}
		}
		foreach (NumberBox box in Boxes)
		{
			box.ValueChanged += (_, _) => Guard("row marks", RefreshMarks);
		}
		StudioLog.Info(Part, $"transform rows: typed operations on 9 fields, scrub on {found.Count} labels ({string.Join(", ", found)}); {Layout(Boxes[0])}");
	}

	private static readonly Button[] Marks = new Button[3];

	// The mark of a changed row is its reset arrow, amber, in the section's left padding before the label: the label
	// column and the fields keep their widths, so a long coordinate is not cut.
	private static void MakeMarks(TextBlock label, int row)
	{
		var mark = Marks[row] = new Button
		{
			Content = new FontIcon { Glyph = "\uE72C", FontSize = 10, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE8, 0xB8, 0x60)) },
			Width = 12, MinWidth = 12, Height = 22, Padding = new Thickness(0), Margin = new Thickness(-13, 0, 0, 0),
			HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed,
			Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)), BorderThickness = new Thickness(0),
		};
		ToolTipService.SetToolTip(mark, L.T("Reset this row"));
		mark.Click += (_, _) => Guard("reset row", () => Reset(row));
		if (label.Parent is Grid cell)
		{
			Grid.SetRow(mark, Grid.GetRow(label));
			Grid.SetColumn(mark, Grid.GetColumn(label));
			cell.Children.Add(mark);
		}
	}

	// The rest of each of the nine values for the selected object, NaN where there is none.
	private static double[]? Rest()
	{
		if (_studio?.Window.Session is not { } s || s.Selected is not ScenePlacement selected)
		{
			return null;
		}
		if (selected.Original is { } original)
		{
			PlacementTransform t = original.Transform;
			EulerAngles e = EulerAngles.FromQuaternion(t.Rotation);
			return new double[] { t.Position.X, t.Position.Y, t.Position.Z, e.Yaw, e.Pitch, e.Roll, t.Scale.X, t.Scale.Y, t.Scale.Z };
		}
		return new[] { double.NaN, double.NaN, double.NaN, 0, 0, 0, 1, 1, 1 };
	}

	// A row is changed when one of its fields is off its rest by more than the field's own last digit.
	private static void RefreshMarks()
	{
		double[]? rest = Rest();
		for (int r = 0; r < 3; r++)
		{
			if (Marks[r] == null)
			{
				continue;
			}
			double tolerance = r == 1 ? 0.006 : 0.0006;
			bool changed = rest != null && Enumerable.Range(r * 3, 3).Any(i => double.IsFinite(rest[i]) && double.IsFinite(Boxes[i].Value)
				&& Math.Abs(r == 1 ? Angle(Boxes[i].Value - rest[i]) : Boxes[i].Value - rest[i]) > tolerance);
			Marks[r].Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
		}
	}

	// An angle difference brought into -180..180, so 359.99 and -0.01 count as the same.
	private static double Angle(double d) => d - 360 * Math.Round(d / 360);

	private static void Reset(int row)
	{
		if (Rest() is not { } rest || _studio?.Window.Session is not { } session)
		{
			return;
		}
		double[] v = Boxes.Select(b => b.Value).ToArray();
		for (int i = row * 3; i < row * 3 + 3; i++)
		{
			if (double.IsFinite(rest[i]))
			{
				v[i] = rest[i];
			}
		}
		session.SetTransform(Transform(v, session));
		_studio!.Window._inspected = null;
		StudioLog.Info(Part, $"row {row} reset to its rest");
	}

	// The row's label: a TextBlock beside the field in the same Grid row, or before it in the same panel, looked for
	// up to three parents above the field.
	private static TextBlock? Label(FrameworkElement box)
	{
		FrameworkElement el = box;
		for (int level = 0; level < 3 && el.Parent is Panel panel; level++, el = panel)
		{
			int index = panel.Children.IndexOf(el);
			TextBlock? label = panel switch
			{
				Grid => panel.Children.OfType<TextBlock>().Where(t => Grid.GetRow(t) == Grid.GetRow(el) && Grid.GetColumn(t) < Grid.GetColumn(el)).OrderBy(Grid.GetColumn).FirstOrDefault(),
				_ => panel.Children.Take(Math.Max(0, index)).OfType<TextBlock>().FirstOrDefault(),
			};
			if (label != null)
			{
				return label;
			}
		}
		return null;
	}

	// The fields' parents as Studio builds them, for the log: what the label search walked.
	private static string Layout(FrameworkElement box)
	{
		var parts = new List<string>();
		FrameworkElement? el = box;
		for (int level = 0; level < 4 && el?.Parent is FrameworkElement parent; level++, el = parent)
		{
			parts.Add($"{parent.GetType().Name}{(string.IsNullOrEmpty(parent.Name) ? "" : "#" + parent.Name)}[r{Grid.GetRow(el)} c{Grid.GetColumn(el)} of {(parent as Panel)?.Children.Count}]");
		}
		return string.Join(" < ", parts);
	}

	// "+2" on 7.6 gives 9.6, "--2" gives 5.6; "-2" or "=-2" gives -2. Anything else is left to the NumberBox.
	private static void Typed(NumberBox box)
	{
		string text = InputText(box);
		Match m = Operation.Match(text);
		if (!m.Success || double.IsNaN(box.Value))
		{
			return;
		}
		double operand = double.Parse(m.Groups[2].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
		double before = box.Value;
		double? after = m.Groups[1].Value switch
		{
			"+" => before + operand,
			"--" => before - operand,
			"*" => before * operand,
			"/" => operand == 0 ? null : before / operand,
			_ => operand,
		};
		if (after is not { } value || double.IsNaN(value) || double.IsInfinity(value))
		{
			StudioLog.Warn(Part, $"{box.Name}: “{text}” gives no number, the value stays {before}");
			SetInput(box, before);
			return;
		}
		value = Math.Clamp(value, box.Minimum, box.Maximum);
		StudioLog.Info(Part, $"{box.Name}: {before.ToString(CultureInfo.InvariantCulture)} {text.Trim()} → {value.ToString(CultureInfo.InvariantCulture)}");
		// The text first, so the NumberBox's own check on Enter or on leaving finds a number; then the value, which
		// raises Studio's ValueChanged once.
		SetInput(box, value);
		box.Value = value;
	}

	private static TextBox? Input(NumberBox box) => Descendants(box).OfType<TextBox>().FirstOrDefault();

	private static string InputText(NumberBox box) => Input(box)?.Text ?? box.Text ?? "";

	// In the field's own format, as Studio shows it (3 decimals for a position, 2 for a rotation).
	private static void SetInput(NumberBox box, double value)
	{
		string text = box.NumberFormatter?.FormatDouble(value) ?? value.ToString("0.######", L.Culture);
		if (Input(box) is { } input)
		{
			input.Text = text;
		}
	}

	private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
	{
		int n = VisualTreeHelper.GetChildrenCount(root);
		for (int i = 0; i < n; i++)
		{
			DependencyObject child = VisualTreeHelper.GetChild(root, i);
			yield return child;
			foreach (DependencyObject d in Descendants(child))
			{
				yield return d;
			}
		}
	}

	private static void MakeScrub(TextBlock label, int row)
	{
		ToolTipService.SetToolTip(label, row == 2
			? L.T("Drag to scale the three axes together. Shift: finer. Ctrl: by steps. Esc: cancel")
			: L.T("Drag to change the field that had focus last. Shift: finer. Ctrl: by steps. Esc: cancel"));
		label.PointerEntered += (_, _) => Guard("scrub cursor", () => Cursor(label, "SizeWestEast"));
		label.PointerPressed += (_, e) => Guard("scrub start", () =>
		{
			if (!LeftButton(e, label) || !Editable())
			{
				return;
			}
			Begin(row, label, e.Pointer.PointerId, X(e));
			label.CapturePointer(e.Pointer);
			e.Handled = true;
		});
		label.PointerMoved += (_, e) => Guard("scrub", () =>
		{
			if (_scrub is { } s && s.Pointer == e.Pointer.PointerId)
			{
				VirtualKeyModifiers keys = e.KeyModifiers;
				Move(X(e) - s.X, keys.HasFlag(VirtualKeyModifiers.Shift), keys.HasFlag(VirtualKeyModifiers.Control));
				e.Handled = true;
			}
		});
		label.PointerReleased += (_, e) => Guard("scrub end", () => End(commit: true));
		label.PointerCaptureLost += (_, _) => Guard("scrub end", () => End(commit: true));
	}

	private static void Begin(int row, UIElement label, uint pointer, double x)
	{
		UIElement root = label.XamlRoot.Content;
		KeyEventHandler keys = (_, k) =>
		{
			if (k.Key == VirtualKey.Escape)
			{
				Guard("scrub cancel", () => End(commit: false));
				k.Handled = true;
			}
		};
		root.AddHandler(UIElement.KeyDownEvent, keys, true);
		_scrub = new Scrub(row, pointer, x, Boxes.Select(b => b.Value).ToArray(), label, root, keys);
	}

	// dx in pixels: 1 cm a pixel for a position, half a degree for a rotation, a factor e^(dx/200) for a scale.
	internal static void Move(double dx, bool fine, bool steps)
	{
		if (_scrub is not { } s || s.Start.Any(double.IsNaN))
		{
			return;
		}
		double slow = fine ? 0.1 : 1;
		double[] v = (double[])s.Start.Clone();
		if (s.Row == 2)
		{
			double factor = Math.Exp(dx * slow / 200);
			if (steps)
			{
				factor = Math.Max(0.1, Math.Round(factor * 10) / 10);
			}
			for (int a = 6; a < 9; a++)
			{
				v[a] = s.Start[a] * factor;
			}
		}
		else
		{
			int i = s.Row * 3 + Target[s.Row];
			double step = s.Row == 0 ? 0.1 : 5;
			double delta = dx * slow * (s.Row == 0 ? 0.01 : 0.5);
			v[i] = steps ? Math.Round((s.Start[i] + delta) / step) * step : s.Start[i] + delta;
		}
		StudioSession session = Session();
		session.PreviewTransform(Transform(v, session));
		Show(v);
	}

	private static void End(bool commit)
	{
		if (_scrub is not { } s)
		{
			return;
		}
		_scrub = null;
		s.Root.RemoveHandler(UIElement.KeyDownEvent, s.Keys);
		StudioSession session = Session();
		bool previewing = session.Preview != null;
		if (commit && previewing)
		{
			session.CommitPreview();
		}
		else
		{
			session.CancelPreview();
		}
		if (!commit)
		{
			Show(s.Start);
		}
		_studio!.Window._inspected = null;
		StudioLog.Info(Part, $"scrub of row {s.Row} {(commit && previewing ? "applied" : "cancelled")}");
	}

	// The transform the nine values describe, as Studio's OnTransformEdited builds it: an unchanged rotation keeps
	// the object's own quaternion.
	private static PlacementTransform Transform(double[] v, StudioSession session)
	{
		var t = new PlacementTransform(
			new Vector3((float)v[0], (float)v[1], (float)v[2]),
			new EulerAngles((float)v[3], (float)v[4], (float)v[5]).ToQuaternion(),
			new Vector3((float)v[6], (float)v[7], (float)v[8]));
		if (session.Selected is ScenePlacement selected
			&& MathF.Abs(Quaternion.Dot(selected.Transform.Rotation, t.Rotation)) > 0.9999999f)
		{
			t = t with { Rotation = selected.Transform.Rotation };
		}
		return t;
	}

	// The fields follow the drag without raising Studio's ValueChanged handler.
	private static void Show(double[] v)
	{
		_studio!.Window._updatingInspector = true;
		try
		{
			for (int i = 0; i < 9; i++)
			{
				Boxes[i].Value = v[i];
			}
		}
		finally
		{
			_studio!.Window._updatingInspector = false;
		}
	}

	private static StudioSession? Session() => _studio!.Window.Session ?? throw new InvalidOperationException("no Studio session");

	private static bool Editable() =>
		_studio!.Window.Session is { } s && s.Selected is ScenePlacement { CanEdit: true, Deleted: false };

	private static void Cursor(UIElement element, string shape)
	{
		var cursor = Microsoft.UI.Input.InputSystemCursor.Create(Enum.Parse<Microsoft.UI.Input.InputSystemCursorShape>(shape));
		// Reflection stays: UIElement.ProtectedCursor is protected in WinUI, and the label is not a class of ours.
		typeof(UIElement).GetProperty("ProtectedCursor", Any)?.SetValue(element, cursor);
	}

	private static double X(PointerRoutedEventArgs e) => e.GetCurrentPoint(null).Position.X;

	private static bool LeftButton(PointerRoutedEventArgs e, UIElement relativeTo) => e.GetCurrentPoint(relativeTo).Properties.IsLeftButtonPressed;

	// NCWE_ROW_CHECK="<field>,<text>;…[;scrub:<row>,<dx>][;undo]": once an object is selected, each text is
	// typed into its field and applied as Enter would; a scrub drags a row's label by dx pixels and releases; undo
	// takes back one step. A check by log and capture.
	public static void Check()
	{
		if (Environment.GetEnvironmentVariable("NCWE_ROW_CHECK") is not { Length: > 0 } check)
		{
			return;
		}
		int delay = int.TryParse(Environment.GetEnvironmentVariable("NCWE_ROW_CHECK_DELAY"), out int d) ? d : 60;
		string[] steps = check.Split(';', StringSplitOptions.RemoveEmptyEntries);
		void Step(int n)
		{
			if (n >= steps.Length)
			{
				StudioLog.Info(Part, $"row check ready: {Values()}, marks {string.Join(" ", Marks.Select(b => b?.Visibility == Visibility.Visible ? "on" : "off"))}");
				return;
			}
			Guard("row check step " + steps[n], () =>
			{
				string[] p = steps[n].Split(',', 2);
				if (p[0].StartsWith("reset:"))
				{
					Reset(int.Parse(p[0][6..]));
					RenderMenu.Later(() => StudioLog.Info(Part, $"row check reset: {Values()}, marks {string.Join(" ", Marks.Select(b => b?.Visibility == Visibility.Visible ? "on" : "off"))}"), TimeSpan.FromSeconds(1));
					return;
				}
				if (p[0] == "undo")
				{
					StudioSession session = Session();
					session.Undo();
					_studio!.Window._inspected = null;
					RenderMenu.Later(() => StudioLog.Info(Part, $"row check undo: {Values()}"), TimeSpan.FromSeconds(1));
					return;
				}
				if (p[0].StartsWith("scrub:"))
				{
					int row = int.Parse(p[0][6..]);
					Begin(row, Boxes[row * 3], 0, 0);
					Move(double.Parse(p[1], CultureInfo.InvariantCulture), false, false);
					End(commit: true);
					return;
				}
				NumberBox box = Boxes.First(b => b.Name == p[0]);
				if (Input(box) is { } input)
				{
					input.Text = p[1];
				}
				// Twice, as Enter then leaving the field do: the second must change nothing.
				Typed(box);
				Typed(box);
			});
			RenderMenu.Later(() => Step(n + 1), TimeSpan.FromSeconds(2));
		}
		RenderMenu.Later(() => Step(0), TimeSpan.FromSeconds(delay));
	}

	private static string Values() => string.Join(" ", Boxes.Select(b => $"{b.Name}={b.Value.ToString("0.###", CultureInfo.InvariantCulture)}"));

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
