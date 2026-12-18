// SPDX-License-Identifier: GPL-3.0-only
// What the material sheet says about each slot, computed
// without WinUI. The slot rows follow Studio's own rule (MainWindow.LoadMaterialsAsync-23284): a project
// material first, then a custom mesh's own material, then the game's. "Wears …", the kind line, the status line
// and the Names rows are read from Studio's data.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NCWE.Core;
using NCWE.Formats;
using NCWE.Formats.CustomMeshes;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal enum SlotOrigin
{
	// A project material is worn on the slot.
	Project,
	// The custom mesh's own material.
	Custom,
	// The game mesh refers to a material file (.mi, .mt, .remt).
	External,
	// The game mesh holds the material inside itself.
	Local,
}

internal static class Glyphs
{
	public const string Names = "", Chain = "", Values = "", Layers = "";
	public const string Slot = "", Document = "", Mask = "", Mesh = "", Rename = "", Tag = "", Export = "";
	public const string Level = "", Shader = "";
	public const string Lock = "", Project = "", Bank = "", Game = "", Warning = "", Error = "", Hidden = "";
	public const string Copy = "", Check = "", Add = "", Look = "", More = "", Reset = "", Change = "", Close = "";
	public const string Search = "", OpenFile = "", Info = "", Down = "", Right = "", Edit = "";
}

// One slot of the selected mesh, as the row and the sheet show it.
internal sealed record SlotFact(int Index, GameArchiveIndex.SlotInfo Slot, SlotOrigin Origin, ProjectMaterial? Worn, CustomMaterial? Custom, MeshMaterialInfo? Game, SurfaceMaterial? Surface, string MaterialName, string Detail)
{
	public string Name => Slot.Name;

	public bool Drawn => Slot.Parts > 0;

	// The slot's names as the game file holds them (MaterialNames), null until they are read.
	public NCWE.Studio.MaterialName? Real { get; init; }
}

// A labelled name of the material, copyable when it has a value; a sentence when the name does not exist.
internal sealed record NameRow(string Glyph, string Label, string? Shown, string? Copy, string? Tip, bool Mono = true)
{
	public string? Sentence { get; init; }
}

// The sheet's identity and Names, read off the UI thread.
internal sealed record SheetFacts(string Title, string KindGlyph, string KindTemplate, string? KindLink, string StatusGlyph, string Status, bool ReadOnly, bool Danger, IReadOnlyList<NameRow> Names, CustomMaterial? Definition, int Skipped);

internal static class MaterialFacts
{
	// The slot rows, in slot order, as Studio's loop builds its own.
	public static List<SlotFact> Slots(StudioSession s, IReadOnlyList<(GameArchiveIndex.SlotInfo Slot, ProjectMaterial? Worn)> slots, IReadOnlyList<MeshMaterialInfo> infos, MeshReference mesh, Func<CustomMaterialKind, string> kindText)
	{
		CustomMeshInfo? custom = MaterialStudio.CustomMeshes(s)?.ByHash(mesh.Hash);
		var facts = new List<SlotFact>(slots.Count);
		int index = 0;
		IReadOnlyList<NCWE.Studio.MaterialName>? real = NCWE.Studio.MaterialNames.TryGet(MaterialStudio.Index(s), mesh.Hash);
		foreach ((GameArchiveIndex.SlotInfo slot, ProjectMaterial? worn) in slots)
		{
			MeshMaterialInfo? game = infos.FirstOrDefault(i => i.Slot == slot.Name);
			if (worn != null)
			{
				facts.Add(new SlotFact(index++, slot, SlotOrigin.Project, worn, null, game, MaterialStudio.DefinitionSurface(s, worn.Material), worn.Name, kindText(worn.Material.Kind)));
				continue;
			}
			CustomMaterial? own = custom?.Materials.Select((c, i) => (c, i)).FirstOrDefault(x => MaterialInstances.CustomSlot(x.c, x.i) == slot.Name).c;
			if (own != null)
			{
				SurfaceMaterial? surface = MaterialStudio.DefinitionSurface(s, own, MaterialStudio.CustomMeshes(s)!.TexturesFolder(custom!.Id));
				facts.Add(new SlotFact(index++, slot, SlotOrigin.Custom, null, own, game, surface, own.Name, kindText(own.Kind)));
				continue;
			}
			bool external = !slot.Local && slot.Material.Length > 0;
			string name = external ? Path.GetFileNameWithoutExtension(slot.Material) : slot.Name;
			facts.Add(new SlotFact(index++, slot, external ? SlotOrigin.External : SlotOrigin.Local, null, null, game, game?.Material, name, KindShort(game?.Material)) { Real = NCWE.Studio.MaterialNames.Find(real, slot.Name) });
		}
		return facts;
	}

