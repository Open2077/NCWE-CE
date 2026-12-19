// SPDX-License-Identifier: GPL-3.0-only
// The material sheet's base chain, values and layers, computed
// without WinUI, off the UI thread.
// The chain: level 0 is the material the slot wears; each base is read while it is a material instance (.mi) with
// GameArchiveIndex.ImportMaterialFile, down to the game shader (.mt, .remt), whose defaults come from
// GameArchiveIndex.BaseParameters. Studio's own Chain and ExternalChain are private and flatten the levels,
// so the walk is redone here to keep one value set per level. A base that is not in the archives, a loop and a depth
// over 8 end the walk with an error level.
// The layers: names read in the material's .mlsetup (Multilayer_Setup.Layers, in the order Studio's
// GameArchiveIndex.SurfaceSetup reads them), colours and tiling from the SurfaceMaterial Studio draws.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using Vector3 = System.Numerics.Vector3;
using NCWE.Core;
using NCWE.Formats;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Types;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal enum LevelRole
{
	This,
	Base,
	Shader,
}

// One level of the base chain: what it is, where it lives, what it sets.
internal sealed record ChainLevel(int Depth, LevelRole Role, string Name, string? Path, string Where, ImmutableArray<MaterialParameter> Sets, string? Error = null);

// One value as the sheet shows it from a given level: the value, the level that sets it, what it replaces.
internal sealed record ValueFact(MaterialParameter Value, int Depth, string Origin, MaterialParameter? Replaces, string? ReplacesWhere, bool Missing);

internal sealed record LayerFact(int Number, string Name, string? Template, string ColorScale, Vector3 Color, float Tile, float Opacity);

internal sealed record ChainFacts(IReadOnlyList<ChainLevel> Levels, IReadOnlyList<LayerFact> Layers, string? LayersError);

internal static class MaterialValues
{
	private const int MaxDepth = 8;

