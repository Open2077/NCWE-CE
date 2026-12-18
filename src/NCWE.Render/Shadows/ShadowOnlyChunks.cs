// SPDX-License-Identifier: GPL-3.0-only
// Chunks the game draws in shadows only stay out of the scene.
// A mesh chunk whose render mask holds MCF_RenderInShadows
// (2) and not MCF_RenderInScene (1) is a shadow proxy: the game draws it into the shadow maps only. NCWE 1.0.0 uploads every chunk
// as a scene part, and its scene pass draws such a part when its material is not one it hides: gi_visible_game_invisible.w2mesh
// with a standard material, gi_shadowbox.w2mesh untextured (no material), a megabuilding's distant shadow mesh, a player
// collision floor (read with check_scan's studio_scene at the jungle walkway, Jig-Jig Street and the Arasaka lobby).
// - Both of Studio's scene loops (DrawOpaqueParallel and DrawBatches) look the batch's mesh up once in
//   MeshShadowFlags.ShadowOnlyFlags, a table that holds only the meshes with a shadow-only chunk, and skip a part whose chunk is
//   one. The part's index is its chunk's when its lod mask matches the chunk's (MeshShadowFlags.cs, ShadowChunkMasks).
// - Only meshes whose flags are read count (the shadow maps ask for their casters, a scan or a list for the others): a mesh not
//   read yet draws as in 1.0.0. The scene asks for no read: every streamed mesh read cost 73 s of a core (S1).
// - The shadow maps still draw those chunks (ShadowMaps.cs ShadowParts keeps MCF_RenderInShadows chunks).
// Cost: one lookup per batch in a table of a few meshes, nothing per part for the others; nothing on the GPU, fewer draws.
// Key: view_settings effects.shadow_only_chunks_hidden (default on). Reply: effects.mesh_shadows.shadow_only_meshes, shadow_only_parts_hidden.
using System.Text.Json;
using System.Text.Json.Nodes;
using NCWE.Core;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	private static bool _hideShadowOnly = true;

	public static bool HideShadowOnlyChunks
	{
		get => _hideShadowOnly;
		set
		{
			if (value != _hideShadowOnly)
			{
				_hideShadowOnly = value;
				Touch();
			}
		}
	}

	// Parts left out of the scene since start (both loops).
	public static long ShadowOnlyPartsHidden { get; private set; }

	// Once per batch: the mesh's flags when it has a shadow-only chunk, else null (nearly every mesh).
	private static MeshShadowFlags.MeshFlags? SceneShadowOnly(ulong mesh) => _hideShadowOnly ? MeshShadowFlags.ShadowOnlyFlags(mesh) : null;

	// Per part of such a mesh: its chunk draws in shadows only.
	private static bool SceneHides(MeshShadowFlags.MeshFlags flags, GpuPart part)
	{
		int i = part.Index;
		if (i < 0 || i >= flags.RenderMasks.Length || flags.LodMasks[i] != part.LodMask || (flags.RenderMasks[i] & 3) != 2)
		{
			return false;
		}
		ShadowOnlyPartsHidden++;
		return true;
	}
}

public static class ShadowOnlyChunks
{
	// view_settings effects.shadow_only_chunks_hidden (RenderSettings.Apply through MeshShadowFlags.ApplySettings).
	internal static void ApplySettings(JsonElement command, System.Collections.Generic.List<JsonObject> ignored)
	{
		JsonElement? key = command.TryGetProperty("effects", out JsonElement effects) && effects.ValueKind == JsonValueKind.Object
			&& effects.TryGetProperty("shadow_only_chunks_hidden", out JsonElement nested) ? nested
			: command.TryGetProperty("effects.shadow_only_chunks_hidden", out JsonElement dotted) ? dotted : null;
		if (key is not { } value)
		{
			return;
		}
		if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
		{
			D3DRenderer.HideShadowOnlyChunks = value.GetBoolean();
		}
		else
		{
			ignored.Add(new JsonObject { ["key"] = "effects.shadow_only_chunks_hidden", ["why"] = "needs true or false" });
		}
	}
}
