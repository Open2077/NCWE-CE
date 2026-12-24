// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using NCWE.Core;
using Vortice.D3DCompiler;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace NCWE.Render;

// Game materials on what is near the camera (Material shading): within MaterialRange, a mesh
// whose surface (UV0 + materials, see NCWE.Core.Materials) has been read draws its parts with
// their textures and a physically based model (sun, sky light and reflections, tone mapping);
// farther, and until its surface arrives, it keeps its flat color, lit the same way.
// - Surfaces, textures and multilayer masks load on the thread pool and are created on it
//   (the device is free-threaded); the frame only registers what arrived.
// - Textures are uploaded block-compressed as the game ships them (no decoding), capped at
//   TextureLimit pixels, within TextureBudget bytes (least recently drawn evicted first).
// - Multilayered surfaces are composited per pixel like the engine: each layer's shared
//   textures tiled and recolored, blended through the mesh's mask.
// - Glass, water and decals draw after the opaque world, blended, without writing depth.
public sealed partial class D3DRenderer
{
    public IMaterialSource? MaterialSource { get; set; }
    // Metres from the camera within which game materials are drawn (0: off).
    public float MaterialRange { get; set; } = 120;
    public int TextureLimit { get; set; } = 1024;
    public long TextureBudget { get; set; } = 1536L << 20;
    // The budget in force now (TextureBudget, or less while the card is short of memory).
    public long TextureBudgetNow { get; private set; } = 1536L << 20;
    public bool GameMaterials => MaterialSource is not null && MaterialRange > 0 && Shading == SceneShading.Material;
    // Diagnostics.
    public int SurfaceCount => _surfaceEntries.Count(e => e.Value.Ready);
    public int TextureCount => _textures.Count(t => t.Value.View is not null);
    public long TextureBytes => _textureBytes;
    public int MaterialLoads => _surfaceLoads + _textureLoads;
    public int MaterialDraws { get; private set; }
    // Of the material draws of the last frame: those whose material was already the one bound.
    public int MaterialBindsSkipped { get; private set; }

    private const int MaxLayers = 20, MaxSurfaceLoads = 6, MaxTextureLoads = 10;

    // --- Surfaces -------------------------------------------------------------------------------
    private sealed class SurfaceEntry
    {
        public MeshSurface? Surface;
        public ID3D11Buffer?[] Uvs = [];
        public bool Ready, Failed;
        public string? Problem;
        public long LastUsed;
        public readonly Dictionary<string, GpuMaterial?[]> Materials = new(StringComparer.Ordinal);
        public void Dispose() { foreach (var uv in Uvs) uv?.Dispose(); Uvs = []; }
    }
    private readonly Dictionary<ulong, SurfaceEntry> _surfaceEntries = [];
    private readonly ConcurrentQueue<(ulong Hash, MeshSurface? Surface, ID3D11Buffer?[] Uvs)> _surfaceArrivals = new();
    private readonly Dictionary<ulong, float> _surfaceWanted = [];
    // Meshes that wear another mesh's surface (bent road pieces and cables: their template's).
    private readonly Dictionary<ulong, ulong> _surfaceAliases = [];
    private readonly Dictionary<ulong, int[]> _worldVertexCounts = [];
    private int _surfaceLoads;
    private CancellationTokenSource _materialCancel = new();

    // --- Textures -------------------------------------------------------------------------------
    private sealed class TextureEntry { public ID3D11ShaderResourceView? View; public long Bytes, LastUsed; public bool Loading, Failed; }
    private readonly Dictionary<(ulong Hash, bool Mask), TextureEntry> _textures = [];
    private readonly ConcurrentQueue<((ulong, bool) Key, ID3D11ShaderResourceView? View, long Bytes)> _textureArrivals = new();
    private readonly Queue<(ulong, bool)> _textureQueue = new();
    // Textures read at their full size (the sky's: see SurfaceMaterial.Backdrop), a handful.
    private readonly HashSet<ulong> _wholeTextures = [];
    private const int WholeTextureLimit = 4096;
    private int _textureLoads;
    private long _textureBytes, _arrivalGeneration, _evictionGeneration;

    // --- Materials --------------------------------------------------------------------------------
    private sealed class GpuMaterial(SurfaceMaterial source)
    {
        public SurfaceMaterial Source { get; } = source;
        public ID3D11Buffer? Constants;
        public ID3D11ShaderResourceView?[] Views = [];
        public uint Start = 4;
        public long Arrival = -1, Eviction = -1;
        public int Missing = int.MaxValue;
        // The textures it shows (those that are there), and the frame they were last marked as used.
        public TextureEntry[] Entries = [];
        public long Touched = -1;
    }
    private readonly Dictionary<string, GpuMaterial> _gpuMaterials = new(StringComparer.Ordinal);
    private readonly float[] _materialScratch = new float[(8 + MaxLayers * 5) * 4];

    private ID3D11VertexShader _materialVs = null!;
    private ID3D11PixelShader _standardPs = null!, _multilayerPs = null!, _glassPs = null!, _waterPs = null!, _decalPs = null!, _windowPs = null!, _flatLitPs = null!, _surfaceLitPs = null!;
    private ID3D11SamplerState _materialSampler = null!;
    private ID3D11BlendState _premultiplied = null!;
    private ID3D11DepthStencilState _transparentDepth = null!;
    private ID3D11RasterizerState _decalRasterizer = null!, _decalCullBack = null!, _decalCullMirrored = null!;
    private ID3D11Buffer _materialFrame = null!;
    private readonly long _startTicks = System.Diagnostics.Stopwatch.GetTimestamp();

    [StructLayout(LayoutKind.Sequential)]
    private struct MaterialFrame { public Vector4 TimeExposure, SunColor; }

