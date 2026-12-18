// SPDX-License-Identifier: GPL-3.0-only
// Block-compressed texture decoding for the multilayer bake.
// GameArchiveIndex.DecodePixels hands BC1, BC2, BC3, BC5 and BC7 data to
// WolvenKit.Common's CP77.Common.Image.BlockCompression.DecodeBC. The WolvenKit builds on this
// machine (9.1.0, the 9.1.1 fork Studio ships, 10.0.0-beta.2) decode BC4 only there and answer false
// for every other format, so each layer colour texture of a multilayer template threw "Block
// decompression failed" and the layer was baked without its colour. DecodePixels hands
// its data here: the same result layout (RGBA8, alpha 255), decoded by BCnEncoder, which Studio
// already ships for its own texture reader.
using System;
using System.IO;
using BCnEncoder.Decoder;
using BCnEncoder.Shared;
using WolvenKit.Common.DDS;
using NCWE.Core;

namespace NCWE.Formats;

public static class BlockDecode
{
	public static byte[] DecodePixels(DXGI_FORMAT format, int w, int h, byte[] data)
	{
		var rgba = new byte[w * h * 4];
		CompressionFormat? block = BlockFormat(format);
		if (block.HasValue)
		{
			ColorRgba32[] pixels = new BcDecoder().DecodeRaw(new MemoryStream(data), w, h, block.Value);
			bool grey = block.Value == CompressionFormat.Bc4;
			bool twoChannels = block.Value == CompressionFormat.Bc5;
			int count = Math.Min(pixels.Length, w * h);
			for (int i = 0; i < count; i++)
			{
				ColorRgba32 p = pixels[i];
				rgba[i * 4] = p.r;
				rgba[i * 4 + 1] = grey ? p.r : p.g;
				rgba[i * 4 + 2] = grey ? p.r : twoChannels ? (byte)0 : p.b;
				rgba[i * 4 + 3] = byte.MaxValue;
			}
			return rgba;
		}
		if (format == DXGI_FORMAT.DXGI_FORMAT_R8_UNORM)
		{
			for (int i = 0; i < w * h; i++)
			{
				rgba[i * 4] = rgba[i * 4 + 1] = rgba[i * 4 + 2] = data[i];
				rgba[i * 4 + 3] = byte.MaxValue;
			}
		}
		else if (format == DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM || format == DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM_SRGB)
		{
			for (int i = 0; i < w * h; i++)
			{
				rgba[i * 4] = data[i * 4 + 2];
				rgba[i * 4 + 1] = data[i * 4 + 1];
				rgba[i * 4 + 2] = data[i * 4];
				rgba[i * 4 + 3] = data[i * 4 + 3];
			}
		}
		else
		{
			data.AsSpan(0, rgba.Length).CopyTo(rgba);
		}
		return rgba;
	}

	private static CompressionFormat? BlockFormat(DXGI_FORMAT format)
	{
		switch (format)
		{
			case DXGI_FORMAT.DXGI_FORMAT_BC1_TYPELESS:
			case DXGI_FORMAT.DXGI_FORMAT_BC1_UNORM:
			case DXGI_FORMAT.DXGI_FORMAT_BC1_UNORM_SRGB:
				return CompressionFormat.Bc1;
			case DXGI_FORMAT.DXGI_FORMAT_BC2_TYPELESS:
			case DXGI_FORMAT.DXGI_FORMAT_BC2_UNORM:
			case DXGI_FORMAT.DXGI_FORMAT_BC2_UNORM_SRGB:
				return CompressionFormat.Bc2;
			case DXGI_FORMAT.DXGI_FORMAT_BC3_TYPELESS:
			case DXGI_FORMAT.DXGI_FORMAT_BC3_UNORM:
			case DXGI_FORMAT.DXGI_FORMAT_BC3_UNORM_SRGB:
				return CompressionFormat.Bc3;
			case DXGI_FORMAT.DXGI_FORMAT_BC4_TYPELESS:
			case DXGI_FORMAT.DXGI_FORMAT_BC4_UNORM:
			case DXGI_FORMAT.DXGI_FORMAT_BC4_SNORM:
				return CompressionFormat.Bc4;
			case DXGI_FORMAT.DXGI_FORMAT_BC5_TYPELESS:
			case DXGI_FORMAT.DXGI_FORMAT_BC5_UNORM:
			case DXGI_FORMAT.DXGI_FORMAT_BC5_SNORM:
				return CompressionFormat.Bc5;
			case DXGI_FORMAT.DXGI_FORMAT_BC7_TYPELESS:
			case DXGI_FORMAT.DXGI_FORMAT_BC7_UNORM:
			case DXGI_FORMAT.DXGI_FORMAT_BC7_UNORM_SRGB:
				return CompressionFormat.Bc7;
			default:
				return null;
		}
	}
}
