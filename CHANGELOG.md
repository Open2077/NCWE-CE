# Changelog

## Unreleased

### Added

- **Navigation where the game has none:** The export now carries the navigation mesh of places built outside the game's world, for people and vehicles. Tiles in a block the game has no navigation in used to be left out with a message. They are now written in navigation sectors of the project's own, listed in its streaming block. Tiles in the game's own navigation are written as before. Tiles with nothing walkable are not written.

## 1.0.0 — 2026-11-03

NCWE Studio leaves beta with its first stable release for Cyberpunk 2077 2.5. This release includes the complete world editor, Animation Studio, Population workspace, cloud saves, live collaboration and MCP integration, alongside the improvements below.

### Added

- **Distant LOD editing:** Added **World → Edit distant LODs** to isolate distant proxy meshes and keep them visible when approaching them. These objects can now be selected and deleted, with changes preserved in projects and ArchiveXL exports, including Cyberpunk 2077 2.5 cooked generic proxies.
- **Restore original game objects:** Added a restoration command to the Edit menu, Inspector and Outliner context menu. Revert saved changes and replacement objects to their original game state, even after closing and reopening the project. Restoration supports Undo/Redo.
- **Create faces from vertices:** Select coplanar boundary vertices in mesh edit mode and press **F**, or click **Create face**. Four corners create a triangulated quad. Invalid selections are rejected without changing the mesh.
- **ENV reflection probes:** Added a searchable catalog of the game's `.envprobe` resources, placement tools, editable settings and influence-volume previews. Configure ambient contribution, neighbor blending, blend edges, emissive scale, streaming distance, priority, shadow state and channel masks. Settings persist through project saves and ArchiveXL/Open77 exports.
- **3D text generator:** Added **Add → 3D text…** to assemble the game's Konpeki letter meshes into an Outliner group. Supports letter height, proportional spacing, multiple lines and alignment. Creating the text and its group is a single undo step.
- **UV fitting:** Added **Fit to texture** to fit selected UVs into the texture tile while preserving proportions, and **Fill texture (stretch)** to fill both axes independently.

### Improved

- **Selection history:** Undo/Redo now includes object selection changes. Deselect objects to inspect an edit, then undo to restore the previous selection. Selection changes do not mark the project as modified or broadcast a world edit to collaborators.
- Automatic selection after creating, deleting or replacing objects now belongs to the same undo step as the edit.
- Added quick access to **Fit to texture**, **Cube projection** and **Unwrap** in the UV editor. Existing move, rotate and scale controls remain available.
- Added French, Spanish, Japanese, Polish and Brazilian Portuguese translations for the new interface controls.

### Fixed

- Fixed edited terrain disappearing after a brush stroke by refreshing the renderer's cached mesh parts when terrain geometry changes.
- Fixed the UV Material background showing the original game material instead of the custom diffuse texture assigned to the object. The preview now updates when the assigned material changes.
- Fixed automation picking in LOD editing mode to match the geometry displayed and selected in the viewport.

### Notes

- A distant proxy can represent several objects or an entire area. Deleting it removes that combined distant representation.
- ENV probes reuse existing baked game resources. Studio previews their influence volumes; lighting and reflection results must be checked in the game.
- The text generator supports A–Z, 0–9, spaces, line breaks, `-`, `/` and `_`. Lowercase input is converted to uppercase, and unsupported characters are reported before creating objects.

### Validation

- Release build completed with zero errors.
- 486 automated tests passed; 31 optional tests were skipped because their fixtures or external services were unavailable.
- Verified terrain editing, Undo/Redo, project reopening and ArchiveXL export with installed game assets.
- Verified custom diffuse previews at 512×512 and 1024×1024 on `int_kts_apartment_a_floor_a_l300_w200.mesh`, face creation and export with the custom material.
- Verified close-up LOD selection, deletion, project reopening, export and restoration, plus project save/reload and export of ENV probes and grouped text.
