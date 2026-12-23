// SPDX-License-Identifier: GPL-3.0-only
// Studio's own per-frame rebuilds, done only when their inputs changed.
// - Preview lights (StudioSession.UpdatePreviewLights, every frame): FogFeed.Update still runs first at each call;
//   then SkipLights answers true, and the light list Studio built last stays with the renderer,
//   while the document, the published sectors, a drag preview, a light draft, the game light nodes read, the
//   advertisement lights, a render setting, the game world switch and the camera to the metre are all the same
//   and no playing effect has lights (effect lights animate). The renderer's light stamps run at each drawn frame regardless.
//   When the list is rebuilt, HideFar drops before the 256-light cut the game lights the game itself hides at this
//   distance: autoHideDistance of the light's node, -1 meaning max(30, 8 x radius) as Studio uses for a new light,
//   0 never hiding. Project lights follow the same rule; a light without a node read yet is kept.
// - Overlays (StudioSession.BuildOverlays, every frame): SkipOverlays answers true while Studio's own overlay inputs
//   are the same and no overlay is being built in the background; Studio's lines and fills of the last build are
//   then copied back into the cleared lists, and Studio's own overlays (Repeat, linked groups, the gap fill)
//   append after them as on every frame. OverlaysBuilt keeps a copy of Studio's lists at the end of each build.
// The inputs are read through accessors compiled once (no reflection per frame, no allocation): a member that is
// missing turns that gate off for the run, with one log line. NCWE_POLLING_GATES=0 turns both gates and the
// light hiding off, to measure. NCWE_POLLING_STATS=1 logs the counters once a second
// from the per-frame call.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using System.Threading;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class PollingGates
{
	private const string Part = "gates";

	public static bool On { get; set; } = Environment.GetEnvironmentVariable("NCWE_POLLING_GATES") != "0";

	private static readonly bool Stats = Environment.GetEnvironmentVariable("NCWE_POLLING_STATS") == "1";

	// ---- Preview lights ----------------------------------------------------------------------------------------

	private static readonly string[] LightInputs =
	{
		"Document.Revision", "_publishedRevision", "_drawableVersion", "_renderer.GatherLights", "_previews",
	};

	private static StateKey? _lightKey;

	private static Func<object, Vector3>? _eye;

	private static Func<object, bool>? _effectLights;

	private static bool _lightsBroken;

	private static Vector3 _lightEye = new(float.NaN);

	private static (long, int, int, long, bool) _lightStatics;

	public static long LightRebuilds { get; private set; }

	public static long LightSkips { get; private set; }

	// What made the last rebuild: "session" (a StudioSession input), "statics", "effect lights" or "camera".
	public static string LastLightRebuild { get; private set; } = "";

	// The last rebuilt list: lights offered, and game or project lights hidden by their autoHideDistance.
	public static int LightsGathered { get; private set; }

	public static int LightsHidden { get; private set; }

	// Called from StudioSession.UpdatePreviewLights, right after FogFeed.Update(this). True: keep the last list.
	public static bool SkipLights(StudioSession session)
	{
		StatsTick();
		if (!On || _lightsBroken)
		{
			return false;
		}
		try
		{
			if (_lightKey == null)
			{
				Type type = session.GetType();
				_lightKey = StateKey.Build(type, LightInputs, out string? missing);
				_eye = Accessor<Vector3>(type, "Camera.Eye");
				_effectLights = EffectLights(type);
				if (_lightKey == null || _eye == null || _effectLights == null)
				{
					_lightsBroken = true;
					StudioLog.Warn(Part, $"StudioSession.{missing ?? "Camera.Eye or _effects"} not found: the preview lights are rebuilt every frame");
					return false;
				}
			}
			bool changed = _lightKey.Changed(session);
			LastLightRebuild = changed ? "session" : LastLightRebuild;
			var statics = (NCWE.Studio.LightDraft.Version, LightNodeState.Known, AdLights.Count, D3DRenderer.SettingsVersion, D3DRenderer.GameWorldOff);
			if (statics != _lightStatics)
			{
				_lightStatics = statics;
				changed = true;
				LastLightRebuild = "statics";
			}
			Vector3 eye = _eye!(session);
			bool fx = _effectLights!(session), moved = !(Vector3.DistanceSquared(eye, _lightEye) < 1f);
			if (changed || fx || moved)
			{
				LastLightRebuild = changed ? LastLightRebuild : fx ? "effect lights" : "camera";
				_lightEye = eye;
				LightRebuilds++;
				return false;
			}
			LightSkips++;
			return true;
		}
		catch (Exception ex)
		{
			_lightsBroken = true;
			StudioLog.Error(Part, "preview light gate stopped: the lights are rebuilt every frame from now on", ex);
			return false;
		}
	}

	private static readonly Predicate<(float Distance, D3DRenderer.PreviewLight Light)> Hidden = IsHidden;

	// Called from StudioSession.UpdatePreviewLights, on _lightScratch just before its sort and its 256-light cut.
	public static void HideFar(List<(float Distance, D3DRenderer.PreviewLight Light)> scratch)
	{
		try
		{
			int before = scratch.Count;
			if (On)
			{
				scratch.RemoveAll(Hidden);
			}
			LightsGathered = before;
			LightsHidden = before - scratch.Count;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "lights not hidden by their autoHideDistance", ex);
		}
	}

	private static bool IsHidden((float Distance, D3DRenderer.PreviewLight Light) entry)
	{
		if (LightNodeState.AtView(entry.Light.Position) is not { } node)
		{
			return false;
		}
		float hide = node.AutoHideDistance < 0f ? MathF.Max(30f, 8f * entry.Light.Radius) : node.AutoHideDistance;
		return hide > 0f && entry.Distance > hide;
	}

	// True while a playing effect of the session (_effects: id -> PlayingEffect) has lights in its playback.
	private static Func<object, bool>? EffectLights(Type type)
	{
		try
		{
			ParameterExpression instance = Expression.Parameter(typeof(object));
			Expression effects = Expression.PropertyOrField(Expression.Convert(instance, type), "_effects");
			Type[] kv = effects.Type.GetGenericArguments();
			ParameterExpression effect = Expression.Parameter(kv[1]);
			Expression playback = Expression.PropertyOrField(effect, "Playback");
			Expression lights = Expression.PropertyOrField(playback, "Lights");
			Expression count = Expression.Condition(Expression.Equal(playback, Expression.Constant(null, playback.Type)), Expression.Constant(0),
				Expression.Condition(Expression.Equal(lights, Expression.Constant(null, lights.Type)), Expression.Constant(0), Expression.Property(lights, "Count")));
			Delegate perEffect = Expression.Lambda(typeof(Func<,>).MakeGenericType(kv[1], typeof(int)), count, effect).Compile();
			MethodInfo any = typeof(PollingGates).GetMethod(nameof(AnyLights), BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(kv);
			return Expression.Lambda<Func<object, bool>>(Expression.Call(any, effects, Expression.Constant(perEffect)), instance).Compile();
		}
		catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
		{
			StudioLog.Warn(Part, $"{type.Name}._effects not readable: {ex.Message}");
			return null;
		}
	}

	private static bool AnyLights<TKey, TValue>(Dictionary<TKey, TValue> effects, Func<TValue, int> lights) where TKey : notnull
	{
		foreach (TValue effect in effects.Values)
		{
			if (lights(effect) > 0)
			{
				return true;
			}
		}
		return false;
	}

	// ---- Overlays ----------------------------------------------------------------------------------------------

	private static readonly string[] OverlayInputs =
	{
		"Document.Revision", "SelectionVersion", "_selection.Count", "_previews", "HoverId", "_hover", "_hoverShape",
		"ShowSelectionBounds", "ShowSectorBounds", "ShowCollision", "ShowGameCollision", "ShowProjectCollision", "ShowOccluders",
		"ShowNavigation", "ShowNavigationTriangles", "ShowTrafficOverlay", "TrafficMode", "ElevatorMode", "DimWorld", "Layer",
		"LayerDisplayVersion", "RoadVersion", "NavigationDisplayVersion", "TrafficVersion", "MeshEditVersion", "ElementVersion",
		"SelectedId", "SelectedRoadId", "SelectedLane", "SelectedLanePoint", "SelectedElevatorId", "SelectedElevatorFloor",
		"MeshSelectMode", "MeshSelected", "MeshHover", "_occluderVersion", "_navVersion", "_cookedVersion", "_fillVersion",
		"_xrayVersion", "_publishedRevision", "_drawableVersion", "_assetsVersion", "_elevatorGhost", "_meshCut",
		"_meshEditPreview", "_buildGhost", "_draw", "_draw.Plan", "_drawAt", "_floorHover", "_cut", "_pull", "_pull.Plan", "_pullHover", "_structure", "_structure.Splits", "_chain", "_chain.Next", "_taken", "_stairs", "_ghostStretch", "_roadGhost", "_lanePreview", "_drag", "_drawPoints.Count", "_puppetPose",
		"_puppetTransform", "ShowDoorOpenings", "_doorSketchVersion", "Camera.Eye", "Camera.Forward",
	};

	// Work under way: while any is, every frame builds, as Studio does.
	private static readonly string[] OverlayBusy = { "_collisionBuild", "_occluderBuild", "_navigationBuild", "_trafficBuild" };

	private static StateKey? _overlayKey;

	private static Func<object, object?>[]? _busy;

	private static Func<object, int>? _occluderPending;

	private static Func<object, bool>? _meshEditing;

	private static bool _overlaysBroken, _overlaysKept;

	private static (long, long) _overlayStatics;

	private static readonly List<DebugLine> KeptScene = new(), KeptOverlay = new(), KeptXray = new();

	private static readonly List<DebugTriangle> KeptFills = new();

	public static long OverlayBuilds { get; private set; }

	public static long OverlaySkips { get; private set; }

	// Called at the head of StudioSession.BuildOverlays. True: the lists hold Studio's last build, go to the overlay appenders.
	public static bool SkipOverlays(StudioSession session, D3DRenderer renderer)
	{
		if (!On || _overlaysBroken)
		{
			return false;
		}
		try
		{
			if (_overlayKey == null)
			{
				Type type = session.GetType();
				_overlayKey = StateKey.Build(type, OverlayInputs, out string? missing);
				_busy = OverlayBusy.Select(name => Accessor<object?>(type, name)).ToArray()!;
				_occluderPending = Accessor<int>(type, "_occluderPending.Count");
				_meshEditing = Accessor<bool>(type, "MeshEditing");
				if (_overlayKey == null || _busy.Any(b => b == null) || _occluderPending == null || _meshEditing == null)
				{
					_overlaysBroken = true;
					StudioLog.Warn(Part, $"StudioSession.{missing ?? "build task or MeshEditing"} not found: the overlays are rebuilt every frame");
					return false;
				}
			}
			bool changed = _overlayKey.Changed(session);
			var statics = (NCWE.Studio.LightDraft.Version, D3DRenderer.SettingsVersion);
			if (statics != _overlayStatics)
			{
				_overlayStatics = statics;
				changed = true;
			}
			bool busy = _meshEditing!(session) || _occluderPending!(session) > 0 || renderer.Puppets.Count > 0;
			foreach (Func<object, object?> task in _busy!)
			{
				busy |= task(session) != null;
			}
			if (changed || busy || !_overlaysKept)
			{
				OverlayBuilds++;
				return false;
			}
			Restore(renderer.SceneLines, KeptScene);
			Restore(renderer.OverlayLines, KeptOverlay);
			Restore(renderer.XrayLines, KeptXray);
			Restore(renderer.OverlayFills, KeptFills);
			OverlaySkips++;
			return true;
		}
		catch (Exception ex)
		{
			_overlaysBroken = true;
			StudioLog.Error(Part, "overlay gate stopped: the overlays are rebuilt every frame from now on", ex);
			return false;
		}
	}

	// Called at each return of StudioSession.BuildOverlays, before the overlay appenders: Studio's lists as built.
	public static void OverlaysBuilt(D3DRenderer renderer)
	{
		if (!On || _overlaysBroken)
		{
			return;
		}
		try
		{
			Restore(KeptScene, renderer.SceneLines);
			Restore(KeptOverlay, renderer.OverlayLines);
			Restore(KeptXray, renderer.XrayLines);
			Restore(KeptFills, renderer.OverlayFills);
			_overlaysKept = true;
		}
		catch (Exception ex)
		{
			_overlaysBroken = true;
			StudioLog.Error(Part, "overlay lists not kept: the overlays are rebuilt every frame from now on", ex);
		}
	}

	private static void Restore<T>(List<T> into, List<T> from)
	{
		into.Clear();
		into.AddRange(from);
	}

	// ---- Measurements ------------------------------------------------------------------------------------------

	private static long _statsAt, _statsTicks, _statsAlloc, _statsLightSkips, _statsOverlaySkips, _statsFlushes;

	private static TimeSpan _statsCpu;

	private static void StatsTick()
	{
		if (!Stats)
		{
			return;
		}
		long now = Stopwatch.GetTimestamp();
		if (_statsAt != 0 && now - _statsAt < Stopwatch.Frequency)
		{
			return;
		}
		double seconds = _statsAt == 0 ? 1 : (now - _statsAt) / (double)Stopwatch.Frequency;
		long ticks = NCWE.Studio.FramePacer.Ticks, alloc = GC.GetAllocatedBytesForCurrentThread();
		TimeSpan cpu = Process.GetCurrentProcess().TotalProcessorTime;
		if (_statsAt != 0)
		{
			int fps = Math.Max(1, NCWE.Studio.FramePacer.MeasuredFps);
			StudioLog.Info(Part, $"stats: wakes/s {(ticks - _statsTicks) / seconds:F0}, fps {fps}, process CPU ms/s {(cpu - _statsCpu).TotalMilliseconds / seconds:F1}, "
				+ $"UI alloc B/frame {(alloc - _statsAlloc) / seconds / fps:F0}, lights kept/s {(LightSkips - _statsLightSkips) / seconds:F0} (rebuilt {LightRebuilds}, last for {LastLightRebuild}, "
				+ $"gathered {LightsGathered}, hidden {LightsHidden}), overlays kept/s {(OverlaySkips - _statsOverlaySkips) / seconds:F0} (built {OverlayBuilds}), "
				+ $"event flushes/s {(StudioEvents.Flushes - _statsFlushes) / seconds:F1}, studio params uploads {D3DRenderer.StudioParamUploads} skips {D3DRenderer.StudioParamSkips}, "
				+ $"scenes drawn {D3DRenderer.ScenesDrawn} kept {D3DRenderer.ScenesKept}, gates {(On ? "on" : "off")}");
		}
		(_statsAt, _statsTicks, _statsAlloc, _statsCpu) = (now, ticks, alloc, cpu);
		(_statsLightSkips, _statsOverlaySkips, _statsFlushes) = (LightSkips, OverlaySkips, StudioEvents.Flushes);
	}

	// ---- Accessors ---------------------------------------------------------------------------------------------

	// A compiled reader of a member path ("Camera.Eye", "_drawPoints.Count") on an instance of `type`, or null.
	private static Func<object, T>? Accessor<T>(Type type, string path)
	{
		try
		{
			ParameterExpression instance = Expression.Parameter(typeof(object));
			Expression body = Member(Expression.Convert(instance, type), path);
			if (body.Type != typeof(T))
			{
				body = Expression.Convert(body, typeof(T));
			}
			return Expression.Lambda<Func<object, T>>(body, instance).Compile();
		}
		catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
		{
			StudioLog.Warn(Part, $"{type.Name}.{path} not readable: {ex.Message}");
			return null;
		}
	}

	private static Expression Member(Expression on, string path)
	{
		foreach (string name in path.Split('.'))
		{
			Expression next = Expression.PropertyOrField(on, name);
			// Nothing there yet (no room being drawn): its members count as empty.
			on = on is MemberExpression && !on.Type.IsValueType ? Expression.Condition(Expression.ReferenceEqual(on, Expression.Constant(null)), Expression.Default(next.Type), next) : next;
		}
		return on;
	}

	// The inputs of a gate: value members hashed to a long each, reference members compared by identity.
	private sealed class StateKey
	{
		private readonly Func<object, long>[] _values;

		private readonly Func<object, object?>[] _refs;

		private readonly long[] _lastValues;

		private readonly object?[] _lastRefs;

		private bool _valid;

		private StateKey(Func<object, long>[] values, Func<object, object?>[] refs)
		{
			(_values, _refs) = (values, refs);
			_lastValues = new long[values.Length];
			_lastRefs = new object?[refs.Length];
		}

		public static StateKey? Build(Type type, string[] paths, out string? missing)
		{
			missing = null;
			var values = new List<Func<object, long>>();
			var refs = new List<Func<object, object?>>();
			ParameterExpression instance = Expression.Parameter(typeof(object));
			Expression typed = Expression.Convert(instance, type);
			foreach (string path in paths)
			{
				Expression member;
				try
				{
					member = Member(typed, path);
				}
				catch (ArgumentException)
				{
					missing = path;
					return null;
				}
				if (member.Type.IsValueType)
				{
					MethodInfo hash = typeof(StateKey).GetMethod(nameof(Hash), BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(member.Type);
					values.Add(Expression.Lambda<Func<object, long>>(Expression.Call(hash, member), instance).Compile());
				}
				else
				{
					refs.Add(Expression.Lambda<Func<object, object?>>(Expression.Convert(member, typeof(object)), instance).Compile());
				}
			}
			return new StateKey(values.ToArray(), refs.ToArray());
		}

		// Every member is read at each call, so the stored state is always the last one.
		public bool Changed(object instance)
		{
			bool changed = !_valid;
			for (int i = 0; i < _values.Length; i++)
			{
				long v = _values[i](instance);
				if (v != _lastValues[i])
				{
					_lastValues[i] = v;
					changed = true;
				}
			}
			for (int i = 0; i < _refs.Length; i++)
			{
				object? r = _refs[i](instance);
				if (!ReferenceEquals(r, _lastRefs[i]))
				{
					_lastRefs[i] = r;
					changed = true;
				}
			}
			_valid = true;
			return changed;
		}

		// A value as a long: exact for the integers, booleans, floats and vectors, a hash for any other struct.
		private static long Hash<T>(T value)
		{
			if (typeof(T) == typeof(long))
			{
				return (long)(object)value!;
			}
			if (typeof(T) == typeof(int))
			{
				return (int)(object)value!;
			}
			if (typeof(T) == typeof(bool))
			{
				return (bool)(object)value! ? 1 : 0;
			}
			if (typeof(T) == typeof(float))
			{
				return BitConverter.SingleToInt32Bits((float)(object)value!);
			}
			if (typeof(T) == typeof(Vector3))
			{
				Vector3 v = (Vector3)(object)value!;
				return (((long)BitConverter.SingleToInt32Bits(v.X) << 32) | (uint)BitConverter.SingleToInt32Bits(v.Y)) ^ (BitConverter.SingleToInt32Bits(v.Z) * unchecked((long)0x9E3779B97F4A7C15));
			}
			return EqualityComparer<T>.Default.GetHashCode(value!);
		}
	}
}