	// The kind of what a game slot draws, short, as the "Wears …" line ends: Studio's own words (MainWindow.KindText).
	public static string KindShort(SurfaceMaterial? m) => MaterialStudio.KindText(m);

	// The file part of a game slot's names: the .mi stem, the readable name of a material stored in the mesh, or the
	// hash of a path no archive names. Short names cut a hash-tailed name for a row; the full one goes in its tooltip.
	public static string FileText(NCWE.Studio.MaterialName m, bool shortNames)
	{
		if (m.Local)
		{
			string readable = m.Readable ?? "";
			return L.F("In the mesh: {0}", shortNames ? NCWE.Studio.MaterialNames.Short(readable) : readable);
		}
		if (m.Readable != null)
		{
			return shortNames ? NCWE.Studio.MaterialNames.Short(m.Readable) : m.Readable;
		}
		string text = Unresolved(m.FileHash);
		return m.InArchive ? text : text + " · " + L.T("not in the archives");
	}

	public static string Unresolved(ulong hash) => L.F("{0} · unresolved", $"#{hash:x16}");

	// The name to show for what the slot wears: the readable name of a material stored in the mesh (the row's other
	// line already says it is the mesh's own), else the file part.
	public static string Shown(NCWE.Studio.MaterialName m, bool shortNames) => m.Local && m.Readable is { Length: > 0 } readable
		? shortNames ? NCWE.Studio.MaterialNames.Short(readable) : readable : FileText(m, shortNames);

	// "slot · file": short for a row, full (with "In the mesh:") for its tooltip.
	public static string Line1(NCWE.Studio.MaterialName m, bool shortNames) => shortNames
		? NCWE.Studio.MaterialNames.Short(m.Slot) + " · " + Shown(m, true) : m.Slot + " · " + FileText(m, false);

	// The template the chain ends on, else the direct base, else the unresolved base's hash.
	public static string Line2(NCWE.Studio.MaterialName m) => m.Template is { Length: > 0 } t ? Path.GetFileNameWithoutExtension(t)
		: m.Base is { Length: > 0 } b ? Path.GetFileNameWithoutExtension(b) : m.BaseHash != 0 ? Unresolved(m.BaseHash) : "";

	// "Wears …": what the slot wears, behind the glyph of where it comes from.
	public static (string Glyph, string Text) Wears(SlotFact f) => f.Real is { Local: false, Resolved: false } unresolved && f.Origin == SlotOrigin.Local
		? (Glyphs.Chain, L.F("Wears {0} · game material", FileText(unresolved, true)))
		: f.Origin switch
	{
		SlotOrigin.Project => (Glyphs.Project, L.F("Wears {0} · project material, {1}", f.MaterialName, f.Detail)),
		SlotOrigin.Custom => (Glyphs.Mesh, L.F("Wears {0} · this custom mesh's own", f.MaterialName)),
		SlotOrigin.External => (Glyphs.Chain, L.F("Wears {0} · game material", Path.GetFileName(f.Slot.Material))),
		_ => (f.Surface?.Kind == SurfaceKind.Multilayer ? Glyphs.Layers : Glyphs.Mesh, L.F("Wears the mesh's own · {0}", f.Detail)),
	};

