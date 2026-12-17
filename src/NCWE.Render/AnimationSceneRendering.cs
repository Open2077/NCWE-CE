// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;
using Vortice.Mathematics;

namespace NCWE.Render;

// The animation studio's scene: no world, a backdrop colour, the ground grid and the skeletons
// (SceneLines, depth tested; OverlayLines, on top), the skinned characters (Puppets) lit as the
// world's preview lights them.
public sealed partial class D3DRenderer
{
    public void RenderAnimationScene(SceneCamera camera, Vector3 background)
    {
        if (_sceneView is null) return;
        Context.ClearState();
        Context.OMSetRenderTargets(_sceneView, _depthView);
        Context.ClearRenderTargetView(_sceneView, new Color4(background.X, background.Y, background.Z, 1));
        Context.ClearDepthStencilView(_depthView!, Vortice.Direct3D11.DepthStencilClearFlags.Depth | Vortice.Direct3D11.DepthStencilClearFlags.Stencil, 0, 0);
        Context.RSSetViewport(0, 0, SceneWidth, SceneHeight);
        DrawCalls = 0; DrawnTriangles = 0;
        var frame = new CameraFrame(Vector3.Zero, camera.View, camera.Projection((float)SceneWidth / SceneHeight));
        UpdateLighting(frame, false);
        BeginGeometry();
        DrawPuppets(frame);
        if (SceneLines.Count > 0 || OverlayLines.Count > 0) DrawLines(frame);
        if (_multisampled is not null) Context.ResolveSubresource(_scene!, 0, _multisampled, 0, Vortice.DXGI.Format.B8G8R8A8_UNorm);
    }
}
