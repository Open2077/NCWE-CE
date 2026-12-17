// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;

namespace NCWE.Studio.UvEditor;

// The UV editor's picture, drawn in memory (BGRA, premultiplied, as a WriteableBitmap takes it):
// thousands of UV edges cost a few milliseconds this way, where as many XAML shapes would take
// the interface down. Colours are straight RGBA 0..1, blended over what is there. A dense mesh is
// drawn by several threads at once, each in its own band of rows (Band): no pixel is written by two.
internal sealed class UvRaster
{
    public int Width { get; private set; }
    public int Height { get; private set; }
    public byte[] Pixels { get; private set; } = [];

    public void Resize(int width, int height)
    {
        width = Math.Max(1, width); height = Math.Max(1, height);
        if (width == Width && height == Height) return;
        Width = width; Height = height; Pixels = new byte[width * height * 4];
    }

    // The whole picture, or the rows [y0, y1).
    public Band All => new(this, 0, Height);
    public Band Rows(int y0, int y1) => new(this, Math.Max(0, y0), Math.Min(Height, y1));

    public void Clear(Vector4 color)
    {
        byte b = B(color.Z), g = B(color.Y), r = B(color.X);
        for (int i = 0; i < Pixels.Length; i += 4) { Pixels[i] = b; Pixels[i + 1] = g; Pixels[i + 2] = r; Pixels[i + 3] = 255; }
    }

    private static byte B(float v) => (byte)Math.Clamp((int)(v * 255 + .5f), 0, 255);

    // The background: each pixel's UV (pixel × scale + offset) sampled from a picture repeated over
    // UV space (or a checker), dimmed outside the 0..1 square.
    public void Background(Band band, Vector2 scale, Vector2 offset, SurfaceTexture? texture, bool checker, float dim)
    {
        var pixels = Pixels;
        for (int y = band.Y0; y < band.Y1; y++)
        {
            int row = y * Width * 4;
            float v = (y + .5f) * scale.Y + offset.Y, fy = v - MathF.Floor(v);
            bool insideV = v >= 0 && v < 1;
            for (int x = 0; x < Width; x++)
            {
                float u = (x + .5f) * scale.X + offset.X, fx = u - MathF.Floor(u);
                bool inside = insideV && u >= 0 && u < 1;
                float r, g, b;
                if (texture is { Width: > 0, Height: > 0 } t && !checker)
                {
                    int tx = Math.Clamp((int)(fx * t.Width), 0, t.Width - 1), ty = Math.Clamp((int)(fy * t.Height), 0, t.Height - 1);
                    int ti = (ty * t.Width + tx) * 4;
                    r = t.Rgba[ti] / 255f; g = t.Rgba[ti + 1] / 255f; b = t.Rgba[ti + 2] / 255f;
                }
                else if (checker)
                {
                    // Blender's UV grid: eight squares a side, a hue across the square.
                    bool odd = ((int)MathF.Floor(fx * 8) + (int)MathF.Floor(fy * 8)) % 2 == 0;
                    float shade = odd ? .82f : .55f;
                    r = shade * (.75f + .25f * fx); g = shade * (.8f + .2f * (1 - fy)); b = shade * (.75f + .25f * (1 - fx));
                }
                else { r = .12f; g = .13f; b = .15f; }
                float k = inside ? 255 : dim * 255;
                int i = row + x * 4;
                pixels[i] = (byte)(b * k); pixels[i + 1] = (byte)(g * k); pixels[i + 2] = (byte)(r * k); pixels[i + 3] = 255;
            }
        }
    }

    // A dot's pixels and their coverage, per radius (sixteenths of a pixel).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, (int X, int Y, float A)[]> Stamps = new();

    private static (int X, int Y, float A)[] Stamp(float radius) => Stamps.GetOrAdd((int)MathF.Round(radius * 16), key =>
    {
        float rr = key / 16f; int r = (int)MathF.Ceiling(rr);
        var pixels = new List<(int, int, float)>();
        for (int y = -r; y <= r; y++)
            for (int x = -r; x <= r; x++)
            {
                float d = MathF.Sqrt(x * x + y * y);
                if (d <= rr + .5f) pixels.Add((x, y, Math.Clamp(rr + .5f - d, 0, 1)));
            }
        return [.. pixels];
    });