	public static string PartsText(SlotFact f) => f.Drawn ? L.F("Slot {0} · {1} part(s)", f.Index, f.Slot.Parts) : L.F("Slot {0} · not drawn", f.Index);

	// "used by n other appearances", per mesh: the appearances, other than the shown one, that draw one of the slots
	// the shown one leaves out. Read off the UI thread once per mesh (GameArchiveIndex.DescribeMaterials).
	private static readonly ConcurrentDictionary<(ulong, string), int> OtherAppearances = new();

	public static int? UsedByOthers(GameArchiveIndex index, MeshReference mesh, IReadOnlyCollection<string> undrawn)
	{
		if (OtherAppearances.TryGetValue((mesh.Hash, mesh.Appearance), out int known))
		{
			return known;
		}
		try
		{
			MeshMaterials described = index.DescribeMaterials(mesh.Hash);
			var hidden = new HashSet<string>(undrawn, StringComparer.Ordinal);
			int count = described.Appearances.Count(a => a.Name != mesh.Appearance && a.ChunkMaterials.Any(hidden.Contains));
			OtherAppearances[(mesh.Hash, mesh.Appearance)] = count;
			return count;
		}
		catch (Exception ex)
		{
			// A custom mesh is not in the game's archives: the count is left out.
			NCWE.Core.StudioLog.Info("materials", $"{mesh.Path}: other appearances not counted: {ex.Message}");
			return null;
		}
	}

	// The sheet's identity and Names for one slot. Reads the game's material once (GameArchiveIndex.ImportSlotMaterial,
	//): its base (level 1 of the chain) and its mask and setup files.
	public static SheetFacts Sheet(StudioSession s, SlotFact f, MeshReference mesh, Func<CustomMaterialKind, string> kindText)
	{
		EditorDocument doc = MaterialStudio.Document(s);
		GameArchiveIndex? index = MaterialStudio.Index(s);
		var names = new List<NameRow> { new(Glyphs.Slot, L.T("Slot"), NCWE.Studio.MaterialNames.Short(f.Name), f.Name, f.Name) };
		NCWE.Studio.MaterialName? real = f.Origin is SlotOrigin.External or SlotOrigin.Local
			? f.Real ?? NCWE.Studio.MaterialNames.Find(NCWE.Studio.MaterialNames.TryGet(index, mesh.Hash), f.Name) : null;
		CustomMaterial? definition = f.Worn?.Material ?? f.Custom;
		int skipped = 0;
		if (definition == null && index != null && f.Origin is SlotOrigin.External or SlotOrigin.Local)
		{
			try
			{
				GameArchiveIndex.ImportedMaterial imported = index.ImportSlotMaterial(mesh.Hash, f.Name, true);
				definition = imported.Material;
				skipped = imported.Skipped;
			}
			catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException or IOException or NotSupportedException)
			{
				NCWE.Core.StudioLog.Warn("materials", $"slot {f.Name} of {mesh.Path} not read: {ex.Message}");
			}
		}

