// SPDX-License-Identifier: GPL-3.0-only
using WolvenKit.RED4.Archive.IO;
using WolvenKit.RED4.Types;
using EFileReadErrorCodes = WolvenKit.RED4.Archive.IO.EFileReadErrorCodes;

namespace NCWE.Formats.GameAudio;

// The game's cooked audio metadata: named settings that world nodes refer to by name. An
// ambience area names its parent preset (amb_area_int_default_room_small...) and its reverb
// there, and inherits from the preset what it does not set itself.
public sealed partial class GameSounds
{
    public const string MetadataPath = @"base\sound\metadata\cooked_metadata.audio_metadata";
    private List<(string Name, RedBaseClass Entry)>? _metadata;

    // Every entry of the cooked metadata, in file order (empty when the file is not there).
    public IReadOnlyList<(string Name, RedBaseClass Entry)> Metadata()
    {
        if (_metadata is not null) return _metadata;
        var entries = new List<(string, RedBaseClass)>();
        if (Read(MetadataPath) is { } bytes)
        {
            using var stream = new MemoryStream(bytes);
            using var reader = new CR2WReader(stream);
            if (reader.ReadFile(out var file) == EFileReadErrorCodes.NoError && file?.RootChunk is { } root
                && root.GetType().GetProperty("Entries")?.GetValue(root) is System.Collections.IEnumerable list)
                foreach (var item in list)
                {
                    // Handles: their chunk is the entry.
                    var entry = item?.GetType().GetProperty("Chunk")?.GetValue(item) as RedBaseClass ?? item as RedBaseClass;
                    if (entry is null) continue;
                    string name = entry.GetType().GetProperty("Name")?.GetValue(entry)?.ToString() ?? "";
                    entries.Add((name, entry));
                }
        }
        return _metadata = entries;
    }
}
