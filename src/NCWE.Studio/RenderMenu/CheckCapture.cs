// SPDX-License-Identifier: GPL-3.0-only
// A check of the render menu by capture, without the screen.
// With NCWE_MENU_OPEN set, the menu opens that popup at start (RenderMenu.ApplyAtStart). Once it is
// open, this renders the open popups and the toolbar with RenderTargetBitmap into raw BGRA files,
// %TEMP%\ncwe-menu-check-<name>.bgra (two int32, width and height, then the pixels). A window launched
// in the background cannot come to the front, and PrintWindow leaves out the XAML popups: this is the
// way to see the real popups while nobody is at the screen. Converted by menu/tools/live_check.py.
using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

internal static class CheckCapture
{
	public static async Task Run(UIElement anchor, string state)
	{
		try
		{
			int i = 0;
			foreach (Popup popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(anchor.XamlRoot))
			{
				if (popup.Child is FrameworkElement child)
				{
					await Save(child, $"{state}-{i++}");
				}
			}
			StudioLog.Info("menu", $"check capture: {i} popup(s) written to {Path.GetTempPath()}ncwe-menu-check-*.bgra");
		}
		catch (Exception ex)
		{
			StudioLog.Error("menu", "check capture failed", ex);
		}
	}

	private static async Task Save(UIElement element, string name)
	{
		var bitmap = new RenderTargetBitmap();
		await bitmap.RenderAsync(element);
		byte[] pixels = (await bitmap.GetPixelsAsync()).ToArray();
		string file = Path.Combine(Path.GetTempPath(), $"ncwe-menu-check-{name}.bgra");
		await using var stream = File.Create(file);
		stream.Write(BitConverter.GetBytes(bitmap.PixelWidth));
		stream.Write(BitConverter.GetBytes(bitmap.PixelHeight));
		stream.Write(pixels);
	}
}