		// Names: the material file, then its mask and setup, the mesh, and what the mod writes.
		switch (f.Origin)
		{
			case SlotOrigin.External:
				names.Add(new NameRow(Glyphs.Document, L.T("Material file"), Path.GetFileName(f.Slot.Material), f.Slot.Material, f.Slot.Material));
				break;
			case SlotOrigin.Local when real is { Local: false }:
				names.Add(new NameRow(Glyphs.Warning, L.T("Material file"), FileText(real, true), $"#{real.FileHash:x16}", FileText(real, false)));
				break;
			case SlotOrigin.Local when real?.Readable is { Length: > 0 } readable:
				names.Add(new NameRow(Glyphs.Mesh, L.T("Material"), NCWE.Studio.MaterialNames.Short(readable), readable, L.T("None: the material is stored inside the mesh.") + "\n" + FileText(real, false)));
				break;
			case SlotOrigin.Local:
				names.Add(new NameRow(Glyphs.Document, L.T("Material file"), null, null, null) { Sentence = L.T("None: the material is stored inside the mesh.") });
				break;
			case SlotOrigin.Project:
				names.Add(new NameRow(Glyphs.Rename, L.T("Material"), f.Worn!.Name, f.Worn.Name, f.Worn.Name, Mono: false));
				string? based = f.Worn.Material.BaseMaterial ?? f.Worn.Material.GameMaterial;
				if (based != null)
				{
					// A project base shows by its name; its id is what is copied.
					string shown = MaterialBases.IsProjectBase(based) && doc.Materials.TryGetValue(based, out ProjectMaterial? b) ? b.Name : Path.GetFileName(based);
					names.Add(new NameRow(Glyphs.Document, L.T("Based on"), shown, based, based, Mono: !MaterialBases.IsProjectBase(based)));
				}
				names.Add(new NameRow(Glyphs.Tag, L.T("Studio id"), f.Worn.Id, f.Worn.Id, f.Worn.Id));
				break;
			case SlotOrigin.Custom:
				names.Add(new NameRow(Glyphs.Rename, L.T("Material"), f.Custom!.Name, f.Custom.Name, f.Custom.Name, Mono: false));
				break;
		}
		if (real != null)
		{
			bool baseIsTemplate = real.Base != null && real.Base == real.Template;
			if (real.Base is { Length: > 0 } baseFile && !baseIsTemplate)
			{
				names.Add(new NameRow(Glyphs.Chain, L.T("Based on"), Path.GetFileName(baseFile), baseFile, baseFile));
			}
			else if (real.Base == null && real.BaseHash != 0)
			{
				names.Add(new NameRow(Glyphs.Warning, L.T("Based on"), Unresolved(real.BaseHash), $"#{real.BaseHash:x16}", Unresolved(real.BaseHash)));
			}
			if (real.Template is { Length: > 0 } templateFile)
			{
				names.Add(new NameRow(Glyphs.Shader, L.T("Template"), Path.GetFileName(templateFile), templateFile, templateFile));
			}
		}
		string? mask = definition?.MultilayerMask ?? Parameter(definition, "MultilayerMask");
		string? setup = definition?.MultilayerSetup ?? Parameter(definition, "MultilayerSetup");
		if (mask != null)
		{
			names.Add(new NameRow(Glyphs.Mask, L.T("Mask file"), Path.GetFileName(mask), mask, mask));
		}
		if (setup != null)
		{
			names.Add(new NameRow(Glyphs.Layers, L.T("Setup file"), Path.GetFileName(setup), setup, setup));
		}
		names.Add(new NameRow(Glyphs.Mesh, L.T("Mesh file"), Path.GetFileName(mesh.Path), mesh.Path, mesh.Path));
		switch (f.Origin)
		{
			case SlotOrigin.Project:
				// MaterialPaths.Instance: Studio names the file by the material's id key, not by its name.
				string exported = MaterialPaths.Instance(doc.Project.Id, f.Worn!);
				names.Add(new NameRow(Glyphs.Export, L.T("Exported as"), Path.GetFileName(exported), exported, exported));
				break;
			case SlotOrigin.Custom:
				names.Add(new NameRow(Glyphs.Export, L.T("Exported as"), null, null, null) { Sentence = L.F("Slot {0} of the custom mesh the mod writes.", f.Name) });
				break;
			default:
				names.Add(new NameRow(Glyphs.Export, L.T("Exported as"), null, null, null) { Sentence = L.T("Unchanged: the mod keeps the game's mesh and its slot names.") });
				break;
		}

