// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Core;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace NCWE.Render;

// The opaque world drawn from several threads. A dense district is ten thousand draws a frame,
// each a handful of Direct3D calls: on one thread that alone took 15 to 30 ms, which is the frame
// rate while moving. Here the calls are recorded on deferred contexts, a slice of the draws per
// thread, and the lists played in order on the device's own context.
// What changes anything shared is done first, on the calling thread: which material each part
// wears, its constants written, its textures asked for and marked as used. The recorders only
// read. NCWE_PERF_OFF=parallel-draw draws on the one thread, as before.
// The depth of the solid parts goes first (Performance/DepthFirst.cs), whatever the number of draws: a view of few of them
// plays the same two passes on the device's own context.
public sealed partial class D3DRenderer
{
    private enum DrawKind : byte { Flat, Baked, Material }
    private readonly record struct DrawItem(Batch Batch, GpuPart Part, DrawKind Kind, ID3D11Buffer? Uv, GpuMaterial? Material, ID3D11Buffer Color, ID3D11RasterizerState Raster, uint Stencil, FirstPass First);
    private readonly List<DrawItem> _drawItems = [];
    private ID3D11DeviceContext[] _recorders = [];
    private ID3D11CommandList?[] _recorded = [], _recordedDepth = [];
    private readonly bool _drawParallel = PerfSwitches.On("parallel-draw");
    // Fewer draws than this are not worth the lists.
    private const int ParallelDraws = 1500, DrawsPerThread = 500, MaximumRecorders = 12;
    // The threads the last frame's opaque world was recorded on (0: drawn on the one thread).
    public int DrawThreads { get; private set; }

    // True when the opaque batches were drawn here; false: the caller draws them itself.
    private bool DrawOpaque(ID3D11PixelShader flatPs, bool surfaces, bool materials, bool sides)
    {
        DrawThreads = 0; DepthFirstDraws = 0;
        if (!_drawFast || Wireframe || _slotStream is null || _instanceStaticView is null || _sceneView is null) return false;
        int expected = 0;
        foreach (var batch in _activeBatches) expected += batch.Parts.Length;
        bool parallel = _drawParallel && expected >= ParallelDraws, depthFirst = DepthFirstReady();
        if (!parallel && !depthFirst) return false;

        // 1. What each part is drawn with, in the order the one thread would draw them.
        var items = _drawItems; items.Clear();
        _defaultColor ??= PartColorBuffer(default);
        void Add(in DrawItem item)
        {
            var first = depthFirst ? FirstPassOf(item.Batch, item.Kind, item.Material) : FirstPass.None;
            if (first != FirstPass.None) DepthFirstDraws++;
            items.Add(item with { First = first });
        }
        foreach (var batch in _activeBatches)
        {
            uint stencil = ObjectStencil(batch.Parts.Length > 0 ? batch.Parts[0].ObjectType : MeshAsset.StaticObject, batch.Ground);
            var surface = materials && batch.Detailed ? ReadySurface(batch.Mesh) : null;
            var mats = surface is not null ? MaterialsFor(surface, batch.Appearance) : null;
            // Light, not a surface: after everything solid (DrawLightGradients), or not at all.
            if (Shading == SceneShading.Material && LightGradient.IsMesh(batch.Mesh))
            {
                foreach (var part in batch.Parts)
                    if (mats is not null && part.Index < mats.Length && mats[part.Index] is { Source.Gradient: not null } gradient && part.Index < surface!.Uvs.Length && surface.Uvs[part.Index] is { } gradientUv)
                        _gradientDraws.Add((batch, part, gradientUv, gradient));
                continue;
            }
            var shadowOnly = SceneShadowOnly(batch.Mesh);
            foreach (var part in batch.Parts)
            {
                if (shadowOnly is not null && SceneHides(shadowOnly, part)) continue;
                var raster = !sides || !part.OneSided ? _rasterizer : batch.Mirrored ? _cullMirrored : _cullBack;
                var color = batch.Colors is { } colors && part.Index < colors.Length ? colors[part.Index] : default;
                var mat = mats is not null && part.Index < mats.Length ? mats[part.Index] : null;
                var uv = mat is not null && part.Index < surface!.Uvs.Length ? surface.Uvs[part.Index] : null;
                var buffer = PartColor(batch, part.Index, color);
                if (mat is not null && uv is not null)
                {
                    if (mat.Source.Kind == SurfaceKind.Hidden && Holograms.Get(mat.Source) is null) continue;
                    if (Holograms.IsTransparent(mat.Source)) { _transparentDraws.Add((batch, part, uv, mat, color)); continue; }
                    PrepareMaterial(mat);
                    Add(new(batch, part, DrawKind.Material, uv, mat, buffer, raster, stencil, default));
                    MaterialDraws++;
                }
                else if (surfaces && part is { Surface: not null, Uv: not null }) Add(new(batch, part, DrawKind.Baked, part.Uv, null, buffer, raster, stencil, default));
                else Add(new(batch, part, DrawKind.Flat, null, null, buffer, raster, stencil, default));
                DrawCalls++; DrawnTriangles += (long)part.Count / 3 * batch.Count;
            }
        }
        if (items.Count == 0) return true;

        // 2. Few draws: played here, the state left as the caller had it.
        if (!parallel)
        {
            if (DepthFirstDraws > 0)
            {
                Mark(GpuMark.DepthBegin);
                PlayDepth(Context, items, 0, items.Count);
                Mark(GpuMark.DepthEnd);
            }
            PlayColor(Context, items, 0, items.Count, flatPs);
            Context.IASetInputLayout(_instanceLayout); Context.VSSetShader(_instanceVs); Context.PSSetShader(flatPs);
            Context.RSSetState(_rasterizer); Context.OMSetDepthStencilState(_depthState);
            return true;
        }

        // 3. Recorded: a slice of the draws per thread, each on its own deferred context.
        int threads = Math.Clamp(Math.Min(Math.Max(1, Environment.ProcessorCount / 2), items.Count / DrawsPerThread), 1, MaximumRecorders);
        if (_recorders.Length < threads)
        {
            var grown = new ID3D11DeviceContext[threads];
            for (int i = 0; i < threads; i++) grown[i] = i < _recorders.Length ? _recorders[i] : Device.CreateDeferredContext();
            _recorders = grown; _recorded = new ID3D11CommandList?[threads]; _recordedDepth = new ID3D11CommandList?[threads];
        }
        int per = (items.Count + threads - 1) / threads;
        var recorded = _recorded; var recordedDepth = _recordedDepth; var recorders = _recorders; bool first = DepthFirstDraws > 0; var sampler = SceneSampler;
        UiParallel.For(threads, t =>
        {
            int start = t * per, end = Math.Min(items.Count, (t + 1) * per);
            if (first) recordedDepth[t] = RecordDepth(recorders[t], items, start, end);
            recorded[t] = Record(recorders[t], items, start, end, flatPs, sampler);
        }, threads);

        // 4. Played in order, every slice's depth before the first colour. The device's own context is left as it was (what draws next
        //    sets its own state as before).
        if (first)
        {
            Mark(GpuMark.DepthBegin);
            Execute(recordedDepth, threads);
            Mark(GpuMark.DepthEnd);
        }
        Execute(recorded, threads);
        DrawThreads = threads;
        return true;
    }

