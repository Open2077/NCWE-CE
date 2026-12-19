// SPDX-License-Identifier: GPL-3.0-only
// The material sheet's way into Studio: the StudioSession, MainWindow and MaterialPreviews members the sheet uses,
// in one place. Each call goes through Studio's own method, so undo, the collaboration and the MCP replies stay
// Studio's.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using NCWE.Core;
using NCWE.Formats;
using NCWE.Formats.CustomMeshes;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal sealed class MaterialStudio
{
	private readonly StudioBridge _bridge;

	public MaterialStudio(StudioBridge bridge)
	{
		_bridge = bridge;
	}

	public StudioBridge Bridge => _bridge;

	// MainWindow.Session: the viewport's StudioSession, null before the 3D view exists.
	public StudioSession? Session => _bridge.Window.Session;

	// ---- StudioSession ------------------------------------------------------------------------------

	public static GameArchiveIndex? Index(StudioSession s) => s.Index;

	public static EditorDocument Document(StudioSession s) => s.Document;

	public static IReadOnlyList<string> SelectedIds(StudioSession s) => s.SelectedIds;

	public static CustomMeshLibrary? CustomMeshes(StudioSession s) => s.CustomMeshes;

	// StudioSession.MaterialBank: the user's bank of materials and its textures.
	public static MaterialStore? Bank(StudioSession s) => s.MaterialBank;

	public static long MaterialVersion(StudioSession s) => s.MaterialVersion;

	public static void SetStatus(StudioSession s, string text) => s.Status = text;

	public static void SetError(StudioSession s, string text) => s.Error = text;

	public static object? Trial(StudioSession s) => s.Trial;

	// StudioSession.SlotsOf: every slot of the mesh, with the project material it wears.
	public static IReadOnlyList<(GameArchiveIndex.SlotInfo Slot, ProjectMaterial? Worn)> SlotsOf(StudioSession s, string id) => s.SlotsOf(id);

	// StudioSession.DefinitionSurface: what a material definition draws.
	public static SurfaceMaterial? DefinitionSurface(StudioSession s, CustomMaterial material, string? textureFolder = null) =>
		s.DefinitionSurface(material, textureFolder);

	public static bool CanWearMaterials(StudioSession s, string id, out string reason) => s.CanWearMaterials(id, out reason);

	public static object? HighlightTrial(StudioSession s, IReadOnlyList<string> ids, string slot) => s.HighlightTrial(ids, slot);

	public static void TryMaterial(StudioSession s, object? trial, object owner) => s.TryMaterial((StudioSession.MaterialTrial?)trial, owner);

	public static void EndTrial(StudioSession s, object owner) => s.EndTrial(owner);

	public static bool TrialIs(StudioSession s, object owner) => s.TrialIs(owner);

	public static object? SaveProjectMaterialToBank(StudioSession s, string id, bool asNew) => s.SaveProjectMaterialToBank(id, asNew);

	public static object? ImportSlotToBank(StudioSession s, ulong mesh, string slot, string name, string category) =>
		s.ImportSlotToBank(mesh, slot, true, name, category);

	public static IReadOnlyList<string> ApplyMaterial(StudioSession s, IEnumerable<string> ids, string? slot, string? materialId, IReadOnlyList<ProjectMaterial>? add = null) =>
		s.ApplyMaterial(ids, slot, materialId, add);

	public static void AddProjectMaterial(StudioSession s, ProjectMaterial material) => s.AddProjectMaterial(material);

	// StudioSession.UpdateProjectMaterial: Document.UpdateMaterial in one "Edit material" undo step, sent to the
	// collaboration, as Studio's own dialog does.
	public static void UpdateProjectMaterial(StudioSession s, ProjectMaterial material) => s.UpdateProjectMaterial(material);

	// StudioSession.TrialOf: the look of a material on some slots, without changing the project.
	public static object? TrialOf(StudioSession s, IReadOnlyList<string> ids, IReadOnlyCollection<string>? slots, CustomMaterial material) => s.TrialOf(ids, slots, material);

	// StudioSession.AddMaterialTexture: copies an image into the bank's textures, returns its name.
	public static string? AddMaterialTexture(StudioSession s, string file) => s.AddMaterialTexture(file);

	public static void SelectMany(StudioSession s, IEnumerable<string> ids) => s.SelectMany(ids, true);

	// StudioSession.SaveBankMaterial and ApplyBankMaterial: the bank, then a slot wearing it.
	public static MaterialAsset? SaveBankMaterial(StudioSession s, MaterialAsset asset) => s.SaveBankMaterial(asset);

	public static IReadOnlyList<string> ApplyBankMaterial(StudioSession s, IEnumerable<string> ids, string? slot, string bankId) =>
		s.ApplyBankMaterial(ids, slot, bankId);

	// ---- MainWindow ---------------------------------------------------------------------------------

	public object SectionOwner => _bridge.Window._materialSectionOwner;

	public object DragOwner => _bridge.Window._materialDragOwner;

	// MainWindow._materialInfos: each slot as the game draws it, set by LoadMaterialsAsync.
	public IReadOnlyList<MeshMaterialInfo> MaterialInfos => _bridge.Window._materialInfos;

	// MainWindow._draggedMaterial: a material dragged from Add ▸ Materials, or null.
	public MainWindow.MaterialDrag? DraggedMaterial => _bridge.Window._draggedMaterial;

	public static string MaterialKindText(CustomMaterialKind kind) => MainWindow.MaterialKindText(kind);

	public static string Error(StudioSession s) => s.Error;

	// MainWindow.KindText, short form: the kind of what a slot draws, as Studio's slot rows say it.
	public static string KindText(SurfaceMaterial? m) => MainWindow.KindText(m, true);

	// MainWindow.Trying: the trial that tints the selection, or one slot with a surface.
	public object Trying(IReadOnlyList<string> ids, string? slot, SurfaceMaterial? surface) => MainWindow.Trying(ids, slot, surface);

	// MainWindow.OpenMaterialViewer: Studio's large turning preview.
	public void OpenMaterialViewer(StudioSession s, MeshMaterialInfo info) => _bridge.Window.OpenMaterialViewer(s, info);

	// MainWindow.EditProjectMaterialAsync: Studio's dialog for a project material that is not an instance.
	public void EditProjectMaterial(StudioSession s, string id) => _ = _bridge.Window.EditProjectMaterialAsync(s, id);

	// choice is a MainWindow.MaterialChoice, carried as object by the picker and the drag.
	public IReadOnlyList<string> ApplyChoice(StudioSession s, IReadOnlyList<string> ids, string slot, object choice) =>
		MainWindow.ApplyChoice(s, ids, slot, (MainWindow.MaterialChoice)choice);

	public void Applied(StudioSession s, IReadOnlyList<string> done) => _bridge.Window.Applied(s, done);

	// MainWindow.PickFile: Studio's own file picker, bound to its window.
	public Task<string?> PickFile(Microsoft.Windows.Storage.Pickers.PickerLocationId start, IEnumerable<string> types) => _bridge.Window.PickFile(start, types);

	// MainWindow.Previews -> MaterialPreviews.Enqueue and Cancel.
	public void Preview(StudioSession s, object owner, SurfaceMaterial surface, int size, Action<WriteableBitmap> done) =>
		_bridge.Window.Previews(s).Enqueue(owner, surface, size, (bitmap, _) => done(bitmap), 0.6f, 0.35f);

	// MaterialPreviews.Source: what Studio's spheres read the game's materials and textures from (null before a session).
	public IMaterialSource? PreviewSource(StudioSession s) => _bridge.Window.Previews(s).Source;

	public void CancelPreviews(object owner) => _bridge.Window._materialPreviews?.Cancel(owner);
}
