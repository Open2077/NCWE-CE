// SPDX-License-Identifier: GPL-3.0-only
// Connects the lower projects to the Studio code they call. Core, Formats and Render cannot
// reference NCWE.Studio, so each such call goes through a hook those projects declare (StudioHooks and the
// feeds' state classes); Install sets them all. Until it runs every hook is null and the calls do nothing.
using NCWE.Core;
using NCWE.Formats;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static class HookSetup
{
	// The language and the state folder, which the lower projects read from the first line on: set first in Main,
	// for every role of the executable (editor, cache worker, animation import worker).
	public static void InstallEarly()
	{
		L.Use(Loc.T, () => Loc.Code, () => Loc.Culture);
		StudioState.StateDirectory = () => StudioSettings.StateDirectory;
	}

	public static void Install()
	{
		StudioHooks.TouchRenderer = () => D3DRenderer.Touch();
		StudioHooks.SetEmissiveLights = on => EmissiveLights.Enabled = on;
		StudioHooks.RenderSettingsChanged = RenderSettings.Changed;
		StudioHooks.ViewportModal = () => (ViewportMenus.Main as MainWindow)?._viewport?.Modal;
		StudioHooks.ViewportTool = () => (ViewportMenus.Main as MainWindow)?._viewport is { } v ? ((int)v.Tool, v.SnapObjects) : null;
		FogFeedState.BusyProbe = () => FogFeed.Busy;
		GradeState.RequestLut = GradeFeed.Request;
		MeshShadowFlags.ReadMesh = MeshShadowCapture.ReadMesh;
		GiCells.BufferReader = GiCellReader.ReadBuffer;
		D3DRenderer.ReadySampler = ReadyState.Sample;
		D3DRenderer.SelectedColor = SpaceMode.SelectedColor;
	}
}