    private void Execute(ID3D11CommandList?[] lists, int count)
    {
        for (int t = 0; t < count; t++)
        {
            if (lists[t] is not { } commands) continue;
            Context.ExecuteCommandList(commands, true);
            commands.Dispose(); lists[t] = null;
        }
    }

    // A part's color buffer (see SetPartColor); the default one when no more can be made.
    private ID3D11Buffer PartColor(Batch batch, int part, System.Numerics.Vector4 color)
    {
        if (batch.Colors is { } colors && part < colors.Length)
        {
            var known = batch.ColorBuffers;
            if (known is null || known.Length != colors.Length) batch.ColorBuffers = known = new ID3D11Buffer?[colors.Length];
            return (known[part] ??= PartColorBuffer(color)) ?? _defaultColor!;
        }
        return _defaultColor!;
    }

    private ID3D11CommandList Record(ID3D11DeviceContext context, List<DrawItem> items, int start, int end, ID3D11PixelShader flatPs, ID3D11SamplerState sampler)
    {
        // Everything the draws read, set here: a deferred context starts from nothing.
        BeginRecord(context);
        context.PSSetConstantBuffer(0, _instanceFrame); context.PSSetShaderResource(3, _previewLightView); BindStudioResources(context);
        if (Shading == SceneShading.Material) context.PSSetConstantBuffer(4, _materialFrame);
        context.PSSetSampler(0, sampler);
        PlayColor(context, items, start, end, flatPs);
        return context.FinishCommandList(false);
    }

    private ID3D11CommandList RecordDepth(ID3D11DeviceContext context, List<DrawItem> items, int start, int end)
    {
        BeginRecord(context);
        PlayDepth(context, items, start, end);
        return context.FinishCommandList(false);
    }

    private void BeginRecord(ID3D11DeviceContext context)
    {
        context.OMSetRenderTargets(_sceneView!, _depthView);
        context.RSSetViewport(0, 0, SceneWidth, SceneHeight);
        context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        context.VSSetConstantBuffer(0, _instanceFrame); context.VSSetShaderResource(0, _instanceStaticView!);
        context.IASetVertexBuffer(1, _slotStream!, 4);
        context.PSSetConstantBuffer(1, _lighting);
    }