    private void CreateMaterialPipeline()
    {
        var vs = ShaderCache.Compile(MaterialShader, "VS", "NCWE.Material", "vs_5_0");
        _materialVs = Device.CreateVertexShader(vs.Span);
        ID3D11PixelShader Ps(string entry) => Device.CreatePixelShader(ShaderCache.Compile(MaterialShader, entry, "NCWE.Material", "ps_5_0").Span);
        _standardPs = Ps("StandardPS"); _multilayerPs = Ps("MultilayerPS"); _glassPs = Ps("GlassPS"); _waterPs = Ps("WaterPS");
        _hologramPs = Ps("HologramPS"); _screenPs = Ps("ScreenTransparentPS");
        _decalPs = Ps("DecalPS"); _windowPs = Ps("WindowPS"); _flatLitPs = Ps("FlatPS"); _surfaceLitPs = Ps("BakedPS");
        _materialSampler = Device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.Anisotropic, AddressU = TextureAddressMode.Wrap, AddressV = TextureAddressMode.Wrap, AddressW = TextureAddressMode.Wrap,
            MaxAnisotropy = 8, ComparisonFunc = ComparisonFunction.Never, MinLOD = 0, MaxLOD = float.MaxValue
        });
        var blend = new BlendDescription();
        blend.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true, SourceBlend = Blend.One, DestinationBlend = Blend.InverseSourceAlpha, BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.One, DestinationBlendAlpha = Blend.InverseSourceAlpha, BlendOperationAlpha = BlendOperation.Add, RenderTargetWriteMask = ColorWriteEnable.All
        };
        _premultiplied = Device.CreateBlendState(blend);
        _transparentDepth = Device.CreateDepthStencilState(new DepthStencilDescription { DepthEnable = true, DepthWriteMask = DepthWriteMask.Zero, DepthFunc = ComparisonFunction.GreaterEqual });
        _decalRasterizer = Device.CreateRasterizerState(new RasterizerDescription { FillMode = FillMode.Solid, CullMode = CullMode.None, DepthClipEnable = true, MultisampleEnable = SampleCount > 1, DepthBias = 48, SlopeScaledDepthBias = 1.5f });
        _decalCullBack = Device.CreateRasterizerState(new RasterizerDescription { FillMode = FillMode.Solid, CullMode = CullMode.Back, FrontCounterClockwise = FrontCounterClockwise, DepthClipEnable = true, MultisampleEnable = SampleCount > 1, DepthBias = 48, SlopeScaledDepthBias = 1.5f });
        _decalCullMirrored = Device.CreateRasterizerState(new RasterizerDescription { FillMode = FillMode.Solid, CullMode = CullMode.Front, FrontCounterClockwise = FrontCounterClockwise, DepthClipEnable = true, MultisampleEnable = SampleCount > 1, DepthBias = 48, SlopeScaledDepthBias = 1.5f });
        _materialFrame = Device.CreateBuffer((uint)Marshal.SizeOf<MaterialFrame>(), BindFlags.ConstantBuffer);
        // A quarter of the video memory (the world's meshes take up to half of it): 4 GiB on a
        // 16 GiB card. It was capped at 1.5 GiB, less than what 600 m of a dense district wears:
        // turning the head then threw textures out and read them again, without end.
        TextureBudget = Math.Clamp((long)DedicatedVideoMemory / 4, 256L << 20, PerfSwitches.On("texture-budget") ? 4096L << 20 : 1536L << 20);
    }

    // Night: a little more exposure, so lit windows and neons read as they do after dusk.
    private void UpdateMaterialFrame()
    {
        double seconds = System.Diagnostics.Stopwatch.GetElapsedTime(_startTicks).TotalSeconds;
        bool night = LightsOnly && _worldInstances is not null;
        Context.UpdateSubresource(new MaterialFrame { TimeExposure = new(MaterialTime(seconds), FrameExposure(night ? 1.6f : 1f), night ? 1 : 0, 0), SunColor = SunColorNow(new(2.7f, 2.58f, 2.38f, 0)) }, _materialFrame);
        Context.PSSetConstantBuffer(4, _materialFrame);
    }

    // --- Requests (UI thread) -----------------------------------------------------------------------

    // A mesh built from another one (same parts, same vertices) reads that one's surface.
    public void AliasSurface(ulong mesh, ulong source) => _surfaceAliases[mesh] = source;

    // Called by the cull pass for each instance drawn within range.
    private void WantSurface(ulong mesh, float distance)
    {
        if (_surfaceWanted.TryGetValue(mesh, out var known) && known <= distance) return;
        _surfaceWanted[mesh] = distance;
    }

    private SurfaceEntry? ReadySurface(ulong mesh)
    {
        if (!_surfaceEntries.TryGetValue(mesh, out var entry) || !entry.Ready) return null;
        entry.LastUsed = _frameNumber;
        return entry;
    }

    // Once per frame: registers arrivals, starts the nearest wanted loads, keeps the budget.
    private void PumpMaterials()
    {
        MaterialDataDrained();
        while (_surfaceArrivals.TryDequeue(out var arrival))
        {
            _surfaceLoads--;
            if (!_surfaceEntries.TryGetValue(arrival.Hash, out var entry)) { foreach (var uv in arrival.Uvs) uv?.Dispose(); continue; }
            // The surface must describe the parts the world draws (same count, same vertices).
            bool matches = arrival.Surface is { } s && _worldVertexCounts.TryGetValue(arrival.Hash, out var counts) && counts.AsSpan().SequenceEqual(s.VertexCounts);
            if (!matches)
            {
                foreach (var uv in arrival.Uvs) uv?.Dispose();
                entry.Failed = true;
                entry.Problem = arrival.Surface is null ? "no surface (not in the archives, or unreadable)"
                    : $"parts differ: world [{string.Join(",", _worldVertexCounts.GetValueOrDefault(arrival.Hash) ?? [])}] surface [{string.Join(",", arrival.Surface.VertexCounts)}]";
                continue;
            }
            // The UVs live in the GPU buffers now: the entry keeps the surface without its copies.
            entry.Surface = arrival.Surface! with { Uvs = [] }; entry.Uvs = arrival.Uvs; entry.Ready = true; entry.LastUsed = _frameNumber;
        }
        while (_textureArrivals.TryDequeue(out var arrival))
        {
            _textureLoads--;
            if (!_textures.TryGetValue(arrival.Key, out var entry)) { arrival.View?.Dispose(); continue; }
            entry.Loading = false;
            if (arrival.View is null) { entry.Failed = true; _arrivalGeneration++; continue; }
            entry.View = arrival.View; entry.Bytes = arrival.Bytes; entry.LastUsed = _frameNumber;
            _textureBytes += arrival.Bytes; _arrivalGeneration++;
        }
        if (MaterialSource is { } source && _surfaceWanted.Count > 0)
        {
            foreach (var (hash, _) in _surfaceWanted.OrderBy(w => w.Value))
            {
                if (_surfaceLoads >= MaxSurfaceLoads) break;
                if (_surfaceEntries.ContainsKey(hash)) continue;
                _surfaceEntries[hash] = new SurfaceEntry { LastUsed = _frameNumber };
                _surfaceLoads++;
                var token = _materialCancel.Token;
                ulong read = _surfaceAliases.GetValueOrDefault(hash, hash);
                _ = Task.Run(async () =>
                {
                    MeshSurface? surface = null; ID3D11Buffer?[] uvs = [];
                    try
                    {
                        surface = await source.ReadSurfaceAsync(read, token).ConfigureAwait(false);
                        if (surface is not null) uvs = surface.Uvs.Select(uv => uv is { Length: > 0 } ? Device.CreateBuffer(uv, BindFlags.VertexBuffer) : null).ToArray();
                    }
                    catch (Exception) { surface = null; }
                    _surfaceArrivals.Enqueue((hash, surface, uvs));
                    MaterialDataLanded();
                });
            }
        }
        _surfaceWanted.Clear();
        if (MaterialSource is { } textures)
            while (_textureLoads < MaxTextureLoads && _textureQueue.TryDequeue(out var key))
            {
                if (!_textures.TryGetValue(key, out var entry) || !entry.Loading || entry.View is not null) continue;
                _textureLoads++;
                int limit = _wholeTextures.Contains(key.Item1) ? WholeTextureLimit : TextureLimit; var token = _materialCancel.Token;
                _ = Task.Run(async () =>
                {
                    ID3D11ShaderResourceView? view = null; long bytes = 0;
                    try
                    {
                        if (key.Item2) { if (await textures.ReadMaskAsync(key.Item1, Math.Min(limit, 512), token).ConfigureAwait(false) is { } mask) (view, bytes) = CreateMaskTexture(mask); }
                        else if (await textures.ReadTextureAsync(key.Item1, limit, token).ConfigureAwait(false) is { } data) (view, bytes) = CreateGameTexture(data);
                    }
                    catch (Exception) { view?.Dispose(); view = null; }
                    _textureArrivals.Enqueue((key, view, bytes));
                    MaterialDataLanded();
                });
            }
        EvictMaterials();
    }

    // The frame that was drawn a given time ago (what was used since is "warm"): a count of frames
    // says nothing of time when the frame rate goes from 20 to 165.
    private readonly Queue<(long Frame, long Ticks)> _frameClock = new();
    private long _nextEviction;
    private long FrameSecondsAgo(double seconds)
    {
        long before = System.Diagnostics.Stopwatch.GetTimestamp() - (long)(seconds * System.Diagnostics.Stopwatch.Frequency);
        // Nothing is that old while the oldest frame remembered is more recent.
        long frame = long.MinValue;
        foreach (var (f, ticks) in _frameClock) { if (ticks > before) break; frame = f; }
        return frame;
    }

    private void EvictMaterials()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        _frameClock.Enqueue((_frameNumber, now));
        while (_frameClock.Count > 2 && now - _frameClock.Peek().Ticks > 90 * System.Diagnostics.Stopwatch.Frequency) _frameClock.Dequeue();
        if (!PerfSwitches.On("texture-eviction")) { EvictMaterialsByFrames(); return; }
        // Twice a second is enough, and over the budget only.
        if (now < _nextEviction) return;
        _nextEviction = now + System.Diagnostics.Stopwatch.Frequency / 2;
        // The budget is the card's share (TextureBudget), less when the system grants this process
        // less video memory than it uses: the game running beside the editor fills the card, and
        // textures kept beyond what is granted would be moved to the main memory, a stall each time.
        long budget = TextureBudget;
        if (PerfSwitches.On("texture-budget") && VideoMemory() is { } video)
        {
            // What is granted, less the meshes, the instances and the render targets (the usage the
            // system reports is no guide: it leaves out what it already moved off the card).
            long room = video.Budget - WorldGpuBytes - (768L << 20);
            budget = Math.Clamp(room, Math.Min(TextureBudget, 768L << 20), TextureBudget);
        }
        TextureBudgetNow = budget;
        if (_textureBytes > budget)
        {
            // What was not drawn for ten seconds goes first, least recently used first. A view that
            // wears more than the budget keeps what it shows (it would be read again at once);
            // past a quarter above the budget, what was not drawn this last second goes too.
            long cold = FrameSecondsAgo(10), recent = FrameSecondsAgo(1);
            long target = budget / 10 * 9, hard = budget / 4 * 5;
            bool evicted = false;
            foreach (var (key, entry) in _textures.Where(t => t.Value.View is not null && t.Value.LastUsed < recent).OrderBy(t => t.Value.LastUsed).ToArray())
            {
                if (_textureBytes <= target) break;
                if (entry.LastUsed >= cold && _textureBytes <= hard) break;
                entry.View!.Dispose(); _textureBytes -= entry.Bytes;
                _textures.Remove(key); evicted = true;
            }
            // Materials look their textures up again only when one of them left.
            if (evicted) _evictionGeneration++;
        }
        // Surfaces (a mesh's texture coordinates and materials): a minute unused, beyond a count that follows the card's memory.
        int most = (int)Math.Clamp((long)DedicatedVideoMemory / (1L << 30) * 600, 2500, 12000);
        if (_surfaceEntries.Count > most)
        {
            long unused = FrameSecondsAgo(60);
            foreach (var (hash, entry) in _surfaceEntries.Where(e => e.Value.Ready && e.Value.LastUsed < unused).OrderBy(e => e.Value.LastUsed).Take(_surfaceEntries.Count - most * 4 / 5).ToArray())
            { entry.Dispose(); _surfaceEntries.Remove(hash); }
        }
    }

    // As it was (NCWE_PERF_OFF=texture-eviction): by counts of frames.
    private void EvictMaterialsByFrames()
    {
        if (_textureBytes > TextureBudget)
        {
            long target = TextureBudget / 10 * 9;
            foreach (var (key, entry) in _textures.Where(t => t.Value.View is not null && t.Value.LastUsed < _frameNumber - 30).OrderBy(t => t.Value.LastUsed).ToArray())
            {
                if (_textureBytes <= target) break;
                entry.View!.Dispose(); _textureBytes -= entry.Bytes;
                _textures.Remove(key);
            }
            _evictionGeneration++;
        }
        if (_surfaceEntries.Count > 2500 && _frameNumber % 60 == 0)
            foreach (var (hash, entry) in _surfaceEntries.Where(e => e.Value.Ready && e.Value.LastUsed < _frameNumber - 600).OrderBy(e => e.Value.LastUsed).Take(_surfaceEntries.Count - 2000).ToArray())
            { entry.Dispose(); _surfaceEntries.Remove(hash); }
    }

    // A texture's view, or null while it loads (asked for the first time: queued). whole: at its
    // full size, whatever TextureLimit says (the sky's pictures, seen across the whole view).
    private ID3D11ShaderResourceView? TextureView(ulong hash, bool mask, out bool pending, bool whole = false)
    {
        pending = false;
        if (hash == 0) return null;
        if (_textures.TryGetValue((hash, mask), out var entry))
        {
            if (entry.View is not null) { entry.LastUsed = _frameNumber; return entry.View; }
            pending = entry.Loading;
            return null;
        }
        if (MaterialSource is null) return null;
        _textures[(hash, mask)] = new TextureEntry { Loading = true, LastUsed = _frameNumber };
        if (whole) _wholeTextures.Add(hash);
        _textureQueue.Enqueue((hash, mask));
        pending = true;
        return null;
    }

    // --- GPU resources (thread pool) -----------------------------------------------------------------

    private (ID3D11ShaderResourceView, long) CreateGameTexture(TextureData data)
    {
        var format = data.Encoding switch
        {
            TextureEncoding.BC1 => data.Srgb ? Format.BC1_UNorm_SRgb : Format.BC1_UNorm,
            TextureEncoding.BC2 => data.Srgb ? Format.BC2_UNorm_SRgb : Format.BC2_UNorm,
            TextureEncoding.BC3 => data.Srgb ? Format.BC3_UNorm_SRgb : Format.BC3_UNorm,
            TextureEncoding.BC4 => Format.BC4_UNorm,
            TextureEncoding.BC5 => Format.BC5_UNorm,
            TextureEncoding.BC7 => data.Srgb ? Format.BC7_UNorm_SRgb : Format.BC7_UNorm,
            TextureEncoding.R8 => Format.R8_UNorm,
            _ => data.Srgb ? Format.R8G8B8A8_UNorm_SRgb : Format.R8G8B8A8_UNorm
        };
        var handles = data.Mips.Select(m => GCHandle.Alloc(m, GCHandleType.Pinned)).ToArray();
        try
        {
            var initial = data.Mips.Select((m, i) => new SubresourceData(handles[i].AddrOfPinnedObject(), (uint)data.RowPitches[i])).ToArray();
            using var texture = Device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)data.Width, Height = (uint)data.Height, MipLevels = (uint)data.Mips.Length, ArraySize = 1, Format = format,
                SampleDescription = new(1, 0), Usage = ResourceUsage.Immutable, BindFlags = BindFlags.ShaderResource
            }, initial);
            return (Device.CreateShaderResourceView(texture), data.Bytes);
        }
        finally { foreach (var h in handles) h.Free(); }
    }

    // One R8 slice per layer, with a box-filtered mip chain.
    private (ID3D11ShaderResourceView, long) CreateMaskTexture(MaskData mask)
    {
        int levels = 1; for (int s = Math.Max(mask.Width, mask.Height); s > 1; s /= 2) levels++;
        var subresources = new List<byte[]>(); var pitches = new List<int>(); long bytes = 0;
        for (int layer = 0; layer < mask.Layers; layer++)
        {
            int w = mask.Width, h = mask.Height;
            var level = mask.Pixels.AsSpan(layer * w * h, w * h).ToArray();
            for (int l = 0; l < levels; l++)
            {
                subresources.Add(level); pitches.Add(w); bytes += level.Length;
                int nw = Math.Max(1, w / 2), nh = Math.Max(1, h / 2);
                var next = new byte[nw * nh];
                for (int y = 0; y < nh; y++)
                    for (int x = 0; x < nw; x++)
                    {
                        int x0 = Math.Min(x * 2, w - 1), x1 = Math.Min(x * 2 + 1, w - 1), y0 = Math.Min(y * 2, h - 1), y1 = Math.Min(y * 2 + 1, h - 1);
                        next[y * nw + x] = (byte)((level[y0 * w + x0] + level[y0 * w + x1] + level[y1 * w + x0] + level[y1 * w + x1] + 2) / 4);
                    }
                level = next; w = nw; h = nh;
            }
        }
        var handles = subresources.Select(m => GCHandle.Alloc(m, GCHandleType.Pinned)).ToArray();
        try
        {
            var initial = subresources.Select((m, i) => new SubresourceData(handles[i].AddrOfPinnedObject(), (uint)pitches[i])).ToArray();
            using var texture = Device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)mask.Width, Height = (uint)mask.Height, MipLevels = (uint)levels, ArraySize = (uint)mask.Layers, Format = Format.R8_UNorm,
                SampleDescription = new(1, 0), Usage = ResourceUsage.Immutable, BindFlags = BindFlags.ShaderResource
            }, initial);
            return (Device.CreateShaderResourceView(texture), bytes);
        }
        finally { foreach (var h in handles) h.Free(); }
    }

    // --- Material binding (UI thread) ------------------------------------------------------------------

    private GpuMaterial?[] MaterialsFor(SurfaceEntry entry, string? appearance)
    {
        string name = appearance ?? "default";
        if (entry.Materials.TryGetValue(name, out var known)) return known;
        var sources = entry.Surface!.For(name) ?? [];
        var result = new GpuMaterial?[sources.Length];
        for (int i = 0; i < sources.Length; i++)
            if (sources[i] is { } s) result[i] = _gpuMaterials.TryGetValue(s.Key, out var shared) ? shared : _gpuMaterials[s.Key] = new GpuMaterial(s);
        return entry.Materials[name] = result;
    }

    // The material whose constants and textures are bound (while the world's batches are drawn: see DrawBatches).
    private GpuMaterial? _boundMaterial;
    private bool _bindOnce;
    private readonly List<TextureEntry> _entryScratch = [];

    // A material made ready to be bound from any thread: put together again when a texture of
    // its own arrived or left, its textures marked as used (once per frame).
    private void PrepareMaterial(GpuMaterial m)
    {
        if (m.Eviction != _evictionGeneration || (m.Missing > 0 && m.Arrival != _arrivalGeneration)) { RefreshMaterial(m); m.Touched = _frameNumber; }
        else if (m.Touched != _frameNumber) { m.Touched = _frameNumber; foreach (var entry in m.Entries) entry.LastUsed = _frameNumber; }
    }

    private void BindMaterial(GpuMaterial m)
    {
        if (m.Eviction != _evictionGeneration || (m.Missing > 0 && m.Arrival != _arrivalGeneration)) { RefreshMaterial(m); m.Touched = _frameNumber; _boundMaterial = null; }
        else if (!_bindOnce) TouchTextures(m);
        // Its textures are kept from eviction once per frame, through the entries found when it was last put together.
        else if (m.Touched != _frameNumber) { m.Touched = _frameNumber; foreach (var entry in m.Entries) entry.LastUsed = _frameNumber; }
        // Parts drawn one after the other with the same material bind it once.
        if (_bindOnce && ReferenceEquals(_boundMaterial, m)) { MaterialBindsSkipped++; return; }
        _boundMaterial = m;
        Context.PSSetConstantBuffer(3, m.Constants);
        Context.PSSetShaderResources(m.Start, (uint)m.Views.Length, m.Views!);
    }

    // Keeps the textures of a drawn material from being evicted.
    private void TouchTextures(GpuMaterial m)
    {
        var s = m.Source;
        if (s.Kind == SurfaceKind.Multilayer)
        {
            Touch(s.Mask, true); Touch(s.GlobalNormal, false); Touch(s.BaseColor, false);
            foreach (var l in s.Layers) { Touch(l.Color, false); Touch(l.Normal, false); Touch(l.Roughness, false); Touch(l.Metalness, false); Touch(LayerMicroblends.Get(l)?.Texture ?? 0, false); }
        }
        else
        {
            Touch(s.BaseColor, false); Touch(s.Normal, false); Touch(s.Roughness, false); Touch(s.Metalness, false); Touch(s.Emissive, false); Touch(Holograms.Get(s)?.Diffuse ?? 0, false); Touch(s.Clouds, false);
            if (s.DetailSize > 0 && s.Layers.Length > 0) { Touch(s.Layers[0].Color, false); Touch(s.Layers[0].Normal, false); Touch(s.Layers[0].Roughness, false); }
        }
        void Touch(ulong hash, bool mask) { if (hash != 0 && _textures.TryGetValue((hash, mask), out var e)) e.LastUsed = _frameNumber; }
    }

    private void RefreshMaterial(GpuMaterial m)
    {
        var s = m.Source;
        TransparentTemplates.NoteDrawn(s);
        m.Arrival = _arrivalGeneration; m.Eviction = _evictionGeneration;
        int missing = 0;
        _entryScratch.Clear();
        ID3D11ShaderResourceView? View(ulong hash, bool mask, uint bit, ref uint flags, uint pendingBit = 0)
        {
            var view = TextureView(hash, mask, out bool pending, s.Backdrop);
            if (pending) { missing++; flags |= pendingBit; }
            if (view is not null) { flags |= bit; if (_textures.TryGetValue((hash, mask), out var shown)) _entryScratch.Add(shown); }
            return view;
        }
        var f = _materialScratch; Array.Clear(f);
        var u = MemoryMarshal.Cast<float, uint>(f.AsSpan());
        void Set(int index, Vector4 v) { f[index * 4] = v.X; f[index * 4 + 1] = v.Y; f[index * 4 + 2] = v.Z; f[index * 4 + 3] = v.W; }
        uint flags = 0;
        if (s.Kind == SurfaceKind.Multilayer)
        {
            int count = Math.Min(s.Layers.Length, MaxLayers);
            if (m.Views.Length != 104) m.Views = new ID3D11ShaderResourceView?[104];
            Array.Clear(m.Views);
            m.Views[0] = View(s.Mask, true, 32, ref flags);
            m.Views[1] = View(s.GlobalNormal, false, 64, ref flags);
            // Terrain cells (UVs from the position): their global normal is a world-space normal,
            // and their tint (BaseColor, 0.5 neutral) multiplies the layers, as in the game.
            // Their layers are also projected from the sides on slopes (8192, UVs per metre in UvXform).
            if (s.GeneratedUv != default)
            {
                if ((flags & 64) != 0) flags |= 128;
                m.Views[2] = View(s.BaseColor, false, 4096, ref flags);
                flags |= 8192;
                Set(1, s.GeneratedUv);
            }
            for (int i = 0; i < count; i++)
            {
                var l = s.Layers[i]; uint layerFlags = 0;
                m.Views[4 + i] = View(l.Color, false, 1, ref layerFlags);
                m.Views[24 + i] = View(l.Normal, false, 2, ref layerFlags);
                m.Views[44 + i] = View(l.Roughness, false, 4, ref layerFlags);
                m.Views[64 + i] = View(l.Metalness, false, 8, ref layerFlags);
                int b = 8 + i * 5;
                Set(b, new(l.ColorScale, l.Opacity)); Set(b + 1, new(l.Tile, l.Offset.X, l.Offset.Y, l.NormalStrength));
                Set(b + 2, l.RoughLevels); Set(b + 3, l.MetalLevels);
                if (LayerMicroblends.Get(l) is { } microblend)
                {
                    m.Views[84 + i] = View(microblend.Texture, false, 16, ref layerFlags);
                    u[(b + 4) * 4 + 1] = BitConverter.SingleToUInt32Bits(microblend.Tile);
                    u[(b + 4) * 4 + 2] = LayerMicroblends.PackHalves(microblend.Contrast, microblend.NormalStrength);
                    u[(b + 4) * 4 + 3] = LayerMicroblends.PackHalves(microblend.OffsetU, microblend.OffsetV);
                }
                u[(b + 4) * 4] = layerFlags;
            }
            u[6 * 4 + 1] = (uint)count;
            Set(3, new(s.NormalStrength, 0, 0, 1));
            Set(7, s.GlobalNormalTransform);
        }
        else
        {
            bool detail = s.DetailSize > 0 && s.Layers.Length > 0;
            if (m.Views.Length != (detail ? 8 : 5)) m.Views = new ID3D11ShaderResourceView?[detail ? 8 : 5];
            m.Views[0] = View(s.BaseColor, false, 1, ref flags, 256);
            m.Views[1] = View(s.Normal, false, 2, ref flags);
            m.Views[2] = View(s.Roughness, false, 4, ref flags);
            m.Views[3] = View(s.Metalness, false, 8, ref flags);
            // The Earth's cloud cover takes the emissive map's place (32768): it has none.
            m.Views[4] = s.Clouds != 0 ? View(s.Clouds, false, 32768, ref flags) : View(s.Emissive, false, 16, ref flags);
            // Sky objects: no haze, no draw distance (16384).
            if (s.Backdrop) flags |= 16384;
            if (detail)
            {
                // The layer as the multilayered shader takes it, then where it stands in the bake.
                var l = s.Layers[0];
                m.Views[5] = View(l.Color, false, 512, ref flags);
                m.Views[6] = View(l.Normal, false, 1024, ref flags);
                m.Views[7] = View(l.Roughness, false, 2048, ref flags);
                Set(8, new(l.ColorScale, l.Opacity)); Set(9, new(l.Tile, l.Offset.X, l.Offset.Y, l.NormalStrength));
                Set(10, l.RoughLevels); Set(11, l.MetalLevels); Set(13, new(s.DetailBase, s.DetailSize));
            }
            Set(0, s.BaseColorScale); Set(1, s.UvTransform);
            Set(2, new(s.RoughnessScale, s.RoughnessBias, s.MetalnessScale, s.MetalnessBias));
            Set(3, new(s.NormalStrength, s.AlphaThreshold, s.EmissiveIntensity, s.Opacity));
            Set(4, new(s.EmissiveColor, 0)); Set(5, new(s.Tint, 0)); Set(7, s.Screen);
            if (s.BaseColor == 0) flags &= ~256u;
            // Light gradients: their parameters in the first layer's rows, for their own pixel stage.
            if (s.Gradient is { } g)
            {
                Set(8, new(g.Bottom, g.AdditiveAlphaBlend)); Set(9, new(g.Top, g.LerpGradient));
                Set(10, new(g.Multiplier, g.MinProximityAlpha, g.MaxProximityAlpha, g.DistanceToSurface));
                Set(11, new(g.GroundPosition, g.TopPosition, g.GradientDirection, g.RoundGradientPosition));
                Set(13, new(g.RoundGradientScale, 0, 0, 0));
            }
        }
        // Where a light gradient is drawn as a surface (the material's sphere, a mesh by itself), it is a light of its mean color.
        if (s.Kind != SurfaceKind.Multilayer && MaterialAnimation.Get(s) is { } motion)
        {
            if (s.Screen == default && motion.Atlas != default) Set(7, motion.Atlas);
            Set(18, motion.Motion); Set(19, motion.Blink);
        }
        if (s.Kind != SurfaceKind.Multilayer && Holograms.Get(s) is { } hologram)
        {
            if (hologram.Diffuse != 0 && m.Views.Length > 0) m.Views[0] = View(hologram.Diffuse, false, 1, ref flags);
            Set(8, new(hologram.SurfaceColor, hologram.Opacity));
            Set(9, new(hologram.SurfaceShadows, hologram.LightBleed));
            Set(10, new(hologram.FalloffColor, hologram.FresnelStrength));
            Set(11, new(hologram.DotsColor, hologram.DotsSize));
            Set(13, new(hologram.ScanlineDensity, hologram.ScanlineThickness, hologram.GlowStrength, hologram.DotsFresnelStrength));
            Set(14, new(hologram.FlickerChance, hologram.FlickerThreshold, hologram.Additive, hologram.Mode));
            Set(15, hologram.MaskUv);
        }
        if (s.Kind != SurfaceKind.Multilayer && TransparentScreens.Get(s) is { } screen)
        {
            Set(23, screen.Intensity);
            Set(24, new(screen.Separation, screen.Additive, 0, 0));
        }
        u[6 * 4] = flags; u[6 * 4 + 2] = (uint)(s.Kind == SurfaceKind.LightGradient ? SurfaceKind.Emissive : s.Kind);
        m.Missing = missing;
        m.Entries = _entryScratch.Count == m.Entries.Length && _entryScratch.SequenceEqual(m.Entries) ? m.Entries : [.. _entryScratch];
        m.Constants ??= Device.CreateBuffer((uint)(f.Length * 4), BindFlags.ConstantBuffer);
        Context.UpdateSubresource(f.AsSpan(), m.Constants);
    }

    private ID3D11PixelShader PixelShaderFor(SurfaceKind kind) => kind switch
    {
        SurfaceKind.Multilayer => _multilayerPs,
        SurfaceKind.Glass => _glassPs,
        SurfaceKind.Water => _waterPs,
        SurfaceKind.Decal => _decalPs,
        SurfaceKind.Window => _windowPs,
        _ => _standardPs
    };

    private void DisposeMaterials()
    {
        _materialCancel.Cancel();
        foreach (var entry in _surfaceEntries.Values) entry.Dispose();
        _surfaceEntries.Clear();
        foreach (var t in _textures.Values) t.View?.Dispose();
        _textures.Clear(); _textureBytes = 0;
        foreach (var m in _gpuMaterials.Values) m.Constants?.Dispose();
        _gpuMaterials.Clear();
        while (_surfaceArrivals.TryDequeue(out var a)) foreach (var uv in a.Uvs) uv?.Dispose();
        while (_textureArrivals.TryDequeue(out var t)) t.View?.Dispose();
        _materialVs?.Dispose(); _standardPs?.Dispose(); _multilayerPs?.Dispose(); _hologramPs?.Dispose(); _screenPs?.Dispose(); _glassPs?.Dispose(); _waterPs?.Dispose(); _decalPs?.Dispose(); _windowPs?.Dispose();
        _flatLitPs?.Dispose(); _surfaceLitPs?.Dispose(); _materialSampler?.Dispose(); _premultiplied?.Dispose(); _transparentDepth?.Dispose(); _decalRasterizer?.Dispose(); _decalCullBack?.Dispose(); _decalCullMirrored?.Dispose(); _materialFrame?.Dispose();
    }

    // Everything read from the archives is dropped (another game folder, another texture size).
    public void ResetMaterials()
    {
        _materialCancel.Cancel(); _materialCancel = new();
        foreach (var entry in _surfaceEntries.Values) entry.Dispose();
        _surfaceEntries.Clear();
        foreach (var t in _textures.Values) t.View?.Dispose();
        _textures.Clear(); _textureBytes = 0; _textureQueue.Clear();
        foreach (var m in _gpuMaterials.Values) m.Constants?.Dispose();
        _gpuMaterials.Clear();
        // Decal materials still loading keep their entry (their arrival settles the count).
        foreach (var hash in _decalEntries.Where(e => !e.Value.Loading).Select(e => e.Key).ToArray()) _decalEntries.Remove(hash);
        _evictionGeneration++;
    }

    // Diagnostics (automation): where a mesh's game materials stand.
    public object SurfaceDiagnostic(ulong mesh, string? appearance)
    {
        if (!_surfaceEntries.TryGetValue(mesh, out var entry)) return new { state = _worldVertexCounts.ContainsKey(mesh) ? "not requested (out of range, or never drawn in Material shading)" : "mesh not in the world" };
        if (entry.Failed) return new { state = "failed", problem = entry.Problem };
        if (!entry.Ready) return new { state = "loading" };
        var materials = MaterialsFor(entry, appearance);
        return new
        {
            state = "ready", parts = entry.Surface!.VertexCounts.Length, appearances = entry.Surface.Appearances.Keys.ToArray(),
            materials = materials.Select((m, i) => m is null ? new { part = i, kind = "none", key = "", baseColor = "", missing = 0, uv = i < entry.Uvs.Length && entry.Uvs[i] is not null }
                : new { part = i, kind = m.Source.Kind.ToString(), key = m.Source.Key, baseColor = m.Source.BaseColor.ToString("x16"), missing = m.Missing == int.MaxValue ? -1 : m.Missing, uv = i < entry.Uvs.Length && entry.Uvs[i] is not null }).ToArray()
        };
    }

    // A mesh left the world (or was replaced): its surface goes too.
    private void ForgetSurface(ulong hash)
    {
        _worldVertexCounts.Remove(hash);
        if (_surfaceEntries.Remove(hash, out var entry)) entry.Dispose();
    }

    // --- Shaders -----------------------------------------------------------------------------------------
    private const string MaterialShader = LowerFunction + """
    cbuffer Frame : register(b0) { row_major float4x4 VP; float4 Eye; float4 Origin; };
    cbuffer Lighting : register(b1) { row_major float4x4 InverseVP; float4 EyeFog; float4 Sun; float4 Horizon; float4 Zenith; float4 Ground; float4 LightInfo; float4 StoreyCut; };
    cbuffer Part : register(b2) { float4 PartColor; };
    struct Layer { float4 color; float4 tile; float4 rough; float4 metal; uint4 flags; };
    // Aux: multilayered, the global normal's UV scale and bias; others, the screen (atlas columns,
    // rows, frames per second, picture read top-down).
    cbuffer Material : register(b3) { float4 BaseScale; float4 UvXform; float4 RoughMetal; float4 Misc; float4 EmissiveColor; float4 Tint; uint4 Flags; float4 Aux; Layer Layers[20]; };
    cbuffer MaterialFrame : register(b4) { float4 TimeExposure; float4 SunColor; };
    struct Instance { float4 r0, r1, r2, t, n0, n1, n2, color; };
    StructuredBuffer<Instance> Instances : register(t0);
    Texture2D Baked : register(t1);
    struct PreviewLight { float3 position; float radius; float3 color; float spot; float3 direction; float cosOuter; float cosInner; float3 pad; };
    StructuredBuffer<PreviewLight> PreviewLights : register(t3);
    // Light channels (Lights/LightChannels.cs): the volumes near the camera, LightInfo.w of them.
    struct ChannelVolume { float4 i0, i1, i2, rect, height, poly; };
    StructuredBuffer<ChannelVolume> ChannelVolumes : register(t120);
    // A volume whose outline is not its rectangle: poly = (first point, count) in ChannelPoints, even-odd rule.
    StructuredBuffer<float2> ChannelPoints : register(t119);
    bool ChannelPolygon(float2 q, float4 poly) {
      bool inside = false; uint first = (uint)poly.x, count = (uint)poly.y;
      for (uint i = 0, j = count - 1; i < count; j = i++) { float2 a = ChannelPoints[first + i], b = ChannelPoints[first + j];
        if ((a.y > q.y) != (b.y > q.y) && q.x < (b.x - a.x)*(q.y - a.y)/(b.y - a.y) + a.x) inside = !inside; }
      return inside;
    }
    uint PixelChannels(float3 p) {
      uint c = 0; uint n = (uint)abs(LightInfo.w);
      for (uint k = 0; k < n; k++) {
        ChannelVolume v = ChannelVolumes[k];
        float3 q = float3(dot(p, v.i0.xyz) + v.i0.w, dot(p, v.i1.xyz) + v.i1.w, dot(p, v.i2.xyz) + v.i2.w);
        if (q.x >= v.rect.x && q.x <= v.rect.y && q.y >= v.rect.z && q.y <= v.rect.w && q.z >= v.height.x && q.z <= v.height.y && (v.poly.y < 3 || ChannelPolygon(q.xy, v.poly))) c |= (uint)v.height.z;
      }
      return c == 0 ? 256u : c;
    }
    uint LightChannelOf(PreviewLight l) { uint c = (uint)l.pad.x; return c == 0 ? 256u : c; }
    // Shadows (Shadows/ShadowMaps.cs): pad.z = cube slot + 1, faces drawn left-handed, depth 0..1, near 0.05, far the radius.
    TextureCubeArray<float> ShadowMaps : register(t121);
    SamplerComparisonState ShadowCmp : register(s7);
    float LightShadow(PreviewLight l, float3 p) {
      if (l.pad.z < .5) return 1;
      float3 v = p - l.position; float z = max(abs(v.x), max(abs(v.y), abs(v.z)));
      float n = .05, f = max(l.radius, .2);
      float depth = f/(f - n) - f*n/((f - n)*max(z, n));
      return ShadowMaps.SampleCmpLevelZero(ShadowCmp, float4(v, l.pad.z - 1), depth);
    }
    // Light grid (Lights/LightGrid.cs): the lights of the pixel's cell, or all of them outside the grid.
    StructuredBuffer<uint2> LightCells : register(t122);
    StructuredBuffer<float4> LightGrid : register(t123);
    StructuredBuffer<uint> LightIndex : register(t124);
    // Studio values (GameRender/StudioParams.cs): x the selection tint, y 1 when set.
    StructuredBuffer<float4> StudioParams : register(t126);
    // Light shapes (Lights/LightShapes.cs): a = capsule half-axis and source radius, b = (linear, specular scale, set, diffuse).
    struct LightShape { float4 a, b, c, d; };
    StructuredBuffer<LightShape> LightShapes : register(t127);
    float3 ShapeVector(uint li, float3 lp, float3 p) { LightShape s = LightShapes[li]; if (s.b.z < .5) return lp - p; float3 ax = s.a.xyz; float t = clamp(dot(p - lp, ax)/max(dot(ax, ax), 1e-6), -1, 1); return lp + ax*t - p; }
    // Flicker (Lights/LightShapes.cs c.z, c.w): a triangle wave from 1 to 1 - strength, StudioParams[1] the clock.
    float LightFlicker(LightShape s) { if (s.c.z <= 0 || StudioParams[1].y < .5) return 1; float p = max(floor(s.c.w)/1000, .01); float t = frac(StudioParams[1].x/p + frac(s.c.w)); return 1 - s.c.z*(1 - abs(1 - 2*t)); }
    float Falloff(uint li, float d) { LightShape s = LightShapes[li]; float f = LightFlicker(s); if (s.b.z < .5) return f/(d*d + 1); return f*(s.b.x > .5 ? 1 : 1/(d*d + max(s.a.w*s.a.w, .0025))); }
    float ShapeDiffuse(uint li) { LightShape s = LightShapes[li]; return s.b.z < .5 ? 1 : s.b.w; }
    float ShapeSpecular(uint li) { LightShape s = LightShapes[li]; return s.b.z < .5 ? 1 : s.b.y; }
    // A one-sided area light (c.y): cosine emission about its forward axis; L points to the light, unit length.
    float Emission(uint li, PreviewLight l, float3 L) { LightShape s = LightShapes[li]; return (s.b.z > .5 && s.c.y > .5) ? saturate(dot(-L, l.direction)) : 1; }
    // B4: the shadow averaged over 8 taps on a ring of c.x shadow texels around the pixel (512 px faces).
    float LightShadowSoft(uint li, PreviewLight l, float3 p) {
      if (l.pad.z < .5) return 1;
      float k = LightShapes[li].b.z < .5 ? 1.5 : LightShapes[li].c.x;
      if (k <= 0) return LightShadow(l, p);
      float3 v = p - l.position; float len = length(v); float3 n = v/max(len, 1e-4);
      float3 t1 = normalize(cross(n, abs(n.y) < .99 ? float3(0, 1, 0) : float3(1, 0, 0))); float3 t2 = cross(n, t1);
      float r = len*k*(2.0/512); float s = 0;
      [unroll] for (uint i = 0; i < 8; i++) { float a = i*.7853982; s += LightShadow(l, p + (t1*cos(a) + t2*sin(a))*r*((i & 1) ? 1 : .5)); }
      return s/8;
    }
    float SelectionTint() { float4 p = StudioParams[0]; return p.y > .5 ? p.x : 1; }
    float HologramStrength() { float4 p = StudioParams[0]; return p.y > .5 ? p.z : 1; }
    float3 AmbientOr(float3 old) { return StudioParams[13].x > .5 ? StudioParams[12].xyz*StudioParams[12].w : old; }
    uint2 LightCell(float3 p, uint count) {
      float4 g0 = LightGrid[0], g1 = LightGrid[1];
      int3 c = (int3)floor((p - g0.xyz)*g0.w);
      if (g1.w < .5 || any(c < 0) || any(c >= (int3)g1.xyz)) return uint2(0, count);
      return LightCells[(c.z*(int)g1.y + c.y)*(int)g1.x + c.x];
    }
    Texture2D BaseTex : register(t4);
    Texture2D NormalTex : register(t5);
    Texture2D RoughTex : register(t6);
    Texture2D MetalTex : register(t7);
    Texture2D EmissiveTex : register(t8);
    Texture2D DetailColorTex : register(t9);
    Texture2D DetailNormalTex : register(t10);
    Texture2D DetailRoughTex : register(t11);
    Texture2DArray<float> MaskArray : register(t4);
    Texture2D GlobalNormalTex : register(t5);
    Texture2D TerrainTint : register(t6);
    Texture2D LayerColor[20] : register(t8);
    Texture2D LayerNormal[20] : register(t28);
    Texture2D LayerRough[20] : register(t48);
    Texture2D LayerMetal[20] : register(t68);
    Texture2D LayerMicro[20] : register(t88);
    SamplerState S : register(s0);

    struct VSIn { float3 position:POSITION; float3 normal:NORMAL; uint slot:ISLOT; float2 uv:TEXCOORD1; };
    struct MOut { float4 position:SV_POSITION; float3 normal:NORMAL; float4 color:COLOR; float3 world:TEXCOORD0; float2 uv:TEXCOORD1; };
    MOut VS(VSIn v) {
      Instance i = Instances[v.slot];
      float3 world = v.position.x*i.r0.xyz + v.position.y*i.r1.xyz + v.position.z*i.r2.xyz + (i.t.xyz - Origin.xyz);
      world = Lower(world, i.r1, i.r2, Origin.y);
      if (i.r0.w > .5) { float3 d=world-Eye.xyz; float dist=max(length(d),1e-3); world+=d/dist*(.35+dist*.004); }
      MOut o; o.position=mul(float4(world,1),VP); o.world=world; o.uv=v.uv;
      o.normal = v.normal.x*i.n0.xyz + v.normal.y*i.n1.xyz + v.normal.z*i.n2.xyz;
      // Linear color: selection (w=2) / the part's flat color / the instance tint (display encoded).
      o.color = i.color.w > 1.5 ? float4(pow(saturate(i.color.rgb),2.2),2) : PartColor.w > 0 ? float4(saturate(PartColor.rgb),1) : float4(pow(saturate(i.color.rgb),2.2),1);
      return o;
    }

    static const float PI = 3.14159265;
    float3 Lin(float3 c) { return pow(saturate(c), 2.2); }
    // 0 while lighting the terrain: its sky reflection leaves the sun's disk out (a rough ground
    // mirrored it as white spots; its sun highlight is the GGX term's).
    float3 PreviewBoxes(float3 dir) {
      float3 k = pow(saturate(dot(dir, Sun.xyz)), 24)*SunColor.rgb*.22;
      float3 f = pow(saturate(dot(dir, StudioParams[14].xyz)), 16)*StudioParams[15].rgb*.8;
      float3 r = pow(saturate(dot(dir, StudioParams[16].xyz)), 24)*StudioParams[17].rgb*.35;
      return k + f + r;
    }
    static float SunDisk = 1;
    float3 SkyLinear(float3 dir) {
      float up = dir.y;
      float3 sky = up >= 0 ? lerp(Lin(Horizon.rgb), Lin(Zenith.rgb), pow(saturate(up), .55)) : lerp(Lin(Horizon.rgb), Lin(Ground.rgb)*1.2, saturate(-up*3));
      float s = saturate(dot(dir, Sun.xyz));
      if (StudioParams[14].w > .5) sky += PreviewBoxes(dir);
      // In the game render the sun reaches a surface through its direct term, shadowed by the sun map; a disc and halo
      // in the reflected sky lit facades through the buildings in front (levels without the game's probes).
      else if (LightInfo.y < .5 && StudioParams[3].z < .5) sky += (pow(s, 600)*30*SunDisk + pow(s, 12)*.15) * float3(1,.92,.8);
      return sky;
    }
    float D_GGX(float NoH, float a) { float a2=a*a; float d=NoH*NoH*(a2-1)+1; return a2/(PI*d*d+1e-7); }
    float V_Smith(float NoV, float NoL, float a) { float k=a*.5; return .25/((NoV*(1-k)+k)*(NoL*(1-k)+k)+1e-5); }
    float3 F_Schlick(float3 f0, float c) { return f0 + (1-f0)*pow(1-c, 5); }
    float3 EnvBRDF(float3 f0, float rough, float NoV) {
      const float4 c0 = float4(-1, -.0275, -.572, .022); const float4 c1 = float4(1, .0425, 1.04, -.04);
      float4 r = rough*c0 + c1; float a004 = min(r.x*r.x, exp2(-9.28*NoV))*r.x + r.y;
      float2 ab = float2(-1.04, 1.04)*a004 + r.zw; return f0*ab.x + ab.y;
    }
    """ + ClipFarFunction + """
    // The linear colour that Display() turns into the sky as SkyShader draws it in a direction
    // (the tone curve run backwards): what a surface nearing the draw distance goes to, so that
    // nothing shows where it stops.
    float3 BackdropLinear(float3 dir) {
      float up = dir.y;
      float3 sky = up >= 0 ? lerp(Horizon.rgb, Zenith.rgb, pow(saturate(up), .55)) : lerp(Horizon.rgb, Ground.rgb*1.2, saturate(-up*3));
      float s = saturate(dot(dir, Sun.xyz));
      sky += (pow(s, 180)*.9 + pow(s, 12)*.12)*float3(1,.92,.78);
      float3 y = pow(clamp(sky, 0, .995), 2.2);
      float3 p = .59*y - .03, q = 2.43*y - 2.51;
      return (-p - sqrt(max(p*p - .56*q*y, 0)))/(2*q)/TimeExposure.y;
    }
    // Game fog (Fog/GameFog.cs): StudioParams[2] = (density, fogHeight, falloff, simpleDensity),
    // StudioParams[3].x nearDistance; height in the view's absolute up axis (y + Origin.y).
    float GameFogAmount(float3 world, float d) {
      float4 g = StudioParams[2];
      float h0 = EyeFog.y + Origin.y, h1 = world.y + Origin.y, k = max(g.z, 1e-5);
      float a0 = exp(clamp(-k*(h0 - g.y), -30, 0)), a1 = exp(clamp(-k*(h1 - g.y), -30, 0));
      float dh = h1 - h0;
      float mean = (abs(dh*k) > 1e-3 && abs(a0 - a1) > 1e-5) ? (a0 - a1)/(k*dh) : a0;
      return 1 - exp(-(g.x*d*mean + g.w*max(d - StudioParams[3].x, 0)));
    }
    // The air between the eye and a see-through surface (holograms, screens): the game fog when on, else Studio's.
    float AirFade(float3 w) { float d = length(w - EyeFog.xyz); return StudioParams[3].y > .5 ? 1 - GameFogAmount(w, d) : (EyeFog.w > 0 ? exp(-d*EyeFog.w) : 1); }
    // Every pixel stage ends here: the draw distance cuts first, then the distance fog; a
    // surface nearing the draw distance goes to the backdrop's colour whatever the fog.
    float3 Fog(float3 c, float3 world) {
      ClipFar(world);
      float3 view = world - EyeFog.xyz; float d = length(view);
      float gone = ClipGone(d);
      if (EyeFog.w <= 0 && gone <= 0 && StudioParams[3].y < .5) return c;
      float3 dir = view/max(d,1e-3);
      float fogDisk = SunDisk; SunDisk = 0; float3 fogSky = SkyLinear(dir); SunDisk = fogDisk;
    // The fog takes the sky colour without the sun disc: a disc blended into a wall showed the sun through it.
    if (StudioParams[3].y > .5) c = lerp(c, fogSky, GameFogAmount(world, d)); else if (EyeFog.w > 0) c = lerp(c, fogSky, saturate(1-exp(-d*EyeFog.w)));
      return gone > 0 ? lerp(c, BackdropLinear(dir), gone) : c;
    }
    // Sun and sky by day; by night, a faint sky and the placed and game lights.
    Texture2D<float> SunShadowMap : register(t118);
    struct SkyMap { row_major float4x4 vp; float4 dir; float4 centre; };
    StructuredBuffer<SkyMap> SkyMaps : register(t116);
    Texture2DArray<float> SkyDepth : register(t117);
    float SkyVisibility(float3 world, float3 n) {
      if (StudioParams[11].w < .5) return 1;
      float vis = 0, total = 0;
      [unroll] for (uint i = 0; i < 8; i++) {
        SkyMap m = SkyMaps[i];
        float w = saturate(dot(n, m.dir.xyz)) + .1, lit = 1;
        if (m.centre.w > .5) {
          float4 s = mul(float4(world + Origin.xyz - m.centre.xyz, 1), m.vp);
          float2 uv = s.xy*float2(.5, -.5) + .5;
          if (all(uv > 0) && all(uv < 1) && s.z < 1) lit = SkyDepth.SampleCmpLevelZero(ShadowCmp, float3(uv, i), s.z - .0003);
        }
        vis += lit*w; total += w;
      }
      return vis/total;
    }
    // Beyond the sun map nothing shadowed the sun, so a far tower stood lit on its shaded side. There, the sky map
    // that looks most nearly along the sun stands in for it.
    float SunBeyondMap(float3 world) {
      if (StudioParams[11].w < .5) return 1;
      float best = -2, lit = 1;
      [unroll] for (uint i = 0; i < 8; i++) {
        SkyMap m = SkyMaps[i];
        float k = dot(m.dir.xyz, Sun.xyz);
        if (m.centre.w > .5 && k > best) {
          float4 s = mul(float4(world + Origin.xyz - m.centre.xyz, 1), m.vp);
          float2 uv = s.xy*float2(.5, -.5) + .5;
          if (all(uv > 0) && all(uv < 1) && s.z < 1) { best = k; lit = SkyDepth.SampleCmpLevelZero(ShadowCmp, float3(uv, i), s.z - .0003); }
        }
      }
      return lit;
    }
    float SunShadow(float3 world) {
      if (StudioParams[10].w < .5) return 1;
      float4x4 m = float4x4(StudioParams[6], StudioParams[7], StudioParams[8], StudioParams[9]);
      float4 s = mul(float4(world + Origin.xyz - StudioParams[10].xyz, 1), m);
      float2 uv = s.xy*float2(.5, -.5) + .5;
      if (any(uv < 0) || any(uv > 1) || s.z > 1) return SunBeyondMap(world);
      float d = s.z - .0001, t = max(StudioParams[10].w, 1.)/2048, sum = 0;
      [unroll] for (int y = -1; y <= 1; y++) [unroll] for (int x = -1; x <= 1; x++)
        sum += SunShadowMap.SampleCmpLevelZero(ShadowCmp, uv + float2(x, y)*t, d);
      return sum/9;
    }
    float3 PreviewRig(float3 n, float3 V, float NoV, float a, float3 diffuse, float3 f0) {
      float3 c = 0;
      [unroll] for (int k = 0; k < 2; k++) {
        float3 L = StudioParams[14 + k*2].xyz; float3 col = StudioParams[15 + k*2].rgb;
        float NoL = saturate(dot(n, L)); float3 H = normalize(V + L);
        float3 spec = D_GGX(saturate(dot(n, H)), a)*V_Smith(NoV, NoL, a)*F_Schlick(f0, saturate(dot(V, H)));
        c += (diffuse/PI + spec)*col*NoL;
      }
      return c;
    }
    float AreaSpec(uint li, PreviewLight l, float3 world, float3 n, float3 V, float3 R, float a, float3 L, float power, float norm) {
      float plain = pow(saturate(dot(n, normalize(V + L))), power)*norm;
      if (StudioParams[18].x < .5) return plain;
      LightShape s = LightShapes[li];
      if (s.b.z < .5) return plain;
      float3 c = l.position - world;
      float3 ax = s.a.xyz;
      bool segment = dot(ax, ax) > 1e-6;
      if (segment) {
        float3 l0 = c - ax, ld = ax*2;
        float rl = dot(R, ld), den = dot(ld, ld) - rl*rl;
        float t = den > 1e-6 ? (dot(R, l0)*rl - dot(l0, ld))/den : .5;
        c = l0 + ld*saturate(t);
      }
      float r = s.d.x;
      float3 off = dot(c, R)*R - c;
      c += off*saturate(r/max(length(off), 1e-4));
      float dl = max(length(c), 1e-3);
      float a2 = saturate(a + r/(2*dl));
      float pw = clamp(2/(a2*a2) - 2, 1, 2048);
      float k = a/a2;
      return pow(saturate(dot(n, normalize(V + c/dl))), pw)*((pw + 8)/(8*PI))*(segment ? k : k*k);
    }
    // Reflections (Probes/ReflectionProbes.cs, GameRender/ScreenReflections.cs): Refl = (radiance, coverage), set by Light().
    struct ReflectionProbe { float4 i0, i1, i2, centre, params, amb0, amb1, sky0, sky1, c0, c1, c2, c3, c4, c5; };
    TextureCubeArray<float4> ProbeCubes : register(t108);
    StructuredBuffer<ReflectionProbe> Probes : register(t109);
    Texture2D<float4> ReflectColour : register(t110);
    Texture2D<float> ReflectDepth : register(t111);
    SamplerState ReflectSampler : register(s9);
    static float4 Refl = 0;
    static float4 ReflSsr = 0;
    // A pixel in a probe's box (unit box from -1 to 1): its cube, box-projected when asked, faded by the edge scale, highest priority first.
    // Mip 5 r (2 - r) of the GGX-prefiltered chain, r clamped to 0.04 .. 1, as the game's lighting pass reads its probes.
    // Each sample is dimmed as the game dims it: saturate(the pixel's ambient luma / the probe's ambient cube at the normal
    // + the probe's bias), the ambient cube weighed by the squared normal (Probes/ReflectionProbes.cs, ProbeDimming). A bias of
    // 1 leaves the sample as relit and skips the pixel's ambient.
    // Past mip 4 the sample gives way to the probe's ambient cube along the same direction, saturate((mip - 4) 1.5) of it, so a
    // rough surface reflects the cube's ambient from mip 4.67 on (params.w: on, effects.probe_rough_ambient).
    float AmbientCube(float3 n, float4 a, float2 z) { float3 m = max(n, 0), k = max(-n, 0); return dot(m*m, float3(a.x, a.z, z.x)) + dot(k*k, float3(a.y, a.w, z.y)); }
    float3 AmbientCubeRgb(float3 n, ReflectionProbe b) { float3 m = max(n, 0), k = max(-n, 0); m *= m; k *= k; return m.x*b.c0.rgb + k.x*b.c1.rgb + m.y*b.c2.rgb + k.y*b.c3.rgb + m.z*b.c4.rgb + k.z*b.c5.rgb; }
    float ProbeLocalAmbient(float3 world, float3 n, ReflectionProbe b);
    float ProbeDim(ReflectionProbe b, float3 n, float local) { return saturate(local/max(AmbientCube(n, b.amb0, b.amb1.xy), 1e-8) + b.amb1.z); }
    float4 ProbeReflection(float3 world, float3 R, float rough, float3 n) {
      float4 p = StudioParams[19]; uint count = (uint)p.x;
      float rr = clamp(rough, .04, 1), lod = rr*(2 - rr)*(p.z - 1);
      if (count == 0 || (PixelChannels(world) & 256u) == 0) return 0;
      float3 acc = 0; float left = 1, local = -1;
      for (uint k = 0; k < count; k++) {
        ReflectionProbe b = Probes[k];
        float3 q = float3(dot(world, b.i0.xyz) + b.i0.w, dot(world, b.i1.xyz) + b.i1.w, dot(world, b.i2.xyz) + b.i2.w);
        float edge = max(abs(q.x), max(abs(q.y), abs(q.z)));
        if (edge >= 1) continue;
        float w = saturate((1 - edge)/max(1 - b.params.x, .02))*left;
        float3 dir = R;
        if (b.params.y > .5) {
          float3 r = float3(dot(R, b.i0.xyz), dot(R, b.i1.xyz), dot(R, b.i2.xyz));
          float3 far = max((1 - q)/r, (-1 - q)/r);
          dir = world + R*min(far.x, min(far.y, far.z)) - b.centre.xyz;
        }
        float dim = 1;
        if (b.amb1.z < 1) { if (local < 0) local = ProbeLocalAmbient(world, n, b); dim = ProbeDim(b, n, local); }
        float3 s = ProbeCubes.SampleLevel(ReflectSampler, float4(dir, b.centre.w), lod).rgb;
        float toAmbient = b.params.w > .5 ? saturate((lod - 4)*1.5) : 0;
        if (toAmbient > 0) s = lerp(s, AmbientCubeRgb(normalize(dir), b), toAmbient);
        acc += s*(w*dim);
        left -= w;
        if (left < .01) break;
      }
      float cover = 1 - left;
      return cover > 0 ? float4(acc/cover*p.y, cover) : 0;
    }
    float3 ProbeDebug(float3 world) { return ProbeCubes.SampleLevel(ReflectSampler, float4(normalize(world - EyeFog.xyz), Probes[0].centre.w), 0).rgb; }
    // debug.probe_dim_view (StudioParams[19].w = 2 to 4): the first probe over the pixel, its dimming factor, the pixel's ambient or
    // its ambient cube at the normal, the last two at half grey for the open sky's ambient there.
    float3 ProbeDimShow(float3 world, float3 n) {
      uint count = (uint)StudioParams[19].x; float mode = StudioParams[19].w - 1;
      for (uint k = 0; k < count; k++) {
        ReflectionProbe b = Probes[k];
        float3 q = float3(dot(world, b.i0.xyz) + b.i0.w, dot(world, b.i1.xyz) + b.i1.w, dot(world, b.i2.xyz) + b.i2.w);
        if (max(abs(q.x), max(abs(q.y), abs(q.z))) >= 1) continue;
        float local = ProbeLocalAmbient(world, n, b), open = max(AmbientCube(n, b.sky0, b.sky1.xy), 1e-6);
        float g = mode < 1.5 ? ProbeDim(b, n, local) : mode < 2.5 ? .5*local/open : .5*AmbientCube(n, b.amb0, b.amb1.xy)/open;
        return g*(.5/max(TimeExposure.y, 1e-4));
      }
      return float3(.5, 0, 0)*(.5/max(TimeExposure.y, 1e-4));
    }
    // The reflection ray marched in the kept frame (GameRender/ScreenReflections.cs).
    // The kept depth at a screen position, at a mip (0 full resolution; the next ones the nearest of each 2 x 2), and as a distance.
    float KeptDepth(float2 uv, float2 size, float mip) { float2 s = max(floor(size/exp2(mip)), 1); return ReflectDepth.Load(int3(min(uv*s, s - 1), mip)); }
    float KeptDistance(float d, float4 pj) { return abs(pj.y/(d*pj.z - pj.x)); }
    // The smallest value over the 2 x 2 pixel quad (fine derivatives: every lane of the quad must run it).
    float QuadMin(float v, uint2 q) {
      float x = ddx_fine(v); v = min(v, q.x ? v - x : v + x);
      float y = ddy_fine(v); return min(v, q.y ? v - y : v + y);
    }
    // A pixel hidden in the kept frame skips the trace (Studio draws without a depth pre-pass, so hidden pixels are shaded
    // too). The coarse march reads the depth mip StudioParams[27].w, four steps per round. Flag 4 of StudioParams[27].z: the
    // four pixels of a 2 x 2 quad march interleaved steps of one step sequence and share the first crossing. A shared or
    // coarse crossing is found again on the pixel's own ray at full resolution, then refined between two steps.
    float4 ScreenReflection(float3 world, float3 R, float rough) {
      float4 s = StudioParams[20], o = StudioParams[21], pj = StudioParams[26], sz = StudioParams[27];
      if (s.x < .5 || o.w < .5) return 0;
      bool quad = ((uint)sz.z & 4u) != 0;
      float4x4 m = float4x4(StudioParams[22], StudioParams[23], StudioParams[24], StudioParams[25]);
      float3 base = world + Origin.xyz - o.xyz;
      bool active = rough <= s.y;
      if (active) {
        float4 c0 = mul(float4(base, 1), m);
        float d0 = KeptDepth(saturate(c0.xy/c0.w*float2(.5, -.5) + .5), sz.xy, 0);
        if (c0.w > .01 && d0 > 0 && c0.w > KeptDistance(d0, pj)*1.03 + .15) active = false;
      }
      float n = s.x;
      float jitter = .5;
      uint2 q = 0; float lane = 0, stride = 1;
      if (quad) {
        float4 cs = mul(float4(world, 1), VP);
        q = (uint2)floor((cs.xy/cs.w*float2(.5, -.5) + .5)*sz.xy) & 1u;
        lane = q.x + q.y*2; stride = 4;
        // One step sequence for the quad, so a step index means the same distance on its four rays.
        jitter = QuadMin(jitter, q);
      }
      float mip = sz.w, hit = 1e4, before = -1;
      // Far away the kept depth is coarse: a ray must leave its own surface by a margin that grows with distance, or it
      // hits that surface and draws bands.
      float dist0 = max(mul(float4(base, 1), m).w, 0), eps0 = dist0*.004;
      float last = active ? n : 0;
      [loop] for (float i = lane + 1; i <= last; i += stride*4) {
        float4 c[4]; float d[4]; float t[4]; float w[4];
        [unroll] for (uint k = 0; k < 4; k++) {
          float f = (i + k*stride - 1 + jitter)/n; t[k] = s.z*f*f + .05;
          float g = max(f - stride/n, 0); w[k] = s.z*(f*f - g*g);
          c[k] = mul(float4(base + R*t[k], 1), m);
          d[k] = KeptDepth(saturate(c[k].xy/c[k].w*float2(.5, -.5) + .5), sz.xy, mip);
        }
        bool done = false;
        [unroll] for (uint k2 = 0; k2 < 4; k2++) {
          if (!done) {
            float2 uv = c[k2].xy/c[k2].w*float2(.5, -.5) + .5;
            if (i + k2*stride > last || c[k2].w <= .01 || any(uv < 0) || any(uv > 1)) done = true;
            else {
              // A hit: this step behind the kept surface within a thickness, the last one in front of it, not the start surface.
              float behind = c[k2].w - KeptDistance(d[k2], pj);
              if (d[k2] > 0 && behind > eps0 && before <= eps0 && behind < max(max(.3, t[k2]*.06), w[k2]*1.5) && t[k2] > max(.12, dist0*.03)) { hit = i + k2*stride; done = true; }
              else before = d[k2] > 0 ? behind : -1;
            }
          }
        }
        if (done) break;
      }
      if (quad) hit = QuadMin(hit, q);
      if (!active || hit > 1e3) return 0;
      if (quad || mip > 0) {
        // Steps hit - 1 to hit + 2 on this pixel's own ray, at full resolution, in one round.
        float4 c[4]; float d[4]; float t[4]; float w[4];
        [unroll] for (uint k = 0; k < 4; k++) {
          float f = (max(hit - 1 + k, 1) - 1 + jitter)/n; t[k] = s.z*f*f + .05;
          float g = max(f - 1/n, 0); w[k] = s.z*(f*f - g*g);
          c[k] = mul(float4(base + R*t[k], 1), m);
          d[k] = KeptDepth(saturate(c[k].xy/c[k].w*float2(.5, -.5) + .5), sz.xy, 0);
        }
        float found = 1e4; before = -1;
        [unroll] for (uint k2 = 0; k2 < 4; k2++) {
          float behind = c[k2].w - KeptDistance(d[k2], pj);
          if (found > 1e3 && hit - 1 + k2 <= n && c[k2].w > .01) {
            if (d[k2] > 0 && behind > eps0 && before <= eps0 && behind < max(max(.3, t[k2]*.06), w[k2]*1.5) && t[k2] > max(.12, dist0*.03)) found = max(hit - 1 + k2, 1);
            else before = d[k2] > 0 ? behind : -1;
          }
        }
        if (found > 1e3) return 0;
        hit = found;
      }
      // Refine between the last step in front and the crossing.
      float fa = (hit - 2 + jitter)/n, fb = (hit - 1 + jitter)/n;
      float a = hit < 2 ? 0 : s.z*fa*fa + .05, b = s.z*fb*fb + .05;
      for (uint r = 0; r < (uint)pj.w; r++) {
        float mid = (a + b)*.5; float4 c = mul(float4(base + R*mid, 1), m);
        float dm = KeptDepth(saturate(c.xy/c.w*float2(.5, -.5) + .5), sz.xy, 0);
        if (dm > 0 && c.w - KeptDistance(dm, pj) > 0) b = mid; else a = mid;
      }
      // The crossing between a (in front) and b (behind), by the depth error at both ends: a hit that only snapped to
      // b moved in steps along the reflected surface and drew stair bands.
      float4 ca = mul(float4(base + R*a, 1), m), cb = mul(float4(base + R*b, 1), m);
      float da = KeptDepth(saturate(ca.xy/ca.w*float2(.5, -.5) + .5), sz.xy, 0), db = KeptDepth(saturate(cb.xy/cb.w*float2(.5, -.5) + .5), sz.xy, 0);
      float ea = da > 0 ? ca.w - KeptDistance(da, pj) : -1, eb = db > 0 ? cb.w - KeptDistance(db, pj) : 0;
      if (ea < 0 && eb > ea) b = a + (b - a)*saturate(-ea/(eb - ea));
      float4 h = mul(float4(base + R*b, 1), m);
      float2 uv = h.xy/h.w*float2(.5, -.5) + .5;
      // The kept colour's mip covers the GGX lobe's footprint at the hit: the reflected lobe's half width at half
      // maximum, 2 atan(0.644 alpha), alpha = r^2, as a cone along the ray, its diameter in kept-frame pixels.
      float ra = clamp(rough, .04, 1); ra *= ra;
      float3 side = normalize(cross(R, abs(R.y) < .99 ? float3(0, 1, 0) : float3(1, 0, 0)));
      float4 h2 = mul(float4(base + R*b + side*(b*tan(2*atan(.644*ra))), 1), m);
      float spread = length((h2.xy/h2.w*float2(.5, -.5) + .5 - uv)*sz.xy)*2;
      float3 col = ReflectColour.SampleLevel(ReflectSampler, uv, log2(max(spread, 1))).rgb;
      float2 e = min(uv, 1 - uv);
      float fade = saturate(min(e.x, e.y)*12)*saturate((s.y - rough)/(s.y*.35))*saturate(1 - (b/s.z)*(b/s.z));
      return float4(pow(max(col, 0), 2.2)/max(TimeExposure.y, 1e-4), fade);
    }
    // The probes are read along the game's dominant direction, R bent toward the normal by 0.75 r^2.
    float4 Reflections(float3 world, float3 R, float rough, float3 n) {
      if (StudioParams[14].w > .5) return 0;
      float rr = clamp(rough, .04, 1);
      float4 p = StudioParams[19].x > .5 ? ProbeReflection(world, normalize(lerp(R, n, .75*rr*rr)), rough, n) : 0;
      float4 s = ScreenReflection(world, R, rough);
      ReflSsr = s;
      float cover = s.a + (1 - s.a)*p.a;
      return cover > 0 ? float4((s.rgb*s.a + p.rgb*p.a*(1 - s.a))/cover, cover) : 0;
    }
    // Ambient occlusion (GameRender/AmbientOcclusion.cs): the last drawn frame's occlusion at half resolution (t112: x the
    // visibility, y the texel's distance), read through the kept frame's camera (StudioParams[21..25]) with a depth-aware upsample.
    // StudioParams[28] = (1 while valid, diffuse strength, specular strength, debug view), [29] = (width, height, 1: min with the sky maps).
    Texture2D<float2> AoTex : register(t112);
    float AoAt(float3 world) {
      float4 c = mul(float4(world + Origin.xyz - StudioParams[21].xyz, 1), float4x4(StudioParams[22], StudioParams[23], StudioParams[24], StudioParams[25]));
      if (c.w <= .01) return 1;
      float2 uv = c.xy/c.w*float2(.5, -.5) + .5;
      if (any(uv <= 0) || any(uv >= 1)) return 1;
      float2 size = StudioParams[29].xy, t = uv*size - .5, f = frac(t), g = (floor(t) + 1)/size;
      // The 2 x 2 texels around the pixel, in Gather's order (0, 1), (1, 1), (1, 0), (0, 0): bilinear weights times depth agreement.
      float4 vis = AoTex.GatherRed(ReflectSampler, g), dist = AoTex.GatherGreen(ReflectSampler, g);
      float4 w = (float4((1 - f.x)*f.y, f.x*f.y, f.x*(1 - f.y), (1 - f.x)*(1 - f.y)) + .01)*saturate(1 - abs(dist - c.w)/(c.w*.05 + .05));
      float sum = dot(w, 1);
      return sum > 1e-3 ? dot(w, vis)/sum : 1;
    }
    // Light()'s ambient terms, kept as they are added: ambient diffuse, the sky's diffuse and its sky-map visibility, the fallback
    // reflections with their EnvBRDF; AoSo the specular occlusion once computed.
    static float3 AoAmb = 0, AoSkyD = 0, AoFall = 0, AoEnv = 0;
    static float AoSkyV = 1, AoSo = 1;
    // The GI's terms (GlobalIllumination/GlobalIllumination.cs) for the occlusion's cut: the bounce added, the share of the night ambient kept.
    static float3 AoGi = 0;
    static float AoGiNight = 1;
    // Specular occlusion (Lagarde and de Rousiers 2014, Moving Frostbite to PBR), scaled by the specular strength.
    float AoSpecular(float ao, float NoV, float rough) { return lerp(1, saturate(pow(NoV + ao, exp2(-16*rough - 1)) - 1 + ao), StudioParams[28].z); }
    // The share the occlusion takes off: the sky's diffuse by min with the sky maps (or by product), the fallback reflections
    // but not the screen reflection's hit.
    float3 AoCut(float ao) {
      float aoD = pow(ao, StudioParams[28].y);
      float sky = StudioParams[29].z > .5 ? min(AoSkyV, aoD) : AoSkyV*aoD;
      return AoAmb*(1 - aoD) + AoGi*(1 - aoD) + AoSkyD*(AoSkyV - sky) + (AoFall - ReflSsr.rgb*ReflSsr.a*AoEnv)*(1 - AoSo);
    }
    float3 AoShow(float ao) { return ao*(.5/max(TimeExposure.y, 1e-4)); }
    // Keepers: each returns the term it is given, as Light() adds it, and keeps its parts for AoCut.
    float3 AoKeepSky(float3 d, float v) { AoSkyD = d; AoSkyV = v; return d*v; }
    float3 AoKeepFall(float3 r, float3 env) { AoEnv = env; AoFall = r*env; return AoFall; }
    float3 AoKeepAmb(float3 d) { AoAmb = d; return d; }
    // Global illumination (GlobalIllumination/GlobalIllumination.cs): the game's probes at half resolution (t113, t114), read through
    // the kept frame's camera with a depth-aware upsample. StudioParams[30] = (1 while valid, bounce gain, debug view, night sky
    // share), [31] = (width, height, 0, 0). Returns the coverage; gi = (sun bounce, sky visibility over an open field's).
    Texture2D<float4> GiTex : register(t113);
    Texture2D<float2> GiInfo : register(t114);
    float GiAt(float3 world, out float4 gi) {
      gi = float4(0, 0, 0, 1);
      float4 c = mul(float4(world + Origin.xyz - StudioParams[21].xyz, 1), float4x4(StudioParams[22], StudioParams[23], StudioParams[24], StudioParams[25]));
      if (c.w <= .01) return 0;
      float2 uv = c.xy/c.w*float2(.5, -.5) + .5;
      if (any(uv <= 0) || any(uv >= 1)) return 0;
      float2 size = StudioParams[31].xy, t = uv*size - .5, f = frac(t), g = (floor(t) + 1)/size;
      // The 2 x 2 texels in Gather's order (0, 1), (1, 1), (1, 0), (0, 0): bilinear weights times depth agreement, then coverage.
      float4 dist = GiInfo.GatherRed(ReflectSampler, g), cover = GiInfo.GatherGreen(ReflectSampler, g);
      float4 w = (float4((1 - f.x)*f.y, f.x*f.y, f.x*(1 - f.y), (1 - f.x)*(1 - f.y)) + .01)*saturate(1 - abs(dist - c.w)/(c.w*.05 + .1));
      float sum = dot(w, 1);
      float4 wc = w*cover; float k = dot(wc, 1);
      if (sum < 1e-3 || k < 1e-4) return 0;
      gi = float4(dot(wc, GiTex.GatherRed(ReflectSampler, g)), dot(wc, GiTex.GatherGreen(ReflectSampler, g)), dot(wc, GiTex.GatherBlue(ReflectSampler, g)), dot(wc, GiTex.GatherAlpha(ReflectSampler, g)))/k;
      return k/sum;
    }
    // debug.gi_view: 1 the bounce on a white surface, 2 the sky visibility in grey.
    float3 GiShow(float4 gi, float cover) { return StudioParams[30].z > 1.5 ? lerp(1, gi.a, cover)*(.5/max(TimeExposure.y, 1e-4)) : gi.rgb*(cover*StudioParams[30].y); }
    // The probes' dimming (ProbeReflection): the luma of the ambient a white surface at the pixel gets, in the probe's own unit,
    // Studio's stand-in for the game's GI diffuse. By day the open sky's ambient cube (b.sky0, b.sky1) times the pixel's sky
    // visibility; with the GI on, its visibility, the ground half's share given way to the bounce, as in Light(). In the
    // lights-only view the night ambient, the light the probe was relit with.
    float ProbeLocalAmbient(float3 world, float3 n, ReflectionProbe b) {
      float3 Y = float3(.299, .587, .114);
      if (LightInfo.y > .5) return dot(AmbientOr(StudioParams[3].z > .5 ? float3(.024,.024,.022) : float3(.02,.024,.035)), Y);
      float open = AmbientCube(n, b.sky0, b.sky1.xy), v = SkyVisibility(world, n);
      [branch] if (StudioParams[30].x > .5) {
        float4 gi; float cover = GiAt(world, gi);
        float up = n.y*.5 + .5, sky = dot(Lin(Zenith.rgb)*1.6 + Lin(Horizon.rgb)*.6, Y)*up, ground = dot(Lin(Ground.rgb)*.8, Y)*(1 - up);
        return open*lerp(v, min(v, gi.a), cover)*(1 - cover*ground/max(sky + ground, 1e-6)) + dot(gi.rgb, Y)*StudioParams[30].y*cover;
      }
      return open*v;
    }
    float3 SunSky(float3 n, float3 V, float NoV, float a, float rough, float3 diffuse, float3 f0, float3 R, float3 world) {
      float3 L = Sun.xyz; float NoL = saturate(dot(n,L)); float3 H = normalize(V+L);
      float3 spec = D_GGX(saturate(dot(n,H)),a)*V_Smith(NoV,NoL,a)*F_Schlick(f0,saturate(dot(V,H)));
      float3 skyIrradiance = lerp(Lin(Ground.rgb)*.8, Lin(Zenith.rgb)*1.6 + Lin(Horizon.rgb)*.6, n.y*.5+.5);
      float aa = a; float3 rig = 0;
      if (StudioParams[14].w > .5) {
        aa = max(a, .035);
        spec = D_GGX(saturate(dot(n,H)), aa)*V_Smith(NoV, NoL, aa)*F_Schlick(f0, saturate(dot(V,H)));
        rig = PreviewRig(n, V, NoV, aa, diffuse, f0);
      }
      return (diffuse/PI + spec)*SunColor.rgb*NoL*(NoL > 0 ? SunShadow(world + n*(.04 + .12*(1 - NoL))) : 1) + rig + AoKeepSky(diffuse*skyIrradiance, SkyVisibility(world, n)) + AoKeepFall(lerp(SkyLinear(R)*(1-rough*.5), Refl.rgb, Refl.a), EnvBRDF(f0, rough, NoV));
    }
    float3 Light(float3 albedo, float3 n, float rough, float metal, float3 world) {
      float3 V = normalize(EyeFog.xyz - world); float NoV = saturate(dot(n,V)) + 1e-4;
      float3 diffuse = albedo*(1-metal); float3 f0 = lerp(.04, albedo, metal);
      float a = max(rough*rough, .003);
      float3 R = reflect(-V, n);
      float3 c = 0;
      Refl = Reflections(world, R, rough, n);
      if (StudioParams[19].w > 1.5) return ProbeDimShow(world, n);
      if (StudioParams[19].w > .5) return ProbeDebug(world);
      if (LightInfo.y > .5 || StudioParams[1].z > .5) {
        c = LightInfo.y > .5 ? diffuse*AmbientOr(StudioParams[3].z > .5 ? float3(.024,.024,.022) : float3(.02,.024,.035)) + lerp(SkyLinear(R)*.5*(StudioParams[3].z > .5 ? StudioParams[4].z : 1)*(StudioParams[18].y > .5 ? StudioParams[18].z : 1), Refl.rgb, Refl.a)*EnvBRDF(f0, rough, NoV) : SunSky(n, V, NoV, a, rough, diffuse, f0, R, world)*max(StudioParams[1].w, 1);
        // Global illumination (GlobalIllumination/GlobalIllumination.cs): off, this branch is all that runs.
        [branch] if (StudioParams[30].x > .5) {
          float4 gi; float cover = GiAt(world, gi);
          if (StudioParams[30].z > .5) return GiShow(gi, cover);
          if (LightInfo.y > .5) {
            AoGiNight = 1 - cover*StudioParams[30].w*(1 - gi.a);
            c -= diffuse*AmbientOr(StudioParams[3].z > .5 ? float3(.024,.024,.022) : float3(.02,.024,.035))*(1 - AoGiNight);
            // The lamps' bounce (the only light the probes gather at night).
            AoGi = diffuse*gi.rgb*(StudioParams[30].y*cover);
            c += AoGi;
          } else {
            // The sky term's two halves (SunSky): the ground half gives way to the bounce, the sky half takes the probes' sky visibility.
            float up = n.y*.5 + .5;
            float3 ground = diffuse*Lin(Ground.rgb)*.8*(1 - up), sky = diffuse*(Lin(Zenith.rgb)*1.6 + Lin(Horizon.rgb)*.6)*up;
            float3 before = AoSkyD*AoSkyV;
            AoSkyV = lerp(AoSkyV, min(AoSkyV, gi.a), cover);
            AoSkyD = sky + ground*(1 - cover);
            AoGi = diffuse*gi.rgb*(StudioParams[30].y*cover);
            c += (AoSkyD*AoSkyV + AoGi - before)*max(StudioParams[1].w, 1);
          }
        }
        // The lights-only terms are taken again inside the branch: off, nothing of the occlusion runs.
        float3 f0L = f0;
        [branch] if (StudioParams[28].x > .5) {
          float ao = AoAt(world); if (StudioParams[28].w > .5) return AoShow(ao);
          AoSo = AoSpecular(ao, NoV, rough);
          f0L *= lerp(1, ao, StudioParams[29].w);
          if (LightInfo.y > .5) { AoSkyD = 0; AoEnv = EnvBRDF(f0, rough, NoV); AoAmb = diffuse*AmbientOr(StudioParams[3].z > .5 ? float3(.024,.024,.022) : float3(.02,.024,.035))*AoGiNight;
            AoFall = lerp(SkyLinear(R)*.5*(StudioParams[3].z > .5 ? StudioParams[4].z : 1)*(StudioParams[18].y > .5 ? StudioParams[18].z : 1), Refl.rgb, Refl.a)*AoEnv; }
          else AoAmb = 0;
          c -= AoCut(ao)*(LightInfo.y > .5 ? 1 : max(StudioParams[1].w, 1));
        }
        // The nearest 160 lights (sorted by the host), with a light Blinn-Phong highlight:
        // every textured pixel runs this loop.
        uint count=min((uint)LightInfo.x, 160u);
        float power = clamp(2/(a*a) - 2, 1, 2048), norm = (power + 8)/(8*PI);
        bool roomOn = LightInfo.y > .5 && StudioParams[18].y > .5; float3 envAcc = 0;
        uint pc=PixelChannels(world);
        if(LightInfo.w<0) { float s=2; for(uint k=0;k<count;k++){ PreviewLight q=PreviewLights[k]; if(q.pad.z>.5 && length(q.position-world)<q.radius) s=min(s,LightShadow(q,world)); } return s>1.5?float3(.3,.3,.3):float3(1-s,s,0); }
        uint2 lc=LightCell(world,count);
        for (uint j=0;j<lc.y;j++) {
          uint li=LightIndex[lc.x+j]; PreviewLight l=PreviewLights[li];
          if((LightChannelOf(l)&pc)==0) continue;
          float3 L=ShapeVector(li,l.position,world); float d2=dot(L,L);
          if (d2>=l.radius*l.radius) continue;
          float d=sqrt(d2); L/=max(d,1e-3);
          float w=saturate(1-d2*d2/(l.radius*l.radius*l.radius*l.radius)); w*=w; w*=LightShadowSoft(li,l,world);
          float cone=Emission(li,l,L); if (l.spot>.5) cone=saturate((dot(-L,l.direction)-l.cosOuter)/max(l.cosInner-l.cosOuter,1e-3));
          float NoL=saturate(dot(n,L));
          float spec=AreaSpec(li, l, world, n, V, R, a, L, power, norm);
          if (roomOn) envAcc += l.color*(w*Falloff(li,max(d,1.)))*cone*(dot(n,L)*.5+.5);
          c += (diffuse/PI*ShapeDiffuse(li) + f0L*spec*ShapeSpecular(li))*l.color*(w*Falloff(li,d))*NoL*cone*PI;
        }
        if (roomOn) { float3 room = EnvBRDF(f0, rough, NoV)*envAcc*StudioParams[18].w*(1 - Refl.a); c += room; [branch] if (StudioParams[28].x > .5) c -= room*(1 - AoSo); }
        return LightInfo.y > .5 ? c : c/max(StudioParams[1].w, 1);
      }
      float3 L = Sun.xyz; float NoL = saturate(dot(n,L)); float3 H = normalize(V+L);
      float3 spec = D_GGX(saturate(dot(n,H)),a)*V_Smith(NoV,NoL,a)*F_Schlick(f0,saturate(dot(V,H)));
      c = (diffuse/PI + spec)*SunColor.rgb*NoL;
      float3 skyIrradiance = lerp(Lin(Ground.rgb)*.8, Lin(Zenith.rgb)*1.6 + Lin(Horizon.rgb)*.6, n.y*.5+.5);
      c += AoKeepAmb(diffuse*skyIrradiance) + AoKeepFall(lerp(SkyLinear(R)*(1-rough*.5), Refl.rgb, Refl.a), EnvBRDF(f0, rough, NoV));
      [branch] if (StudioParams[28].x > .5) { float ao = AoAt(world); if (StudioParams[28].w > .5) return AoShow(ao); AoSo = AoSpecular(ao, NoV, rough); c -= AoCut(ao); }
      return c;
    }
    float3 Aces(float3 x) { return saturate((x*(2.51*x+.03))/(x*(2.43*x+.59)+.14)); }
    Texture3D<float4> GradeLut : register(t125);
    SamplerState GradeSampler : register(s6);
    float3 GameGrade(float3 x) {
      float3 s = saturate(x);
      float3 l = StudioParams[5].x > 1.5 ? (x > .010591 ? .247190*log10(5.555556*x + .052272) + .385537 : 5.367655*x + .092809)
        : StudioParams[5].x > .5 ? (s <= .0031308 ? 12.92*s : 1.055*pow(s, 1/2.4) - .055) : s;
      float3 o = saturate(GradeLut.SampleLevel(GradeSampler, l*(31./32) + .5/32, 0).rgb);
      return StudioParams[5].y > .5 ? o : (o <= .0031308 ? 12.92*o : 1.055*pow(o, 1/2.4) - .055);
    }
    float3 Display(float3 c) { return StudioParams[4].x > .5 ? GameGrade(max(c*TimeExposure.y, 0)) : pow(Aces(c*TimeExposure.y), 1/2.2); }
    float3 Selected(float3 c, float4 color) { float t = SelectionTint(); return color.w > 1.5 ? c*lerp(1, color.rgb*1.5, t) + color.rgb*(t*.04) : c; }

    // Tangent frame from screen-space derivatives (no tangents in the vertex data).
    float3 Perturb(float3 N, float3 p, float2 uv, float3 tn) {
      float3 dp1 = ddx(p), dp2 = ddy(p); float2 duv1 = ddx(uv), duv2 = ddy(uv);
      float3 dp2perp = cross(dp2, N), dp1perp = cross(N, dp1);
      float3 T = dp2perp*duv1.x + dp1perp*duv2.x; float3 B = dp2perp*duv1.y + dp1perp*duv2.y;
      float invmax = rsqrt(max(max(dot(T,T), dot(B,B)), 1e-20));
      return normalize(T*invmax*tn.x - B*invmax*tn.y + N*tn.z);
    }
    float3 TangentNormal(float4 s, float strength) { float2 xy = (s.xy*2-1)*strength; return normalize(float3(xy, sqrt(saturate(1-dot(xy,xy))) + 1e-3)); }

    // Materials/MaterialAnimation.cs: a blinking (mode 1) or flickering (mode 2) light;
    // Layers[2].tile = (mode, cycles per second, lowest level, phase in cycles), Layers[2].color.z = the blink's smoothness.
    float AnimBlink() {
      float4 b = Layers[2].tile;
      if (b.x < .5) return 1;
      if (b.x < 1.5) { float w = sin((TimeExposure.x*b.y + b.w)*6.2831853)*.5 + .5; float k = max(Layers[2].color.z, .02)*.5; return lerp(b.z, 1, smoothstep(.5 - k, .5 + k, w)); }
      return lerp(b.z, 1, frac(sin((floor(TimeExposure.x*b.y*.1) + b.w)*12.9898)*43758.5453));
    }
    // Screens: the picture top-down; an atlas shows one frame at a time.
    float2 ScreenUv(float2 uv) {
      if (Aux.w > .5) uv.y = 1 - uv.y;
      if (Aux.x*Aux.y > 1.5) {
        uint columns = max((uint)Aux.x, 1u), rows = max((uint)Aux.y, 1u);
        uint frame = (uint)(TimeExposure.x*Aux.z) % (columns*rows);
        uv = (frac(uv) + float2(frame % columns, frame / columns))/float2(columns, rows);
      }
      return uv;
    }

    // Multilayer levels: (In.x, In.y, Out.x, Out.y).
    float Level(float x, float4 l) { return saturate(saturate(x*l.x + l.y)*l.z + l.w); }

    struct Surface { float3 albedo; float alpha; float3 n; float rough; float metal; float3 emissive; };
    Surface Standard(MOut v, bool front) {
      float2 uv = ScreenUv(v.uv*UvXform.xy + UvXform.zw + frac(TimeExposure.x*Layers[2].color.xy));
      uint f = Flags.x;
      float4 base = (f & 1) ? BaseTex.Sample(S, uv) : float4(1,1,1,1);
      if (f & 256) base.rgb = v.color.rgb;
      Surface s;
      s.alpha = base.a*BaseScale.a;
      s.albedo = base.rgb*BaseScale.rgb;
      float3 n = normalize(v.normal); if (!front) n = -n;
      if (f & 2) n = Perturb(n, v.world, uv, TangentNormal(NormalTex.Sample(S, uv), Misc.x));
      s.n = n;
      s.rough = saturate(((f & 4) ? RoughTex.Sample(S, uv).r : .55)*RoughMetal.x + RoughMetal.y);
      s.metal = saturate(((f & 8) ? MetalTex.Sample(S, uv).r : 0)*RoughMetal.z + RoughMetal.w);
      // The Earth: its cloud cover (in the emissive map's place), white and matte over the ground.
      if (f & 32768) { float cloud = saturate(EmissiveTex.Sample(S, uv).r*Misc.w); s.albedo = lerp(s.albedo, .92, cloud); s.rough = lerp(s.rough, .95, cloud); }
      // Over a low-resolution bake (bent road pieces, road proxies): the street asphalt
      // (Layers[0], tiled in world space at Layers[1].color.w metres per UV unit) is drawn where
      // the bake shows its asphalt (Layers[1].color.rgb); the bake's departures from it (markings,
      // curbs, sidewalks) brighten or tint it. Projected from above, it fades out on steep faces.
      float flat = saturate(abs(normalize(v.normal).y)*3 - 2);
      if ((f & 3584) && flat > 0) {
        Layer l = Layers[0]; float4 d = Layers[1].color;
        // Where a proxy's bake is cut out (alpha test), the game draws a generated junction or road
        // mesh the archives do not ship: on the road's top faces it is plain asphalt here.
        if (Misc.y > 0 && s.alpha < Misc.y && flat > .5) { s.albedo = d.rgb; s.alpha = 1; }
        float2 duv = float2(v.world.x + Origin.x, -(v.world.z + Origin.z))/d.w*l.tile.x + l.tile.yz;
        if (f & 512) {
          float3 tex = DetailColorTex.Sample(S, duv).rgb, mean = DetailColorTex.SampleLevel(S, duv, 12).rgb;
          float3 ratio = s.albedo/max(d.rgb, .004);
          float bright = dot(ratio, float3(.3,.59,.11));
          ratio = lerp(bright, ratio, .7);
          // Far from asphalt (curbs, sidewalks, paint): the bake's own color, with the asphalt's grain.
          float away = saturate((bright - 1.5)/1.5);
          float3 asphalt = tex*l.color.rgb*min(ratio, 2.5), own = s.albedo*lerp(1, tex/max(mean, .02), .5);
          s.albedo = lerp(s.albedo, lerp(asphalt, own, away), flat);
        }
        if (f & 1024) s.n = normalize(lerp(s.n, Perturb(s.n, v.world, duv, TangentNormal(DetailNormalTex.Sample(S, duv), l.tile.w)), flat));
        // Real streets mix rougher layers (sand, patches) through their masks: matter than the bare layer.
        if (f & 2048) s.rough = lerp(s.rough, lerp(saturate(Level(DetailRoughTex.Sample(S, duv).r, l.rough)), .85, .5), flat);
      }
      s.emissive = 0;
      if (Misc.z > 0) {
        float3 e = EmissiveColor.rgb*Misc.z;
        if (Flags.z == 4) { e *= (f & 1) ? base.rgb : 1; s.albedo *= .15; }   // emissive kinds: the texture is the light
        else if (f & 16) e *= EmissiveTex.Sample(S, uv).rgb;
        s.emissive = e*(LightInfo.y > .5 && StudioParams[3].z < .5 ? 1.6 : 1)*AnimBlink()*(StudioParams[4].x > .5 ? StudioParams[4].y : 1);
      }
      return s;
    }

    float4 StandardPS(MOut v, bool front:SV_IsFrontFace):SV_TARGET {
      Surface s = Standard(v, front);
      if (Misc.y > 0) clip(s.alpha - Misc.y);
      // The sky of the orbital station (16384) stands outside the air: no haze, no draw distance.
      // The stars are their picture alone, black until it arrives and beyond its edges where it
      // does not span the sphere (the galaxy's band); the Earth is lit like the rest.
      if (Flags.x & 16384) {
        float along = v.uv.y*UvXform.y + UvXform.w;
        float band = UvXform.y > 1.001 ? saturate(min(along, 1 - along)*12) : 1;
        float3 sky = Flags.z == 4 ? ((Flags.x & 1) ? s.emissive*band : 0) : Light(s.albedo, s.n, s.rough, s.metal, v.world) + s.emissive;
        return float4(Display(Selected(sky, v.color)), 1);
      }
      float3 c = Light(s.albedo, s.n, s.rough, s.metal, v.world) + s.emissive;
      return float4(Display(Selected(Fog(c, v.world), v.color)), 1);
    }

    // Decals: the surface's color over what is below, by its alpha.
    float4 DecalPS(MOut v, bool front:SV_IsFrontFace):SV_TARGET {
      Surface s = Standard(v, front);
      float a = saturate(s.alpha*Misc.w);
      if (a < .01) discard;
      float3 c = Light(s.albedo, s.n, s.rough, s.metal, v.world) + s.emissive;
      return float4(Display(Selected(Fog(c, v.world), v.color))*a, a);
    }

    // Multilayered: per layer, its mask weight (layer 0 covers all) blends its tiled, recolored
    // surface over the layers below. Explicit gradients: sampling happens in dynamic branches.
    struct LayerSample { float3 c; float2 n; float r; float m; };
    LayerSample SampleLayer(Layer l, Texture2D color, Texture2D normal, Texture2D roughness, Texture2D metalness, float2 p, float2 pdx, float2 pdy) {
      LayerSample s;
      float2 luv = p*l.tile.x + l.tile.yz; float2 ldx = pdx*l.tile.x, ldy = pdy*l.tile.x;
      uint lf = l.flags.x;
      s.c = ((lf & 1) ? color.SampleGrad(S, luv, ldx, ldy).rgb : .5)*l.color.rgb;
      s.n = (lf & 2) ? (normal.SampleGrad(S, luv, ldx, ldy).xy*2-1)*l.tile.w : 0;
      s.r = Level((lf & 4) ? roughness.SampleGrad(S, luv, ldx, ldy).r : .5, l.rough);
      s.m = Level((lf & 8) ? metalness.SampleGrad(S, luv, ldx, ldy).r : 0, l.metal);
      return s;
    }
    void AddLayerSample(inout LayerSample a, LayerSample s, float w) { a.c += s.c*w; a.n += s.n*w; a.r += s.r*w; a.m += s.m*w; }

    float4 MultilayerPS(MOut v, bool front:SV_IsFrontFace):SV_TARGET {
      float2 uv = v.uv; float2 dx = ddx(uv), dy = ddy(uv);
      float3 albedo = .5; float2 nxy = 0; float2 mbAcc = 0; float rough = .5, metal = 0;
      // Terrain (UVs from the position, scale in UvXform.x): the layers seen from above, and from
      // the sides where the ground is steep; UVs from above alone stretch them into streaks down
      // slopes. Its detail normals are then bent in world space (dN), not by a UV tangent frame.
      bool terrain = (Flags.x & 8192) != 0;
      float3 tw = float3(0, 1, 0), dN = 0;
      float h = (v.world.y + Origin.y)*UvXform.x;
      float2 sx = float2(uv.y, -h), sz = float2(uv.x, -h);
      float2 sxdx = ddx(sx), sxdy = ddy(sx), szdx = ddx(sz), szdy = ddy(sz);
      if (terrain) { tw = max(abs(normalize(v.normal)) - .45, 0); tw /= tw.x + tw.y + tw.z; }      uint count = Flags.y;
      [unroll] for (int i = 0; i < 20; i++) {
        [branch] if ((uint)i < count) {
          Layer l = Layers[i];
          float w = i == 0 ? 1 : ((Flags.x & 32) ? MaskArray.SampleGrad(S, float3(uv, i), dx, dy) : 0);
          float2 mbn = 0;
          [branch] if (i > 0 && (l.flags.x & 16)) {
            float mbTile = asfloat(l.flags.y); float2 cn = f16tof32(uint2(l.flags.z, l.flags.z >> 16)); float2 mbo = f16tof32(uint2(l.flags.w, l.flags.w >> 16));
            float4 mb = LayerMicro[i].SampleGrad(S, uv*mbTile + mbo, dx*mbTile, dy*mbTile);
            float c = max(cn.x, 1e-5);
            w = saturate(((1 - c)*(mb.a + w - 1) + c*w)/c);
            mbn = w < 1 ? (mb.xy*2 - 1)*cn.y : 0;
          }
          w *= l.color.w;
          [branch] if (w > .002) {
            LayerSample s = (LayerSample)0, t; float3 d = 0;
            [branch] if (tw.y > 0) { t = SampleLayer(l, LayerColor[i], LayerNormal[i], LayerRough[i], LayerMetal[i], uv, dx, dy); AddLayerSample(s, t, tw.y); d += float3(t.n.x, 0, -t.n.y)*tw.y; }
            [branch] if (tw.x > 0) { t = SampleLayer(l, LayerColor[i], LayerNormal[i], LayerRough[i], LayerMetal[i], sx, sxdx, sxdy); AddLayerSample(s, t, tw.x); d += float3(0, t.n.y, t.n.x)*tw.x; }
            [branch] if (tw.z > 0) { t = SampleLayer(l, LayerColor[i], LayerNormal[i], LayerRough[i], LayerMetal[i], sz, szdx, szdy); AddLayerSample(s, t, tw.z); d += float3(t.n.x, t.n.y, 0)*tw.z; }
            w = saturate(w);
            albedo = lerp(albedo, s.c, w); nxy = lerp(nxy, s.n, w); mbAcc = lerp(mbAcc, mbn, w); dN = lerp(dN, d, w); rough = lerp(rough, s.r, w); metal = lerp(metal, s.m, w);
          }
        }
      }
      nxy += mbAcc;
      if (Flags.x & 4096) albedo *= TerrainTint.SampleGrad(S, uv, dx, dy).rgb*2;
      float3 N = normalize(v.normal); if (!front) N = -N;
      if (Flags.x & 64) {
        float2 g = GlobalNormalTex.SampleGrad(S, uv*Aux.xy + Aux.zw, dx*Aux.x, dy*Aux.y).xy*2-1;
        // Terrain: the ground's own world normal (game x, y), not a detail over the mesh's slope.
        if (Flags.x & 128) N = normalize(float3(g.x, sqrt(saturate(1 - dot(g, g))), -g.y));
        else nxy += g*Misc.x;
      }
      // Ground is not metal, nor glossy: the terrain setup's metalness (0.3 to 0.5) and roughness
      // levels (0.3 at places) gave it a silver, wet sheen the game does not show.
      if (terrain) { N = normalize(N + dN - N*dot(dN, N)); metal = 0; rough = max(rough, .7); SunDisk = 0; }
      else N = Perturb(N, v.world, uv, normalize(float3(nxy, 1)));
      float3 c = Light(albedo, N, saturate(rough), saturate(metal), v.world);
      SunDisk = 1;
      return float4(Display(Selected(Fog(c, v.world), v.color)), 1);
    }

    // The game's holograms (hologram.mt, particles_hologram.mt on a mesh), approximated.
    float HoloHash(float x) { return frac(sin(x*12.9898)*43758.5453); }
    float4 HologramPS(MOut v, bool front:SV_IsFrontFace):SV_TARGET {
      ClipFar(v.world);
      float2 uv = v.uv*UvXform.xy + UvXform.zw;
      float3 n = normalize(v.normal); if (!front) n = -n;
      float3 V = normalize(EyeFog.xyz - v.world);
      float NoV = saturate(abs(dot(n, V)));
      float4 surf = Layers[0].color, shad = Layers[0].tile, edge = Layers[0].rough, dots = Layers[0].metal;
      float4 scan = Layers[1].color, flick = Layers[1].tile, muv = Layers[1].rough;
      float fade = AirFade(v.world);
      float h = v.world.y + Origin.y;
      if (flick.w > .5) {
        float4 t = (Flags.x & 1) ? BaseTex.Sample(S, uv*muv.xy + frac(TimeExposure.x*muv.zw)) : 1;
        float shape = t.a;
        float2 gd = frac(uv*max(dots.w, 1)) - .5;
        float3 cc = surf.rgb*max(shad.w, 1)*.12*lerp(.5, 1, smoothstep(.45, .2, length(gd)));
        cc *= lerp(.6, 1, step(frac(h*12 - TimeExposure.x*.35), .6));
        float cover = saturate(shape*surf.w)*fade*HologramStrength();
        return float4(Display(Selected(cc, v.color))*cover, cover*saturate(1 - flick.z));
      }
      float lit = LightInfo.y > .5 ? .7 : saturate(dot(n, Sun.xyz))*.5 + .5;
      float3 c;
      if (Flags.x & 1) {
        // With a diffuse map the colour is the map times DotsColor, as the community Blender
        // importer reads hologram.mt: the paper lantern (near-white SurfaceColor, red DotsColor)
        // is red and keeps its pattern. Most holograms carry the same SurfaceColor and DotsColor.
        float3 tex = BaseTex.Sample(S, uv).rgb;
        c = lerp(shad.rgb, dots.rgb, saturate(lit + shad.w*.3))*tex;
      }
      else c = lerp(shad.rgb, surf.rgb, saturate(lit + shad.w*.3));
      float rim = pow(1 - NoV, 2);
      c += edge.rgb*rim*edge.w*.35;
      float s = frac(h*max(scan.x, 1)/40 - TimeExposure.x*.35);
      c *= lerp(.35, 1, step(s, lerp(.25, .85, saturate((scan.y + 4)/5))));
      float2 g = frac(uv*max(dots.w, 1)/4) - .5;
      c += dots.rgb*smoothstep(.3, .15, length(g))*saturate(scan.w*(.3 + rim))*.5;
      if (HoloHash(floor(TimeExposure.x*14) + dots.w) < flick.x) c *= max(flick.y, .15);
      c *= (1 + scan.z)*1.6;
      // Under the game's LUT the emissive gain applies, as on emissive surfaces and screens:
      // the LUT keeps the range Studio's ACES curve flattened, and the surface burned white.
      if (StudioParams[4].x > .5) c *= StudioParams[4].y;
      float cover = saturate(surf.w)*fade*HologramStrength();
      return float4(Display(Selected(c, v.color))*cover, cover*.6*saturate(1 - flick.z));
    }

    // The game's transparent screens (parallaxscreen_transparent.mt), approximated.
    // Layers[3].color = IntensityPerLayer; Layers[3].tile = (LayersSeparation, additive). Up to four copies of
    // the picture, each deeper along the view; the picture's alpha is the coverage.
    float4 ScreenTransparentPS(MOut v, bool front:SV_IsFrontFace):SV_TARGET {
      ClipFar(v.world);
      if (StudioParams[0].w > .5) return float4(1, 0, 1, 1);
      float2 uv = v.uv*UvXform.xy + UvXform.zw + frac(TimeExposure.x*Layers[2].color.xy);
      float3 n = normalize(v.normal); if (!front) n = -n;
      float3 V = normalize(EyeFog.xyz - v.world);
      float3 tv = float3(dot(-V, normalize(ddx(v.world))), dot(-V, normalize(ddy(v.world))), dot(-V, n));
      float2 shift = tv.xy/max(abs(tv.z), .25)*Layers[3].tile.x;
      float4 w = Layers[3].color; float3 c = 0; float a = 0;
      [unroll] for (int i = 0; i < 4; i++) {
        [branch] if (w[i] > 0) { float4 t = (Flags.x & 1) ? BaseTex.Sample(S, ScreenUv(uv + shift*i)) : 1; c += t.rgb*w[i]; a += t.a*w[i]; }
      }
      c *= EmissiveColor.rgb*Misc.z*(LightInfo.y > .5 ? 1.6 : 1)*AnimBlink();
      float fade = AirFade(v.world)*HologramStrength();
      a = saturate(a*BaseScale.a)*fade;
      // Alpha blend: the picture shows by its coverage (WolvenKit's port feeds it to the BSDF alpha);
      // additive: the whole light adds, nothing behind darkens.
      bool additive = Layers[3].tile.y > .5;
      return float4(Display(Selected(c*(StudioParams[4].x > .5 ? StudioParams[4].y : 1), v.color))*(additive ? fade : a), additive ? 0 : a);
    }

    // Glass: the sky and the sun reflected (Fresnel), the tint over what is behind.
    float4 GlassPS(MOut v, bool front:SV_IsFrontFace):SV_TARGET {
      float2 uv = v.uv*UvXform.xy + UvXform.zw;
      float3 n = normalize(v.normal); if (!front) n = -n;
      if (Flags.x & 2) n = Perturb(n, v.world, uv, TangentNormal(NormalTex.Sample(S, uv), Misc.x*.5));
      float3 V = normalize(EyeFog.xyz - v.world); float NoV = saturate(abs(dot(n,V)));
      float F = .04 + .96*pow(1-NoV, 5);
      float rough = (Flags.x & 4) ? saturate(RoughTex.Sample(S, uv).r*.5) : .05;
      float3 refl = SkyLinear(reflect(-V, n));
      if (LightInfo.y < .5) { float3 H = normalize(V + Sun.xyz); refl += D_GGX(saturate(dot(n,H)), max(rough*rough,.002))*.25*SunColor.rgb*saturate(dot(n,Sun.xyz)); }
      else refl *= .35;
      float opacity = saturate(Misc.w);
      float3 body = Light(Tint.rgb*.2, n, .2, 0, v.world);
      float a = saturate(opacity + F*(1-opacity));
      float3 c = (refl*F + body*opacity*(1-F))/max(a, 1e-3);
      return float4(Display(Fog(c, v.world))*a, a);
    }

    // Water: rolling waves (a few directional ripples), the sky reflected, a deep tint.
    float4 WaterPS(MOut v, bool front:SV_IsFrontFace):SV_TARGET {
      float t = TimeExposure.x;
      float3 p = v.world + Origin.xyz;
      float2 q = p.xz;
      float2 slope = 0;
      const float2 dirs[4] = { float2(1,.3), float2(-.4,1), float2(.7,-.8), float2(-1,-.2) };
      const float freq[4] = { .21, .37, .63, 1.13 };
      [unroll] for (int i = 0; i < 4; i++) { float2 d = normalize(dirs[i]); float ph = dot(d, q)*freq[i] + t*(1.1 + i*.45); slope += d*cos(ph)*freq[i]*.06/(1+i*.6); }
      float3 n = normalize(float3(-slope.x, 1, -slope.y));
      float3 N = normalize(v.normal); if (!front) N = -N;
      n = normalize(N*n.y + float3(n.x, 0, n.z));
      float3 V = normalize(EyeFog.xyz - v.world); float NoV = saturate(dot(n, V));
      float F = .02 + .98*pow(1-NoV, 5);
      float3 refl = SkyLinear(reflect(-V, n));
      if (LightInfo.y < .5) { float3 H = normalize(V + Sun.xyz); refl += D_GGX(saturate(dot(n,H)), .004)*.25*SunColor.rgb; }
      else refl *= .4;
      float3 deep = Light(Tint.rgb, N, .9, 0, v.world)*.6 + Tint.rgb*.05;
      float opacity = saturate(Misc.w);
      float a = saturate(opacity + F*(1-opacity));
      float3 c = (refl*F + deep*opacity*(1-F))/max(a, 1e-3);
      return float4(Display(Fog(c, v.world))*a, a);
    }

    // Windows: reflective glass over a dim room; at night some rooms are lit (per window).
    float4 WindowPS(MOut v, bool front:SV_IsFrontFace):SV_TARGET {
      float2 uv = v.uv*UvXform.xy + UvXform.zw;
      float3 n = normalize(v.normal); if (!front) n = -n;
      float3 N = n;
      if (Flags.x & 2) n = Perturb(n, v.world, uv, TangentNormal(NormalTex.Sample(S, uv), Misc.x*.4));
      float3 V = normalize(EyeFog.xyz - v.world); float NoV = saturate(dot(n, V));
      float F = .04 + .96*pow(1-NoV, 5);
      // The room: the atlas seen a little deeper than the glass (view parallax), blurred.
      float3 room = float3(.012,.013,.016);
      if (Flags.x & 16) {
        float3 tv = float3(dot(-V, normalize(ddx(v.world))), dot(-V, normalize(ddy(v.world))), dot(-V, N));
        float2 offset = tv.xy/max(abs(tv.z), .25)*.03;
        room = EmissiveTex.SampleLevel(S, frac(uv*.5) + offset, 1.5).rgb*.35;
      }
      float3 cell = floor((v.world + Origin.xyz)*float3(.33,.3,.33));
      float lit = frac(sin(dot(cell, float3(12.9898,78.233,37.719)))*43758.5453);
      float3 c;
      if (LightInfo.y > .5) c = room*(lit > .45 ? Tint.rgb*Misc.z*3 : float3(.05,.06,.08)) + SkyLinear(reflect(-V,n))*F*.4;
      else {
        float3 refl = SkyLinear(reflect(-V, n));
        float3 H = normalize(V + Sun.xyz); refl += D_GGX(saturate(dot(n,H)), .004)*.25*SunColor.rgb*saturate(dot(n,Sun.xyz));
        c = lerp(Light(room, N, .3, 0, v.world) + room*.5, refl, saturate(F + .18));
      }
      if (Flags.x & 1) { float4 w = BaseTex.Sample(S, uv); c = lerp(c, Light(w.rgb, n, .6, 0, v.world), w.a*.6); }
      return float4(Display(Selected(Fog(c, v.world), v.color)), 1);
    }

    // Parts without a game material in Material shading: their flat color, lit the same way.
    struct FlatIn { float4 position:SV_POSITION; float3 normal:NORMAL; float4 color:COLOR; float3 world:TEXCOORD0; };
    float4 FlatPS(FlatIn v, bool front:SV_IsFrontFace):SV_TARGET {
      float3 n = normalize(v.normal); if (!front) n = -n;
      float3 albedo = Lin(v.color.rgb);
      float3 c = Light(albedo, n, .65, 0, v.world);
      return float4(Display(Fog(c, v.world)), 1);
    }
    struct BakedIn { float4 position:SV_POSITION; float3 normal:NORMAL; float4 color:COLOR; float3 world:TEXCOORD0; float2 uv:TEXCOORD1; };
    float4 BakedPS(BakedIn v, bool front:SV_IsFrontFace):SV_TARGET {
      float3 n = normalize(v.normal); if (!front) n = -n;
      // Cut-out surfaces (custom meshes with alpha cut-out; road bakes are opaque), as SurfacePS.
      float4 texel = Baked.Sample(S, v.uv);
      clip(texel.a - .5);
      float3 albedo = Lin(texel.rgb);
      if (v.color.w > 1.5) albedo = lerp(albedo, Lin(v.color.rgb), .55);
      float3 c = Light(albedo, n, .6, 0, v.world);
      return float4(Display(Fog(c, v.world)), 1);
    }
    """;
}