		// The kind line: what the material is, and the file it comes from (a link-coloured part, {0} in the template).
		string glyph, template;
		string? link;
		SurfaceMaterial? surface = f.Surface;
		string shader = f.Game?.Template is { Length: > 0 } t ? Path.GetFileName(t) : "";
		if (surface?.Kind == SurfaceKind.Multilayer && f.Origin is SlotOrigin.External or SlotOrigin.Local)
		{
			(glyph, template, link) = (Glyphs.Layers, L.F("Multilayer material · {0} layers, from ", surface.Layers.Length) + "{0}", shader.Length > 0 ? shader : "multilayered.mt");
		}
		else if (definition?.Kind == CustomMaterialKind.Instance && definition.BaseMaterial is { Length: > 0 } baseMaterial)
		{
			(glyph, template, link) = (Glyphs.Chain, f.Origin == SlotOrigin.Project ? L.T("Instance of {0}, a project material") : L.T("Instance of {0}, a game material"), MaterialBases.IsProjectBase(baseMaterial) && doc.Materials.TryGetValue(baseMaterial, out ProjectMaterial? pb) ? pb.Name : Path.GetFileName(baseMaterial));
		}
		else if (definition?.Kind == CustomMaterialKind.Game && definition.GameMaterial is { Length: > 0 } gameMaterial)
		{
			(glyph, template, link) = (Glyphs.Game, f.Origin == SlotOrigin.Project ? L.T("The game's {0}, worn as is") : L.T("The game's {0}, a game shader"), Path.GetFileName(gameMaterial));
		}
		else if (definition != null)
		{
			(glyph, template, link) = (definition.Kind == CustomMaterialKind.Multilayer ? Glyphs.Layers : Glyphs.Project, f.Origin == SlotOrigin.Custom ? L.F("{0}, this custom mesh's own", kindText(definition.Kind)) : L.F("{0}, a project material", kindText(definition.Kind)), null);
		}
		else
		{
			(glyph, template, link) = (Glyphs.Mesh, shader.Length > 0 ? L.F("{0}, from ", KindShort(surface)) + "{0}" : KindShort(surface), shader.Length > 0 ? shader : null);
		}

		// The status line: read only and why, or where an editable material lives.
		string statusGlyph = Glyphs.Lock, status;
		bool readOnly = true;
		if (doc.ReadOnly)
		{
			status = L.T("Read only: this world is open read only.");
		}
		else
		{
			switch (f.Origin)
			{
				case SlotOrigin.Local:
					status = L.T("Read only: it is stored inside the game mesh. Create an instance to change it.");
					break;
				case SlotOrigin.External:
					status = L.T("Read only: a game file. Create an instance to change it.");
					break;
				case SlotOrigin.Custom:
					status = L.T("Read only here: edit it in Custom ▸ Materials.");
					break;
				default:
					int wearers = doc.ObjectsWearing(f.Worn!.Id).Count();
					if (f.Worn.Material.Kind == CustomMaterialKind.Game)
					{
						status = L.F("A game material worn as is, in this project · worn by {0} mesh(es)", wearers);
					}
					else
					{
						(statusGlyph, status, readOnly) = (Glyphs.Project, L.F("In this project · worn by {0} mesh(es)", wearers), false);
					}
					break;
			}
		}
		if (skipped > 0)
		{
			status += " " + L.F("{0} value(s) of a type Studio does not read are left to its base.", skipped);
		}
		string title = f.Origin is SlotOrigin.Project or SlotOrigin.Custom ? f.MaterialName : real != null ? Shown(real, false) : f.Name;
		return new SheetFacts(title, glyph, template, link, statusGlyph, status, readOnly, false, names, definition, skipped);
	}

	private static string? Parameter(CustomMaterial? m, string name)
	{
		if (m == null || m.Parameters.IsDefault)
		{
			return null;
		}
		MaterialParameter? p = m.Parameters.FirstOrDefault(x => x.Name == name);
		if (p == null || p.Text.Length == 0)
		{
			return null;
		}
		return p.File ?? p.Text;
	}
}
