// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Studio.Session;

namespace NCWE.Studio;

// A cache folder named "<kind>-v<N>" under the state directory: the folders of other versions
// (drawn from another game update or by an older Studio) are deleted in the background.
internal static class CacheFolder
{
    public static string Current(string name)
    {
        var root = Path.Combine(StudioSettings.StateDirectory, "Cache");
        var folder = Path.Combine(root, name);
        Directory.CreateDirectory(folder);
        string prefix = name[..(name.LastIndexOf("-v", StringComparison.Ordinal) + 2)];
        _ = Task.Run(() =>
        {
            try
            {
                foreach (var stale in new DirectoryInfo(root).EnumerateDirectories(prefix + "*"))
                    if (!string.Equals(stale.FullName, Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase))
                        try { stale.Delete(true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        });
        return folder;
    }
}
