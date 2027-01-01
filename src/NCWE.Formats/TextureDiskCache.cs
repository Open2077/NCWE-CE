// SPDX-License-Identifier: GPL-3.0-only
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using NCWE.Core;

namespace NCWE.Formats;

// Game textures and layer masks as the renderer takes them (the mip chain kept for a size limit,
// rows packed; a mask's layers decoded), in the user's local cache. Reading one from the archives
// parses the whole resource with WolvenKit and takes its full-size picture apart, even when a
// quarter of it is kept: most of the garbage made while materials stream in, and made again each
// time a texture left the video memory and came back into view. From here a texture is one file
// read into the arrays that are handed to the graphics card.
// Entries are keyed by the texture, the archive entry that holds it and the size limit. Like the
// other caches: a folder per format version, written atomically, checked on reading, trimmed least
// recently used first down to 85 % of the budget.
public sealed class TextureDiskCache
{
    public const string Conversion = "ncwe-texture-v1";
    private const string VersionPrefix = "ncwe-texture-";
    private const uint Magic = 0x3154434E; // "NCT1"
    private const int MaximumMips = 16, MaximumLayers = 64;
    private readonly string _root, _directory;
    private readonly long _budget;
    private long _bytes, _writes, _hits, _misses;
    private int _trimming;
    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);
    public string Directory => _directory;

    public TextureDiskCache(string directory, long budget)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)); _budget = Math.Max(budget, 256L << 20);
        _directory = Path.Combine(_root, Conversion);
        System.IO.Directory.CreateDirectory(_directory);
        _ = Task.Run(() =>
        {
            try
            {
                long total = 0;
                foreach (var file in new DirectoryInfo(_directory).EnumerateFiles("*.tex")) total += file.Length;
                Interlocked.Add(ref _bytes, total);
                foreach (var stale in new DirectoryInfo(_root).EnumerateDirectories(VersionPrefix + "*"))
                    if (!string.Equals(stale.FullName, _directory, StringComparison.OrdinalIgnoreCase)) try { stale.Delete(true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                foreach (var temporary in new DirectoryInfo(_directory).EnumerateFiles("*.tmp-*"))
                    if (DateTime.UtcNow - temporary.LastWriteTimeUtc > TimeSpan.FromMinutes(10)) try { temporary.Delete(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                if (Interlocked.Read(ref _bytes) > _budget) Trim();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        });
    }

    // entrySha1: the fingerprint of the archive entry the texture is read from (its own, or that of
    // the mesh file that embeds it).
    public static string Key(ulong texture, string entrySha1, int maximumSize, bool mask)
    {
        if (entrySha1 is not { Length: 40 }) throw new InvalidDataException("A cache key requires an archive-entry fingerprint.");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{Conversion}|{(mask ? "mask2" : "texture")}|{texture:x16}|{entrySha1.ToUpperInvariant()}|{maximumSize}")));
    }

    public TextureData? ReadTexture(string key) => Read(key, mask: false) as TextureData;
    public MaskData? ReadMask(string key) => Read(key, mask: true) as MaskData;

    // The stored texture or mask, or null (absent, unreadable or of another key: it is then deleted).
    private object? Read(string key, bool mask)
    {
        var path = Path.Combine(_directory, key + ".tex");
        if (!File.Exists(path)) { Interlocked.Increment(ref _misses); return null; }
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
            long length = file.Length;
            Span<byte> head = stackalloc byte[28];
            file.ReadExactly(head);
            if (MemoryMarshal.Read<uint>(head) != Magic || head[4] != (mask ? 1 : 0)) throw new InvalidDataException("Texture cache header mismatch.");
            int width = MemoryMarshal.Read<int>(head[8..]), height = MemoryMarshal.Read<int>(head[12..]), third = MemoryMarshal.Read<int>(head[16..]), count = MemoryMarshal.Read<int>(head[20..]);
            bool srgb = head[5] != 0;
            if (width is < 1 or > 16384 || height is < 1 or > 16384) throw new InvalidDataException("Invalid cached texture size.");
            ulong sum = 0; object result;
            if (mask)
            {
                // third: the layer count; one array for every layer.
                if (third is < 1 or > MaximumLayers || (long)width * height * third != length - 28 - 8) throw new InvalidDataException("Invalid cached mask.");
                var pixels = GC.AllocateUninitializedArray<byte>(width * height * third);
                file.ReadExactly(pixels); sum = Sum(pixels, sum);
                result = new MaskData(width, height, third, pixels);
            }
            else
            {
                // third: the encoding; then each level's row pitch and length, then the levels.
                if (count is < 1 or > MaximumMips || !Enum.IsDefined((TextureEncoding)third)) throw new InvalidDataException("Invalid cached texture.");
                Span<byte> table = stackalloc byte[count * 8];
                file.ReadExactly(table);
                var mips = new byte[count][]; var pitches = new int[count]; long total = 0;
                for (int i = 0; i < count; i++)
                {
                    pitches[i] = MemoryMarshal.Read<int>(table[(i * 8)..]); int bytes = MemoryMarshal.Read<int>(table[(i * 8 + 4)..]);
                    if (bytes < 1 || pitches[i] < 1 || (total += bytes) > length) throw new InvalidDataException("Invalid cached texture level.");
                    mips[i] = GC.AllocateUninitializedArray<byte>(bytes);
                }
                if (28 + count * 8 + total + 8 != length) throw new InvalidDataException("Invalid cached texture length.");
                foreach (var mip in mips) { file.ReadExactly(mip); sum = Sum(mip, sum); }
                result = new TextureData(width, height, (TextureEncoding)third, srgb, mips, pitches);
            }
            Span<byte> tail = stackalloc byte[8];
            file.ReadExactly(tail);
            if (MemoryMarshal.Read<ulong>(tail) != sum) throw new InvalidDataException("Texture cache checksum mismatch.");
            Interlocked.Increment(ref _hits);
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromHours(12))
                try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (Exception touch) when (touch is IOException or UnauthorizedAccessException) { }
            return result;
        }
        catch (UnauthorizedAccessException) { Interlocked.Increment(ref _misses); return null; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or NotSupportedException or OverflowException)
        {
            Interlocked.Increment(ref _misses);
            try { File.Delete(path); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return null;
        }
    }

    public void Store(string key, TextureData data)
    {
        if (data.Mips.Length is < 1 or > MaximumMips || data.Mips.Length != data.RowPitches.Length) return;
        Span<byte> head = stackalloc byte[28 + data.Mips.Length * 8];
        Head(head, mask: false, data.Srgb, data.Width, data.Height, (int)data.Encoding, data.Mips.Length);
        for (int i = 0; i < data.Mips.Length; i++) { MemoryMarshal.Write(head[(28 + i * 8)..], data.RowPitches[i]); MemoryMarshal.Write(head[(32 + i * 8)..], data.Mips[i].Length); }
        Write(key, head, data.Mips);
    }

    public void Store(string key, MaskData mask)
    {
        if (mask.Layers is < 1 or > MaximumLayers || mask.Pixels.Length != (long)mask.Width * mask.Height * mask.Layers) return;
        Span<byte> head = stackalloc byte[28];
        Head(head, mask: true, false, mask.Width, mask.Height, mask.Layers, 0);
        Write(key, head, [mask.Pixels]);
    }

    private static void Head(Span<byte> head, bool mask, bool srgb, int width, int height, int third, int count)
    {
        head.Clear();
        MemoryMarshal.Write(head, Magic); head[4] = (byte)(mask ? 1 : 0); head[5] = (byte)(srgb ? 1 : 0);
        MemoryMarshal.Write(head[8..], width); MemoryMarshal.Write(head[12..], height); MemoryMarshal.Write(head[16..], third); MemoryMarshal.Write(head[20..], count);
    }

    private void Write(string key, ReadOnlySpan<byte> head, byte[][] parts)
    {
        var path = Path.Combine(_directory, key + ".tex");
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            long written = head.Length + 8; ulong sum = 0;
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.None))
            {
                output.Write(head);
                foreach (var part in parts) { output.Write(part); sum = Sum(part, sum); written += part.Length; }
                Span<byte> tail = stackalloc byte[8];
                MemoryMarshal.Write(tail, sum);
                output.Write(tail);
            }
            File.Move(temporary, path, true);
            long total = Interlocked.Add(ref _bytes, written);
            if (total > _budget || Interlocked.Increment(ref _writes) % 2048 == 0) ScheduleTrim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }

    // A running sum of the data, eight bytes at a time: enough to tell a file cut short or damaged.
    private static ulong Sum(ReadOnlySpan<byte> data, ulong sum)
    {
        var words = MemoryMarshal.Cast<byte, ulong>(data);
        foreach (ulong word in words) sum = (sum << 1 | sum >> 63) ^ word;
        foreach (byte rest in data[(words.Length * 8)..]) sum = (sum << 1 | sum >> 63) ^ rest;
        return sum;
    }

    private void ScheduleTrim()
    {
        if (Interlocked.CompareExchange(ref _trimming, 1, 0) != 0) return;
        Task.Run(() => { try { Trim(); } finally { Volatile.Write(ref _trimming, 0); } });
    }

    private void Trim()
    {
        try
        {
            var files = new DirectoryInfo(_directory).EnumerateFiles("*.tex").ToArray();
            long bytes = files.Sum(f => f.Length);
            if (bytes > _budget)
            {
                long target = _budget / 100 * 85;
                foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc))
                {
                    if (bytes <= target) break;
                    long length = file.Length;
                    try { file.Delete(); bytes -= length; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
            Interlocked.Exchange(ref _bytes, bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
