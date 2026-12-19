// SPDX-License-Identifier: GPL-3.0-only
// Annotate marks that turn with the piece they frame. A wall
// at yaw 22.9° beside a world-aligned box reads askew.
// Studio's Automation.Annotate draws a "box" from min/max or center/size on the world axes, and an
// "objects" mark as each object's world-aligned bounds. Automation.Annotate now first calls
// Prepare, which rewrites them before Studio reads them:
// - a "box" with "yaw" (degrees about +Z, counter-clockwise seen from above, as NCWE's yaw), or
//   "rotation" (a yaw number, or a game-space quaternion [x, y, z, w]): its size is along the turned
//   axes, around its center;
// - an "objects" mark: each object's own box, turned with it (all its parts in its own frame).
//   "aligned": "world" keeps Studio's world-aligned bounds.
// Each turned box becomes a "line" mark that runs along its 12 edges, so Studio keeps the clear,
// duration, colour, label and count handling. An object that cannot be read stays a world box.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using NCWE.Core;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class AnnotateMarks
{
	private const string Part = "annotate";

	// The corners in the order the path visits them: bottom loop, then up and around the top, each
	// remaining vertical edge walked down and back. Corner i: bit 0 x, bit 1 y, bit 2 z.
	private static readonly int[] Walk = { 0, 1, 3, 2, 0, 4, 5, 1, 5, 7, 3, 7, 6, 2, 6, 4 };

	// Called first in Automation.Annotate(session, viewport, command).
	public static JsonElement Prepare(StudioSession session, JsonElement command)
	{
		try
		{
			if (command.ValueKind != JsonValueKind.Object || !command.TryGetProperty("items", out JsonElement items)
				|| items.ValueKind != JsonValueKind.Array || !items.EnumerateArray().Any(Turns))
			{
				return command;
			}
			JsonObject root = JsonNode.Parse(command.GetRawText())!.AsObject();
			var rewritten = new JsonArray();
			foreach (JsonElement item in items.EnumerateArray())
			{
				foreach (JsonNode node in Rewrite(session, item))
				{
					rewritten.Add(node);
				}
			}
			root["items"] = rewritten;
			return JsonSerializer.SerializeToElement(root);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "turned marks not prepared, Studio draws them on the world axes", ex);
			return command;
		}
	}

	private static string Kind(JsonElement item) =>
		(item.TryGetProperty("type", out JsonElement t) && t.ValueKind == JsonValueKind.String ? t.GetString()
			: item.TryGetProperty("kind", out JsonElement k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null)?.ToLowerInvariant() ?? "point";

	private static bool Turns(JsonElement item) => Kind(item) switch
	{
		"box" => item.TryGetProperty("yaw", out _) || item.TryGetProperty("rotation", out _),
		"objects" => !(item.TryGetProperty("aligned", out JsonElement a) && a.ValueKind == JsonValueKind.String && a.GetString() == "world"),
		_ => false,
	};

	private static IEnumerable<JsonNode> Rewrite(StudioSession session, JsonElement item)
	{
		if (!Turns(item))
		{
			return new[] { JsonNode.Parse(item.GetRawText())! };
		}
		if (Kind(item) == "box")
		{
			return new[] { Line(item, BoxCorners(item), keepText: true) };
		}
		var nodes = new List<JsonNode>();
		bool first = true;
		foreach (string id in Ids(item).Take(200))
		{
			Vector3[]? corners = ObjectCorners(session, id);
			if (corners == null)
			{
				JsonObject world = JsonNode.Parse(item.GetRawText())!.AsObject();
				world["ids"] = new JsonArray(id);
				world["aligned"] = "world";
				if (!first)
				{
					world.Remove("text");
					world.Remove("label");
				}
				nodes.Add(world);
			}
			else
			{
				nodes.Add(Line(item, corners, keepText: first));
			}
			first = false;
		}
		return nodes;
	}

	private static IEnumerable<string> Ids(JsonElement item)
	{
		if (!item.TryGetProperty("ids", out JsonElement ids))
		{
			return Array.Empty<string>();
		}
		return ids.ValueKind == JsonValueKind.Array
			? ids.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)
			: ids.ValueKind == JsonValueKind.String ? new[] { ids.GetString()! } : Array.Empty<string>();
	}

	// A line mark along the 12 edges, with the item's text, colour and duration.
	private static JsonNode Line(JsonElement item, Vector3[] corners, bool keepText)
	{
		var line = new JsonObject
		{
			["type"] = "line",
			["points"] = new JsonArray(Walk.Select(i => (JsonNode)new JsonArray(corners[i].X, corners[i].Y, corners[i].Z)).ToArray()),
		};
		foreach (string key in keepText ? new[] { "text", "label", "color", "duration" } : new[] { "color", "duration" })
		{
			if (item.TryGetProperty(key, out JsonElement value))
			{
				line[key] = JsonNode.Parse(value.GetRawText());
			}
		}
		return line;
	}

	// Game space: the box's size along its own axes, turned about its center.
	private static Vector3[] BoxCorners(JsonElement item)
	{
		Vector3 center, size;
		if (item.TryGetProperty("min", out JsonElement min) && item.TryGetProperty("max", out JsonElement max))
		{
			Vector3 a = V3(min), b = V3(max);
			center = (a + b) * 0.5f;
			size = Vector3.Abs(b - a);
		}
		else
		{
			center = item.TryGetProperty("center", out JsonElement c) ? V3(c) : throw new InvalidOperationException("A box needs min and max, or center and size.");
			size = !item.TryGetProperty("size", out JsonElement s) ? Vector3.One : s.ValueKind == JsonValueKind.Number ? new Vector3(s.GetSingle()) : V3(s);
		}
		Quaternion turn = Rotation(item);
		Vector3 half = size * 0.5f;
		return Enumerable.Range(0, 8).Select(i => center + Vector3.Transform(new Vector3(
			(i & 1) == 0 ? -half.X : half.X, (i & 2) == 0 ? -half.Y : half.Y, (i & 4) == 0 ? -half.Z : half.Z), turn)).ToArray();
	}

	private static Quaternion Rotation(JsonElement item)
	{
		if (item.TryGetProperty("yaw", out JsonElement yaw) && yaw.ValueKind == JsonValueKind.Number)
		{
			return Quaternion.CreateFromAxisAngle(Vector3.UnitZ, yaw.GetSingle() * MathF.PI / 180f);
		}
		if (item.TryGetProperty("rotation", out JsonElement r))
		{
			if (r.ValueKind == JsonValueKind.Number)
			{
				return Quaternion.CreateFromAxisAngle(Vector3.UnitZ, r.GetSingle() * MathF.PI / 180f);
			}
			if (r.ValueKind == JsonValueKind.Array && r.GetArrayLength() == 4)
			{
				return Quaternion.Normalize(new Quaternion(r[0].GetSingle(), r[1].GetSingle(), r[2].GetSingle(), r[3].GetSingle()));
			}
		}
		return Quaternion.Identity;
	}

	private static Vector3 V3(JsonElement e) =>
		e.ValueKind == JsonValueKind.Array && e.GetArrayLength() >= 3 ? new Vector3(e[0].GetSingle(), e[1].GetSingle(), e[2].GetSingle())
			: throw new InvalidOperationException("Expected a point [x, y, z].");

	// The object's own box in game space, turned with it: every part's mesh bounds in the object's
	// frame (view space, as Studio keeps mesh bounds), boxed there, then placed by its transform.
	// Null when the object or its meshes are not loaded.
	internal static Vector3[]? ObjectCorners(StudioSession session, string id)
	{
		EditorDocument document = session.Document;
		if (document.TryGetObject(id) is not ScenePlacement item)
		{
			return null;
		}
		IReadOnlyDictionary<ulong, MeshAsset> assets = session.Assets;
		var parts = new List<(MeshAsset Mesh, PlacementTransform Local)>();
		ImmutableEntityParts(item, session).ForEach(p =>
		{
			if (assets.TryGetValue(p.Mesh.Hash, out MeshAsset? mesh))
			{
				parts.Add((mesh, p.Local));
			}
		});
		if (parts.Count == 0 && item.Mesh is { } own
			&& assets.TryGetValue(session.MeshKeyFor(item.Id, own), out MeshAsset? single))
		{
			parts.Add((single, PlacementTransform.Identity));
		}
		if (parts.Count == 0)
		{
			return null;
		}
		Vector3 lo = new(float.PositiveInfinity), hi = new(float.NegativeInfinity);
		foreach ((MeshAsset mesh, PlacementTransform local) in parts)
		{
			Matrix4x4 m = local.ViewMatrix;
			for (int i = 0; i < 8; i++)
			{
				Vector3 corner = Vector3.Transform(Corner(mesh.Bounds, i), m);
				lo = Vector3.Min(lo, corner);
				hi = Vector3.Max(hi, corner);
			}
		}
		Matrix4x4 world = item.Transform.ViewMatrix;
		var box = new Bounds3(lo, hi);
		return Enumerable.Range(0, 8).Select(i => Coordinates.ViewToGame(Vector3.Transform(Corner(box, i), world))).ToArray();
	}

	private static Vector3 Corner(Bounds3 b, int i) =>
		new((i & 1) == 0 ? b.Min.X : b.Max.X, (i & 2) == 0 ? b.Min.Y : b.Max.Y, (i & 4) == 0 ? b.Min.Z : b.Max.Z);

	// The entity's parts as Studio's GameBounds reads them: the source's own parts, else the
	// authored element's (StudioSession.ElementParts).
	private static List<EntityPart> ImmutableEntityParts(ScenePlacement item, StudioSession session)
	{
		if (item.Original?.EntityParts is { IsDefaultOrEmpty: false } own)
		{
			return own.ToList();
		}
		if (item.Element is { } element
			&& session.ElementParts(element) is { IsDefaultOrEmpty: false } authored)
		{
			return authored.ToList();
		}
		return new List<EntityPart>();
	}
}
