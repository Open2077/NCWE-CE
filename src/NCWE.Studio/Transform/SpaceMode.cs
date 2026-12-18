// SPDX-License-Identifier: GPL-3.0-only
// One Local / World switch for the gizmo, the Transform panel and Distribution
//:
// - The top bar's Local / World button (MainWindow.LocalSpaceButton, IsChecked = world) drove the gizmo only.
// - The Transform panel always showed and took world values: position, the Euler angles of the world rotation, and
//   the scale, which is on the object's own axes already (MainWindow.ShowTransform, OnTransformEdited).
//   (StudioSession.AlignSelection, DistributeSelection, DuplicateSeries, through GameBounds and Axis).
// While the button says Local:
// - The panel's Position and Rotation fields hold an offset along the selected object's own axes, back at 0 after each
//   value; its world position is written under them. Scale is unchanged.
// - Align and distribute work on the axes of the last selected object, the one the others already align to: each
//   mesh box goes into that object's frame corner by corner, so the boxes are tight along its axes. A series' offset
//   turns with it.
//   frames.
// With two objects or more selected, the last selected one (the one the others align to) takes a lighter selection
// tint, as Blender's active object, whatever the switch says: it carries a marker in its RenderPlacement.TypeKey
// (0 on that path, read only for unselected objects' NodeType shading), so Studio's scene rebuild on a selection
// change and the renderer's own diff re-record the old and the new lead; nothing else is redrawn.
// Attach comes from SplineHooks.Attach.
using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class SpaceMode
{
	private const string Part = "space";
	// The button's state: true when it says Local.
	public static bool Local { get; private set; }

	private static MainWindow? _window;

	private static PanelHeader? _transformHeader, _arrangeHeader;

	private static TextBlock? _worldLine;

	// The Transform panel's fields: Position and Rotation (an offset in Local), then Scale. Empty until Attach.
	private static NumberBox[] _offsetBoxes = Array.Empty<NumberBox>(), _scaleBoxes = Array.Empty<NumberBox>();

	// A section and the header text Studio gave it.
	private sealed record PanelHeader(PanelSection Section, string Base);

	internal static void Attach(MainWindow window)
	{
		_window = window;
		_offsetBoxes = new[] { window.PosX, window.PosY, window.PosZ, window.RotYaw, window.RotPitch, window.RotRoll };
		_scaleBoxes = new[] { window.ScaleX, window.ScaleY, window.ScaleZ };
		ToggleButton space = window.LocalSpaceButton;
		_transformHeader = Header(window.TransformSection);
		_arrangeHeader = Header(window.ArrangeSection);
		if (window.TransformEditor is Panel editor)
		{
			_worldLine = new TextBlock { Opacity = 0.7, FontSize = 11, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
			editor.Children.Add(_worldLine);
		}
		Set(space.IsChecked != true);
		space.RegisterPropertyChangedCallback(ToggleButton.IsCheckedProperty, (_, _) => Guard("switch", () => Set(space.IsChecked != true)));
		StudioLog.Info(Part, $"Local / World switch drives the Transform panel and Distribution (now {(Local ? "local" : "world")})");
	}

	private static PanelHeader? Header(PanelSection section) => section.Header is string text ? new PanelHeader(section, text) : null;

	private static void Set(bool local)
	{
		Local = local;
		string space = local ? L.T("Local") : L.T("World");
		foreach (PanelHeader? h in new[] { _transformHeader, _arrangeHeader })
		{
			if (h != null)
			{
				h.Section.Header = h.Base + " · " + space;
			}
		}
		if (_worldLine != null)
		{
			_worldLine.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
		}
		if (RepeatModes.Frame != RepeatModes.FrameKind.Pick)
		{
			RepeatModes.SetFrame(local ? RepeatModes.FrameKind.Selection : RepeatModes.FrameKind.World);
		}
		// The panel shows the selection again in the new space, under Studio's own guard: its writes to the fields are
		// then no edit.
		if (_window != null && _window.Session is { } session
			&& session.Selected is ScenePlacement selected)
		{
			bool was = _window._updatingInspector;
			_window._updatingInspector = true;
			try
			{
				_window.ShowTransform(session, selected);
			}
			finally
			{
				_window._updatingInspector = was;
			}
		}
	}

	// T1, at each return of MainWindow.ShowTransform: in Local, the Position and Rotation fields read 0 (an offset to type)
	// and the world position is written under them. Studio's own guard keeps the fields' change events quiet.
	public static void AfterShow(MainWindow window, StudioSession session, ScenePlacement selected)
	{
		// The texture-scale row under Scale follows the same refresh.
		if (session.Document is EditorDocument shownDocument)
		{
			TextureScaleRow.Show(session, shownDocument);
		}
		if (!Local || _window == null)
		{
			return;
		}
		try
		{
			PlacementTransform t = session.Preview ?? selected.Transform;
			Zero(window);
			if (_worldLine != null)
			{
				EulerAngles e = EulerAngles.FromQuaternion(t.Rotation);
				_worldLine.Text = L.F("World: X {0}  Y {1}  Z {2} · yaw {3}° pitch {4}° roll {5}°",
					t.Position.X.ToString("0.000", L.Culture), t.Position.Y.ToString("0.000", L.Culture), t.Position.Z.ToString("0.000", L.Culture),
					e.Yaw.ToString("0.##", L.Culture), e.Pitch.ToString("0.##", L.Culture), e.Roll.ToString("0.##", L.Culture));
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "Transform panel not shown in local", ex);
		}
	}

	private static void Zero(MainWindow window)
	{
		bool was = window._updatingInspector;
		window._updatingInspector = true;
		try
		{
			foreach (NumberBox box in _offsetBoxes)
			{
				if (box.Value != 0)
				{
					box.Value = 0;
				}
			}
		}
		finally
		{
			window._updatingInspector = was;
		}
	}

	// T2, first in MainWindow.OnTransformEdited: in Local the fields are an offset along the object's own axes. True when
	// taken (Studio's handler then returns at once).
	// Only the edited field counts (the event's sender): a field another write left behind is never applied.
	public static bool Edited(MainWindow window, object sender)
	{
		if (!Local || _window == null)
		{
			return false;
		}
		try
		{
			if (window._updatingInspector)
			{
				return true;
			}
			if (window.Session is not { } session
				|| session.Selected is not ScenePlacement selected || !selected.CanEdit)
			{
				StudioLog.Debug(Part, "local value ignored: no editable selection");
				return true;
			}
			int index = Array.FindIndex(_offsetBoxes.Concat(_scaleBoxes).ToArray(), box => ReferenceEquals(box, sender));
			double value = (sender as NumberBox)?.Value ?? double.NaN;
			if (index < 0 || double.IsNaN(value))
			{
				Zero(window);
				return true;
			}
			PlacementTransform t = selected.Transform;
			float x = (float)value;
			var move = index switch { 0 => new Vector3(x, 0, 0), 1 => new Vector3(0, x, 0), 2 => new Vector3(0, 0, x), _ => Vector3.Zero };
			var turn = index switch { 3 => new EulerAngles(x, 0, 0), 4 => new EulerAngles(0, x, 0), 5 => new EulerAngles(0, 0, x), _ => new EulerAngles(0, 0, 0) };
			Vector3 scale = t.Scale;
			if (index >= 6)
			{
				scale = index switch { 6 => scale with { X = x }, 7 => scale with { Y = x }, _ => scale with { Z = x } };
			}
			bool turns = turn.Yaw != 0 || turn.Pitch != 0 || turn.Roll != 0;
			if (move == Vector3.Zero && !turns && Vector3.DistanceSquared(scale, t.Scale) < 1e-12f)
			{
				return true;
			}
			// Along the object's own axes: the offset turned by its rotation, the turn applied before its rotation.
			var result = new PlacementTransform(t.Position + Vector3.Transform(move, t.Rotation),
				turns ? Quaternion.Normalize(Quaternion.Concatenate(turn.ToQuaternion(), t.Rotation)) : t.Rotation, scale);
			try
			{
				session.SetTransform(result.Validated());
			}
			catch (InvalidDataException ex)
			{
				session.Error = ex.Message;
			}
			window._inspected = null;
			Zero(window);
			StudioLog.Info(Part, $"local offset on {selected.Id}: move {move}, turn {turn.Yaw}/{turn.Pitch}/{turn.Roll}");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "local value not applied", ex);
		}
		return true;
	}

	// Enter and Exit bracket StudioSession.AlignSelection and DistributeSelection: the frame of the last
	private static bool _framed;

	private static Quaternion _toFrame = Quaternion.Identity, _fromFrame = Quaternion.Identity;

	public static void Enter(StudioSession session)
	{
		_framed = false;
		if (Local && session.Selected is ScenePlacement lead)
		{
			_fromFrame = Quaternion.Normalize(lead.Transform.Rotation);
			_toFrame = Quaternion.Inverse(_fromFrame);
			_framed = true;
		}
	}

	public static void Exit() => _framed = false;

	// D3, in place of PlacementTransform.TransformBounds inside GameBounds: in a frame, the mesh box's eight corners go
	// through the placement (Studio's view matrix, then back to game axes) and into the lead's frame.
	public static Bounds3 TransformBounds(ref PlacementTransform t, Bounds3 mesh)
	{
		if (!_framed)
		{
			return t.TransformBounds(mesh);
		}
		Matrix4x4 view = t.ViewMatrix;
		Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
		for (int i = 0; i < 8; i++)
		{
			var corner = new Vector3((i & 1) == 0 ? mesh.Min.X : mesh.Max.X, (i & 2) == 0 ? mesh.Min.Y : mesh.Max.Y, (i & 4) == 0 ? mesh.Min.Z : mesh.Max.Z);
			Vector3 p = Vector3.Transform(Coordinates.ViewToGame(Vector3.Transform(corner, view)), _toFrame);
			min = Vector3.Min(min, p);
			max = Vector3.Max(max, p);
		}
		return new Bounds3(min, max);
	}

	// D4, in place of StudioSession.GameBox inside GameBounds: in a frame the box is already in game axes.
	public static Bounds3 GameBox(Bounds3 view)
	{
		if (_framed)
		{
			return view;
		}
		Vector3 a = Coordinates.ViewToGame(view.Min), b = Coordinates.ViewToGame(view.Max);
		return new Bounds3(Vector3.Min(a, b), Vector3.Max(a, b));
	}

	// D5, at the return of StudioSession.Axis: in a frame, the lead's own axis.
	public static Vector3 Axis(Vector3 world) => _framed ? Vector3.Transform(world, _fromFrame) : world;

	// D6, first in DuplicateSeries: in Local, the series' offset turns with the last selected object.
	public static Vector3 SeriesOffset(StudioSession session, Vector3 offset) =>
		Local && session.Selected is ScenePlacement lead ? Vector3.Transform(offset, lead.Transform.Rotation) : offset;

	// ---- The lead's tint ----

	// The lead's marker, in RenderPlacement.TypeKey: render-only, it tells D3DRenderer.InstanceRecord (L3) to draw the
	// lead in LeadColor. What reads TypeKey here: InstanceRecord's NodeType
	// shading (unselected instances only, so never the lead) and StudioSession.Grid, which leaves out FoliageTypeKey
	// alone. On the path the marker takes (AddInstance) TypeKey is 0, and a RenderPlacement goes to the renderer and
	// the picking grid only: the scene save and the export read the EditorDocument's ScenePlacements, never it.
	public const ulong LeadKey = 0x4C45414400000001UL;

	private static string? _leadId;

	private static readonly Vector4 LeadColor = new(1f, 0.93f, 0.62f, 2f);

	// L1, at each return of StudioSession.SelectionChanged: the lead, when two objects or more are selected.
	public static void Selection(StudioSession session)
	{
		try
		{
			_leadId = session.SelectedIds.Count >= 2 ? session.SelectedId : null;
		}
		catch (Exception ex)
		{
			_leadId = null;
			StudioLog.Error(Part, "selection lead not read", ex);
		}
	}

	// L2, in place of each RenderPlacement construction in StudioSession.AddInstance (the project's objects, the selected
	// ones among them): the lead carries LeadKey.
	public static RenderPlacement Placement(string id, ulong meshHash, Matrix4x4 transform, bool selected, bool placeholder = false, float hideNear = 0,
		string? appearance = null, ulong typeKey = 0, float hideFar = 0, bool ground = false, bool proxy = false) =>
		new(id, meshHash, transform, selected, placeholder, hideNear, appearance, selected && _leadId != null && id == _leadId ? LeadKey : typeKey, hideFar, ground, proxy);

	// L3, D3DRenderer.SelectedColor: the color InstanceRecord gives a selected instance.
	public static Vector4 SelectedColor(RenderPlacement source) => source.TypeKey == LeadKey ? LeadColor : D3DRenderer.SelectionColor;

	// Checks (SplineChecks "space"), in order: select [ids], local true|false (the top bar's button, as a click),
	// type {"field": "PosX", "value": 2} (the field's value, as Studio's NumberBox sets it), align [axis, 0|1|2 for
	// min|centre|max], distribute axis. The answer holds each selected object's position and yaw, and the switch.
	internal static void Check(System.Text.Json.JsonElement r, System.Text.Json.Nodes.JsonObject answer, StudioSession session)
	{
		if (r.TryGetProperty("select", out System.Text.Json.JsonElement select))
		{
			string[] ids = select.EnumerateArray().Select(e => e.GetString() ?? "").ToArray();
			session.SelectMany(ids, true);
		}
		// keep n: the first n objects of the selection stay selected (0: none), for the lead's reset.
		if (r.TryGetProperty("keep", out System.Text.Json.JsonElement keep))
		{
			IReadOnlyList<string> now = session.SelectedIds;
			session.SelectMany(now.Take(keep.GetInt32()).ToArray(), true);
		}
		if (r.TryGetProperty("local", out System.Text.Json.JsonElement local) && _window != null
			&& _window.LocalSpaceButton is ToggleButton button)
		{
			button.IsChecked = !local.GetBoolean();
			_window.OnSpaceToggle(button, new RoutedEventArgs());
		}
		if (r.TryGetProperty("type", out System.Text.Json.JsonElement type) && _window != null
			&& _offsetBoxes.Concat(_scaleBoxes).FirstOrDefault(b => b.Name == type.GetProperty("field").GetString()) is NumberBox box)
		{
			box.Value = type.GetProperty("value").GetDouble();
		}
		if (r.TryGetProperty("align", out System.Text.Json.JsonElement align))
		{
			session.AlignSelection(align[0].GetInt32(), (StudioSession.AlignEdge)align[1].GetInt32());
		}
		if (r.TryGetProperty("distribute", out System.Text.Json.JsonElement distribute))
		{
			session.DistributeSelection(distribute.GetInt32());
		}
		answer["local"] = Local;
		answer["lead"] = _leadId;
		// The marker as the renderer was last given it: Studio's published render sets.
		answer["marked"] = session._published.SelectMany(s => s.Groups).SelectMany(g => g.Items).Count(p => p.TypeKey == LeadKey);
		answer["selected"] = session.SelectedIds.Count;
		answer["repeat_frame"] = RepeatModes.Frame.ToString();
		answer["status"] = session.Status;
		var objects = new System.Text.Json.Nodes.JsonArray();
		EditorDocument doc = session.Document;
		foreach (string id in session.SelectedIds)
		{
			if (doc.TryGetObject(id) is ScenePlacement p)
			{
				objects.Add(new System.Text.Json.Nodes.JsonObject
				{
					["id"] = id,
					["position"] = $"{p.Transform.Position.X:0.###} {p.Transform.Position.Y:0.###} {p.Transform.Position.Z:0.###}",
					["yaw"] = MathF.Round(EulerAngles.FromQuaternion(p.Transform.Rotation).Yaw, 2),
				});
			}
		}
		answer["objects"] = objects;
		if (_window != null)
		{
			answer["fields"] = string.Join(" ", _offsetBoxes.Select(box => (box.Value).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)));
			answer["world_line"] = _worldLine?.Text;
			answer["headers"] = string.Join(" | ", new[] { _transformHeader, _arrangeHeader }.Select(h => h?.Section.Header));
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
			StudioLog.Error(Part, what + " failed", ex);
		}
	}
}
