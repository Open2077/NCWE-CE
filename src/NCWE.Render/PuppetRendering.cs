// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using NCWE.Core;
using NCWE.Core.Puppets;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace NCWE.Render;

public sealed record PuppetRenderInstance(PuppetModel Model, PuppetPose Pose, Matrix4x4 Transform)
{
    public float Opacity { get; init; } = 1;
    public bool Xray { get; init; }
}

public sealed partial class D3DRenderer
{
    public IReadOnlyList<PuppetRenderInstance> Puppets { get; set; } = [];
    public long PuppetGpuBytes { get; private set; }
    private readonly Dictionary<PuppetModel, PuppetGpuModel> _puppetModels = new(ReferenceEqualityComparer.Instance);
    private ID3D11VertexShader? _puppetVs;
    private ID3D11PixelShader? _puppetPs;
    private ID3D11InputLayout? _puppetLayout;
    private ID3D11Buffer? _puppetBones;
    private ID3D11ShaderResourceView? _puppetBoneView;
    private ID3D11BlendState? _puppetBlend;
    private ID3D11DepthStencilState? _puppetTransparentDepth;
    private int _puppetBoneCapacity;

    private sealed record PuppetGpuPart(ID3D11Buffer Vertices, ID3D11Buffer Weights, ID3D11Buffer Indices, uint Count, Vector4 Color) : IDisposable
    {
        public void Dispose() { Vertices.Dispose(); Weights.Dispose(); Indices.Dispose(); }
    }
    private sealed class PuppetGpuModel : IDisposable
    {
        public List<PuppetGpuPart> Parts { get; } = [];
        public long Bytes;
        public void Dispose() { foreach (var part in Parts) part.Dispose(); Parts.Clear(); }
    }

    private void CreatePuppetPipeline()
    {
        if (_puppetVs is not null) return;
        var vs = ShaderCache.Compile(PuppetShader, "VS", "NCWE.Puppet", "vs_5_0");
        var ps = ShaderCache.Compile(PuppetShader, "PS", "NCWE.Puppet", "ps_5_0");
        _puppetVs = Device.CreateVertexShader(vs.Span); _puppetPs = Device.CreatePixelShader(ps.Span);
        _puppetLayout = Device.CreateInputLayout([
            new("POSITION", 0, Format.R32G32B32_Float, 0, 0), new("NORMAL", 0, Format.R32G32B32_Float, 12, 0),
            new("BLENDINDICES", 0, Format.R32G32B32A32_Float, 0, 1), new("BLENDWEIGHT", 0, Format.R32G32B32A32_Float, 16, 1),
            new("BLENDINDICES", 1, Format.R32G32B32A32_Float, 32, 1), new("BLENDWEIGHT", 1, Format.R32G32B32A32_Float, 48, 1)
        ], vs.Span);
        _puppetBlend = Device.CreateBlendState(BlendDescription.NonPremultiplied);
        _puppetTransparentDepth = Device.CreateDepthStencilState(new DepthStencilDescription
        { DepthEnable = true, DepthWriteMask = DepthWriteMask.Zero, DepthFunc = ComparisonFunction.GreaterEqual });
    }

    private PuppetGpuModel UploadPuppet(PuppetModel model)
    {
        var gpu = new PuppetGpuModel();
        try
        {
            foreach (var part in model.Parts)
            {
                var geometry = part.Geometry;
                if (part.Weights.Length != geometry.Vertices.Length) throw new InvalidDataException("Puppet skin/vertex count mismatch.");
                var vertices = Device.CreateBuffer(geometry.Vertices, BindFlags.VertexBuffer);
                ID3D11Buffer? weights = null, indices = null;
                try
                {
                    weights = Device.CreateBuffer(part.Weights, BindFlags.VertexBuffer);
                    indices = Device.CreateBuffer(geometry.Indices, BindFlags.IndexBuffer);
                    gpu.Parts.Add(new(vertices, weights, indices, (uint)geometry.Indices.Length, part.Color));
                    gpu.Bytes += geometry.Vertices.LongLength * 88 + geometry.Indices.LongLength * 4;
                }
                catch { vertices.Dispose(); weights?.Dispose(); indices?.Dispose(); throw; }
            }
            return gpu;
        }
        catch { gpu.Dispose(); throw; }
    }

