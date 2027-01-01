// SPDX-License-Identifier: GPL-3.0-only
// What the game says of each light node (channels, shadows, units, shapes), as LightNodeFeed reads it, keyed by the
// light's game position: the renderer looks each preview light up here.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using Vector3 = System.Numerics.Vector3;

namespace NCWE.Core;

public static class LightNodeState
{
	// The unit of the lights the emissive surfaces stand in for (EmissiveLights).
	public const string DirectUnit = "LU_Direct";

	// A light node's key: its game position to the centimetre.
	public static (long, long, long) Key(Vector3 game)
	{
		return ((long)MathF.Round(game.X * 100f), (long)MathF.Round(game.Y * 100f), (long)MathF.Round(game.Z * 100f));
	}

	// What the game says of a light, beyond what Studio reads.
	public sealed record LightNode(uint Channels, bool Shadows, bool StaticShadowsOnly, float ShadowFadeDistance, float ShadowFadeRange, float ScaleVolFog, float SourceRadius, string AreaShape, string Unit, float Intensity, float EV, float CapsuleLength,
		float Temperature, System.Numerics.Vector3 Color, string EnvColorGroup,
		string Type, string Attenuation, bool SceneDiffuse, float SceneSpecularScale, Vector3 AxisView, string ShadowSoftnessMode, bool AreaTwoSided,
		float FlickerStrength, float FlickerPeriod, float InnerAngle = 0f, float OuterAngle = 180f, Vector3 ForwardView = default, bool ClampAttenuation = false, bool SpotCapsule = false,
		float AutoHideDistance = -1f, float ScaleGI = 100f, float Softness = 0f, float RoughnessBias = 0f);

	// Bumped whenever a light node is read, registered or a project light rebuilt: the GI's lamp list
	// (GlobalIllumination.cs) reads each light's scaleGI again only then.
	public static long _version;

	public static long Version => Interlocked.Read(ref _version);

	public static readonly ConcurrentDictionary<(long, long, long), LightNode> Lights = new();

	// D3 hook R3: the project's own lights, from their ElementProperties (LightStore.Effective,
	// the "lp1:" carrier included), keyed like the game lights. Rebuilt by FogFeed.Update when the
	// document's revision or a light draft changes. AtView answers them first, so shapes, units,
	// falloff, flicker, fog, channels and shadows draw a project light like a game light.
	public static Dictionary<(long, long, long), LightNode> _project = new();

	// The game archive index of the last FogFeed pass, for ReadNode's own reads.
	public static object? Index { get; set; }

	// The game folder of that index (GameArchiveIndex.GameDirectory).
	public static string? GameDirectory { get; set; }

	public static int Known => Lights.Count;

	// A light that is not a worldStaticLightNode (an advertisement's, AdLights.cs), keyed like one.
	public static void Register(Vector3 game, LightNode node)
	{
		Lights[Key(game)] = node;
		Interlocked.Increment(ref _version);
	}

	// The mask of the game light at this view-space position, or null when no light node matches.
	public static uint? ChannelAtView(Vector3 viewPosition)
	{
		var key = Key(Coordinates.ViewToGame(viewPosition));
		return _project.TryGetValue(key, out LightNode? own) ? own.Channels : Lights.TryGetValue(key, out LightNode? node) ? (node.Unit == DirectUnit ? null : node.Channels) : null;
	}

	// True when a project light stands at this view position (Assets mode: the game's lights are dropped).
	public static bool IsProject(Vector3 viewPosition) => _project.ContainsKey(Key(Coordinates.ViewToGame(viewPosition)));

	// The game light at this view-space position, or null when no light node matches.
	public static LightNode? AtView(Vector3 viewPosition)
	{
		var key = Key(Coordinates.ViewToGame(viewPosition));
		return _project.TryGetValue(key, out LightNode? own) ? own : Lights.TryGetValue(key, out LightNode? node) ? node : null;
	}
}
