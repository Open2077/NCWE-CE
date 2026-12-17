// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Core;

namespace NCWE.Studio.Session;

internal sealed partial class StudioSession
{
    public async Task<IReadOnlyList<string>?> CreateTextAsync(LetterTextOptions options, PlacementTransform origin)
    {
        try
        {
            if (Index is not { } index) throw new InvalidOperationException("Load the game archives first.");
            options = options.Validated();
            var document = Document;
            var glyphs = new Dictionary<char, LetterGlyph>();
            foreach (char c in options.Text.Append('A').Where(c => !char.IsWhiteSpace(c)).Distinct())
            {
                var path = LetterTextOptions.AssetPath(c)!;
                var resource = index.Find(WolvenKit.Common.FNV1A.FNV1A64HashAlgorithm.HashString(path)) ?? throw new InvalidDataException("Missing game letter: " + c);
                var mesh = await index.ReadMeshConcurrentAsync(resource.Hash);
                glyphs.Add(c, new(new MeshReference(resource.Hash, path, "default"), mesh.Bounds));
            }
            if (Document != document || Index != index) throw new InvalidOperationException("The project changed while preparing the text.");
            var placements = LetterText.Layout(options, glyphs, origin);
            IReadOnlyList<string>? ids = null;
            string name = options.Text.Replace('\n', ' ').Trim(); if (name.Length > 80) name = name[..80];
            if (!Apply(() => ids = Document.AddBatch(placements, [], [], Loc.T("Create 3D text"), name))) return null;
            SelectMany(ids!, recordHistory: false); OutlinerVersion++;
            Status = Loc.F("Created {0} letters in one group.", placements.Length);
            return ids;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException)
        { Error = ex.Message; return null; }
    }
}
