// SPDX-License-Identifier: GPL-3.0-only
using System.IO.Compression;
using System.Text.Json;
using NCWE.Core;

namespace NCWE.Formats;

// The sector snapshots an older Studio (or an older game) cached, kept by SnapshotCache as
// baselines: a project's source fingerprint finds the sector exactly as the project's edits saw
// it, so that they can follow their objects to the sectors of a game update.
public sealed class SnapshotBaselines
{
    private static readonly JsonSerializerOptions Options = new() { IncludeFields = true, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals };
    private readonly Dictionary<string, string> _byFingerprint = new(StringComparer.OrdinalIgnoreCase);

    // root: the sector cache folder (Cache\Sectors-v1), whose older version folders are read.
    public SnapshotBaselines(string root)
    {
        if (!Directory.Exists(root)) return;
        foreach (var folder in new DirectoryInfo(root).EnumerateDirectories("ncwe-snapshot-*"))
        {
            if (folder.Name == SnapshotCache.Conversion) continue;
            foreach (var file in folder.EnumerateFiles("*.json.gz"))
                if (Fingerprint(file.FullName) is { } fingerprint) _byFingerprint.TryAdd(fingerprint, file.FullName);
        }
    }

    public int Count => _byFingerprint.Count;

    public SectorSnapshot? Find(ResourceIdentity sector)
    {
        if (!_byFingerprint.TryGetValue(sector.Fingerprint, out var path)) return null;
        try
        {
            using var gzip = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
            using var document = JsonDocument.Parse(gzip);
            var snapshot = document.RootElement.GetProperty("Value").Deserialize<SectorSnapshot>(Options);
            if (snapshot?.Resource.Hash != sector.Hash) return null;
            // Snapshots of 2.31 name no node type on their actors: all were worldCollisionNode.
            return snapshot.CollisionActors.Any(a => a.NodeType is null)
                ? snapshot with { CollisionActors = [.. snapshot.CollisionActors.Select(a => a.NodeType is null ? a with { NodeType = NodeFamilies.CollisionNode } : a)] }
                : snapshot;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or KeyNotFoundException) { return null; }
    }

    // The entry's sector fingerprint, from the start of the file: {"Key":…,"Value":{"Resource":{…}.
    private static string? Fingerprint(string path)
    {
        try
        {
            using var gzip = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
            var buffer = new byte[4096]; int read = 0, n;
            while (read < buffer.Length && (n = gzip.Read(buffer, read, buffer.Length - read)) > 0) read += n;
            var reader = new Utf8JsonReader(buffer.AsSpan(0, read), isFinalBlock: false, default);
            bool inResource = false;
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                if (reader.ValueTextEquals("Resource")) inResource = true;
                else if (inResource && reader.ValueTextEquals("Fingerprint") && reader.Read()) return reader.GetString();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException) { }
        return null;
    }
}