    private void DrawPuppets(CameraFrame frame)
    {
        // Only published instances retain GPU models. Switching projects or hiding
        // previews releases the buffers on the render thread, including after errors.
        foreach (var model in _puppetModels.Keys.Where(m => !Puppets.Any(p => ReferenceEquals(p.Model, m))).ToArray())
        {
            var removed = _puppetModels[model]; PuppetGpuBytes -= removed.Bytes;
            removed.Dispose(); _puppetModels.Remove(model);
        }
        if (Puppets.Count == 0) return;
        CreatePuppetPipeline();
        Context.RSSetState(Wireframe ? _wireframe : _rasterizer);
        Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList); Context.IASetInputLayout(_puppetLayout);
        Context.VSSetShader(_puppetVs); Context.PSSetShader(_puppetPs);
        Context.VSSetConstantBuffer(0, _constants); Context.PSSetConstantBuffer(1, _lighting); Context.PSSetShaderResource(3, _previewLightView); BindStudioResources(Context);
        foreach (var instance in Puppets)
        {
            if (!ReferenceEquals(instance.Model.Skeleton, instance.Pose.Skeleton)) throw new InvalidDataException("Puppet pose belongs to another model.");
            if (!_puppetModels.TryGetValue(instance.Model, out var gpu))
            { gpu = UploadPuppet(instance.Model); _puppetModels.Add(instance.Model, gpu); PuppetGpuBytes += gpu.Bytes; }
            int count = instance.Pose.Skin.Length;
            if (_puppetBoneCapacity < count)
            {
                Context.VSSetShaderResource(0, null); _puppetBoneView?.Dispose(); _puppetBones?.Dispose();
                _puppetBoneCapacity = count;
                _puppetBones = Device.CreateBuffer(new BufferDescription((uint)(count * 64), BindFlags.ShaderResource, ResourceUsage.Dynamic,
                    CpuAccessFlags.Write, ResourceOptionFlags.BufferStructured, 64));
                _puppetBoneView = Device.CreateShaderResourceView(_puppetBones);
            }
            var mapped = Context.Map(_puppetBones!, 0, MapMode.WriteDiscard);
            try { unsafe { fixed (Matrix4x4* bones = instance.Pose.Skin) Buffer.MemoryCopy(bones, (void*)mapped.DataPointer, _puppetBoneCapacity * 64L, count * 64L); } }
            finally { Context.Unmap(_puppetBones!, 0); }
            Context.VSSetShaderResource(0, _puppetBoneView);
            float opacity = float.IsFinite(instance.Opacity) ? Math.Clamp(instance.Opacity, 0, 1) : 1;
            Context.OMSetDepthStencilState(instance.Xray ? _skyDepth : opacity < 1 ? _puppetTransparentDepth : _depthState);
            Context.OMSetBlendState(opacity < 1 ? _puppetBlend : null);
            var transform = frame.Relative(instance.Transform);
            if (!Matrix4x4.Invert(transform, out var inverse)) continue;
            var constants = new Constants { Model = transform, ViewProjection = frame.ViewProjection, Normal = Matrix4x4.Transpose(inverse) };
            foreach (var part in gpu.Parts)
            {
                constants.Color = part.Color with { W = opacity };
                Context.UpdateSubresource(constants, _constants);
                Context.IASetVertexBuffer(0, part.Vertices, 24); Context.IASetVertexBuffer(1, part.Weights, 64);
                Context.IASetIndexBuffer(part.Indices, Format.R32_UInt, 0);
                Context.DrawIndexed(part.Count, 0, 0); DrawCalls++; DrawnTriangles += part.Count / 3;
            }
        }
        Context.VSSetShaderResource(0, null); Context.OMSetBlendState(null);
    }

    private void DisposePuppets()
    {
        Puppets = [];
        foreach (var model in _puppetModels.Values) model.Dispose(); _puppetModels.Clear(); PuppetGpuBytes = 0;
        _puppetBoneView?.Dispose(); _puppetBones?.Dispose(); _puppetVs?.Dispose(); _puppetPs?.Dispose();
        _puppetLayout?.Dispose(); _puppetBlend?.Dispose(); _puppetTransparentDepth?.Dispose();
    }

    private const string PuppetShader = """
    cbuffer Frame : register(b0) { row_major float4x4 Model; row_major float4x4 VP; row_major float4x4 Normal; float4 Color; };
    struct Bone { row_major float4x4 skin; };
    StructuredBuffer<Bone> Bones : register(t0);
    struct Input { float3 position:POSITION; float3 normal:NORMAL; float4 joints0:BLENDINDICES0; float4 weights0:BLENDWEIGHT0; float4 joints1:BLENDINDICES1; float4 weights1:BLENDWEIGHT1; };
    struct Output { float4 position:SV_POSITION; float3 normal:NORMAL; float4 color:COLOR; float3 world:TEXCOORD0; };
    Output VS(Input v) {
        float4 p=0; float3 n=0;
        [unroll] for (uint k=0;k<4;k++) {
            p += mul(float4(v.position,1),Bones[(uint)v.joints0[k]].skin)*v.weights0[k];
            p += mul(float4(v.position,1),Bones[(uint)v.joints1[k]].skin)*v.weights1[k];
            n += mul(float4(v.normal,0),Bones[(uint)v.joints0[k]].skin).xyz*v.weights0[k];
            n += mul(float4(v.normal,0),Bones[(uint)v.joints1[k]].skin).xyz*v.weights1[k];
        }
        Output o; float4 world=mul(float4(p.xyz,1),Model); o.position=mul(world,VP);
        o.normal=mul(float4(n,0),Normal).xyz; o.color=Color; o.world=world.xyz; return o;
    }
    """ + ShadeFunction + """
    float4 PS(Output v, bool front:SV_IsFrontFace):SV_TARGET { float4 c=Shade(v.color.rgb,v.normal,v.world,front); c.a=v.color.a; return c; }
    """;
}
