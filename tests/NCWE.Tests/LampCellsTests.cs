// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;

// The light grid's lists (LampCells): every lamp that lights a point is in the list of its cell.
static class LampCellsTests
{
    public static void Run(Action<bool, string> check)
    {
        var random = new Random(77);
        float R(float a, float b) => a + (b - a) * random.NextSingle();
        Vector3 P(float a) => new(R(-a, a), R(-a, a), R(-a, a));
        const int side = 24; const float size = 2.5f; var corner = new Vector3(-31, -28, -30.5f);
        var lamps = new LampCells.Lamp[200]; var axes = new Vector3[lamps.Length]; var inner = new float[lamps.Length];
        for (int i = 0; i < lamps.Length; i++)
        {
            var direction = Vector3.Normalize(P(1) + new Vector3(1e-3f));
            float half = i % 3 == 0 ? R(.1f, 2) : 0, outer = i % 2 == 0 ? MathF.Cos(R(5, 175) * MathF.PI / 180) : -1;
            axes[i] = Vector3.Normalize(P(1) + new Vector3(1e-3f)) * half; inner[i] = Math.Min(1, outer + R(.001f, .5f));
            lamps[i] = new(P(38), R(1, 25), direction, outer, half, i % 5 == 0 ? 0 : MathF.Pow(10, R(-4, -.5f)), i % 4 == 0 ? 18 : 0, i % 7 == 0 ? 1 : 0, i % 11 == 0, i % 13 != 0, float.MaxValue);
        }
        var cells = new LampCells(1 << 20);
        check(cells.Build(lamps, corner, side, size, 256) && cells.Used > 256 && cells.Busiest > 0, $"Light grid: built ({cells.Used - 256} entries, busiest {cells.Busiest})");

        int missed = 0, lit = 0, listed = 0, sphere = 0, outside = 0, points = 0;
        for (int n = 0; n < 200_000; n++)
        {
            Vector3 p = P(42); int x = (int)MathF.Floor((p.X - corner.X) / size), y = (int)MathF.Floor((p.Y - corner.Y) / size), z = (int)MathF.Floor((p.Z - corner.Z) / size);
            bool within = x >= 0 && y >= 0 && z >= 0 && x < side && y < side && z < side; int cell = within ? (z * side + y) * side + x : side * side * side;
            var list = cells.Indices.AsSpan((int)cells.Cells[cell * 2], (int)cells.Cells[cell * 2 + 1]);
            if (within) { points++; listed += list.Length; } else outside++;
            for (int i = 0; i < lamps.Length; i++)
            {
                if (within && Vector3.Distance(p, lamps[i].Position) < lamps[i].Radius + lamps[i].HalfLength + size) sphere++;
                if (!lamps[i].Lit || Light(lamps[i], axes[i], inner[i], p) <= 0) continue;
                lit++; if (list.IndexOf((uint)i) < 0) missed++;
            }
        }
        check(missed == 0 && lit > 100_000 && outside > 10_000, $"Light grid: no lamp that lights a point is missing from its cell ({missed} of {lit}, {outside} points outside)");
        check(listed < sphere * .6f, $"Light grid: far fewer lamps than by their radius alone ({listed / (float)points:0.0} a point, {sphere / (float)points:0.0})");

        bool ordered = true;
        for (int cell = 0; cell <= side * side * side; cell++)
            for (uint k = 1; k < cells.Cells[cell * 2 + 1]; k++) ordered &= cells.Indices[cells.Cells[cell * 2] + k] > cells.Indices[cells.Cells[cell * 2] + k - 1];
        check(ordered, "Light grid: a cell's lamps once each, in their order");
        check(!new LampCells(1000).Build(lamps, corner, side, size, 256) && cells.Build([], corner, side, size, 256) && cells.Used == 256 && cells.Busiest == 0, "Light grid: lists that do not fit are refused, no lamps make empty ones");
        var far = lamps[1] with { Cut = .01f, Clamp = 0, Near = 0, Linear = false, Radius = 30 };
        float reach = LampCells.Reach(far);
        check(reach < 10.2f && reach > 9 && LampCells.Falloff(far, reach * reach) <= .01f && LampCells.Reach(far with { Cut = 0 }) == 30 && LampCells.Reach(far with { Clamp = .005f }) == 0, $"Light grid: a weak lamp ends before its radius ({reach:0.00} m of 30)");
    }

    // LampTo of NCWE.Render/Lights/LampFunctions.cs, flicker apart.
    private static float Light(in LampCells.Lamp l, Vector3 h, float inner, Vector3 p)
    {
        Vector3 to = l.Position - p, a = to - h, b = to + h; bool capsule = h.LengthSquared() > 1e-8f;
        if (to.LengthSquared() - h.LengthSquared() >= l.Radius * l.Radius) return 0;
        float d2 = capsule ? (Vector3.Dot(a, b) + Math.Max(a.Length(), 1e-4f) * Math.Max(b.Length(), 1e-4f)) * .5f : to.LengthSquared();
        float att = LampCells.Falloff(l, d2);
        if (att < 2 * l.Cut) att = Math.Clamp(att - l.Cut, 0, 1) * 2;
        if (l.CosOuter <= -1 || att <= 0) return att;
        Vector3 c = capsule ? a + 2 * h * Math.Clamp(-Vector3.Dot(a, h) / (2 * h.LengthSquared()), 0, 1) : to;
        return att * Math.Clamp((Vector3.Dot(-c, l.Direction) / Math.Max(c.Length(), 1e-4f) - l.CosOuter) / Math.Max(inner - l.CosOuter, 1e-3f), 0, 1);
    }
}
