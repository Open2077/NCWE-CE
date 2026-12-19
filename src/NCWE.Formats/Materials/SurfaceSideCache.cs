// SPDX-License-Identifier: GPL-3.0-only
// What Studio captures per material (layer microblends, hologram looks, animation, transparent screens,
// template names) lives in side tables, not in the NCWE.Core types SurfaceDiskCache stores as JSON. This
// serializer turns those captures into a block SurfaceDiskCache writes after the materials of each .surface
// (format v9), and attaches them again when the surface is read back. A block that does not match the
// surface's appearances, or of another format, makes the read a miss, so the surface is rebuilt once.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using NCWE.Core;

namespace NCWE.Formats;

public static class SurfaceSideCache
{
	// Not an appearance name: a key no mesh uses, whose presence marks the block's format.
	private const string VersionKey = "\u0000lp-v4";

	private static readonly JsonSerializerOptions Options = new JsonSerializerOptions
	{
		IncludeFields = true
	};

	public sealed class PartExtra
	{
		public HologramLook? Hologram { get; set; }

		public LayerMicroblend?[]? Layers { get; set; }

		public MaterialMotion? Motion { get; set; }

		public string? Template { get; set; }

		public ScreenLook? Screen { get; set; }
	}

	// The captures of the surface's materials, or null when they cannot be serialized (the surface is then not stored).
	public static byte[]? Serialize(MeshSurface surface)
	{
		try
		{
			Dictionary<string, PartExtra?[]> data = new Dictionary<string, PartExtra?[]>(StringComparer.Ordinal) { [VersionKey] = Array.Empty<PartExtra?>() };
			foreach (KeyValuePair<string, SurfaceMaterial?[]> appearance in surface.Appearances)
			{
				PartExtra?[] parts = new PartExtra?[appearance.Value.Length];
				for (int i = 0; i < parts.Length; i++)
				{
					SurfaceMaterial? m = appearance.Value[i];
					if ((object?)m == null)
					{
						continue;
					}
					HologramLook? hologram = Holograms.Get(m);
					MaterialMotion? motion = MaterialAnimation.Get(m);
					string? template = TransparentTemplates.TemplateOf(m);
					ScreenLook? screen = TransparentScreens.Get(m);
					LayerMicroblend?[]? layers = null;
					if (!m.Layers.IsDefaultOrEmpty)
					{
						layers = new LayerMicroblend?[m.Layers.Length];
						bool any = false;
						for (int l = 0; l < layers.Length; l++)
						{
							layers[l] = LayerMicroblends.Get(m.Layers[l]);
							any |= (object?)layers[l] != null;
						}
						if (!any)
						{
							layers = null;
						}
					}
					if ((object?)hologram != null || layers != null || (object?)motion != null || template != null)
					{
						parts[i] = new PartExtra { Hologram = hologram, Layers = layers, Motion = motion, Template = template, Screen = screen };
					}
				}
				data[appearance.Key] = parts;
			}
			return JsonSerializer.SerializeToUtf8Bytes(data, Options);
		}
		catch (Exception ex)
		{
			StudioLog.Error("surface-cache", "material captures not serialized, the surface is not stored", ex);
			return null;
		}
	}

	// Attaches a block Serialize wrote to the surface read back; false when it does not belong to it.
	public static bool Attach(MeshSurface surface, ReadOnlySpan<byte> block)
	{
		try
		{
			Dictionary<string, PartExtra?[]>? data = JsonSerializer.Deserialize<Dictionary<string, PartExtra?[]>>(block, Options);
			if (data == null || !data.ContainsKey(VersionKey))
			{
				return false;
			}
			foreach (KeyValuePair<string, SurfaceMaterial?[]> appearance in surface.Appearances)
			{
				if (!data.TryGetValue(appearance.Key, out PartExtra?[]? parts) || parts.Length != appearance.Value.Length)
				{
					return false;
				}
				for (int i = 0; i < parts.Length; i++)
				{
					SurfaceMaterial? m = appearance.Value[i];
					PartExtra? extra = parts[i];
					if ((object?)m == null || extra == null)
					{
						continue;
					}
					if ((object?)extra.Hologram != null)
					{
						Holograms.Attach(m, extra.Hologram);
					}
					if ((object?)extra.Screen != null)
					{
						TransparentScreens.Attach(m, extra.Screen);
					}
					if (extra.Template != null)
					{
						TransparentTemplates.Note(m, extra.Template);
					}
					if ((object?)extra.Motion != null)
					{
						MaterialAnimation.Attach(m, extra.Motion);
					}
					if (extra.Layers != null && !m.Layers.IsDefaultOrEmpty)
					{
						for (int l = 0; l < extra.Layers.Length && l < m.Layers.Length; l++)
						{
							LayerMicroblend? mb = extra.Layers[l];
							if ((object?)mb != null)
							{
								LayerMicroblends.Attach(m.Layers[l], mb);
							}
						}
					}
				}
			}
			return true;
		}
		catch (Exception ex)
		{
			StudioLog.Error("surface-cache", "material captures not read, the surface is rebuilt", ex);
			return false;
		}
	}
}
