// SPDX-License-Identifier: GPL-3.0-only
// The Assets mode over MCP, as view_settings {"assets_scene": {...}}.
// RenderSettings.Apply hands the request here and adds the answer to the api.view reply under "assets_scene"
// (the reply's "assets" is the render side's state). Keys, all
// optional, applied in this order:
// - open (bool): opens or closes the mode (as assets_mode). It is refused until Studio's game index exists: call
//   view_settings {"wait_ready": {"timeout_ms": ...}} first, which returns once the scene is ready.
// - clear (bool): deletes every object of the Assets scene.
// - background (grey, black, blue_grey, dark, green, magenta or #rrggbb), grid, shadow (bool), light (studio, day,
//   popover sets it. The scale figure is not one of the scene's objects. It is placed a moment after the call:
//   its id comes back as stage.figure_id; frame the scene once it is there to see the figure with it.
// - layout (assembled or row): over every object of the scene.
// - frame (three_quarter, front, side, top): the camera fits the scene's box, seen from that side.
// - photo {path, background, view, shadow}: a picture of the scene alone, path absolute. background is transparent by default, or a
//   background key or #rrggbb for a solid colour; view as frame (three_quarter by default); shadow, the floor
//   shadow (off by default). No grid, overlay or selection tint. It takes two calls: this one answers
//   file is written, the stage, camera and selection come back.
// Objects come into the scene through place_objects and prefab_place, which work in the mode.
// The answer: open, objects [{id, name, size, pivot_from_bottom}], stage {background, grid, shadow, light}, photo.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Microsoft.UI.Xaml;
using NCWE.Core;
using Windows.UI;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	// Called by RenderSettings.Apply, on any thread. Never throws.
	public static JsonObject AssetsRequest(JsonElement request)
	{
		try
		{
			if (LightChecks.Ui == null)
			{
				return new JsonObject { ["error"] = "Studio's UI is not attached" };
			}
			string text = request.GetRawText();
			if (Environment.CurrentManagedThreadId == LightChecks.UiThread)
			{
				return AssetsMode.Request(text);
			}
			JsonObject? answer = null;
			using var done = new ManualResetEventSlim();
			LightChecks.Ui.Post(_ =>
			{
				try
				{
					answer = AssetsMode.Request(text);
				}
				finally
				{
					done.Set();
				}
			}, null);
			return done.Wait(TimeSpan.FromSeconds(5)) ? answer! : new JsonObject { ["error"] = "the UI thread did not answer in 5 s" };
		}
		catch (Exception ex)
		{
			StudioLog.Error("assets", "assets request failed", ex);
			return new JsonObject { ["error"] = ex.Message };
		}
	}

	internal static partial class AssetsMode
	{
		private sealed record Photo(string Path, Color? Solid, string Backdrop, Color Custom, bool Grid, bool Shadow,
			(Vector3 Eye, float Yaw, float Pitch) Camera, string[] Selection, string? HiddenFigure);

		private static Photo? _photo;

		private static string _photoState = "none", _photoNote = "";

		private static string? _photoPath;

		private static bool _photoHooked;

		internal static JsonObject Request(string text)
		{
			JsonElement r = JsonDocument.Parse(text).RootElement;
			var errors = new JsonArray();
			void Try(string what, Action action)
			{
				try
				{
					action();
				}
				catch (Exception ex)
				{
					errors.Add($"{what}: {ex.Message}");
				}
			}
			if (r.TryGetProperty("open", out JsonElement open) && open.ValueKind is JsonValueKind.True or JsonValueKind.False)
			{
				Try("open", () => SetAssetsMode(open.GetBoolean()));
			}
			bool needsOpen = r.EnumerateObject().Any(p => p.Name != "open");
			if (needsOpen && !IsOpen)
			{
				errors.Add("the Assets mode is closed: send open: true first");
			}
			else if (Session() is { } session)
			{
				if (r.TryGetProperty("clear", out JsonElement clear) && clear.ValueKind == JsonValueKind.True)
				{
					Try("clear", () => Clear(session));
				}
				Try("stage", () => SetStage(
					backdrop: Str(r, "background") is { } b && !b.StartsWith('#') ? b : null,
					custom: Str(r, "background") is { } c && c.StartsWith('#') ? Hex(c) : null,
					grid: Bool(r, "grid"),
					floorShadow: Bool(r, "shadow"),
					light: Str(r, "light") is { } l ? Enum.Parse<StageLight>(l, ignoreCase: true) : null,
					figure: Bool(r, "figure"),
					figureCharacter: Str(r, "figure_character")));
				if (Str(r, "layout") is { } layout)
				{
					Try("layout", () => Layout(session, layout));
				}
				if (Str(r, "frame") is { } view)
				{
					Try("frame", () => Frame(session, view));
				}
				if (r.TryGetProperty("photo", out JsonElement photo) && photo.ValueKind == JsonValueKind.Object)
				{
					Try("photo", () => StartPhoto(session, photo));
				}
			}
			var answer = new JsonObject
			{
				["open"] = IsOpen,
				["objects"] = IsOpen && Session() is { } s ? Objects(s) : new JsonArray(),
				["stage"] = new JsonObject { ["background"] = _backdrop == CustomKey ? $"#{_custom.R:x2}{_custom.G:x2}{_custom.B:x2}" : _backdrop, ["grid"] = _grid, ["shadow"] = _floorShadow, ["light"] = _light.ToString().ToLowerInvariant(), ["figure"] = _figure, ["figure_character"] = _figureCharacter, ["figure_id"] = _figureId },
				["photo"] = new JsonObject { ["state"] = _photoState, ["path"] = _photoPath, ["note"] = _photoNote },
			};
			if (errors.Count > 0)
			{
				answer["errors"] = errors;
			}
			return answer;
		}

		private static string? Str(JsonElement r, string key) => r.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

		private static bool? Bool(JsonElement r, string key) => r.TryGetProperty(key, out JsonElement v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

		private static Color Hex(string s) => s.Length == 7
			? Rgb(Convert.ToByte(s[1..3], 16), Convert.ToByte(s[3..5], 16), Convert.ToByte(s[5..7], 16))
			: throw new ArgumentException($"a colour is #rrggbb, not \"{s}\"");

		// The scene's objects: added meshes and elements (entities, lights...), the scale figure left out.
		private static string[] SceneIds(StudioSession session) =>
			session.Document is EditorDocument doc
				? doc.Project.Changes.Added.Keys.Concat(doc.Project.Changes.Elements.Keys).Where(id => id != _figureId).Distinct().ToArray()
				: Array.Empty<string>();

		private static void Clear(StudioSession session)
		{
			string[] ids = SceneIds(session);
			ForgetRow();
			if (ids.Length > 0)
			{
				session.DeleteBatch(ids);
			}
			StudioLog.Info(Part, $"assets scene cleared: {ids.Length} object(s)");
		}

		private static void Select(StudioSession session, string[] ids) =>
			session.SelectMany(ids, false);

		private static void Layout(StudioSession session, string layout)
		{
			bool row = layout switch { "row" => true, "assembled" => false, _ => throw new ArgumentException($"layout is assembled or row, not \"{layout}\"") };
			if (row && !InRow)
			{
				Select(session, SceneIds(session));
			}
			SetRow(row);
		}

		// The scene's box in game space, from every object's own box; with the scale figure when asked.
		private static (Vector3 Lo, Vector3 Hi)? SceneBox(StudioSession session, bool withFigure = false)
		{
			IEnumerable<string> ids = withFigure && _figureId != null ? SceneIds(session).Append(_figureId) : SceneIds(session);
			Vector3[] corners = ids.Select(id => AnnotateMarks.ObjectCorners(session, id)).OfType<Vector3[]>().SelectMany(c => c).ToArray();
			return corners.Length == 0 ? null : (corners.Aggregate(Vector3.Min), corners.Aggregate(Vector3.Max));
		}

		// The figure is framed with the scene for a person to judge the scale, never in a photo.
		private static void Frame(StudioSession session, string view, bool withFigure = true)
		{
			(float yaw, float pitch) = view switch
			{
				"three_quarter" => (35f, 22f),
				"front" => (0f, 6f),
				"side" => (90f, 6f),
				"top" => (0f, 89f),
				_ => throw new ArgumentException($"frame is three_quarter, front, side or top, not \"{view}\""),
			};
			var camera = session.Camera;
			camera.Yaw = yaw * MathF.PI / 180f;
			camera.Pitch = pitch * MathF.PI / 180f;
			if (SceneBox(session, withFigure) is { } box)
			{
				// Studio's own tight fit (as preview_asset), for the 3D view's width over height.
				Vector3 a = Coordinates.GameToView(box.Lo), b = Coordinates.GameToView(box.Hi);
				var view3d = _studio!.Window.Viewport;
				float aspect = view3d.ActualHeight > 0 ? (float)(view3d.ActualWidth / view3d.ActualHeight) : 16f / 9f;
				var bounds = new Bounds3(Vector3.Min(a, b), Vector3.Max(a, b));
				camera.Fit(bounds, aspect, anyYaw: false, margin: 1.1f);
				// Fit has chosen the distance, or the eye stays where Frame put it.
				camera.Target = bounds.Center;
			}
			else
			{
				Vector3 centre = Coordinates.GameToView(new Vector3(0f, 0f, 1f));
				camera.Frame(new Bounds3(centre - new Vector3(2f), centre + new Vector3(2f)));
			}
			D3DRenderer.Touch();
		}

		private static JsonArray Objects(StudioSession session)
		{
			var list = new JsonArray();
			if (session.Document is not EditorDocument doc)
			{
				return list;
			}
			foreach (string id in SceneIds(session))
			{
				if (doc.TryGetObject(id) is not ScenePlacement o || AnnotateMarks.ObjectCorners(session, id) is not { } c)
				{
					continue;
				}
				Vector3 ex = c[1] - c[0], ey = c[4] - c[0], ez = c[2] - c[0];
				Vector3 bottom = (c[0] + c[1] + c[4] + c[5]) / 4f, d = o.Transform.Position - bottom;
				Vector3 ux = ex.LengthSquared() > 1e-10f ? Vector3.Normalize(ex) : Vector3.UnitX, uy = ey.LengthSquared() > 1e-10f ? Vector3.Normalize(ey) : Vector3.UnitY, uz = ez.LengthSquared() > 1e-10f ? Vector3.Normalize(ez) : Vector3.UnitZ;
				list.Add(new JsonObject
				{
					["id"] = id,
					["name"] = o.Name,
					["size"] = Triple(new Vector3(ex.Length(), ey.Length(), ez.Length())),
					["pivot_from_bottom"] = Triple(new Vector3(Vector3.Dot(d, ux), Vector3.Dot(d, uy), Vector3.Dot(d, uz))),
				});
			}
			return list;
		}

		private static JsonArray Triple(Vector3 v) => new(MathF.Round(v.X, 3), MathF.Round(v.Y, 3), MathF.Round(v.Z, 3));

		private static void StartPhoto(StudioSession session, JsonElement p)
		{
			if (_photo != null)
			{
				throw new InvalidOperationException("a photo is already being taken");
			}
			string path = Str(p, "path") ?? throw new ArgumentException("photo needs a path");
			// Studio's working folder is its install: a relative or UNC path is refused.
			if (!System.IO.Path.IsPathFullyQualified(path)
				|| path.StartsWith(@"\\", StringComparison.Ordinal)
				|| path.StartsWith("//", StringComparison.Ordinal)
				|| !path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
			{
				throw new ArgumentException($"photo path must be an absolute local .png path (C:\\...\\name.png), not \"{path}\"");
			}
			string background = Str(p, "background") ?? "transparent";
			Color? solid = background == "transparent" ? null
				: background.StartsWith('#') ? Hex(background)
				: Backdrops().FirstOrDefault(b => b.Key == background)?.Top ?? throw new ArgumentException($"unknown photo background \"{background}\"");
			var camera = session.Camera;
			_photo = new Photo(path, solid, _backdrop, _custom, _grid, _floorShadow, (camera.Eye, camera.Yaw, camera.Pitch),
				session.SelectedIds.ToArray(), _figureId);
			Select(session, Array.Empty<string>());
			if (_figureId != null)
			{
				SetHidden(session, _figureId, true);
			}
			SetStage(grid: false, floorShadow: Bool(p, "shadow") ?? false);
			Frame(session, Str(p, "view") ?? "three_quarter", withFigure: false);
			D3DRenderer.RequestTransparentCapture(null);
			_photoState = "requested";
			_photoPath = path;
			_photoNote = "";
			if (!_photoHooked)
			{
				_photoHooked = true;
				// The renderer says when the capture is over (its render thread): the rest runs on the UI thread.
				D3DRenderer.CaptureFinished += () => (LightChecks.Ui ?? System.Threading.SynchronizationContext.Current)?.Post(_ => Guard("assets photo", PhotoDone), null);
			}
			StudioLog.Info(Part, $"photo requested: {path}, background {background}");
		}

		private static void PhotoDone()
		{
			if (_photo is not { } photo || !D3DRenderer.TransparentCaptureReady)
			{
				return;
			}
			try
			{
				string note = D3DRenderer.CaptureNote;
				if (D3DRenderer.TakeTransparentCapture() is not { } shot)
				{
					_photoState = "failed";
					_photoNote = note.Length > 0 ? note : "no capture";
					return;
				}
				byte[] rgba = shot.Rgba;
				if (photo.Solid is { } c)
				{
					rgba = OverColour(rgba, c);
				}
				System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(photo.Path))!);
				D3DRenderer.WritePng(photo.Path, rgba, shot.Width, shot.Height);
				_photoState = "done";
				_photoNote = $"{shot.Width}x{shot.Height}";
				StudioLog.Info(Part, $"photo written: {photo.Path} ({shot.Width}x{shot.Height})");
			}
			catch (Exception ex)
			{
				_photoState = "failed";
				_photoNote = ex.Message;
				StudioLog.Error(Part, "photo not written", ex);
			}
			finally
			{
				_photo = null;
				_backdrop = photo.Backdrop;
				_custom = photo.Custom;
				SetStage(grid: photo.Grid, floorShadow: photo.Shadow);
				if (Session() is { } session)
				{
					SetCamera(session.Camera, photo.Camera);
					Select(session, photo.Selection);
					if (photo.HiddenFigure != null)
					{
						SetHidden(session, photo.HiddenFigure, false);
					}
				}
			}
		}

		private static void SetHidden(StudioSession session, string id, bool hidden) =>
			session.SetHidden(new[] { id }, Array.Empty<string>(), hidden);

		// Straight-alpha RGBA laid over an opaque colour.
		private static byte[] OverColour(byte[] rgba, Color c)
		{
			var result = new byte[rgba.Length];
			for (int i = 0; i < rgba.Length; i += 4)
			{
				int a = rgba[i + 3];
				result[i] = (byte)((rgba[i] * a + c.R * (255 - a)) / 255);
				result[i + 1] = (byte)((rgba[i + 1] * a + c.G * (255 - a)) / 255);
				result[i + 2] = (byte)((rgba[i + 2] * a + c.B * (255 - a)) / 255);
				result[i + 3] = 255;
			}
			return result;
		}
	}
}
