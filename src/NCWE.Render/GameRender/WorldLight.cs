// SPDX-License-Identifier: GPL-3.0-only
// The world light can be turned off, to see a scene lit only by
// its lights. Studio lights every space with one fixed sun and a sky ambient; its night preview
// drops both and lights the scene with the placed and game lights instead (the nearest 256, 160
// in Material shading), over a faint ambient. With WorldLight off, the world view takes that
// lights-only path whatever the night switch says: D3DRenderer reads LightsOnly instead of
// NightPreview in UpdateLighting, UpdateMaterialFrame and UploadPreviewLights, and
// StudioSession.UpdatePreviewLights gathers the lights when LightsOnly. The visible
// sky turns to the night sky too. Thumbnails and the asset previews keep their own light (they
// have no world instances).
// Key: view_settings effects.world_light, default on.
using NCWE.Core;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	public static bool WorldLight { get; set; } = true;

	// (InteriorFeed.cs): the camera inside a game interior drops the world light too.
	public static bool AutoInterior { get; set; }

	public static bool Interior { get; set; }

	// With an hour set (TimeOfDay.cs) the hour decides day or night, over the night and
	// world-light switches: a slider that does nothing while a switch is off reads as broken.
	// An interior found by the light channel volumes drops the world light only in the game render, and only
	// while the auto-interior switch is on: the work views (Textured, Clay) keep Studio's light anywhere, and
	// the detection misses rooms, so it stays off unless asked for.
	public bool LightsOnly => (AutoInterior && GameRender && Interior) || (Hour.HasValue ? Night : NightPreview || !WorldLight);

	// The placed and game lights scattered by the fog volumes (FogVolumes.cs), in the
	// lights-only view. view_settings effects.fog_lights (bool), effects.fog_light_gain (0 to 8).
	public static bool FogLights { get; set; }

	public static float FogLightGain { get; set; } = float.TryParse(System.Environment.GetEnvironmentVariable("NCWE_FOG_LIGHT_GAIN"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float g) && g >= 0 ? g : 1f;
}
