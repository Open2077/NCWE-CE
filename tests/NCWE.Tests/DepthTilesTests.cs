// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;

// What the view skips because it is out of sight (DepthTiles): nothing that shows, whatever the step since the picture was taken.
static class DepthTilesTests
{
    private const int Width = 384, Height = 216;

    public static void Run(Action<bool, string> check)
    {
        var random = new Random(5);
        float R(float a, float b) => a + (b - a) * random.NextSingle();
        // Rooms of 6 m in a row of four by four, walls with door openings 1.2 m wide, a floor, a ceiling, and things in every room.
        var boxes = new List<InstanceBounds> { new(new(12, -.1f, 12), new(12.2f, .1f, 12.2f)), new(new(12, 3.1f, 12), new(12.2f, .1f, 12.2f)) };
        for (int line = 0; line <= 4; line++)
            for (int room = 0; room < 4; room++)
            {
                float a = room * 6, door = line is 0 or 4 ? 0 : 1.2f, left = door > 0 ? R(.5f, 4) : 6;
                void Wall(float from, float to, float low = 0) { if (to - from < .05f) return; float m = (from + to) / 2 + a, h = (to - from) / 2; boxes.Add(new(new(m, (3 + low) / 2, line * 6), new(h, (3 - low) / 2, .1f))); boxes.Add(new(new(line * 6, (3 + low) / 2, m), new(.1f, (3 - low) / 2, h))); }
                Wall(0, left); Wall(left + door, 6); if (door > 0) Wall(left, left + door, 2.2f);
            }
        int walls = boxes.Count;
        for (int i = 0; i < 500; i++) { Vector3 half = new(R(.03f, .5f), R(.03f, .6f), R(.03f, .5f)); boxes.Add(new(new(R(.3f, 23.7f), half.Y + R(0, 1.5f), R(.3f, 23.7f)), half)); }

        int hiddenAtRest = 0, unseenAtRest = 0, wrongAtRest = 0, wrongPixels = 0, pixels = 0, hiddenMoving = 0, restMoving = 0, looks = 0;
        for (int look = 0; look < 6; look++)
        {
            Vector3 eye = new(R(1, 5) + 6 * (look % 4), 1.7f, R(1, 5) + 6 * (look / 2)); float yaw = R(0, 6.28f);
            var frame = Frame(eye, yaw); var (seen, tiles) = Picture(boxes, frame, eye); looks++;
            var hidden = boxes.Select(b => tiles.Hides(b, eye)).ToArray();
            hiddenAtRest += hidden.Count(h => h); var shown = new HashSet<int>(seen); var view = new ViewFrustum(frame.ViewProjection); unseenAtRest += Enumerable.Range(0, boxes.Count).Count(i => !shown.Contains(i) && view.Intersects(boxes[i], frame.Origin));
            wrongAtRest += shown.Count(i => i >= 0 && hidden[i]);
            // A walk of 1 to 4.5 m a second with the picture three frames of a 30th old, turning meanwhile.
            foreach (float length in new[] { .1f, .2f, .3f, .45f })
            {
                float way = R(0, 6.28f); Vector3 now = eye + new Vector3(MathF.Cos(way), 0, MathF.Sin(way)) * length;
                if (boxes.Any(b => Inside(b, now))) continue;
                var moved = boxes.Select(b => tiles.Hides(b, now)).ToArray(); hiddenMoving += moved.Count(h => h); restMoving += hidden.Count(h => h);
                var (after, _) = Picture(boxes, Frame(now, yaw + R(-.1f, .1f)), now);
                pixels += after.Length; wrongPixels += after.Count(i => i >= 0 && moved[i]);
            }
        }
        check(wrongAtRest == 0, $"Out of sight: nothing that shows is skipped ({wrongAtRest} objects)");
        check(hiddenAtRest > unseenAtRest * .6f, $"Out of sight: most of what does not show is skipped ({hiddenAtRest / looks} of {unseenAtRest / looks} a view, {boxes.Count} objects)");
        check(wrongPixels <= pixels / 100_000, $"Out of sight: nor after steps of 10 to 45 cm ({wrongPixels} of {pixels} pixels)");
        check(hiddenMoving > restMoving * .4f, $"Out of sight: still many skipped after the step ({hiddenMoving / (float)restMoving:0%} of those at rest)");
        var (_, one) = Picture(boxes, Frame(new(3, 1.7f, 3), 0), new(3, 1.7f, 3));
        check(!one.Hides(new(new(3, 1, 3), new(.5f)), new(3, 1.7f, 3)) && !one.Hides(new(new(3, 1, 40), new(.5f)), new(3, 1.7f, 9)) && !new DepthTiles().Hides(boxes[0], default), "Out of sight: what is around the eye, outside the picture or without one is kept");
    }

