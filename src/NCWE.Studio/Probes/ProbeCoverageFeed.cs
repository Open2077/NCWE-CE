// SPDX-License-Identifier: GPL-3.0-only
// Gathers the probes for the coverage view and the probes' ambient light (NCWE.Render ProbeCoverage.cs, ProbeAmbient.cs): the game's in the resident sectors, where the project
// put them and without those it deleted or replaced, and the project's own, one being dragged where the gizmo holds it.
// Runs with the reflections off too, and takes every probe, those of interiors included.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NCWE.Core;
using NCWE.Formats;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static partial class ReflectionProbeFeed
{
	private static int _covering;

	private static (int, int, Vector3, int, int, int, bool)? _coverageKey;

	// From FogFeed.Update (UI thread, five times a second).
	internal static void UpdateCoverage(StudioSession session, EditorDocument document, object? index, Vector3 eye)
	{
		if (!D3DRenderer.ProbeCoverage && !D3DRenderer.ProbeAmbientLight)
		{
			_coverageKey = null;
			return;
		}
		var previews = session.Previews;
		var key = (document.Revision.GetHashCode(), document.ResidentSectors.Count, Vector3.Round(eye), previews == null ? 0 : RuntimeHelpers.GetHashCode(previews), Nodes.Count, RuntimeHelpers.GetHashCode(document), D3DRenderer.ProbeAmbientLight);
		if (key == _coverageKey || Interlocked.CompareExchange(ref _covering, 1, 0) != 0)
		{
			return;
		}
		_coverageKey = key;
		SectorSnapshot[] resident = document.ResidentSectors.Values.ToArray();
		var changes = document.Project.Changes;
		// Copied here: a drag may write into its own dictionary while the task runs.
		var moved = previews?.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
		Task.Run(() =>
		{
			try
			{
				var elements = changes.Elements.Values.ToArray();
				var replaced = elements.SelectMany(e => e.Replaces.IsDefault ? [] : e.Replaces.AsEnumerable()).ToHashSet(StringComparer.Ordinal);
				PlacementTransform At(string id, PlacementTransform own) => moved != null && moved.TryGetValue(id, out PlacementTransform live) ? live : own;
				var probes = elements.Select(e => ProbeBox.Of(e, At(e.Id, e.Transform))).OfType<ProbeBox>().ToList();
				foreach (SectorSnapshot sector in resident)
				{
					foreach (Placement p in PlacementsOf(sector))
					{
						if (replaced.Contains(p.Id) || GameVolumeEdit.Effective(changes.Modified, p.Id, p.Transform) is not { } at
							|| Vector3.Distance(at.Position, eye) - at.Scale.Length() > Reach)
						{
							continue;
						}
						if (!Nodes.TryGetValue((sector.Resource.Hash, p.Node), out ReflectionProbeState.ProbeNode? node))
						{
							Load(index, sector.Resource);
							continue;
						}
						if (node != null && ProbeBox.Of(p.Id, node.Name, false, At(p.Id, at), node.Edge, node.Priority, node.Ambient, (uint)node.VolumeChannels,
							new ProbeLight(node.Data, node.HideSky ? 0f : node.SkyScale, node.AllInShadow, node.LightChannels, node.CaptureOffset, node.ReflectionDimming)) is { } box)
						{
							probes.Add(box);
						}
					}
				}
				ProbeBox[] chosen = ProbeMix.Choose(probes, Coordinates.GameToView(eye), Reach, out int left);
				ProbeCoverageState.Left = left;
				if (!chosen.AsSpan().SequenceEqual(ProbeCoverageState.Probes))
				{
					ProbeCoverageState.Probes = chosen;
					D3DRenderer.Touch();
				}
				// The captures the light is made from: read once, kept while their probe is around.
				if (D3DRenderer.ProbeAmbientLight)
				{
					Array.ForEach(chosen.Select(p => p.Light?.Capture ?? "").Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), c => LoadData(index, c));
				}
			}
			catch (Exception ex)
			{
				StudioLog.Error(Part, "probe coverage not gathered", ex);
			}
			finally
			{
				Volatile.Write(ref _covering, 0);
			}
		});
	}

	// view_settings: the reply's probe_coverage, each probe with the colour it paints.
	internal static JsonObject CoverageReply() => new()
	{
		["on"] = D3DRenderer.ProbeCoverage,
		["no_probe_color"] = ProbeCoverageState.Hex(ProbeCoverageState.Uncovered),
		["gpu_ms"] = double.IsNaN(D3DRenderer.LastCoverageGpuMs) ? null : Math.Round(D3DRenderer.LastCoverageGpuMs, 3),
		["left_out"] = ProbeCoverageState.Left,
		["probes"] = !D3DRenderer.ProbeCoverage ? new JsonArray() : new JsonArray(ProbeCoverageState.Probes.Select(p => (JsonNode?)new JsonObject
		{
			["id"] = p.Id,
			["name"] = p.Name,
			["color"] = ProbeCoverageState.Hex(ProbeCoverageState.ColorOf(p.Id)),
			["project"] = p.Project,
			["priority"] = p.Priority,
			["ambient_mode"] = p.Ambient >= 0 && p.Ambient < ReflectionProbeSettings.AmbientModes.Length ? ReflectionProbeSettings.AmbientModes[p.Ambient] : "",
			["edge_scale"] = new JsonArray(p.Edge.X, p.Edge.Y, p.Edge.Z),
			["volume_channels"] = p.VolumeChannels,
		}).ToArray()),
	};

	// view_settings: the reply's probe_ambient. up, down, sides: the light on a white surface facing that way (linear rgb; the
	// sides' mean). captured: what the capture's surfaces give; sky: what the sky gives at a sky scale of 1.
	internal static JsonObject AmbientReply()
	{
		static JsonArray Rgb(Vector3 c) => new(MathF.Round(c.X, 5), MathF.Round(c.Y, 5), MathF.Round(c.Z, 5));
		static Vector3 Mean(Func<int, Vector3> axis) => Enumerable.Range(0, 6).Select(axis).Aggregate(Vector3.Zero, (a, b) => a + b) / 6f;
		bool on = D3DRenderer.ProbeAmbientLight;
		return new JsonObject
		{
			["on"] = on,
			["lighting"] = on ? D3DRenderer.AmbientProbesShown : 0,
			["waiting"] = on ? D3DRenderer.AmbientProbesWaiting : 0,
			["relight_ms"] = Math.Round(D3DRenderer.LastAmbientBuildMs, 1),
			["cost"] = new JsonObject
			{
				["state"] = D3DRenderer.AmbientCostState,
				["scene_gpu_ms_without"] = double.IsNaN(D3DRenderer.AmbientCostOffMs) ? null : Math.Round(D3DRenderer.AmbientCostOffMs, 3),
				["scene_gpu_ms_with"] = double.IsNaN(D3DRenderer.AmbientCostOnMs) ? null : Math.Round(D3DRenderer.AmbientCostOnMs, 3),
				["gpu_ms"] = double.IsNaN(D3DRenderer.AmbientCostOnMs - D3DRenderer.AmbientCostOffMs) ? null : Math.Round(D3DRenderer.AmbientCostOnMs - D3DRenderer.AmbientCostOffMs, 3),
			},
			["probes"] = !on ? new JsonArray() : new JsonArray(ProbeCoverageState.Probes.Select(p =>
			{
				ProbeColors? c = D3DRenderer.AmbientColorsOf(p.Id);
				float sky = p.Light?.Sky ?? 0f;
				var one = new JsonObject
				{
					["id"] = p.Id,
					["name"] = p.Name,
					["project"] = p.Project,
					["capture"] = p.Light?.Capture ?? "",
					["sky_scale"] = sky,
					["state"] = c != null ? "lit" : ReflectionProbeState.Data.TryGetValue(p.Light?.Capture ?? "", out var data) && data != null ? "relighting" : "capture not read",
				};
				if (c != null)
				{
					// View space: +Y is up.
					one["up"] = Rgb(c.Ambient(2, sky));
					one["down"] = Rgb(c.Ambient(3, sky));
					one["sides"] = Rgb((c.Ambient(0, sky) + c.Ambient(1, sky) + c.Ambient(4, sky) + c.Ambient(5, sky)) / 4f);
					one["captured"] = Rgb(Mean(a => c.Surfaces[a]));
					one["sky"] = Rgb(Mean(a => c.Sky[a]));
				}
				return (JsonNode?)one;
			}).ToArray()),
		};
	}
}
