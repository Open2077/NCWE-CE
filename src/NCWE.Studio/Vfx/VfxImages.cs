// SPDX-License-Identifier: GPL-3.0-only
using System.Drawing;
using System.Drawing.Imaging;

namespace NCWE.Studio.Vfx;

// Frames of the VFX scene as picture files (library thumbnails, MCP screenshots).
internal static class VfxImages
{
    // pixels: BGRA rows top to bottom; maxWidth: scaled down to it (aspect kept).
    public static byte[] Png(byte[] pixels, int width, int height, int maxWidth)
    {
        using var bitmap = ToBitmap(pixels, width, height);
        float factor = Math.Min(1, maxWidth / (float)width);
        using var output = new Bitmap(Math.Max(1, (int)(width * factor)), Math.Max(1, (int)(height * factor)), PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(output))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.DrawImage(bitmap, 0, 0, output.Width, output.Height);
        }
        using var stream = new MemoryStream();
        output.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    private static Bitmap ToBitmap(byte[] pixels, int width, int height)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try { for (int row = 0; row < height; row++) System.Runtime.InteropServices.Marshal.Copy(pixels, row * width * 4, data.Scan0 + row * data.Stride, width * 4); }
        finally { bitmap.UnlockBits(data); }
        return bitmap;
    }
}
