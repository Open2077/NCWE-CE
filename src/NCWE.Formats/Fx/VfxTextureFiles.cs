// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Core;
using NCWE.Formats.CustomMeshes;

namespace NCWE.Formats.Fx;

// Pictures of the user's effects (PNG files of the VFX library) as the renderer takes a texture:
// RGBA with every mip level, rows bottom first like the game's own textures.
public static class VfxTextureFiles
{
    public static TextureData Load(string file, int maximumSize)
    {
        var image = TextureFiles.Load(file);
        if (maximumSize > 0 && Math.Max(image.Width, image.Height) > maximumSize) image = TextureFiles.Shrink(image, maximumSize);
        image = TextureFiles.FlipRows(image);
        var levels = new List<byte[]> { image.Pixels }; var pitches = new List<int> { image.Width * 4 };
        int w = image.Width, h = image.Height; var pixels = image.Pixels;
        while (w > 1 || h > 1)
        {
            int nw = Math.Max(1, w / 2), nh = Math.Max(1, h / 2);
            var next = new byte[nw * nh * 4];
            for (int y = 0; y < nh; y++)
                for (int x = 0; x < nw; x++)
                    for (int c = 0; c < 4; c++)
                    {
                        int sum = 0, n = 0;
                        for (int dy = 0; dy < 2; dy++) for (int dx = 0; dx < 2; dx++)
                        {
                            int sx = Math.Min(w - 1, x * 2 + dx), sy = Math.Min(h - 1, y * 2 + dy);
                            sum += pixels[(sy * w + sx) * 4 + c]; n++;
                        }
                        next[(y * nw + x) * 4 + c] = (byte)(sum / n);
                    }
            levels.Add(next); pitches.Add(nw * 4);
            w = nw; h = nh; pixels = next;
        }
        return new TextureData(image.Width, image.Height, TextureEncoding.Rgba8, false, [.. levels], [.. pitches]);
    }

    // Any picture TextureFiles reads (PNG, JPG, TGA...) as PNG bytes for the library.
    public static byte[] ToPng(string file)
    {
        var image = TextureFiles.Load(file);
        var temp = Path.Combine(Path.GetTempPath(), "ncwe-vfx-" + Guid.NewGuid().ToString("N") + ".png");
        try { TextureFiles.SavePng(image, temp); return File.ReadAllBytes(temp); }
        finally { try { File.Delete(temp); } catch (IOException) { } }
    }
}
