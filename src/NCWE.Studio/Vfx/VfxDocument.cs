// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Core.Fx;

namespace NCWE.Studio.Vfx;

// What part of the effect the details panel shows.
public enum VfxPart { Effect, Emitter, Emission, Module, Renderer, Light, Sound }
public readonly record struct VfxSelection(VfxPart Part, int Emitter = -1, int Index = -1)
{
    public static readonly VfxSelection Effect = new(VfxPart.Effect);
}

// The effect open in the VFX workspace: the asset being edited, what is selected, undo and redo
// (whole snapshots: effects are small), whether it differs from what the library holds. The
// interface and the automation commands both edit it through Edit, one undo step per call (steps
// of a slider being dragged are joined into one).
internal sealed class VfxDocument
{
    private readonly List<string> _undo = [], _redo = [];
    private string _saved;
    private string? _mergeKey;
    private long _mergeUntil;

    public VfxAsset Asset { get; private set; }
    public VfxSelection Selection { get; private set; } = VfxSelection.Effect;
    // Changes since the effect was opened; the interface rebuilds what depends on them.
    public long Revision { get; private set; }
    public long StructureRevision { get; private set; }
    // structure: emitters, modules, lights or sounds were added, removed, moved or renamed (the stack is built again).
    public event Action<bool>? Changed;
    public event Action? SelectionChanged;

    public VfxDocument(VfxAsset asset) { Asset = asset.Clone(); _saved = Asset.ToJson(false); }

    public bool Dirty => Asset.ToJson(false) != _saved;
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public bool IsSaved => Asset.Id.Length > 0;

    public void MarkSaved(VfxAsset saved)
    {
        Asset.Id = saved.Id; Asset.Created = saved.Created; Asset.Modified = saved.Modified;
        _saved = Asset.ToJson(false);
        Revision++;
        Changed?.Invoke(false);
    }

    // One undoable change. merge: a key that joins it to the previous change of the same key made
    // less than a second ago (a value dragged with the mouse, typed digit after digit).
    public void Edit(Action<VfxAsset> change, bool structure = false, string? merge = null)
    {
        string before = Asset.ToJson(false);
        long now = Environment.TickCount64;
        bool joined = merge is not null && merge == _mergeKey && now < _mergeUntil && _undo.Count > 0;
        var working = Asset.Clone();
        change(working);
        working.Validated();
        if (working.ToJson(false) == before) return;
        if (!joined) { _undo.Add(before); if (_undo.Count > 200) _undo.RemoveAt(0); }
        _redo.Clear();
        _mergeKey = merge; _mergeUntil = now + 1000;
        Asset = working;
        KeepSelection();
        Revision++; if (structure) StructureRevision++;
        Changed?.Invoke(structure);
    }

    // Replaces the whole effect (an agent's full description, a game effect duplicated into it).
    public void Replace(VfxAsset asset)
    {
        var next = asset.Clone();
        next.Id = Asset.Id; next.Created = Asset.Created;
        Edit(a =>
        {
            a.Name = next.Name; a.Length = next.Length; a.Loop = next.Loop; a.LoopStart = next.LoopStart; a.LoopEnd = next.LoopEnd; a.Prewarm = next.Prewarm;
            a.AutoHideDistance = next.AutoHideDistance; a.Emitters = next.Emitters; a.Lights = next.Lights; a.Sounds = next.Sounds; a.Source = next.Source; a.Notes = next.Notes;
        }, structure: true);
    }

    public bool Undo() => Step(_undo, _redo);
    public bool Redo() => Step(_redo, _undo);

    private bool Step(List<string> from, List<string> to)
    {
        if (from.Count == 0) return false;
        to.Add(Asset.ToJson(false));
        string id = Asset.Id; var created = Asset.Created;
        Asset = VfxAsset.FromJson(from[^1]); from.RemoveAt(from.Count - 1);
        Asset.Id = id; Asset.Created = created;
        _mergeKey = null;
        KeepSelection();
        Revision++; StructureRevision++;
        Changed?.Invoke(true);
        return true;
    }

    public void Select(VfxSelection selection)
    {
        selection = Valid(selection);
        if (selection == Selection) return;
        Selection = selection;
        SelectionChanged?.Invoke();
    }

