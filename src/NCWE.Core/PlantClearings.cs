// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Core;

// Plant clearings (ElementKind.PlantClearing): boxes whose game plants the export leaves out, one
// by one (the game groups plants, litter and debris in worldFoliageNode nodes with many stances
// each, and the editor cannot pick them). Like an interior zone, the element's scale is the box
// size in metres and its position the middle of its base. A box rather than a list of nodes, so
// the clearing still holds when a game update renumbers the sector.
public static class PlantClearings
{
    public const float MinSize = .2f, MaxSize = 2000;
    public static readonly Vector3 DefaultSize = new(4, 4, 3);

    // A clearing's box in game space, for quick tests of many points.
    public readonly record struct Box(Matrix4x4 Inverse, Vector3 Minimum, Vector3 Maximum)
    {
        // The unit cube lifted onto the origin (base at z = 0) maps to the element's box.
        public static Box Of(PlacementTransform transform)
        {
            var model = Matrix4x4.CreateTranslation(0, 0, .5f) * transform.GameMatrix;
            if (!Matrix4x4.Invert(model, out var inverse)) throw new InvalidDataException("A plant clearing needs a box of non-zero size.");
            var min = new Vector3(float.PositiveInfinity); var max = new Vector3(float.NegativeInfinity);
            for (int i = 0; i < 8; i++)
            {
                var corner = Vector3.Transform(new Vector3((i & 1) == 0 ? -.5f : .5f, (i & 2) == 0 ? -.5f : .5f, (i & 4) == 0 ? -.5f : .5f), model);
                min = Vector3.Min(min, corner); max = Vector3.Max(max, corner);
            }
            return new(inverse, min, max);
        }

        public bool Contains(Vector3 point)
        {
            if (point.X < Minimum.X || point.Y < Minimum.Y || point.Z < Minimum.Z || point.X > Maximum.X || point.Y > Maximum.Y || point.Z > Maximum.Z) return false;
            var local = Vector3.Transform(point, Inverse);
            return MathF.Abs(local.X) <= .5f && MathF.Abs(local.Y) <= .5f && MathF.Abs(local.Z) <= .5f;
        }
    }

    public static Box[] Boxes(ProjectData project) => [.. project.Changes.Elements.Values
        .Where(e => e.Properties.Kind == ElementKind.PlantClearing).OrderBy(e => e.Id, StringComparer.Ordinal).Select(e => Box.Of(e.Transform))];

    public static bool Contains(IReadOnlyList<Box> boxes, Vector3 point)
    {
        for (int i = 0; i < boxes.Count; i++) if (boxes[i].Contains(point)) return true;
        return false;
    }
}
