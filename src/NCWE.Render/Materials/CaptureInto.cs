// SPDX-License-Identifier: GPL-3.0-only
// Reading the scene texture back into a caller's buffer.
// Studio's Capture(sceneOnly) creates a staging texture and a new byte array on every call (about 1 MB at 512 px),
// which a preview that reads every frame turns into steady garbage. CaptureSceneInto keeps one staging texture per
// size and fills the caller's array, growing it only when the size grows. Same rows, same BGRA order as Capture.
using System;
using Vortice.Direct3D11;
using NCWE.Core;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	private ID3D11Texture2D? _captureStaging;
	private uint _captureWidth;
	private uint _captureHeight;
	private bool _captureIntoBroken;

	// Fills buffer with the scene texture's pixels (width x height x 4 bytes) and answers the size, or (0, 0) when
	// there is no frame or the read failed. buffer is replaced only when it is too small.
	public unsafe (int Width, int Height) CaptureSceneInto(ref byte[]? buffer)
	{
		if (_captureIntoBroken || _scene == null)
		{
			return (0, 0);
		}
		try
		{
			Texture2DDescription description = _scene.Description;
			if (_captureStaging == null || _captureWidth != description.Width || _captureHeight != description.Height)
			{
				_captureStaging?.Dispose();
				description.BindFlags = BindFlags.None;
				description.Usage = ResourceUsage.Staging;
				description.CPUAccessFlags = CpuAccessFlags.Read;
				description.MiscFlags = ResourceOptionFlags.None;
				_captureStaging = Device.CreateTexture2D(in description);
				_captureWidth = description.Width;
				_captureHeight = description.Height;
			}
			int width = (int)_captureWidth, height = (int)_captureHeight, row = width * 4;
			int size = checked(row * height);
			if (buffer == null || buffer.Length < size)
			{
				buffer = new byte[size];
			}
			Context.CopyResource(_captureStaging, _scene);
			MappedSubresource mapped = Context.Map(_captureStaging, 0u);
			try
			{
				fixed (byte* target = buffer)
				{
					for (int y = 0; y < height; y++)
					{
						Buffer.MemoryCopy((void*)(mapped.DataPointer + (nint)(y * mapped.RowPitch)), target + y * row, row, row);
					}
				}
			}
			finally
			{
				Context.Unmap(_captureStaging, 0u);
			}
			return (width, height);
		}
		catch (Exception ex)
		{
			_captureIntoBroken = true;
			StudioLog.Error("capture", "scene read-back into a reused buffer failed; callers fall back to Capture", ex);
			return (0, 0);
		}
	}
}
