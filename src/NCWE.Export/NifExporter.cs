// SPDX-License-Identifier: GPL-3.0-only
using System.Text.Json;
using NCWE.Core;

namespace NCWE.Export;

public static class NifExporter
{
    public static string Write(ProjectData project, string path)
    {
        EditorDocument.ValidateProject(project);
        var data = NifProjectFormat.Export(project);
        if (data["interactions"]!.AsArray().Count == 0) throw new InvalidDataException("Add an NIF interaction before exporting.");
        path = Path.GetFullPath(path); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, data.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return path;
    }
    public static string? WritePackage(ProjectData project, string directory) => project.Changes.Elements.Values.Any(e => e.Properties.Kind == ElementKind.NativeInteraction)
        ? Write(project, Path.Combine(directory, NifProjectFormat.ProjectDirectory, $"ncwe_{project.Id:N}.json")) : null;
}