    // The vertex stage and the layout of a part: the same ones in both passes, so that its depths are the same to the bit.
    private void VertexStage(ID3D11DeviceContext context, DrawKind kind)
    {
        if (kind == DrawKind.Flat) { context.IASetInputLayout(_instanceLayout); context.VSSetShader(_instanceVs); }
        else { context.IASetInputLayout(_surfaceInstanceLayout); context.VSSetShader(kind == DrawKind.Baked ? _surfaceInstanceVs : _materialVs); }
    }

    // The first pass: the depth and the stencil mark of the solid parts.
    private void PlayDepth(ID3D11DeviceContext context, List<DrawItem> items, int start, int end)
    {
        var raster = _rasterizer; context.RSSetState(raster);
        uint stencil = 0; context.OMSetDepthStencilState(_depthState);
        var pipe = DrawKind.Flat; VertexStage(context, pipe);
        var cut = FirstPass.Solid; context.PSSetShader(null);
        for (int i = start; i < end; i++)
        {
            var item = items[i];
            if (item.First == FirstPass.None) continue;
            if (item.Stencil != stencil) { stencil = item.Stencil; context.OMSetDepthStencilState(_depthState, stencil); }
            if (!ReferenceEquals(item.Raster, raster)) { raster = item.Raster; context.RSSetState(raster); }
            if (item.Kind != pipe) { pipe = item.Kind; VertexStage(context, pipe); }
            if (item.First != cut) { cut = item.First; context.PSSetShader(cut == FirstPass.Cut ? _depthCutPs : null); }
            var part = item.Part;
            if (pipe != DrawKind.Flat) context.IASetVertexBuffer(2, item.Uv!, 8);
            context.IASetVertexBuffer(0, part.Vertices, 24); context.IASetIndexBuffer(part.Indices, Format.R32_UInt, 0);
            context.DrawIndexedInstanced(part.Count, (uint)item.Batch.Count, 0, 0, (uint)item.Batch.Start);
        }
    }

    private void PlayColor(ID3D11DeviceContext context, List<DrawItem> items, int start, int end, ID3D11PixelShader flatPs)
    {
        var raster = _rasterizer; context.RSSetState(raster);
        // Parts of the first pass only read the depth; the others write theirs.
        uint stencil = 0; bool keep = false; context.OMSetDepthStencilState(_depthState);
        var pipe = DrawKind.Flat; VertexStage(context, pipe);
        var shader = flatPs; context.PSSetShader(shader);
        ID3D11Buffer? color = null; GpuMaterial? bound = null;
        for (int i = start; i < end; i++)
        {
            var item = items[i];
            if (item.First != FirstPass.None) { if (!keep) { keep = true; context.OMSetDepthStencilState(_depthKeep!); } }
            else if (keep || item.Stencil != stencil) { keep = false; stencil = item.Stencil; context.OMSetDepthStencilState(_depthState, stencil); }
            if (!ReferenceEquals(item.Raster, raster)) { raster = item.Raster; context.RSSetState(raster); }
            if (!ReferenceEquals(item.Color, color)) { color = item.Color; context.VSSetConstantBuffer(2, color); }
            var wanted = item.Kind switch { DrawKind.Material => PixelShaderFor(item.Material!.Source.Kind), DrawKind.Baked => _surfaceLitPs, _ => flatPs };
            if (item.Kind != pipe) { pipe = item.Kind; VertexStage(context, pipe); }
            if (!ReferenceEquals(wanted, shader)) { context.PSSetShader(wanted); shader = wanted; }
            var part = item.Part;
            if (item.Kind == DrawKind.Material)
            {
                var material = item.Material!;
                if (!ReferenceEquals(material, bound))
                {
                    bound = material;
                    context.PSSetConstantBuffer(3, material.Constants);
                    context.PSSetShaderResources(material.Start, (uint)material.Views.Length, material.Views!);
                }
                context.IASetVertexBuffer(2, item.Uv!, 8);
            }
            else if (item.Kind == DrawKind.Baked) { context.IASetVertexBuffer(2, item.Uv!, 8); context.PSSetShaderResource(1, part.Surface!); }
            context.IASetVertexBuffer(0, part.Vertices, 24); context.IASetIndexBuffer(part.Indices, Format.R32_UInt, 0);
            context.DrawIndexedInstanced(part.Count, (uint)item.Batch.Count, 0, 0, (uint)item.Batch.Start);
        }
    }

    private void DisposeRecorders()
    {
        foreach (var commands in _recorded) commands?.Dispose();
        foreach (var commands in _recordedDepth) commands?.Dispose();
        foreach (var context in _recorders) context.Dispose();
        _recorders = []; _recorded = []; _recordedDepth = [];
        DisposeDepthFirst();
    }
}