    // Drawing restricted to rows [Y0, Y1) of the picture.
    public readonly struct Band(UvRaster raster, int y0, int y1)
    {
        public readonly int Y0 = y0, Y1 = y1;
        private readonly byte[] _pixels = raster.Pixels;
        private readonly int _width = raster.Width;

        private void Blend(int x, int y, Vector4 c)
        {
            if ((uint)x >= (uint)_width || y < Y0 || y >= Y1) return;
            int i = (y * _width + x) * 4; float a = c.W, k = 1 - a;
            _pixels[i] = (byte)(_pixels[i] * k + c.Z * 255 * a);
            _pixels[i + 1] = (byte)(_pixels[i + 1] * k + c.Y * 255 * a);
            _pixels[i + 2] = (byte)(_pixels[i + 2] * k + c.X * 255 * a);
        }

        // A line of one pixel (Xiaolin Wu's, antialiased).
        public void Line(Vector2 a, Vector2 b, Vector4 color)
        {
            if (!float.IsFinite(a.X + a.Y + b.X + b.Y)) return;
            // Outside the band altogether: nothing.
            if (MathF.Max(a.Y, b.Y) < Y0 - 1 || MathF.Min(a.Y, b.Y) > Y1 + 1 || MathF.Max(a.X, b.X) < -1 || MathF.Min(a.X, b.X) > _width + 1) return;
            if (!Clip(ref a, ref b)) return;
            bool steep = MathF.Abs(b.Y - a.Y) > MathF.Abs(b.X - a.X);
            if (steep) { a = new(a.Y, a.X); b = new(b.Y, b.X); }
            if (a.X > b.X) (a, b) = (b, a);
            float dx = b.X - a.X, dy = b.Y - a.Y, gradient = dx < 1e-6f ? 1 : dy / dx;
            int x0 = (int)MathF.Round(a.X), x1 = (int)MathF.Round(b.X);
            // A steep line walks rows: only those of the band.
            if (steep) { x0 = Math.Max(x0, Y0 - 1); x1 = Math.Min(x1, Y1); }
            float y = a.Y + gradient * (x0 - a.X);
            for (int x = x0; x <= x1; x++)
            {
                int iy = (int)MathF.Floor(y); float f = y - iy;
                if (steep) { Blend(iy, x, color with { W = color.W * (1 - f) }); Blend(iy + 1, x, color with { W = color.W * f }); }
                else { Blend(x, iy, color with { W = color.W * (1 - f) }); Blend(x, iy + 1, color with { W = color.W * f }); }
                y += gradient;
            }
        }

        public void ThickLine(Vector2 a, Vector2 b, Vector4 color, float width)
        {
            var d = b - a; float l = d.Length();
            if (l < 1e-6f) { Dot(a, width / 2, color); return; }
            var n = new Vector2(-d.Y, d.X) / l;
            int steps = Math.Max(1, (int)MathF.Ceiling(width));
            for (int i = 0; i < steps; i++) { float o = (i - (steps - 1) / 2f); Line(a + n * o, b + n * o, color); }
        }

        // Cohen-Sutherland against the band with a margin.
        private bool Clip(ref Vector2 a, ref Vector2 b)
        {
            float minX = -2, minY = Y0 - 2, maxX = _width + 2, maxY = Y1 + 2;
            int Code(Vector2 p) => (p.X < minX ? 1 : p.X > maxX ? 2 : 0) | (p.Y < minY ? 4 : p.Y > maxY ? 8 : 0);
            int ca = Code(a), cb = Code(b);
            for (int i = 0; i < 8; i++)
            {
                if ((ca | cb) == 0) return true;
                if ((ca & cb) != 0) return false;
                int c = ca != 0 ? ca : cb; Vector2 p;
                if ((c & 8) != 0) p = new(a.X + (b.X - a.X) * (maxY - a.Y) / (b.Y - a.Y), maxY);
                else if ((c & 4) != 0) p = new(a.X + (b.X - a.X) * (minY - a.Y) / (b.Y - a.Y), minY);
                else if ((c & 2) != 0) p = new(maxX, a.Y + (b.Y - a.Y) * (maxX - a.X) / (b.X - a.X));
                else p = new(minX, a.Y + (b.Y - a.Y) * (minX - a.X) / (b.X - a.X));
                if (c == ca) { a = p; ca = Code(a); } else { b = p; cb = Code(b); }
            }
            return false;
        }

        // A round dot, from a stamp of its pixels' coverage worked out once per radius (a dense mesh
        // draws hundreds of thousands).
        public void Dot(Vector2 p, float radius, Vector4 color)
        {
            int r = (int)MathF.Ceiling(radius), cx = (int)MathF.Round(p.X), cy = (int)MathF.Round(p.Y);
            if (cy + r < Y0 || cy - r >= Y1 || cx + r < 0 || cx - r >= _width) return;
            foreach (var (x, y, a) in Stamp(radius)) Blend(cx + x, cy + y, color with { W = color.W * a });
        }

        // A filled triangle (scanlines).
        public void Triangle(Vector2 a, Vector2 b, Vector2 c, Vector4 color)
        {
            if (!float.IsFinite(a.X + a.Y + b.X + b.Y + c.X + c.Y)) return;
            int minY = Math.Max(Y0, (int)MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y)))), maxY = Math.Min(Y1 - 1, (int)MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))));
            if (minY > maxY || MathF.Max(a.X, MathF.Max(b.X, c.X)) < 0 || MathF.Min(a.X, MathF.Min(b.X, c.X)) > _width) return;
            Span<float> xs = stackalloc float[3];
            for (int y = minY; y <= maxY; y++)
            {
                float py = y + .5f; int n = 0;
                static void Edge(Vector2 p, Vector2 q, float py, Span<float> list, ref int count)
                {
                    if ((p.Y <= py && q.Y > py) || (q.Y <= py && p.Y > py)) list[count++] = p.X + (py - p.Y) / (q.Y - p.Y) * (q.X - p.X);
                }
                Edge(a, b, py, xs, ref n); Edge(b, c, py, xs, ref n); Edge(c, a, py, xs, ref n);
                if (n < 2) continue;
                float x0 = MathF.Min(xs[0], xs[1]), x1 = MathF.Max(xs[0], xs[1]);
                for (int x = Math.Max(0, (int)MathF.Ceiling(x0 - .5f)); x <= Math.Min(_width - 1, (int)MathF.Floor(x1 - .5f)); x++) Blend(x, y, color);
            }
        }

        public void Rectangle(Vector2 a, Vector2 b, Vector4 line, Vector4 fill)
        {
            var min = Vector2.Min(a, b); var max = Vector2.Max(a, b);
            for (int y = Math.Max(Y0, (int)min.Y); y <= Math.Min(Y1 - 1, (int)max.Y); y++)
                for (int x = Math.Max(0, (int)min.X); x <= Math.Min(_width - 1, (int)max.X); x++) Blend(x, y, fill);
            Line(min, new(max.X, min.Y), line); Line(new(max.X, min.Y), max, line); Line(max, new(min.X, max.Y), line); Line(new(min.X, max.Y), min, line);
        }
    }
}
