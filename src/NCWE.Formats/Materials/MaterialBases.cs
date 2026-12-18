// SPDX-License-Identifier: GPL-3.0-only
// A material instance whose base is another instance of the project.
// Studio 1.0.0 knows a base only as a game file. A project base is stored as BaseMaterial = "m:<hex>", the project
// material's id, and flattened here wherever Studio reads a material:
//  - StudioSession.DefinitionSurface first calls Resolve(Document, material), so every preview draws the chain;
//  - StudioSession's material fingerprints go through Fingerprint, so the dressing cache follows a change of the base;
//  - ProjectMaterialCooker.Cook first calls ForExport(material), a self-contained .mi in the mod; it throws when a
//    base was deleted or the chain loops, and the export says why;
//  - StudioSession.SaveBankMaterial first calls ForBank(asset), so a bank copy never carries another project's id.
// Flattening: the base's values, overlaid by the instance's own, on the base's own base, repeated down to a game
// file; a loop or a chain deeper than 8 is refused. Hooked becomes true at the first of these calls: the sheet
// offers project bases only then.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using NCWE.Core;

namespace NCWE.Formats;

public static class MaterialBases
{
	private const int MaxDepth = 8;

	// The open world's document, for the calls that have no session (Cook, Fingerprint): set by the sheet at attach.
	internal static Func<EditorDocument?>? CurrentDocument;

	private static volatile bool _hooked;

	public static bool Hooked => _hooked;

	public static bool IsProjectBase(string? baseMaterial) => baseMaterial?.StartsWith(ProjectMaterial.Prefix, StringComparison.Ordinal) == true;

	// The material a preview draws, its project bases flattened. Unchanged when it has none, or when it cannot be
	// flattened (Studio then reports its missing base as it does today).
	public static CustomMaterial Resolve(EditorDocument document, CustomMaterial material)
	{
		_hooked = true;
		if (!IsProjectBase(material.BaseMaterial))
		{
			return material;
		}
		try
		{
			return Flatten(document.Materials, material);
		}
		catch (InvalidDataException ex)
		{
			StudioLog.Warn("materials", $"{material.Name}: base not drawn: {ex.Message}");
			return material;
		}
	}

	// Studio's fingerprint of the flattened material: a change of a project base changes it.
	public static string Fingerprint(CustomMaterial material)
	{
		_hooked = true;
		if (IsProjectBase(material.BaseMaterial) && CurrentDocument?.Invoke() is { } document)
		{
			try
			{
				material = Flatten(document.Materials, material);
			}
			catch (InvalidDataException)
			{
				// The unflattened material keeps its own fingerprint: a broken chain draws nothing new.
			}
		}
		return MaterialDefinitions.Fingerprint(material);
	}

	// What the mod writes for a project material: a self-contained instance on a game file.
	public static ProjectMaterial ForExport(ProjectMaterial material)
	{
		_hooked = true;
		if (!IsProjectBase(material.Material.BaseMaterial))
		{
			return material;
		}
		EditorDocument document = CurrentDocument?.Invoke() ?? throw new InvalidDataException($"Material “{material.Name}”: its project base cannot be read without the open world.");
		CustomMaterial flat = Flatten(document.Materials, material.Material);
		StudioLog.Info("materials", $"export: {material.Name} flattened onto {flat.BaseMaterial}, {flat.Parameters.Length} values");
		return material with { Material = flat };
	}

	// A bank copy is flattened, so it never names another project's material.
	public static MaterialAsset ForBank(MaterialAsset asset)
	{
		_hooked = true;
		if (!IsProjectBase(asset.Material.BaseMaterial) || CurrentDocument?.Invoke() is not { } document)
		{
			return asset;
		}
		return asset with { Material = Flatten(document.Materials, asset.Material) };
	}

	// The instance on its first game file: each project base's values under the instance's own.
	public static CustomMaterial Flatten(IReadOnlyDictionary<string, ProjectMaterial> materials, CustomMaterial material)
	{
		var visited = new HashSet<string>(StringComparer.Ordinal);
		ImmutableArray<MaterialParameter> values = material.Parameters.IsDefault ? ImmutableArray<MaterialParameter>.Empty : material.Parameters;
		string? next = material.BaseMaterial;
		while (IsProjectBase(next))
		{
			if (!visited.Add(next!) || visited.Count > MaxDepth)
			{
				throw new InvalidDataException(visited.Count > MaxDepth
					? $"Material “{material.Name}”: its chain of project bases is deeper than {MaxDepth}."
					: $"Material “{material.Name}”: its chain of project bases loops on {next}.");
			}
			if (!materials.TryGetValue(next!, out ProjectMaterial? based))
			{
				throw new InvalidDataException($"Material “{material.Name}”: its base {next} is no longer in the project.");
			}
			CustomMaterial b = based.Material;
			switch (b.Kind)
			{
				case CustomMaterialKind.Instance:
					ImmutableArray<MaterialParameter> under = b.Parameters.IsDefault ? ImmutableArray<MaterialParameter>.Empty : b.Parameters;
					var names = new HashSet<string>(values.Select(v => v.Name), StringComparer.Ordinal);
					values = under.Where(u => !names.Contains(u.Name)).Concat(values).ToImmutableArray();
					next = b.BaseMaterial;
					break;
				case CustomMaterialKind.Game:
					next = b.GameMaterial;
					break;
				default:
					throw new InvalidDataException($"Material “{material.Name}”: its base “{based.Name}” is a {b.Kind} material, not an instance or a game material.");
			}
		}
		if (string.IsNullOrEmpty(next))
		{
			throw new InvalidDataException($"Material “{material.Name}”: its chain of project bases ends without a game file.");
		}
		return material with { BaseMaterial = next, Parameters = values };
	}

	// Would `candidate` as the base of `material` make a loop? (the sheet refuses it before it is written)
	public static bool Loops(IReadOnlyDictionary<string, ProjectMaterial> materials, string materialId, string candidate)
	{
		string? next = candidate;
		for (int depth = 0; IsProjectBase(next) && depth <= MaxDepth; depth++)
		{
			if (next == materialId)
			{
				return true;
			}
			next = materials.TryGetValue(next!, out ProjectMaterial? b) ? b.Material.BaseMaterial : null;
		}
		return false;
	}
}