    private void KeepSelection()
    {
        var valid = Valid(Selection);
        if (valid != Selection) { Selection = valid; SelectionChanged?.Invoke(); }
    }

    private VfxSelection Valid(VfxSelection s)
    {
        switch (s.Part)
        {
            case VfxPart.Effect: return VfxSelection.Effect;
            case VfxPart.Light: return s.Index >= 0 && s.Index < Asset.Lights.Count ? s : VfxSelection.Effect;
            case VfxPart.Sound: return s.Index >= 0 && s.Index < Asset.Sounds.Count ? s : VfxSelection.Effect;
        }
        if (s.Emitter < 0 || s.Emitter >= Asset.Emitters.Count) return Asset.Emitters.Count > 0 ? new(VfxPart.Emitter, Math.Clamp(s.Emitter, 0, Asset.Emitters.Count - 1)) : VfxSelection.Effect;
        if (s.Part == VfxPart.Module && (s.Index < 0 || s.Index >= Asset.Emitters[s.Emitter].Modules.Count)) return new(VfxPart.Emitter, s.Emitter);
        return s;
    }

    public VfxEmitter? SelectedEmitter => Selection.Emitter >= 0 && Selection.Emitter < Asset.Emitters.Count ? Asset.Emitters[Selection.Emitter] : null;
    public VfxModule? SelectedModule => Selection.Part == VfxPart.Module && SelectedEmitter is { } e && Selection.Index < e.Modules.Count ? e.Modules[Selection.Index] : null;

    // --- Common edits (interface and automation) ------------------------------------------------------

    public int AddEmitter(VfxEmitter emitter, int at = -1)
    {
        int index = -1;
        Edit(a =>
        {
            emitter.Name = a.UniqueEmitterName(emitter.Name);
            index = at < 0 || at > a.Emitters.Count ? a.Emitters.Count : at;
            a.Emitters.Insert(index, emitter);
        }, structure: true);
        if (index >= 0) Select(new(VfxPart.Emitter, index));
        return index;
    }

    public void RemoveEmitter(int index) => Edit(a => { if (index >= 0 && index < a.Emitters.Count) a.Emitters.RemoveAt(index); }, structure: true);

    public int DuplicateEmitter(int index)
    {
        if (index < 0 || index >= Asset.Emitters.Count) return -1;
        return AddEmitter(Asset.Emitters[index].Clone(), index + 1);
    }

    public void MoveEmitter(int index, int to) => Edit(a =>
    {
        if (index < 0 || index >= a.Emitters.Count) return;
        var e = a.Emitters[index]; a.Emitters.RemoveAt(index);
        a.Emitters.Insert(Math.Clamp(to, 0, a.Emitters.Count), e);
    }, structure: true);

    public int AddModule(int emitter, FxModuleKind kind)
    {
        int index = -1;
        Edit(a =>
        {
            if (emitter < 0 || emitter >= a.Emitters.Count) return;
            var e = a.Emitters[emitter];
            var stage = VfxCatalog.Module(kind).Stage;
            // After the last module of the same stage, so that the stack reads in order.
            int last = e.Modules.FindLastIndex(m => VfxCatalog.Module(m.Kind).Stage == stage);
            index = last < 0 ? (stage == VfxStage.Spawn ? 0 : e.Modules.Count) : last + 1;
            e.Modules.Insert(index, new VfxModule(kind));
        }, structure: true);
        if (index >= 0) Select(new(VfxPart.Module, emitter, index));
        return index;
    }

    public void RemoveModule(int emitter, int module) => Edit(a =>
    {
        if (emitter >= 0 && emitter < a.Emitters.Count && module >= 0 && module < a.Emitters[emitter].Modules.Count) a.Emitters[emitter].Modules.RemoveAt(module);
    }, structure: true);

    public void MoveModule(int emitter, int module, int to) => Edit(a =>
    {
        if (emitter < 0 || emitter >= a.Emitters.Count) return;
        var list = a.Emitters[emitter].Modules;
        if (module < 0 || module >= list.Count) return;
        var m = list[module]; list.RemoveAt(module); list.Insert(Math.Clamp(to, 0, list.Count), m);
    }, structure: true);
}
