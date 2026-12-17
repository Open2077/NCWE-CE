// SPDX-License-Identifier: GPL-3.0-only
namespace NCWE.Studio.Animation;

// What the animation studio edits (an animation, or a locomotion style), with its undo history:
// whole snapshots (as text), edits with the same merge key within a second joining one step
// (typing in a field, dragging a key), at most 200 steps.
internal sealed class AnimDocument<T> where T : class
{
    private readonly Func<T, string> _write;
    private readonly Func<string, T> _read;
    private readonly List<string> _undo = [], _redo = [];
    private string _text;
    private string? _mergeKey;
    private DateTime _mergeAt;

    public AnimDocument(T value, Func<T, string> write, Func<string, T> read, bool dirty = false)
    {
        _write = write; _read = read;
        _text = write(value); Value = value; Dirty = dirty;
    }

    public T Value { get; private set; }
    public bool Dirty { get; set; }
    public long Revision { get; private set; }
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public event Action? Changed;

    // Changes a copy; nothing happens when the result is the same.
    public bool Edit(Func<T, T> change, string? merge = null)
    {
        var next = change(_read(_text));
        string text = _write(next);
        if (text == _text) return false;
        bool join = merge is not null && merge == _mergeKey && (DateTime.UtcNow - _mergeAt).TotalSeconds < 1 && _undo.Count > 0;
        if (!join) { _undo.Add(_text); if (_undo.Count > 200) _undo.RemoveAt(0); }
        _redo.Clear();
        _mergeKey = merge; _mergeAt = DateTime.UtcNow;
        Set(text, next);
        return true;
    }

    public void Replace(T value, bool dirty)
    {
        _undo.Clear(); _redo.Clear(); _mergeKey = null;
        Set(_write(value), value);
        Dirty = dirty;
    }

    public void Undo() => Step(_undo, _redo);
    public void Redo() => Step(_redo, _undo);

    private void Step(List<string> from, List<string> to)
    {
        if (from.Count == 0) return;
        to.Add(_text);
        var text = from[^1]; from.RemoveAt(from.Count - 1);
        _mergeKey = null;
        Set(text, _read(text));
    }

    private void Set(string text, T value)
    {
        _text = text; Value = value; Dirty = true; Revision++;
        Changed?.Invoke();
    }
}
