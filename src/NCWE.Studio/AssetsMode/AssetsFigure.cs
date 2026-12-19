// SPDX-License-Identifier: GPL-3.0-only
// The scale figure of the Assets mode, and the stage's starting values from
// Preferences. The figure is one of the game's photo-mode characters, standing on the floor 1.1 m to the right of the
// scene's box (clear of its arms in the bind pose) and facing the default view. Studio draws a character entity like any entity (its bind pose): it is
// placed through Studio's own automation (Automation.Execute, op api.place, as place_objects does), so it is a scene
// object of the Assets scene, never of the user's world. It stays out of what the mode counts as the scene: the MCP
// AssetsCustomColour, AssetsGrid, AssetsFloorShadow, AssetsLight, AssetsFigure, AssetsFigureCharacter). They are read
// by name when the mode attaches and again when StudioPrefs.Changed names one: a page not built yet leaves the defaults.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using NCWE.Core;
using Windows.UI;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	// For the Preferences page: the stage's backgrounds (custom is the free colour) and the scale figure's characters.
	public static IReadOnlyList<(string Key, string Name, Color Top, Color Bottom)> AssetsBackgroundChoices =>
		AssetsMode.BackgroundChoices();

	public static IReadOnlyList<(string Key, string Name)> AssetsFigureChoices =>
		AssetsMode.Figures.Select(f => (f.Key, f.Name)).ToArray();

	internal static partial class AssetsMode
	{
		internal sealed record Figure(string Key, string Name, string Path);

		// The game's photo-mode characters, average heights first. V is left out: its entity takes the player's look.
		internal static readonly Figure[] Figures =
		{
			new("river_ward", "River Ward", @"base\characters\entities\player\photo_mode\river_ward\river_photomode.ent"),
			new("judy_alvarez", "Judy Alvarez", @"base\characters\entities\player\photo_mode\judy_alvarez\judy_photomode.ent"),
			new("viktor_vektor", "Viktor Vektor", @"base\characters\entities\player\photo_mode\viktor_vektor\viktor_photomode.ent"),
			new("panam_palmer", "Panam Palmer", @"base\characters\entities\player\photo_mode\panam_palmer\panam_photomode.ent"),
			new("evelyn_parker", "Evelyn Parker", @"base\characters\entities\player\photo_mode\evelyn_parker\evelyn_photomode.ent"),
			new("goro_takemura", "Goro Takemura", @"base\characters\entities\player\photo_mode\goro_takemura\goro_photomode.ent"),
			new("meredith_stout", "Meredith Stout", @"base\characters\entities\player\photo_mode\meredith_stout\meredith_photomode.ent"),
			new("kerry_eurodyne", "Kerry Eurodyne", @"base\characters\entities\player\photo_mode\kerry_eurodyne\kerry_photomode.ent"),
			new("johnny_silverhand", "Johnny Silverhand", @"base\characters\entities\player\photo_mode\johnny_silverhand\johnny_photomode_entity.ent"),
			new("hanako_arasaka", "Hanako Arasaka", @"base\characters\entities\player\photo_mode\hanako_arasaka\hanako_photomode.ent"),
			new("rogue_amendiares", "Rogue Amendiares", @"base\characters\entities\player\photo_mode\rogue_amendiares\young_rogue_photomode.ent"),
			new("alt_cunningham", "Alt Cunningham", @"base\characters\entities\player\photo_mode\alt_cunningham\alt_photomode.ent"),
			new("lizzy_wizzy", "Lizzy Wizzy", @"base\characters\entities\player\photo_mode\lizzy_wizzy\lizzy_photomode.ent"),
			new("jackie_welles", "Jackie Welles", @"base\characters\entities\player\photo_mode\jackie_welles\jackie_photomode.ent"),
			new("adam_smasher", "Adam Smasher", @"base\characters\entities\player\photo_mode\adam_smasher\adam_smasher.ent"),
		};

		private static bool _figure;

		private static string _figureCharacter = "river_ward";

		private static string? _figureId;

		private static bool _figurePlacing;

		internal static IReadOnlyList<(string Key, string Name, Color Top, Color Bottom)> BackgroundChoices() =>
			Backdrops().Select(b => (b.Key, b.Name, b.Top, b.Bottom)).Append((CustomKey, L.T("Colour of your choice"), _custom, _custom)).ToArray();

		internal static string? FigureId => _figureId;

		// The figure as it should be now: placed when on and the mode open, its character changed, or removed.
		private static void UpdateFigure()
		{
			if (!IsOpen || Session() is not { } session || _figurePlacing)
			{
				return;
			}
			var doc = session.Document;
			string? placedPath = _figureId != null && doc?.TryGetObject(_figureId) is { } o ? o.ElementProperties?.Resource ?? "" : null;
			if (placedPath == null)
			{
				_figureId = null;
			}
			Figure wanted = Figures.FirstOrDefault(f => f.Key == _figureCharacter) ?? Figures[0];
			if (_figureId != null && (!_figure || !string.Equals(placedPath, wanted.Path, StringComparison.OrdinalIgnoreCase)))
			{
				session.DeleteBatch(new[] { _figureId });
				StudioLog.Info(Part, $"scale figure removed: {_figureId}");
				_figureId = null;
			}
			if (_figure && _figureId == null)
			{
				PlaceFigure(session, wanted);
			}
		}

		private static void PlaceFigure(StudioSession session, Figure figure)
		{
			Automation? automation = _studio!.Window._automation;
			if (automation == null)
			{
				SetStatus(session, L.T("The scale figure needs Studio's AI bridge: turn it on in Preferences."));
				StudioLog.Warn(Part, "scale figure not placed: Studio's automation is not running");
				return;
			}
			(Vector3 lo, Vector3 hi) = SceneBox(session) ?? (new Vector3(-0.5f, -0.5f, 0f), new Vector3(0.5f, 0.5f, 0f));
			var at = new Vector3(hi.X + 1.1f, (lo.Y + hi.Y) / 2f, MathF.Min(lo.Z, 0f));
			string[] selection = session.SelectedIds.ToArray();
			string json = JsonSerializer.Serialize(new
			{
				op = "api.place",
				items = new[] { new { asset = figure.Path, position = new[] { at.X, at.Y, at.Z }, yaw = 180f, name = "assets_scale_figure" } },
			});
			_figurePlacing = true;
			Task<object> task = automation.Execute(JsonDocument.Parse(json).RootElement.Clone());
			task.ContinueWith(t => Guard("assets scale figure placed", () =>
			{
				_figurePlacing = false;
				object? result = t.Status == TaskStatus.RanToCompletion ? t.Result : null;
				// Reflection stays: the api.place answer is an anonymous object built by Automation, read here by its "ids" name.
				string? id = (result?.GetType().GetProperty("ids")?.GetValue(result) as IEnumerable<string>)?.FirstOrDefault();
				if (id == null)
				{
					StudioLog.Warn(Part, $"scale figure {figure.Key} not placed: {t.Exception?.GetBaseException().Message ?? "no id in the answer"}");
					return;
				}
				_figureId = id;
				if (Session() is { } s)
				{
					Select(s, selection);
				}
				StudioLog.Info(Part, $"scale figure placed: {figure.Key} as {id} at {at:0.00}");
				// Switched off or changed while it was being placed.
				UpdateFigure();
			}), TaskScheduler.FromCurrentSynchronizationContext());
		}

		// ---- Starting values from Preferences ----------------------------------------------------------------------

		private static readonly string[] PrefNames =
			{ "AssetsBackground", "AssetsCustomColour", "AssetsGrid", "AssetsFloorShadow", "AssetsLight", "AssetsFigure", "AssetsFigureCharacter" };

		private static void AttachPrefs()
		{
			foreach (string name in PrefNames)
			{
				ReadPref(name);
				if (typeof(StudioPrefs).GetProperty(name) != null)
				{
					StudioPrefs.Consumes(name);
				}
			}
			StudioPrefs.Changed += name => Guard("assets preference", () =>
			{
				if (Array.IndexOf(PrefNames, name) >= 0)
				{
					ReadPref(name);
				}
			});
		}

		private static void ReadPref(string name)
		{
			// Reflection stays: the preferences are read by the names StudioPrefs.Changed reports.
			object? value = typeof(StudioPrefs).GetProperty(name, BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
			switch (name, value)
			{
				case ("AssetsBackground", string b) when b == CustomKey || Backdrops().Any(x => x.Key == b):
					SetStage(backdrop: b);
					break;
				case ("AssetsCustomColour", string c) when c.Length == 7 && c[0] == '#':
					Color colour = Hex(c);
					bool custom = _backdrop == CustomKey;
					_custom = colour;
					SetStage(backdrop: custom ? CustomKey : _backdrop);
					break;
				case ("AssetsGrid", bool g):
					SetStage(grid: g);
					break;
				case ("AssetsFloorShadow", bool s):
					SetStage(floorShadow: s);
					break;
				case ("AssetsLight", string l) when Enum.TryParse(l, ignoreCase: true, out StageLight light):
					SetStage(light: light);
					break;
				case ("AssetsFigure", bool f):
					SetStage(figure: f);
					break;
				case ("AssetsFigureCharacter", string k) when Figures.Any(x => x.Key == k):
					SetStage(figureCharacter: k);
					break;
			}
		}
	}
}