    private static CameraFrame Frame(Vector3 eye, float yaw)
    {
        // Reversed depth, the origin away from the eye as the renderer may have it.
        Vector3 origin = eye - new Vector3(.3f, 0, -.2f), ahead = new(MathF.Sin(yaw), -.05f, MathF.Cos(yaw));
        float focal = 1.3f, aspect = Width / (float)Height, near = .05f, far = 2000;
        var projection = new Matrix4x4(focal / aspect, 0, 0, 0, 0, focal, 0, 0, 0, 0, near / (far - near), -1, 0, 0, near * far / (far - near), 0);
        return new(origin, Matrix4x4.CreateLookAt(eye - origin, eye - origin + ahead, Vector3.UnitY), projection);
    }

    private static (int[] Seen, DepthTiles Tiles) Picture(List<InstanceBounds> boxes, CameraFrame frame, Vector3 eye)
    {
        Matrix4x4.Invert(frame.ViewProjection, out var back); var seen = new int[Width * Height]; var depth = new float[Width * Height];
        Parallel.For(0, Height, y =>
        {
            for (int x = 0; x < Width; x++)
            {
                var far = Vector4.Transform(new Vector4((x + .5f) / Width * 2 - 1, 1 - (y + .5f) / Height * 2, .5f, 1), back);
                Vector3 way = Vector3.Normalize(new Vector3(far.X, far.Y, far.Z) / far.W + frame.Origin - eye), slope = Vector3.One / way; float best = float.MaxValue; int hit = -1;
                for (int i = 0; i < boxes.Count; i++)
                {
                    Vector3 a = (boxes[i].Center - boxes[i].Extents - eye) * slope, b = (boxes[i].Center + boxes[i].Extents - eye) * slope, lo = Vector3.Min(a, b), hi = Vector3.Max(a, b);
                    float enter = MathF.Max(lo.X, MathF.Max(lo.Y, lo.Z)), leave = MathF.Min(hi.X, MathF.Min(hi.Y, hi.Z));
                    if (enter <= leave && enter > 0 && enter < best) { best = enter; hit = i; }
                }
                seen[y * Width + x] = hit;
                if (hit < 0) continue;
                var clip = Vector4.Transform(new Vector4(eye + way * best - frame.Origin, 1), frame.ViewProjection); depth[y * Width + x] = clip.Z / clip.W;
            }
        });
        const int tile = 3; int w = (Width + tile - 1) / tile, h = (Height + tile - 1) / tile; var texels = new Vector2[w * h]; Array.Fill(texels, new(1, 0));
        for (int y = 0; y < Height; y++) for (int x = 0; x < Width; x++) { ref var t = ref texels[y / tile * w + x / tile]; float d = depth[y * Width + x]; t = new(Math.Min(t.X, d), Math.Max(t.Y, d)); }
        var tiles = new DepthTiles(); tiles.Load(texels, Width, Height, tile, frame, eye);
        return (seen, tiles);
    }

    private static bool Inside(InstanceBounds b, Vector3 p) { var d = Vector3.Abs(p - b.Center) - b.Extents; return d.X < .05f && d.Y < .05f && d.Z < .05f; }
}
