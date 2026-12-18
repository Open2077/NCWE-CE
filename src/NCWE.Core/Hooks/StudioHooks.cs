// SPDX-License-Identifier: GPL-3.0-only
// Calls from the lower projects (Core, Formats, Render) into code that lives higher up
// (the renderer, Studio). Each is null until Studio sets it at startup (HookSetup.Install), and a
// call through a null hook does nothing.
namespace NCWE.Core;

public static class StudioHooks
{
	// D3DRenderer.Touch: the next frame is drawn even when the view is still.
	public static Action? TouchRenderer { get; set; }

	// EmissiveLights.Enabled's setter: the game render turns the emissive surfaces' lights on or off.
	public static Action<bool>? SetEmissiveLights { get; set; }

	// RenderSettings.Changed: a render switch changed, the menu and the settings file follow.
	public static Action? RenderSettingsChanged { get; set; }

	// The 3D view's modal transform (G, R, S), null when none runs or before the view exists.
	public static Func<ModalTransform?>? ViewportModal { get; set; }

	// The 3D view's tool (EditorTool as an int, Move is 1) and its object snap switch; null before the view exists.
	public static Func<(int Tool, bool SnapObjects)?>? ViewportTool { get; set; }
}
