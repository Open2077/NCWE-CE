// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Collab;
using NCWE.Collab.Client;
using NCWE.Core;

namespace NCWE.Studio;

internal enum SaveRisk { None, Unknown, Stale, Live }
internal enum SaveChoice { Cancel, Local, Upload, Create }

// A file (including an older copy of the same world) can have the same project ID.
// Only the document we downloaded or uploaded has a known cloud version.
internal sealed class EditSafety
{
    private WeakReference<EditorDocument>? _saved, _disconnected;
    private string? _key;
    private Guid _target;
    private int _version;

    public void Remember(EditorDocument document, string key, Guid target, int version)
    {
        _saved = new(document);
        _key = key;
        _target = target;
        _version = version;
    }

    public async Task<SaveChoice> CheckAsync(CollabClient client, EditorDocument document, string key,
        Guid target, Func<SaveRisk, CloudProjectInfo, Task<SaveChoice>>? ask)
    {
        CloudProjectInfo cloud;
        try { cloud = (await client.GetProjectAsync(target)).Project; }
        catch (CollabApiException ex) when (ex.Status == 404)
        {
            return SaveChoice.Create;   // Never upload to an unverified target.
        }
        if (cloud.Id != target) throw new InvalidDataException("Unexpected cloud project.");
        var risk = cloud.Live is { Online: > 0 } ? SaveRisk.Live
            : _saved is null || !_saved.TryGetTarget(out var saved) || saved != document || key != _key || target != _target ? SaveRisk.Unknown
            : cloud.LatestVersion != _version ? SaveRisk.Stale : SaveRisk.None;
        if (risk == SaveRisk.None) return SaveChoice.Upload;
        if (ask is null) return SaveChoice.Cancel;
        var choice = await ask(risk, cloud);
        return risk == SaveRisk.Live && choice == SaveChoice.Upload ? SaveChoice.Cancel : choice;
    }

    public static bool SnapshotCoversEdits(LiveState state, int pending, long sequence, long savedSequence)
        => state == LiveState.Live && pending == 0 && sequence == savedSequence;

    public void Disconnected(EditorDocument document) => _disconnected = new(document);

    public LiveState? Warning(EditorDocument document, LiveState? state)
    {
        if (state is null && _disconnected is not null && _disconnected.TryGetTarget(out var lost) && lost == document)
            return LiveState.Ended;
        _disconnected = null;
        return state == LiveState.Reconnecting ? state : null;
    }
}
