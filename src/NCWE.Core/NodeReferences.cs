// SPDX-License-Identifier: GPL-3.0-only
namespace NCWE.Core;

public static class NodeReferences
{
    public static string Validate(string reference)
    {
        if (reference.Length == 0) return reference;
        if (reference.Length > 250 || !reference.StartsWith("$/", StringComparison.Ordinal) || reference.Length == 2
            || reference.EndsWith('/') || reference.Contains("//") || reference.Split('/').Any(p => p is "." or "..")
            || reference[2..].Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '/' or '#')))
            throw new InvalidDataException("A NodeRef starts with $/ and uses letters, digits, /, #, _, - or . (250 characters maximum).");
        return reference;
    }

    // Keep the existing entity reference convention so old projects retain their identities.
    public static string Generated(Guid project, string id, string name)
    {
        string clean = System.Text.RegularExpressions.Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "_").Trim('_');
        if (id.StartsWith("e:", StringComparison.Ordinal) || id.StartsWith("a:", StringComparison.Ordinal)) id = id[2..];
        return $"$/mod/ncwe_{project:N}/#{(clean.Length == 0 ? "entity" : clean[..Math.Min(clean.Length, 40)])}_{id[..Math.Min(id.Length, 12)]}";
    }

    public static string Of(ProjectData project, string id)
    {
        if (project.Changes.Added.TryGetValue(id, out var mesh)) return mesh.NodeReference;
        if (!project.Changes.Elements.TryGetValue(id, out var element)) return "";
        if (element.ReplacesNativePopulation) return $"NodeRef.x{element.NativePopulationId:X}";
        return element.NodeReference.Length > 0 ? element.NodeReference
            : PopulationRules.IsPopulation(element.Properties.Kind) ? Generated(project.Id, id, "population")
            : element.Properties.Kind is ElementKind.Entity or ElementKind.Door ? Generated(project.Id, id, element.Name) : "";
    }

    public static void ValidateProject(ProjectData project)
    {
        var used = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string id in project.Changes.Added.Keys.Concat(project.Changes.Elements.Keys))
        {
            string reference = project.Changes.Elements.GetValueOrDefault(id)?.ReplacesNativePopulation == true
                ? PopulationRules.Reference(Of(project, id), true) : Validate(Of(project, id));
            if (reference.Length == 0) continue;
            if (!used.TryAdd(reference, id)) throw new InvalidDataException($"Duplicate NodeRef: {reference}");
        }
    }
}
