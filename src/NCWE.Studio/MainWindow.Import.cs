// SPDX-License-Identifier: GPL-3.0-only
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using NCWE.Core.Import;
using NCWE.Formats.Import;

namespace NCWE.Studio;

// File > Import: another tool's world brought into the project (StudioSession.Import): a World
// Builder group, project or export, an AMM preset, an ArchiveXL mod or its folder. The report says
// what was added, what was changed of the game, and what was left out and why.
public sealed partial class MainWindow
{
    private async void OnImportWorldBuilder(object sender, RoutedEventArgs e)
    {
        if (await PickFile(PickerLocationId.DocumentsLibrary, [".json"]) is { } file) await ImportWorld(file);
    }

    private async void OnImportMod(object sender, RoutedEventArgs e)
    {
        if (await PickFile(PickerLocationId.Downloads, [.. WorldImportFiles.Extensions.Where(x => x != ".json")]) is { } file) await ImportWorld(file);
    }

    private async void OnImportFolder(object sender, RoutedEventArgs e)
    {
        if (await PickFolder(PickerLocationId.ComputerFolder) is { } folder) await ImportWorld(folder);
    }

    internal async Task<ImportReport?> ImportWorld(string path, bool report = true)
    {
        if (Session is not { } s) return null;
        var result = await s.ImportWorldAsync(path);
        UpdateProjectPanel(); _entitiesDirty = true;
        if (result is null || !report) return result;
        await new ContentDialog
        {
            XamlRoot = Root.XamlRoot, Title = Loc.F("Import: {0}", result.Name),
            Content = new ScrollViewer { MaxHeight = 460, Content = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Text = ImportText(result) } },
            CloseButtonText = Loc.T("OK")
        }.ShowAsync();
        return result;
    }

    internal static string ImportText(ImportReport r)
    {
        var text = new StringBuilder();
        text.AppendLine(Loc.F("Read as: {0}", Loc.T(r.Format)));
        if (r.Empty) text.AppendLine().AppendLine(Loc.T("Nothing was imported."));
        else
        {
            text.AppendLine().AppendLine(Loc.F("{0} object(s) added, in the folder \"{1}\" of the outliner (one undo step):", r.Added, r.Name));
            if (r.Meshes > 0) text.AppendLine("• " + Loc.F("{0} mesh(es)", r.Meshes));
            if (r.Entities > 0) text.AppendLine("• " + Loc.F("{0} entity(ies)", r.Entities));
            if (r.Lights > 0) text.AppendLine("• " + Loc.F("{0} light(s)", r.Lights));
            if (r.Decals > 0) text.AppendLine("• " + Loc.F("{0} decal(s)", r.Decals));
            if (r.Effects > 0) text.AppendLine("• " + Loc.F("{0} effect(s) and particle system(s)", r.Effects));
            if (r.Collisions > 0) text.AppendLine("• " + Loc.F("{0} collision(s)", r.Collisions));
            if (r.Occluders > 0) text.AppendLine("• " + Loc.F("{0} occluder(s)", r.Occluders));
            if (r.Deleted + r.Moved > 0) text.AppendLine().AppendLine(Loc.F("Game nodes changed as the mod's ArchiveXL file does: {0} deleted, {1} moved.", r.Deleted, r.Moved));
        }
        if (r.LeftOut > 0)
        {
            text.AppendLine().AppendLine(Loc.F("{0} object(s) left out: they use files the game does not have (the mod's own, or another mod's).", r.LeftOut));
            foreach (var (resource, count) in r.MissingResources.OrderByDescending(m => m.Value).Take(12)) text.AppendLine($"• {count} × {resource}");
            if (r.MissingResources.Count > 12) text.AppendLine("• " + Loc.F("… and {0} more files", r.MissingResources.Count - 12));
        }
        if (r.EditsLeftOut > 0) text.AppendLine().AppendLine(Loc.F("{0} change(s) to game nodes left out (see the notes).", r.EditsLeftOut));
        if (r.Skipped.Count > 0)
        {
            text.AppendLine().AppendLine(Loc.T("Not imported (the editor has no object for them):"));
            foreach (var (kind, count) in r.Skipped) text.AppendLine($"• {count} × {Loc.T(kind)}");
        }
        if (r.Notes.Length > 0)
        {
            text.AppendLine().AppendLine(Loc.T("Notes:"));
            foreach (string note in r.Notes) text.AppendLine("• " + Loc.T(note));
        }
        return text.ToString().TrimEnd();
    }

    // What the readers of NCWE.Core and NCWE.Formats say (they write in English): named here so
    // that each has its translation, and said through Loc.T where it is shown. Never called.
    private static void ReaderTexts()
    {
        _ = Loc.T("World Builder export"); _ = Loc.T("World Builder project"); _ = Loc.T("World Builder group"); _ = Loc.T("World Builder object"); _ = Loc.T("AMM preset");
        _ = Loc.T("ArchiveXL file"); _ = Loc.T("ArchiveXL mod"); _ = Loc.T("sector file"); _ = Loc.T("mod archive (.zip)"); _ = Loc.T("WolvenKit project"); _ = Loc.T("mod folder");
        _ = Loc.T("Scattered groups are imported as they were saved: what they scatter is not made again.");
        _ = Loc.T("Rotating, cloth and dynamic meshes are imported as static meshes.");
        _ = Loc.T("Entities keep their template and appearance; the properties changed on them in World Builder (instance data) are not kept.");
        _ = Loc.T("Devices are imported as plain entities: their connections to other devices are not kept.");
        _ = Loc.T("Lights keep their kind, color, power, reach and cone; their flicker is not kept.");
        _ = Loc.T("Decals keep their material, size and opacity; mirrored ones are imported unmirrored.");
        _ = Loc.T("Sound emitters are not imported: in Studio a game sound is placed by copying one of the game's emitters.");
        _ = Loc.T("The export has variants (states a quest switches): their nodes are imported as plain objects.");
        _ = Loc.T("Scaled AMM props are imported as entities with their scale; an entity takes it only where its components do.");
        _ = Loc.T("The file adds sectors of its own; they are in an .archive that is not beside it under the same name (import that archive, or the mod's folder).");
        _ = Loc.T("The mod's sectors have variants (states a quest switches): their nodes are imported as plain objects.");
        _ = Loc.T("Meshes of other node kinds (destructible, rotating, cloth, proxies, plants) are imported as static meshes.");
        _ = Loc.T("alternatives of randomized groups"); _ = Loc.T("sound emitters"); _ = Loc.T("collision meshes without their shape"); _ = Loc.T("collision shapes of an unknown kind");
        _ = Loc.T("collision nodes without a shape"); _ = Loc.T("props without a template"); _ = Loc.T("sectors that replace a game sector whole"); _ = Loc.T("files that are not sectors");
        _ = Loc.T("sectors that could not be read"); _ = Loc.T("distant stand-ins of entities"); _ = Loc.T("bent meshes (road pieces, cables)"); _ = Loc.T("unknown objects"); _ = Loc.T("unknown nodes");
        _ = Loc.T("objects with values the editor refuses"); _ = Loc.T("objects with an invalid position"); _ = Loc.T("collision shapes whose cooked mesh is not the game's");
    }
}
