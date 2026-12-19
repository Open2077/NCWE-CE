// SPDX-License-Identifier: GPL-3.0-only
// The Snap popup. Studio's toolbar Snap button
// only turns stepping on and off; its steps live in Studio's settings file, which no window changes. A
// chevron right after that button opens this popup: Studio's own Snap switch, the move, turn and scale
// steps (presets and a typed field), the world grid, the box snap and what the keys do. The values are
// NCWE.Render.Snapping's, saved with the menu's choices (MenuState).
using System;
using System.Globalization;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	private static DropDownButton? _snapButton;

	private static readonly double[] MovePresets = { 0.01, 0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10 };

	private static readonly double[] TurnPresets = { 1, 5, 10, 15, 30, 45, 90 };

	private static readonly double[] ScalePresets = { 0.01, 0.05, 0.1, 0.25, 0.5, 1 };

	// A number written with the decimal separator the value fields show (WinRT's DecimalFormatter follows the
	// Windows region, CultureInfo the app's language: they can differ, 0.5 beside 0,500).
	private static readonly string DecimalSeparator = new Windows.Globalization.NumberFormatting.DecimalFormatter { FractionDigits = 1, IntegerDigits = 1 }.Format(1.5).Substring(1, 1);

	private static string Number(double value, string format) => value.ToString(format, CultureInfo.InvariantCulture).Replace(".", DecimalSeparator);

	// The menu's saved snapping, handed to the gizmo at start and after each change.
	private static void ApplySnap()
	{
		Snapping.Grid = _s.SnapGrid;
		Snapping.ObjectSnap = _s.SnapObjects;
		Snapping.Surface = _s.SnapSurface;
		Snapping.Reach = Math.Clamp(_s.SnapReach, 0.01f, 1f);
		NCWE.Studio.DefaultCollision.Enabled = _s.DefaultCollision;
		Snapping.TranslateStep = Math.Clamp(_s.MoveStep, 0.001f, 100f);
		Snapping.RotateStep = Math.Clamp(_s.TurnStep, 0.1f, 90f);
		Snapping.ScaleStep = Math.Clamp(_s.ScaleStep, 0.001f, 1f);
		Snapping.PrecisionFactor = Math.Clamp(_s.PrecisionFactor, 0.01f, 1f);
		SnapLabel();
	}

	// The chevron after Studio's Snap toggle, in the same panel: the toggle stays Studio's.
	private static void AttachSnap()
	{
		ToggleButton snap = _studio!.Window.SnapButton;
		var panel = (Panel)snap.Parent;
		// The steps it sets, as the Camera button shows its speed: "0.5 m · 15°", "0.5 m" when narrow.
		_snapText = new TextBlock { FontFamily = Font("MonoFont"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
		_snapButton = new DropDownButton
		{
			Flyout = SnapFlyout(snap),
			Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = "\uED5E", FontSize = 13 }, _snapText } },
		};
		StyleButton(_snapButton, L.T("Snapping and placing: steps, world grid, keys, collision"));
		_snapButton.Padding = new Thickness(6, 0, 6, 0);
		panel.Children.Insert(panel.Children.IndexOf(snap) + 1, _snapButton);
		SnapLabel();
	}

	private static TextBlock? _snapText;

	// The active tool as the tool header (ToolHeader.cs) names it: Move, Rotate and Scale show their own step.
	// Any other tool, or no header, shows the move and turn steps.
	private static string? _stepTool;

	internal static void ShowStepFor(string? tool)
	{
		_stepTool = tool;
		SnapLabel();
	}

	private static void SnapLabel()
	{
		if (_snapText != null)
		{
			string move = Number(Math.Clamp(_s.MoveStep, 0.001f, 100f), "0.###") + " m";
			string turn = Number(Math.Clamp(_s.TurnStep, 0.1f, 90f), "0.#") + "°";
			_snapText.Text = _stepTool switch
			{
				"Move" => move,
				"Rotate" => turn,
				"Scale" => "×" + Number(Math.Clamp(_s.ScaleStep, 0.001f, 1f), "0.###"),
				_ => _compact >= 1 ? move : $"{move} · {turn} · ×{Number(Math.Clamp(_s.ScaleStep, 0.001f, 1f), "0.###")}",
			};
		}
	}

	private static Flyout SnapFlyout(ToggleButton studioSnap)
	{
		var on = Switch();
		var move = new StepField(MovePresets, 0.001, 100, 0.01, 3, "m");
		var turn = new StepField(TurnPresets, 0.1, 90, 1, 1, "°");
		var scale = new StepField(ScalePresets, 0.001, 1, 0.01, 3, "");
		var grid = Switch();
		var boxes = Switch();
		var surface = Switch();
		var collision = Switch();
		var slow = new NumberField(0.01, 1, 0.05, 2, "×");
		var reach = new NumberField(0.01, 1, 0.01, 2, "m");

		// Studio's own handler, as a click on its toggle: the viewport reads the button's state.
		on.Toggled += (_, _) => Change("snap", () => { studioSnap.IsChecked = on.IsOn; _studio!.Window.OnSnapToggle(studioSnap, new RoutedEventArgs()); });
		move.Changed = v => Change("move step", () => { _s.MoveStep = (float)v; ApplySnap(); });
		turn.Changed = v => Change("turn step", () => { _s.TurnStep = (float)v; ApplySnap(); });
		scale.Changed = v => Change("scale step", () => { _s.ScaleStep = (float)v; ApplySnap(); });
		grid.Toggled += (_, _) => Change("world grid", () => { _s.SnapGrid = grid.IsOn; ApplySnap(); });
		boxes.Toggled += (_, _) => Change("box snap", () => { _s.SnapObjects = boxes.IsOn; ApplySnap(); });
		surface.Toggled += (_, _) => Change("place on surfaces", () => { _s.SnapSurface = surface.IsOn; ApplySnap(); });
		collision.Toggled += (_, _) => Change("collision on placed meshes", () => { _s.DefaultCollision = collision.IsOn; ApplySnap(); });
		slow.Changed = v => Change("slow move", () => { _s.PrecisionFactor = (float)v; ApplySnap(); });
		reach.Changed = v => Change("snap reach", () => { _s.SnapReach = (float)v; ApplySnap(); });

		var d = new MenuState();
		ResetButton R(string what, Func<string> value, Func<bool> isDefault, Action restore) =>
			Reset(() => L.F("{0}: {1}", what, value()), isDefault, () => Change("reset", () => { restore(); ApplySnap(); Sync(); }));
		string N(double v) => Number(v, "0.###");

		var steps = Column(L.T("Steps"),
			Row("\uF0E2", L.T("Snap (the toolbar's button)"), on),
			Row("\uE7C2", L.T("Move"), move.Panel, reset: R(L.T("Move step"), () => $"{N(d.MoveStep)} m", () => Math.Abs(_s.MoveStep - d.MoveStep) < 1e-4f, () => _s.MoveStep = d.MoveStep)),
			Row("\uE7AD", L.T("Turn"), turn.Panel, reset: R(L.T("Turn step"), () => $"{N(d.TurnStep)}°", () => Math.Abs(_s.TurnStep - d.TurnStep) < 1e-3f, () => _s.TurnStep = d.TurnStep)),
			Row("\uE740", L.T("Scale"), scale.Panel, reset: R(L.T("Scale step"), () => N(d.ScaleStep), () => Math.Abs(_s.ScaleStep - d.ScaleStep) < 1e-4f, () => _s.ScaleStep = d.ScaleStep)));
		var how = Column(L.T("How a move snaps"),
			Tip(Row("\uE80A", L.T("World grid"), grid, reset: R(L.T("World grid"), () => OnOff(d.SnapGrid), () => _s.SnapGrid == d.SnapGrid, () => _s.SnapGrid = d.SnapGrid)),
				L.T("On: a move lands on the fixed world grid of the move step. Off: it moves by whole steps from where the drag started.")),
			Tip(Row("\uE71A", L.T("Snap to nearby boxes"), boxes, reset: R(L.T("Snap to nearby boxes"), () => L.T("on"), () => _s.SnapObjects, () => _s.SnapObjects = true)),
				L.T("A move is pulled onto the faces of nearby objects' boxes. Alt held turns it off while you drag.")),
			Tip(Row(null, L.T("Snap reach"), reach.Panel, indent: true, reset: R(L.T("Snap reach"), () => $"{N(d.SnapReach)} m", () => Math.Abs(_s.SnapReach - d.SnapReach) < 1e-4f, () => _s.SnapReach = d.SnapReach)),
				L.T("How close a moved face must come to a nearby box's face to snap onto it.")),
			Tip(Row("\uE707", L.T("Place on surfaces"), surface, reset: R(L.T("Place on surfaces"), () => OnOff(d.SnapSurface), () => _s.SnapSurface == d.SnapSurface, () => _s.SnapSurface = d.SnapSurface)),
				L.T("Drag the gizmo's centre: the object's origin lands on the surface under the pointer.")),
			Tip(Row("\uE916", L.T("Slow move (Shift)"), slow.Panel, reset: R(L.T("Slow move"), () => $"{N(d.PrecisionFactor)} ×", () => Math.Abs(_s.PrecisionFactor - d.PrecisionFactor) < 1e-3f, () => _s.PrecisionFactor = d.PrecisionFactor)),
				L.T("How fast a move goes while Shift is held.")));
		var reset = new HyperlinkButton { Content = L.T("Reset all to defaults"), Padding = new Thickness(0), FontSize = 12 };
		// Placing from the Library: what a new mesh brings with it.
		var placing = Column(L.T("Placing"),
			Tip(Row("\uEA18", L.T("Collision on placed meshes"), collision, reset: R(L.T("Collision on placed meshes"), () => OnOff(d.DefaultCollision), () => _s.DefaultCollision == d.DefaultCollision, () => _s.DefaultCollision = d.DefaultCollision)),
				L.T("Each mesh placed from the Library gets a collision box that follows it. Delete the box to remove it from one object.")));
		var body = new StackPanel
		{
			Spacing = 4,
			Children =
			{
				Title(L.T("Snapping"), reset),
				Hint(L.T("The steps apply while Snap is on. The world grid and the box snap shape every move.")),
				steps,
				how,
				placing,
				Hint(L.T("Shift: slow move · Ctrl held: snapping inverted · V: vertex onto vertex · Alt: no box snap"), top: 8),
			},
		};
		var flyout = Popup(body);
		body.Children.Add(SettingsLink("edit", flyout));
		void Sync() => Synced(() =>
		{
			PullLive();
			// view_settings (MCP) may have changed them since: the popup shows and keeps the gizmo's values.
			on.IsOn = studioSnap.IsChecked == true;
			move.Set(_s.MoveStep);
			turn.Set(_s.TurnStep);
			scale.Set(_s.ScaleStep);
			grid.IsOn = _s.SnapGrid;
			boxes.IsOn = _s.SnapObjects;
			surface.IsOn = _s.SnapSurface;
			collision.IsOn = _s.DefaultCollision;
			slow.Value = _s.PrecisionFactor;
			reach.Value = _s.SnapReach;
		});
		Bind(move.Panel, nameof(MenuState.MoveStep), SnapBack);
		Bind(turn.Panel, nameof(MenuState.TurnStep), SnapBack);
		Bind(scale.Panel, nameof(MenuState.ScaleStep), SnapBack);
		Bind(grid, nameof(MenuState.SnapGrid), SnapBack);
		Bind(boxes, nameof(MenuState.SnapObjects), SnapBack);
		Bind(surface, nameof(MenuState.SnapSurface), SnapBack);
		Bind(collision, nameof(MenuState.DefaultCollision), SnapBack);
		Bind(slow.Panel, nameof(MenuState.PrecisionFactor), SnapBack);
		Bind(reach.Panel, nameof(MenuState.SnapReach), SnapBack);
		Watch(flyout, Sync);
		flyout.Opening += (_, _) => Guard("snap menu", Sync);
		reset.Click += (_, _) => Change("reset snapping", () =>
		{
			(_s.SnapGrid, _s.SnapObjects, _s.SnapSurface, _s.MoveStep, _s.TurnStep, _s.ScaleStep, _s.PrecisionFactor) =
				(d.SnapGrid, d.SnapObjects, d.SnapSurface, d.MoveStep, d.TurnStep, d.ScaleStep, d.PrecisionFactor);
			_s.DefaultCollision = d.DefaultCollision;
			_s.SnapReach = d.SnapReach;
			ApplySnap();
			Sync();
		});
		return flyout;
	}

	// A step: its presets in a short drop-down, the exact value in a typed field. The drop-down shows the
	// preset the value matches, or none.
	private sealed class StepField
	{
		public readonly StackPanel Panel;

		public Action<double>? Changed;

		private readonly ComboBox _presets;

		private readonly NumberField _field;

		private bool _setting;

		public StepField(double[] presets, double min, double max, double step, int digits, string unit)
		{
			_presets = new ComboBox { FontSize = 12, MinWidth = 96, PlaceholderText = L.T("Preset") };
			string Label(double v) => unit == "°" ? Number(v, "0.##") + unit : $"{Number(v, "0.##")} {unit}".TrimEnd();
			presets.Select(v => new ComboBoxItem { Content = Label(v), Tag = v }).ToList().ForEach(_presets.Items.Add);
			_field = new NumberField(min, max, step, digits, unit);
			// The same width whatever the unit, so the drop-downs of the three steps line up.
			_field.Panel.MinWidth = 100;
			Panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { _presets, _field.Panel } };
			_presets.SelectionChanged += (_, _) =>
			{
				if (!_setting && _presets.SelectedItem is ComboBoxItem { Tag: double v })
				{
					_field.Value = v;
					Changed?.Invoke(v);
				}
			};
			_field.Changed = v =>
			{
				Mark(v);
				Changed?.Invoke(v);
			};
		}

		// Shows a value without reporting it as a change.
		public void Set(double value)
		{
			_field.Value = value;
			Mark(value);
		}

		private void Mark(double value)
		{
			_setting = true;
			try
			{
				_presets.SelectedItem = _presets.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Math.Abs((double)i.Tag - value) < 1e-6);
			}
			finally
			{
				_setting = false;
			}
		}
	}
}
