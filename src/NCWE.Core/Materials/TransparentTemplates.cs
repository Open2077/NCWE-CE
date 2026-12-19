// SPDX-License-Identifier: GPL-3.0-only
// A census of the game materials that are transparent in the game
// and that Studio 1.0.0 draws opaque.
// Studio classifies by template name (NCWE.Formats GameArchiveIndex.Classify): glass, water and
// mesh_decal are drawn transparent, nine families are hidden, the rest is Standard or Emissive and
// drawn opaque. Blends (TransparentTemplates.Generated.cs) lists the templates whose main pass blends.
// The census counts, per template file name, the materials the renderer uploads (RefreshMaterial, so
// only what is drawn, each material once) that Studio draws opaque although their template blends,
// and the transparent screens Studio draws; view_settings answers it as "transparent_drawn_opaque".
// Counting at classification instead overcounts: a mesh's every appearance is classified.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using NCWE.Core;

namespace NCWE.Core;

public static partial class TransparentTemplates
{
	private static readonly ConcurrentDictionary<string, int> Opaque = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);

	// The template file name of every classified material: kept in Studio's surface cache (SurfaceSideCache),
	// so a material read back from Studio's surface cache is known too.
	private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SurfaceMaterial, string> Templates = new System.Runtime.CompilerServices.ConditionalWeakTable<SurfaceMaterial, string>();

	// The template's blend ("over", "alpha", "add", "other"), or null when the game draws it opaque.
	public static string? Blend(string templateFileName)
	{
		return Blends.TryGetValue(templateFileName, out string? blend) ? blend : null;
	}

	public static string? TemplateOf(SurfaceMaterial material)
	{
		return Templates.TryGetValue(material, out string? name) ? name : null;
	}

	// Called with every material Studio classifies (MaterialAnimation.Capture), and with every material
	// read back from the surface cache (SurfaceSideCache.Attach).
	public static void Note(SurfaceMaterial material, string templateFileName)
	{
		Templates.AddOrUpdate(material, templateFileName);
	}

	private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SurfaceMaterial, object> Counted = new System.Runtime.CompilerServices.ConditionalWeakTable<SurfaceMaterial, object>();

	// Called by RefreshMaterial for each material the renderer uploads.
	public static void NoteDrawn(SurfaceMaterial material)
	{
		try
		{
			if (TemplateOf(material) is not string name || Counted.TryGetValue(material, out _))
			{
				return;
			}
			Counted.AddOrUpdate(material, Counted);
			if (TransparentScreens.Get(material) != null)
			{
				Opaque.AddOrUpdate(name + " (drawn transparent by Studio)", 1, (_, n) => n + 1);
				return;
			}
			// Game holograms are drawn by Holograms (hologram*.mt but the proxies).
			bool hologram = name.StartsWith("hologram", StringComparison.OrdinalIgnoreCase) && !name.Contains("proxy", StringComparison.OrdinalIgnoreCase);
			if ((material.Kind == SurfaceKind.Standard || material.Kind == SurfaceKind.Emissive) && !material.Transparent
				&& !hologram && Holograms.Get(material) == null && Blend(name) is string blend)
			{
				Opaque.AddOrUpdate(name + " (" + blend + ", " + material.Kind + ")", 1, (_, n) => n + 1);
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error("transparency", "census entry not counted", ex);
		}
	}

	public static Dictionary<string, int> Census()
	{
		return Opaque.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Value);
	}
}
