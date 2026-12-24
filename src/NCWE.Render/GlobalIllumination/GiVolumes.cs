// SPDX-License-Identifier: GPL-3.0-only
// The volumes that choose, per pixel, which of the game's nets of probes lights it (GiVolume.cs in NCWE.Core), as two
// buffers of the GI pass: t6 one entry a volume, in the order they decide, t7 their triangles.
using System;
using System.Numerics;
using System.Threading;
using NCWE.Core;
using Vortice.Direct3D11;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	// The reach of the probes themselves (GiFadeEnd), and a bound for the shader's loops.
	public const float GiVolumeReach = 150f;

	public const int MaxGiVolumes = 96, MaxGiVolumeTriangles = 12000;

	private static GiVolume[] _giVolumes = Array.Empty<GiVolume>();

	private static long _giVolumeVersion;

	public static int GlobalIlluminationVolumes => Volatile.Read(ref _giVolumes).Length;

	private ID3D11Buffer? _giVolumeBuffer, _giTriangleBuffer;

	private ID3D11ShaderResourceView? _giVolumeView, _giTriangleView;

	private long _giVolumeUploaded = -1;

	private int _giVolumeCount;

	// Any thread. In the order of GiVolume.Order.
	public static void SetGiVolumes(GiVolume[] ordered)
	{
		Volatile.Write(ref _giVolumes, ordered);
		Interlocked.Increment(ref _giVolumeVersion);
		Touch();
	}

	private long UpdateGiVolumes()
	{
		long version = Interlocked.Read(ref _giVolumeVersion);
		if (version == _giVolumeUploaded)
		{
			return version;
		}
		GiVolume[] volumes = Volatile.Read(ref _giVolumes);
		var heads = new Vector4[MaxGiVolumes * 2];
		var corners = new Vector4[MaxGiVolumeTriangles * 3];
		int count = 0, at = 0;
		foreach (GiVolume v in volumes)
		{
			if (count == MaxGiVolumes || at + v.Corners.Length > corners.Length)
			{
				break;
			}
			// (lowest corner, first triangle), (highest corner, triangles + 65536 x the net).
			int triangles = v.Corners.Length / 3;
			heads[count * 2] = new Vector4(v.Min, at / 3);
			heads[count * 2 + 1] = new Vector4(v.Max, triangles + 65536 * v.Net);
			foreach (Vector3 c in v.Corners)
			{
				corners[at++] = new Vector4(c, 0f);
			}
			count++;
		}
		ReleaseGiVolumes();
		long bytes = _giBufferBytes;
		_giVolumeBuffer = Structured(heads.AsSpan(0, Math.Max(count, 1) * 2).ToArray(), false, out _giVolumeView, out _);
		_giTriangleBuffer = Structured(corners.AsSpan(0, Math.Max(at, 3)).ToArray(), false, out _giTriangleView, out _);
		_giBufferBytes = bytes;
		_giVolumeCount = count;
		_giVolumeUploaded = version;
		return version;
	}

	private void ReleaseGiVolumes()
	{
		_giVolumeView?.Dispose();
		_giTriangleView?.Dispose();
		_giVolumeBuffer?.Dispose();
		_giTriangleBuffer?.Dispose();
		_giVolumeView = _giTriangleView = null;
		_giVolumeBuffer = _giTriangleBuffer = null;
		_giVolumeCount = 0;
		_giVolumeUploaded = -1;
	}
}
