// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio.Session;

// The session as the object tools of NCWE.Render read it (IEditSession).
internal sealed partial class StudioSession : IEditSession
{
    D3DRenderer IEditSession.Renderer => _renderer;
    Dictionary<ulong, MeshAsset> IEditSession.MeshAssets => _assets;
    HashSet<string> IEditSession.SelectionSet => _selectionSet;
    (DrawnPlacement Item, float Distance)? IEditSession.NearestDrawn(Ray3 ray, CameraFrame frame, Func<DrawnPlacement, bool>? accept, bool lights) =>
        NearestDrawn(ray, frame, accept, lights);
}
