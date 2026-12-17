// SPDX-License-Identifier: GPL-3.0-only
namespace NCWE.Studio.Session;

internal sealed partial class StudioSession
{
    public void RestoreOriginal(IEnumerable<string>? ids = null)
    {
        var targets = (ids ?? SelectedIds).Distinct().ToArray();
        if (targets.Any(IsLocked)) { Status = LockedMessage(targets.First(IsLocked)); return; }
        IReadOnlyList<string> restored = [];
        if (!Apply(() => restored = Document.RestoreOriginal(targets)) || restored.Count == 0) return;
        EndMeshEditing();
        SelectMany(restored, recordHistory: false);
        RoadVersion++; ElementVersion++; OutlinerVersion++;
        Status = Loc.T("Original game objects restored. Undo brings back your edits.");
    }
}
