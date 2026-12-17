// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;
using Vortice.Mathematics;

namespace NCWE.Render;

// The VFX workspace's scene: no world, a backdrop colour, its grid and gizmos (SceneLines,
// OverlayLines) under the particles, then the particle pass as the 3D view draws it.
public sealed partial class D3DRenderer
{
    public void RenderEffectScene(SceneCamera camera, Vector3 background)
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
        if (SceneLines.Count > 0 || OverlayLines.Count > 0) DrawLines(frame);
        if (Particles.Count > 0 && MaterialSource is not null)
        {
            Matrix4x4.Invert(frame.View, out var inverseView);
            var eye = inverseView.Translation;
            _frameNumber++;
            PumpMaterials();
            Context.UpdateSubresource(new InstanceFrame { ViewProjection = frame.ViewProjection, Eye = new(eye, 1f / Math.Max(1, SceneWidth)), Origin = new(Vector3.Zero, 1f / Math.Max(1, SceneHeight)) }, _instanceFrame);
            DrawParticles(frame, eye);
        }
        if (_multisampled is not null) Context.ResolveSubresource(_scene!, 0, _multisampled, 0, Vortice.DXGI.Format.B8G8R8A8_UNorm);
    }
}
