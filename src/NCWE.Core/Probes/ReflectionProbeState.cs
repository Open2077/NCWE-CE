// SPDX-License-Identifier: GPL-3.0-only
// The reflection probes chosen around the camera and their decoded cubes, as ReflectionProbeFeed reads them,
// for the renderer.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

namespace NCWE.Core;

public static class ReflectionProbeState
{
	public const int MaxProbes = 8;

	// ReflectionDimming: the node's reflectionDimming, 0 to 1, how far the GI's ratio dims this probe's reflection (ProbeDimming).
	// NoAmbient: ambientMode is eNO_AMBIENT_CONTRIBUTION (0). GlobalProbe: the node's globalProbe. SimpleFog: the node's
	// simpleFogColor times its alpha, and simpleFogDensity in w (the relight's fog by distance, ProbeGameRelight).
	// Edge: edgeScale per axis (EdgeScale is their mean). Ambient: ambientMode as an index of ReflectionProbeSettings.AmbientModes.
	// LightChannels: the node's lightChannels, the lamps that light its capture.
	public sealed record ProbeNode(string Data, bool BoxProjection, float EdgeScale, int Priority, Vector3 CaptureOffset, float SkyScale, bool HideSky, bool AllInShadow, ulong VolumeChannels, string Name, float ReflectionDimming,
		bool NoAmbient, bool GlobalProbe, Vector4 SimpleFog, Vector3 Edge, int Ambient, uint LightChannels);

	// FaceDepth: the .envprobe's six faceDepth floats, each face's farthest surface depth in metres (not used to decode).
	public sealed record ProbeData(byte[] Texels, float[] FaceDepth);

	// A probe kept for the GPU: its sector and node, what the node says, where it stands.
	public readonly record struct Chosen(ulong Sector, int Node, ProbeNode Probe, PlacementTransform Transform, Matrix4x4 InverseBoxView, float Distance);

	// Each probe's decoded cube, by .envprobe path (null: read and found unusable).
	public static readonly ConcurrentDictionary<string, ProbeData?> Data = new(StringComparer.OrdinalIgnoreCase);

	public static Chosen[] _chosen = Array.Empty<Chosen>();

	public static Chosen[] Current => Volatile.Read(ref _chosen);

	public static ProbeData? DataOf(string path) => Data.TryGetValue(path, out ProbeData? d) ? d : null;
}
