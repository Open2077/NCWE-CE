// SPDX-License-Identifier: GPL-3.0-only
// Which lamps can light each cell of a grid: what the renderer's light grid (NCWE.Render/Lights/LightGrid.cs) lists.
// A lamp is listed in a cell unless it gives no light at all to any point of it, by the same sum the shader adds up
// (Lights/LampFunctions.cs), so a pixel that reads its cell's list gets the light it would get from every lamp:
// - Reach: the distance where the falloff, its window and the share that runs out to 0 leave nothing, often well short of the
//   lamp's radius; a capsule's is widened by its half-length.
// - Cone: a cell whose bounding sphere lies outside the lamp's cone is skipped (a capsule's cone starts anywhere on its axis, which
//   widens the sphere by the same half-length).
// - One list more for what lies outside the grid: the lamps that reach past it.
using System.Numerics;

namespace NCWE.Core;

public sealed class LampCells(int capacity)
{
    // CosOuter at or under -1: no cone. Cut: the falloff left at which the lamp gives nothing (0: none). Clamp: the most the falloff
    // can be (0: no limit). Near: 1 for the falloff 1 / (d^2 + 1), 0 for 1 / d^2. Limit: a reach the caller imposes (day light).
    public readonly record struct Lamp(Vector3 Position, float Radius, Vector3 Direction, float CosOuter, float HalfLength, float Cut, float Clamp, float Near, bool Linear, bool Lit, float Limit);

    private readonly List<(int Cell, int Count, int Lamp)> _runs = [];
    private int[] _counts = [];

    // Offset and count of each cell's list, two numbers a cell, x first, then y, z; then those of what is outside.
    public uint[] Cells { get; private set; } = [];
    public uint[] Indices { get; } = new uint[capacity];
    // Entries used in Indices, Lead included.
    public int Used { get; private set; }
    public int Busiest { get; private set; }

    // The first lead indices are left to the caller. False when the lists do not fit: nothing of them is usable then.
    public bool Build(ReadOnlySpan<Lamp> lamps, Vector3 corner, int side, float size, int lead)
    {
        int cells = side * side * side;
        if (_counts.Length != cells + 1) { _counts = new int[cells + 1]; Cells = new uint[(cells + 1) * 2]; }
        else Array.Clear(_counts);
        _runs.Clear();
        Vector3 end = corner + new Vector3(side * size);
        long used = lead;
        for (int i = 0; i < lamps.Length; i++)
        {
            var lamp = lamps[i];
            float reach = Math.Min(Reach(lamp), lamp.Limit) + lamp.HalfLength;
            if (!lamp.Lit || reach <= lamp.HalfLength) continue;
            // Rounding, here and in the shader, never drops a lamp.
            reach += .01f + reach * 1e-4f;
            Vector3 low = lamp.Position - new Vector3(reach), high = lamp.Position + new Vector3(reach);
            if (low.X < corner.X || low.Y < corner.Y || low.Z < corner.Z || high.X > end.X || high.Y > end.Y || high.Z > end.Z) Add(cells, 1, i);
            int y0 = First(low.Y, corner.Y), y1 = Last(high.Y, corner.Y), z0 = First(low.Z, corner.Z), z1 = Last(high.Z, corner.Z);
            bool cone = lamp.CosOuter > -1;
            float sin = cone ? MathF.Sqrt(Math.Max(0, 1 - lamp.CosOuter * lamp.CosOuter)) : 0, around = size * .8660254f + lamp.HalfLength + .02f;
            for (int z = z0; z <= z1; z++)
            {
                float dz = Away(lamp.Position.Z, corner.Z + z * size), left = reach * reach - dz * dz;
                for (int y = y0; y <= y1; y++)
                {
                    float dy = Away(lamp.Position.Y, corner.Y + y * size), rest = left - dy * dy;
                    if (rest <= 0) continue;
                    float half = MathF.Sqrt(rest);
                    int x0 = First(lamp.Position.X - half, corner.X), x1 = Last(lamp.Position.X + half, corner.X), row = (z * side + y) * side;
                    if (x1 < x0) continue;
                    if (!cone) { Add(row + x0, x1 - x0 + 1, i); continue; }
                    int from = -1;
                    for (int x = x0; x <= x1; x++)
                    {
                        Vector3 to = corner + new Vector3(x + .5f, y + .5f, z + .5f) * size - lamp.Position;
                        float along = Vector3.Dot(to, lamp.Direction), aside = MathF.Sqrt(Math.Max(0, to.LengthSquared() - along * along));
                        bool lit = lamp.CosOuter * aside - along * sin <= around;
                        if (lit && from < 0) from = x;
                        if (!lit && from >= 0) { Add(row + from, x - from, i); from = -1; }
                    }
                    if (from >= 0) Add(row + from, x1 - from + 1, i);
                }
            }
            if (used > capacity) { Used = lead; return false; }
        }
        int at = lead; Busiest = 0;
        for (int cell = 0; cell <= cells; cell++)
        {
            Cells[cell * 2] = (uint)at; Cells[cell * 2 + 1] = 0;
            at += _counts[cell]; Busiest = Math.Max(Busiest, _counts[cell]);
        }
        foreach (var (first, count, lamp) in _runs)
            for (int cell = first; cell < first + count; cell++) Indices[Cells[cell * 2] + Cells[cell * 2 + 1]++] = (uint)lamp;
        Used = at;
        return true;

        int First(float from, float edge) => (int)Math.Clamp(MathF.Floor((from - edge) / size), 0, side);
        int Last(float to, float edge) => (int)Math.Clamp(MathF.Floor((to - edge) / size), -1, side - 1);
        float Away(float p, float edge) => Math.Max(Math.Max(edge - p, p - (edge + size)), 0);
        void Add(int first, int count, int lamp)
        {
            _runs.Add((first, count, lamp)); used += count;
            for (int cell = first; cell < first + count; cell++) _counts[cell]++;
        }
    }

    // The distance from which the lamp's falloff is 0, its half-length apart.
    public static float Reach(in Lamp lamp)
    {
        if (lamp.Cut <= 0 || lamp.Radius <= 0) return Math.Max(0, lamp.Radius);
        if (lamp.Clamp > 0 && lamp.Clamp <= lamp.Cut) return 0;
        float near = 0, far = lamp.Radius;
        for (int i = 0; i < 20; i++)
        {
            float d = (near + far) * .5f;
            if (Falloff(lamp, d * d) > lamp.Cut) near = d; else far = d;
        }
        return far;
    }

    // LampTo's falloff at a squared distance, before its share is cut.
    public static float Falloff(in Lamp lamp, float d2)
    {
        float x = d2 / (lamp.Radius * lamp.Radius), w = Math.Clamp(1 - x * x, 0, 1);
        float att = lamp.Linear ? 1 - Math.Clamp(MathF.Sqrt(x), 0, 1) : w * w / (lamp.Near > 0 ? d2 + 1 : Math.Max(d2, 1e-4f));
        return lamp.Clamp > 0 ? Math.Min(att, lamp.Clamp) : att;
    }
}
