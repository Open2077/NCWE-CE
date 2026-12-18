// SPDX-License-Identifier: GPL-3.0-only
// The preferences that other parts of Studio read, set in the Preferences window
// (SettingsWindow.cs) and saved with the render menu's state (MenuState). A part that draws one of them reads it when
// it builds, and listens to Changed; it says it does so through Consumes, so the window stops tagging the row
using System;
using System.Collections.Generic;
using System.Linq;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

public static class StudioPrefs
{
	// The four looks of the view orientation gizmo, the first one the default.
	public static readonly string[] GizmoStyles = { "circles", "cube", "axes", "cones" };

	private static readonly HashSet<string> Consumers = new();

	// Raised after a preference changes in the window, with the preference's name.
	public static event Action<string>? Changed;

	// A text label under each icon of the Inspector pane's left column (off: icons alone, smaller buttons).
	// Saved and announced through Changed, from the window or from the pane's own right-click menu.
	public static bool InspectorLabels
	{
		get => RenderMenu.State.InspectorLabels ?? false;
		set => Set(nameof(InspectorLabels), () => RenderMenu.State.InspectorLabels = value);
	}

	// The look of the view orientation gizmo: "circles" (default), "cube", "axes" or "cones".
	public static string ViewGizmo
	{
		get => Array.IndexOf(GizmoStyles, RenderMenu.State.ViewGizmo) >= 0 ? RenderMenu.State.ViewGizmo : GizmoStyles[0];
		set => Set(nameof(ViewGizmo), () => RenderMenu.State.ViewGizmo = Array.IndexOf(GizmoStyles, value) >= 0 ? value : GizmoStyles[0]);
	}

	// The Assets mode's stage as it opens: the backgrounds and lights it knows, the first one each time the default.
	public static readonly string[] AssetsBackgrounds = { "grey", "black", "blue_grey", "dark", "green", "magenta", "custom" };

	public static readonly string[] AssetsLights = { "studio", "day", "neutral" };

	public const string AssetsDefaultColour = "#3d3d3d", AssetsDefaultFigure = "river_ward";

	public static string AssetsBackground
	{
		get => OneOf(RenderMenu.State.AssetsBackground, AssetsBackgrounds);
		set => Set(nameof(AssetsBackground), () => RenderMenu.State.AssetsBackground = OneOf(value, AssetsBackgrounds));
	}

	// The background of the custom choice, "#rrggbb".
	public static string AssetsCustomColour
	{
		get => IsColour(RenderMenu.State.AssetsCustomColour) ? RenderMenu.State.AssetsCustomColour : AssetsDefaultColour;
		set => Set(nameof(AssetsCustomColour), () => RenderMenu.State.AssetsCustomColour = IsColour(value) ? value.ToLowerInvariant() : AssetsDefaultColour);
	}

	public static bool AssetsGrid
	{
		get => RenderMenu.State.AssetsGrid;
		set => Set(nameof(AssetsGrid), () => RenderMenu.State.AssetsGrid = value);
	}

	public static bool AssetsFloorShadow
	{
		get => RenderMenu.State.AssetsFloorShadow;
		set => Set(nameof(AssetsFloorShadow), () => RenderMenu.State.AssetsFloorShadow = value);
	}

	public static string AssetsLight
	{
		get => OneOf(RenderMenu.State.AssetsLight, AssetsLights);
		set => Set(nameof(AssetsLight), () => RenderMenu.State.AssetsLight = OneOf(value, AssetsLights));
	}

	// A human figure beside the asset, for its scale.
	public static bool AssetsFigure
	{
		get => RenderMenu.State.AssetsFigure;
		set => Set(nameof(AssetsFigure), () => RenderMenu.State.AssetsFigure = value);
	}

	// The figure's character: a key of RenderMenu.AssetsFigureChoices, checked against it by the window.
	public static string AssetsFigureCharacter
	{
		get => string.IsNullOrEmpty(RenderMenu.State.AssetsFigureCharacter) ? AssetsDefaultFigure : RenderMenu.State.AssetsFigureCharacter;
		set => Set(nameof(AssetsFigureCharacter), () => RenderMenu.State.AssetsFigureCharacter = string.IsNullOrEmpty(value) ? AssetsDefaultFigure : value);
	}

	internal static bool IsColour(string? s) => s is { Length: 7 } && s[0] == '#' && s[1..].All(Uri.IsHexDigit);

	private static string OneOf(string? value, string[] known) => Array.IndexOf(known, value) >= 0 ? value! : known[0];

	// The part that draws a preference calls this once it is built: "InspectorLabels", "ViewGizmo".
	public static void Consumes(string preference) => Consumers.Add(preference);

	internal static bool IsConsumed(string preference) => Consumers.Contains(preference);

	private static void Set(string name, Action write)
	{
		RenderMenu.SavePreference(name, write);
		try
		{
			Changed?.Invoke(name);
		}
		catch (Exception ex)
		{
			StudioLog.Error("settings", $"a listener of the preference {name} failed", ex);
		}
	}
}