	public static ChainFacts Read(StudioSession s, SlotFact f, SheetFacts sheet)
	{
		GameArchiveIndex? index = MaterialStudio.Index(s);
		EditorDocument doc = MaterialStudio.Document(s);
		var levels = new List<ChainLevel>();
		CustomMaterial? m = sheet.Definition;
		string? next = null;
		string where0 = f.Origin switch
		{
			SlotOrigin.Local => L.T("inside the mesh"),
			SlotOrigin.External => L.T("game"),
			SlotOrigin.Custom => L.T("custom mesh"),
			_ => L.T("this project"),
		};
		string name0 = f.Origin == SlotOrigin.External ? Path.GetFileName(f.Slot.Material) : sheet.Title;
		if (m == null)
		{
			levels.Add(new ChainLevel(0, LevelRole.This, name0, null, where0, ImmutableArray<MaterialParameter>.Empty, L.T("Not read: the game's archives did not give this material.")));
		}
		else if (m.Kind == CustomMaterialKind.Instance)
		{
			levels.Add(new ChainLevel(0, LevelRole.This, name0, f.Origin == SlotOrigin.External ? f.Slot.Material : null, where0, Parameters(m)));
			next = m.BaseMaterial;
		}
		else if (m.Kind == CustomMaterialKind.Game && m.GameMaterial is { Length: > 0 } game)
		{
			if (f.Origin == SlotOrigin.Project)
			{
				levels.Add(new ChainLevel(0, LevelRole.This, name0, null, where0, ImmutableArray<MaterialParameter>.Empty));
			}
			next = game;
		}
		else
		{
			// A material Studio defines by its own fields (PBR, glass, a multilayer made in Studio): one level.
			levels.Add(new ChainLevel(0, LevelRole.This, name0, null, where0, FieldValues(m)));
		}
		var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		while (next is { Length: > 0 } path && index != null)
		{
			int depth = levels.Count;
			if (depth > MaxDepth)
			{
				levels.Add(new ChainLevel(depth, LevelRole.Base, Path.GetFileName(path), path, "", ImmutableArray<MaterialParameter>.Empty, L.F("The chain goes deeper than {0} levels: the sheet stops here.", MaxDepth)));
				break;
			}
			if (!visited.Add(path))
			{
				levels.Add(new ChainLevel(depth, LevelRole.Base, Path.GetFileName(path), path, "", ImmutableArray<MaterialParameter>.Empty, L.T("This base comes back: the chain loops.")));
				break;
			}
			if (path.StartsWith(ProjectMaterial.Prefix, StringComparison.Ordinal))
			{
				// A project instance as base: read from the project.
				if (!doc.Materials.TryGetValue(path, out ProjectMaterial? based))
				{
					levels.Add(new ChainLevel(depth, LevelRole.Base, path, null, L.T("this project"), ImmutableArray<MaterialParameter>.Empty, L.T("This project material no longer exists.")));
					break;
				}
				CustomMaterial b = based.Material;
				string? below = b.Kind switch
				{
					CustomMaterialKind.Instance => b.BaseMaterial,
					CustomMaterialKind.Game => b.GameMaterial,
					_ => null,
				};
				if (below is not { Length: > 0 })
				{
					// MaterialBases.Flatten refuses it too: the preview draws nothing and the export stops.
					string why = b.Kind is CustomMaterialKind.Instance or CustomMaterialKind.Game
						? L.T("This project base has no base of its own: the chain ends without a game file.")
						: L.F("A {0} material cannot be a base: only an instance or a game material.", MaterialStudio.MaterialKindText(b.Kind));
					levels.Add(new ChainLevel(depth, LevelRole.Base, based.Name, null, L.T("this project"), Parameters(b), why));
					break;
				}
				levels.Add(new ChainLevel(depth, LevelRole.Base, based.Name, null, L.T("this project"), Parameters(b)));
				next = below;
				continue;
			}
			if (!index.Contains(path))
			{
				levels.Add(new ChainLevel(depth, LevelRole.Base, Path.GetFileName(path), path, "", ImmutableArray<MaterialParameter>.Empty, L.T("Not found in the game's archives.")));
				break;
			}
			if (path.EndsWith(".mi", StringComparison.OrdinalIgnoreCase))
			{
				try
				{
					CustomMaterial read = index.ImportMaterialFile(path, true).Material;
					levels.Add(new ChainLevel(depth, LevelRole.Base, Path.GetFileName(path), path, L.T("game"), Parameters(read)));
					next = read.BaseMaterial;
				}
				catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException or IOException or NotSupportedException)
				{
					levels.Add(new ChainLevel(depth, LevelRole.Base, Path.GetFileName(path), path, L.T("game"), ImmutableArray<MaterialParameter>.Empty, ex.Message));
					break;
				}
				continue;
			}
			levels.Add(new ChainLevel(depth, LevelRole.Shader, Path.GetFileName(path), path, L.T("game shader"), index.BaseParameters(path).ToImmutableArray()));
			break;
		}
		(IReadOnlyList<LayerFact> layers, string? layersError) = Layers(index, f.Surface, sheet);
		return new ChainFacts(levels, layers, layersError);
	}

	private static ImmutableArray<MaterialParameter> Parameters(CustomMaterial m) => m.Parameters.IsDefault ? ImmutableArray<MaterialParameter>.Empty : m.Parameters;

	// A material defined by Studio's fields, shown as the values it sets (read only here: Studio's dialog edits them).
	private static ImmutableArray<MaterialParameter> FieldValues(CustomMaterial m)
	{
		var list = ImmutableArray.CreateBuilder<MaterialParameter>();
		void Number(string name, float v) => list.Add(new MaterialParameter(name, MaterialParameterType.Float) { Numbers = ImmutableArray.Create(v) });
		void File(string name, string? file)
		{
			if (file != null)
			{
				list.Add(new MaterialParameter(name, MaterialParameterType.Resource) { Text = MaterialParameter.FilePrefix + file });
			}
		}
		if (m.Kind == CustomMaterialKind.Multilayer)
		{
			if (m.MultilayerMask != null)
			{
				list.Add(new MaterialParameter("MultilayerMask", MaterialParameterType.Resource) { Text = m.MultilayerMask, ResourceType = "Multilayer_Mask" });
			}
			if (m.MultilayerSetup != null)
			{
				list.Add(new MaterialParameter("MultilayerSetup", MaterialParameterType.Resource) { Text = m.MultilayerSetup, ResourceType = "Multilayer_Setup" });
			}
			return list.ToImmutable();
		}
		list.Add(new MaterialParameter("BaseColor", MaterialParameterType.Color) { Numbers = ImmutableArray.Create(m.BaseColor.X * 255f, m.BaseColor.Y * 255f, m.BaseColor.Z * 255f, m.BaseColor.W * 255f) });
		File("BaseColorTexture", m.BaseColorTexture);
		Number("Roughness", m.Roughness);
		File("RoughnessTexture", m.RoughnessTexture);
		Number("Metalness", m.Metalness);
		File("MetalnessTexture", m.MetalnessTexture);
		File("NormalTexture", m.NormalTexture);
		Number("NormalStrength", m.NormalStrength);
		list.Add(new MaterialParameter("EmissiveColor", MaterialParameterType.Color) { Numbers = ImmutableArray.Create(m.EmissiveColor.X * 255f, m.EmissiveColor.Y * 255f, m.EmissiveColor.Z * 255f, 255f) });
		Number("EmissiveEV", m.EmissiveEV);
		File("EmissiveTexture", m.EmissiveTexture);
		if (m.Kind == CustomMaterialKind.Glass)
		{
			Number("GlassOpacity", m.GlassOpacity);
		}
		list.Add(new MaterialParameter("AlphaCutout", MaterialParameterType.Bool) { Numbers = ImmutableArray.Create(m.AlphaCutout ? 1f : 0f) });
		list.Add(new MaterialParameter("DoubleSided", MaterialParameterType.Bool) { Numbers = ImmutableArray.Create(m.DoubleSided ? 1f : 0f) });
		return list.ToImmutable();
	}

	// Every value seen from level `from`: the shader's defaults overlaid from the bottom up. "Set here" is what level
	// `from` sets; each value says the value it replaces and where that one is set, else none.
	public static List<ValueFact> Values(StudioSession s, IReadOnlyList<ChainLevel> levels, int from)
	{
		GameArchiveIndex? index = MaterialStudio.Index(s);
		MaterialStore? bank = MaterialStudio.Bank(s);
		var chosen = new Dictionary<string, (MaterialParameter P, int Depth)>(StringComparer.Ordinal);
		var order = new List<string>();
		for (int d = levels.Count - 1; d >= from; d--)
		{
			foreach (MaterialParameter p in levels[d].Sets)
			{
				if (!chosen.ContainsKey(p.Name))
				{
					order.Add(p.Name);
				}
				chosen[p.Name] = (p, d);
			}
		}
		var result = new List<ValueFact>(chosen.Count);
		foreach (string name in order)
		{
			(MaterialParameter p, int depth) = chosen[name];
			MaterialParameter? replaces = null;
			string? replacesWhere = null;
			for (int d = depth + 1; d < levels.Count; d++)
			{
				MaterialParameter? deeper = levels[d].Sets.FirstOrDefault(x => x.Name == name);
				if (deeper != null)
				{
					(replaces, replacesWhere) = (deeper, Where(levels[d], from));
					break;
				}
			}
			result.Add(new ValueFact(p, depth, Where(levels[depth], from), replaces, replacesWhere, Missing(index, bank, p)));
		}
		// Set here first, in the level's own order; then the rest, in the shader's order.
		return result.OrderBy(v => v.Depth == from ? 0 : 1).ToList();
	}

	// Where a value is set, in words, from the level the sheet shows.
	private static string Where(ChainLevel level, int from) =>
		level.Depth == from ? L.T("set here") : level.Role == LevelRole.Shader ? L.T("shader") : level.Depth == from + 1 ? L.T("base") : L.F("base {0}", level.Depth - from);

	public static bool Missing(GameArchiveIndex? index, MaterialStore? bank, MaterialParameter p)
	{
		if (p.Type != MaterialParameterType.Resource || p.Text.Length == 0)
		{
			return false;
		}
		if (p.File is { } file)
		{
			return bank != null && bank.TexturePath(file) == null;
		}
		return index != null && !index.Contains(p.Text);
	}

	// A value in words, in Studio's culture: numbers, colours as 0-255 channels, a file by its name.
	public static string Text(MaterialParameter p)
	{
		CultureInfo c = L.Culture;
		ImmutableArray<float> n = p.Numbers.IsDefault ? ImmutableArray<float>.Empty : p.Numbers;
		return p.Type switch
		{
			MaterialParameterType.Float when n.Length > 0 => n[0].ToString("0.###", c),
			MaterialParameterType.Bool when n.Length > 0 => n[0] != 0 ? L.T("true") : L.T("false"),
			MaterialParameterType.Color when n.Length >= 3 => string.Join(", ", n.Take(n.Length >= 4 && n[3] < 254.5f ? 4 : 3).Select(x => MathF.Round(x).ToString("0", c))),
			MaterialParameterType.Vector => string.Join(", ", n.Select(x => x.ToString("0.###", c))),
			MaterialParameterType.Resource => p.Text.Length == 0 ? L.T("none") : Path.GetFileName(p.File ?? p.Text),
			_ => p.Text.Length == 0 ? L.T("none") : p.Text,
		};
	}

	public static string FullText(MaterialParameter p) => p.Type == MaterialParameterType.Resource ? (p.File ?? p.Text) : Text(p);

	public static string Glyph(MaterialParameter p) => p.Type switch
	{
		MaterialParameterType.Resource when p.IsTexture => "",
		MaterialParameterType.Resource => Glyphs.Document,
		MaterialParameterType.Color => "",
		MaterialParameterType.Float => "",
		MaterialParameterType.Vector => "",
		MaterialParameterType.Bool => "",
		_ => Glyphs.Names,
	};

	// Layer names per .mlsetup, read once.
	private static readonly ConcurrentDictionary<string, (string Template, string ColorScale)[]?> Setups = new(StringComparer.OrdinalIgnoreCase);

	private static (IReadOnlyList<LayerFact>, string?) Layers(GameArchiveIndex? index, SurfaceMaterial? surface, SheetFacts sheet)
	{
		if (surface == null || surface.Kind != SurfaceKind.Multilayer || surface.Layers.IsDefaultOrEmpty)
		{
			return (Array.Empty<LayerFact>(), null);
		}
		string? setup = sheet.Names.FirstOrDefault(n => n.Label == L.T("Setup file"))?.Copy;
		(string Template, string ColorScale)[]? named = setup == null || index == null ? null : Setups.TryGetValue(setup, out var known) ? known : ReadSetup(setup);
		if (named != null && setup != null)
		{
			Setups[setup] = named;
		}
		(string Template, string ColorScale)[]? ReadSetup(string path)
		{
			try
			{
				using CR2WFile? file = index.ReadFile(path);
				if (file?.RootChunk is not Multilayer_Setup ml)
				{
					return null;
				}
				return ml.Layers.Select(l => (l.Material.DepotPath.GetResolvedText() ?? "", l.ColorScale.ToString() ?? "")).ToArray();
			}
			catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or InvalidCastException)
			{
				NCWE.Core.StudioLog.Warn("materials", $"layers of {path} not read: {ex.Message}");
				return null;
			}
		}
		var layers = new List<LayerFact>(surface.Layers.Length);
		for (int i = 0; i < surface.Layers.Length; i++)
		{
			MaterialLayer l = surface.Layers[i];
			(string template, string scale) = named != null && i < named.Length ? named[i] : ("", "");
			string name = template.Length > 0 ? Path.GetFileNameWithoutExtension(template) : L.F("layer {0}", i + 1);
			layers.Add(new LayerFact(i + 1, name, template.Length > 0 ? template : null, scale, l.ColorScale, l.Tile, l.Opacity));
		}
		string? error = named == null ? L.T("The layer names were not read from the setup file: Studio's colours and tiling are shown.") : named.Length != surface.Layers.Length ? L.F("The setup file lists {0} layers, Studio draws {1}.", named.Length, surface.Layers.Length) : null;
		return (layers, error);
	}
}
