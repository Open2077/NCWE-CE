// SPDX-License-Identifier: GPL-3.0-only
// The kit family of a piece, for the gap fill's Family style.
// A kit lists one mesh in several lengths in one game folder: `..._l100_a.mesh`, `..._l200_a.mesh`. The siblings of a
// piece are the meshes of its folder whose file name differs from its own in exactly one `_l`, `_w` or `_h` number.
// A sibling joins the family when its box matches the piece's on the two other axes (2 cm or 2 %) and differs on the
// fill axis; its length is read from its own bounds, never from the number in its name. Bounds come from the mesh
// already loaded in the scene, else from the game archive (read once, kept).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using NCWE.Core;
using NCWE.Formats;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class GapFillKit
{
	private const string Part = "gap-fill";
	private static readonly Regex Token = new(@"_([lwh])(\d+)(?=_|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

	// The siblings of a mesh path, by path. The folder scan runs once per path.
	private static readonly Dictionary<string, List<(ulong Hash, string Path)>> Siblings = new(StringComparer.OrdinalIgnoreCase);

	private static readonly Dictionary<ulong, Bounds3?> BoundsOf = new();

	internal sealed record Tagged(ulong Hash, string Path, string Appearance);

	// The family of the source along its box axis f: member 0 is the source, then the other lengths longest first.
	// Null when the kit has no other length that fits.
	internal static List<FamilyMember>? Members(StudioSession session, GapFill.Entry source, int f)
	{
		try
		{
			if (source.Item.Mesh is not { } mesh || session.Index is not GameArchiveIndex index)
			{
				return null;
			}
			Bounds3? own = BoundsFor(session, index, mesh.Hash);
			if (own is not { } ownBounds)
			{
				return null;
			}
			Vector3 scale = source.Item.Transform.Scale;
			Vector3 ownExtent = Extent(ownBounds);
			var members = new List<FamilyMember>
			{
				new() { Tag = new Tagged(mesh.Hash, mesh.Path, mesh.Appearance), Name = Name(mesh.Path), Length = 2f * source.Box.HalfOf(f), Box = source.Box },
			};
			foreach ((ulong hash, string path) in SiblingsOf(index, mesh.Path))
			{
				if (hash == mesh.Hash || BoundsFor(session, index, hash) is not { } bounds)
				{
					continue;
				}
				Vector3 extent = Extent(bounds);
				bool along = MathF.Abs(Pick(extent, f) - Pick(ownExtent, f)) > MathF.Max(0.01f, 0.01f * Pick(ownExtent, f));
				bool across = Enumerable.Range(0, 3).Where(i => i != f).All(i => MathF.Abs(Pick(extent, i) - Pick(ownExtent, i)) <= MathF.Max(0.02f, 0.02f * Pick(ownExtent, i)));
				if (!along || !across)
				{
					continue;
				}
				OBox? box = BoxOf(bounds, source.Item.Transform);
				if (box is not { } placed)
				{
					continue;
				}
				members.Add(new FamilyMember { Tag = new Tagged(hash, path, mesh.Appearance), Name = Name(path), Length = 2f * placed.HalfOf(f), Box = placed });
			}
			if (members.Count < 2)
			{
				return null;
			}
			members.Sort(1, members.Count - 1, Comparer<FamilyMember>.Create((x, y) => y.Length.CompareTo(x.Length)));
			return members;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "the kit family could not be read", ex);
			return null;
		}
	}

	private static string Name(string path) => System.IO.Path.GetFileNameWithoutExtension(path.Replace('/', '\\'));

	private static float Pick(Vector3 v, int i) => i == 0 ? v.X : i == 1 ? v.Y : v.Z;

	private static Vector3 Extent(Bounds3 b) => b.Max - b.Min;

	// The meshes of the same folder whose name differs from this one in exactly one number.
	private static List<(ulong Hash, string Path)> SiblingsOf(GameArchiveIndex index, string path)
	{
		if (Siblings.TryGetValue(path, out List<(ulong, string)>? known))
		{
			return known;
		}
		var found = new List<(ulong, string)>();
		string clean = path.Replace('/', '\\');
		int slash = clean.LastIndexOf('\\');
		string folder = slash >= 0 ? clean[..(slash + 1)] : "";
		string stem = Name(clean);
		Dictionary<char, int> own = Sizes(stem);
		if (own.Count > 0)
		{
			string key = Token.Replace(stem, "");
			foreach (ArchiveResource r in index.Meshes)
			{
				string other = r.Path;
				if (other.Length <= folder.Length || !other.StartsWith(folder, StringComparison.OrdinalIgnoreCase) || other.IndexOf('\\', folder.Length) >= 0)
				{
					continue;
				}
				string name = Name(other);
				if (Token.Replace(name, "") != key)
				{
					continue;
				}
				Dictionary<char, int> theirs = Sizes(name);
				if (theirs.Keys.Count == own.Keys.Count && own.Keys.All(theirs.ContainsKey) && own.Count(kv => theirs[kv.Key] != kv.Value) == 1)
				{
					found.Add((r.Hash, other));
				}
			}
		}
		Siblings[path] = found;
		return found;
	}

	// The `_l`, `_w`, `_h` numbers of a name, in centimetres. A name with a length and no width is a square: `_l100_` is
	// `_l100_w100_`.
	private static Dictionary<char, int> Sizes(string name)
	{
		var sizes = new Dictionary<char, int>();
		foreach (Match m in Token.Matches(name))
		{
			sizes[char.ToLowerInvariant(m.Groups[1].Value[0])] = int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
		}
		if (sizes.TryGetValue('l', out int length) && !sizes.ContainsKey('w'))
		{
			sizes['w'] = length;
		}
		return sizes;
	}

	// A mesh's bounds in its own view axes: from the loaded asset, else from the archive (kept).
	private static Bounds3? BoundsFor(StudioSession session, GameArchiveIndex index, ulong hash)
	{
		if (session.Assets is IReadOnlyDictionary<ulong, MeshAsset> assets && assets.TryGetValue(hash, out MeshAsset? loaded))
		{
			return loaded.Bounds;
		}
		if (BoundsOf.TryGetValue(hash, out Bounds3? kept))
		{
			return kept;
		}
		Bounds3? read = null;
		try
		{
			read = index.ReadEditableMesh(hash).Mesh.Bounds;
		}
		catch (Exception ex)
		{
			StudioLog.Warn(Part, $"bounds of mesh {hash:x} not readable: {ex.Message}");
		}
		BoundsOf[hash] = read;
		return read;
	}

	// The box of a mesh with these bounds as the source's transform would place it, laid out as ObjectCorners gives it.
	private static OBox? BoxOf(Bounds3 b, PlacementTransform t)
	{
		Matrix4x4 m = t.ViewMatrix;
		var corners = new Vector3[8];
		for (int i = 0; i < 8; i++)
		{
			var c = new Vector3((i & 1) == 0 ? b.Min.X : b.Max.X, (i & 2) == 0 ? b.Min.Y : b.Max.Y, (i & 4) == 0 ? b.Min.Z : b.Max.Z);
			corners[i] = Coordinates.ViewToGame(Vector3.Transform(c, m));
		}
		return OBox.FromCorners(corners);
	}

	// The scale of the object along the mesh's view axis i (view X is game X, view up is game Z, view Z is game Y).
	internal static float ViewScale(Vector3 scale, int i) => MathF.Max(1e-6f, MathF.Abs(i == 0 ? scale.X : i == 1 ? scale.Z : scale.Y));
}
