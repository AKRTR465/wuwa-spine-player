using SkiaSharp;
using Spine;

namespace WuwaSpinePlayer.Render;

/// <summary>
/// Skeleton -> SKCanvas. Port of the spine-ts canvas renderer behavior the old
/// cgplayer used (triangleRendering=true): per-slot blend mode, per-vertex
/// color = skeleton*slot*attachment tint, dark color ignored (the canvas
/// renderer ignores it too — matches old output). Clipping attachments are
/// applied via SkeletonClipping.
///
/// The caller sets the layer transform on the canvas first (same as cgplayer:
/// translate to layer origin, scale by worldScale with Y flipped).
/// </summary>
public sealed class SkiaSpineRenderer : IDisposable
{
    private static readonly int[] QuadTriangles = { 0, 1, 2, 2, 3, 0 };
    private static readonly ushort[] QuadTriangles16 = { 0, 1, 2, 2, 3, 0 };

    private readonly SkeletonClipping _clipper = new();
    private float[] _vertices = new float[8];
    // Band-culling scratch (see Draw): reused triangle-index buffer, grown on demand.
    private int[]? _cullIdxScratch;

    // Perf: persistent per-attachment buffers. Mesh indices/UVs are constant, so
    // the exact-size arrays the SkiaSharp 4.151 DrawVertices overload needs (it
    // infers counts from array.Length) are built ONCE and reused — no more 4
    // allocations per slot per frame. Clipped slots still allocate per frame
    // (clipped counts vary), but that path is rare.
    private sealed class MeshBuffers
    {
        public SKPoint[] Pos = null!;
        public SKPoint[] Tuv = null!;
        public SKColor[] Col = null!;
        public ushort[] Idx = null!;
    }
    private readonly Dictionary<Attachment, MeshBuffers> _meshBuf = new();
    private readonly SKPoint[] _quadPos = new SKPoint[4];
    private readonly SKPoint[] _quadTuv = new SKPoint[4];
    private readonly SKColor[] _quadCol = new SKColor[4];

    // Perf: one shader per atlas page, cached (was: new SKShader per slot per frame).
    private readonly Dictionary<SKImage, SKShader> _shaders = new();

    public void Dispose()
    {
        foreach (var s in _shaders.Values) s.Dispose();
        _shaders.Clear();
    }

    private SKShader ShaderFor(SKImage texture)
    {
        if (!_shaders.TryGetValue(texture, out var shader))
        {
            // texture via local-matrix shader: UVs are normalized to the page
            shader = texture.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp,
                SKMatrix.CreateScale(1f / texture.Width, 1f / texture.Height));
            _shaders.Add(texture, shader);
        }
        return shader;
    }

    private MeshBuffers GetMeshBuffers(MeshAttachment mesh)
    {
        if (!_meshBuf.TryGetValue(mesh, out var b))
        {
            int vc = mesh.WorldVerticesLength >> 1;
            b = new MeshBuffers
            {
                Pos = new SKPoint[vc],
                Tuv = new SKPoint[vc],
                Col = new SKColor[vc],
                Idx = new ushort[mesh.Triangles.Length],
            };
            for (int v = 0, vi = 0; v < vc; v++, vi += 2)
                b.Tuv[v] = new SKPoint(mesh.UVs[vi], mesh.UVs[vi + 1]);
            for (int t = 0; t < mesh.Triangles.Length; t++)
                b.Idx[t] = (ushort)mesh.Triangles[t];
            _meshBuf.Add(mesh, b);
        }
        return b;
    }

    /// <summary>Debug: when set, draw each slot flat with this color instead of
    /// texturing (slot-id visualization for isolating stray geometry).</summary>
    public Func<Slot, SKColor>? FlatColorForSlot;

    /// <summary>Debug: when set, only slots passing this filter are drawn.</summary>
    public Func<Slot, bool>? SlotFilter;

    /// <summary>Debug: disable SkeletonClipping entirely.</summary>
    public bool DisableClipping;

    /// <summary>Debug: force SrcOver for every slot (isolate exotic-blend cost).</summary>
    public bool DisableBlend;

    /// <summary>Debug: disable the antialias flag (isolate the Ganesh AA slow path).</summary>
    public bool DisableAA;

    // WUWA_STRIPDIAG=3 instrumentation: per-thread counters read by the striped
    // raster after each band to attribute band cost — DrawVertices calls issued,
    // triangles issued, their device-space area, and time spent inside
    // canvas.DrawVertices vs total renderer time.
    [ThreadStatic] internal static long C_Calls, C_Tris, C_AreaQ; // AreaQ: area in 1/256 px²
    [ThreadStatic] internal static double C_DrawMs;
    internal static bool CountersOn;
    [ThreadStatic] private static System.Diagnostics.Stopwatch? _swT; // short sections only

    /// <summary>Diagnostic (tri-bench replay): when set, receives every issued
    /// DrawVertices call's exact geometry (skeleton-local coords) plus the
    /// canvas CTM at draw time, so a replay can reconstruct device positions.
    /// The handler decides what to keep.</summary>
    public static Action<SKPoint[], SKPoint[], SKColor[], ushort[], int, int, SKBlendMode, SKMatrix>? DumpCall;

    private static SKBlendMode BlendOf(BlendMode mode) => mode switch
    {
        BlendMode.Additive => SKBlendMode.Plus,
        BlendMode.Multiply => SKBlendMode.Multiply,
        BlendMode.Screen => SKBlendMode.Screen,
        _ => SKBlendMode.SrcOver,
    };

    public void Draw(SKCanvas canvas, Skeleton skeleton, SKRect? cullDeviceRect = null)
    {
        var drawOrder = skeleton.DrawOrder.Items;
        float sR = skeleton.R, sG = skeleton.G, sB = skeleton.B, sA = skeleton.A;

        // Band culling (striped CPU raster): when set, drop every triangle
        // whose device-space bbox cannot touch the rect. Skia's CPU
        // DrawVertices pays its raster cost per triangle over that triangle's
        // device extent — unbounded by the target surface height or clip
        // rects (measured: a 23-row band can cost MORE than the whole serial
        // frame because each intersecting attachment pays ~its full-frame
        // time). Only issuing fewer triangles helps. The rect is tested
        // inflated by 1px so AA edge bleed is never culled (pixel-exact).
        SKMatrix ctm = default;
        bool cull = cullDeviceRect != null;
        if (cull) ctm = canvas.TotalMatrix;

        using var paint = new SKPaint { IsAntialias = !DisableAA };

        for (int i = 0, n = skeleton.DrawOrder.Count; i < n; i++)
        {
            Slot slot = drawOrder[i];
            // debug filter bypasses clipping too (superset view — fine for isolation)
            if (SlotFilter != null && !SlotFilter(slot)) continue;
            var attachment = slot.Attachment;
            if (attachment == null) continue;

            float[] vertices;
            int verticesCount, indicesCount;
            int[] indices;
            float[] uvs;
            float aR, aG, aB, aA;
            SKImage? texture = null;

            if (attachment is RegionAttachment region)
            {
                aR = region.R; aG = region.G; aB = region.B; aA = region.A;
                region.ComputeWorldVertices(slot, _vertices, 0, 2);
                vertices = _vertices;
                verticesCount = 4;
                indicesCount = 6;
                indices = QuadTriangles;
                uvs = region.UVs;
                texture = (attachment as IHasTextureRegion)?.Region is AtlasRegion ar ? ar.page.rendererObject as SKImage : null;
            }
            else if (attachment is MeshAttachment mesh)
            {
                aR = mesh.R; aG = mesh.G; aB = mesh.B; aA = mesh.A;
                int vertexCount = mesh.WorldVerticesLength;
                if (_vertices.Length < vertexCount) _vertices = new float[vertexCount];
                mesh.ComputeWorldVertices(slot, _vertices);
                vertices = _vertices;
                verticesCount = vertexCount >> 1;
                indicesCount = mesh.Triangles.Length;
                indices = mesh.Triangles;
                uvs = mesh.UVs;
                texture = mesh.Region is AtlasRegion mr ? mr.page.rendererObject as SKImage : null;
            }
            else if (attachment is ClippingAttachment clip)
            {
                if (!DisableClipping) _clipper.ClipStart(slot, clip);
                continue;
            }
            else continue;

            // Band cull, per TRIANGLE: keep only triangles that can touch the
            // band rows (device-space Y bbox vs the rect inflated by 1px).
            // Surviving triangles are exactly those the serial render would
            // rasterize into these rows, so the stitched output stays
            // pixel-exact while per-band cost drops to in-band geometry.
            // Clipping attachments never reach here (ClipStart above), and a
            // fully-culled slot still toggles ClipEnd like the empty path —
            // clipper state is never disturbed.
            bool idxFiltered = false;
            if (cull)
            {
                float bandTop = cullDeviceRect!.Value.Top - 1f, bandBot = cullDeviceRect.Value.Bottom + 1f;
                if (_cullIdxScratch == null || _cullIdxScratch.Length < indicesCount)
                    _cullIdxScratch = new int[indicesCount];
                int kept = 0;
                for (int t = 0; t < indicesCount; t += 3)
                {
                    float yMin = float.MaxValue, yMax = float.MinValue;
                    float xMin = float.MaxValue, xMax = float.MinValue;
                    for (int k = 0; k < 3; k++)
                    {
                        int vi = indices[t + k] << 1;
                        float dx = ctm.ScaleX * vertices[vi] + ctm.SkewX * vertices[vi + 1] + ctm.TransX;
                        float dy = ctm.SkewY * vertices[vi] + ctm.ScaleY * vertices[vi + 1] + ctm.TransY;
                        if (dx < xMin) xMin = dx;
                        if (dx > xMax) xMax = dx;
                        if (dy < yMin) yMin = dy;
                        if (dy > yMax) yMax = dy;
                    }
                    if (yMax >= bandTop && yMin <= bandBot)
                    {
                        _cullIdxScratch[kept++] = indices[t];
                        _cullIdxScratch[kept++] = indices[t + 1];
                        _cullIdxScratch[kept++] = indices[t + 2];
                        if (CountersOn)
                        {
                            C_Tris++;
                            C_AreaQ += (long)((xMax - xMin) * (yMax - yMin) * 256.0);
                        }
                    }
                }
                if (kept == 0)
                {
                    _clipper.ClipEnd(slot);
                    continue;
                }
                if (kept < indicesCount)
                {
                    indices = _cullIdxScratch;
                    indicesCount = kept;
                    idxFiltered = true;
                }
            }

            bool clipped = _clipper.IsClipping && !DisableClipping;
            if (clipped)
            {
                _clipper.ClipTriangles(vertices, verticesCount << 1, indices, indicesCount, uvs);
                vertices = _clipper.ClippedVertices.Items;
                verticesCount = _clipper.ClippedVertices.Count >> 1;
                indices = _clipper.ClippedTriangles.Items;
                indicesCount = _clipper.ClippedTriangles.Count;
                uvs = _clipper.ClippedUVs.Items;
            }

            if (verticesCount == 0 || indicesCount == 0 || texture == null)
            {
                _clipper.ClipEnd(slot);
                continue;
            }

            float a = sA * slot.A * aA;
            var tint = new SKColor(
                (byte)(Math.Clamp(sR * slot.R * aR, 0, 1) * 255),
                (byte)(Math.Clamp(sG * slot.G * aG, 0, 1) * 255),
                (byte)(Math.Clamp(sB * slot.B * aB, 0, 1) * 255),
                (byte)(Math.Clamp(a, 0, 1) * 255));

            // Persistent exact-size buffers (the DrawVertices array overload infers
            // counts from array.Length, so exact arrays are mandatory — but they
            // only need allocating ONCE per attachment, not per frame).
            SKPoint[] pos, tuv;
            SKColor[] col;
            ushort[] idx;
            if (!clipped && !idxFiltered && attachment is MeshAttachment m)
            {
                var b = GetMeshBuffers(m);
                for (int v = 0, vi = 0; v < verticesCount; v++, vi += 2)
                {
                    b.Pos[v] = new SKPoint(vertices[vi], vertices[vi + 1]);
                    b.Col[v] = tint;
                }
                pos = b.Pos; tuv = b.Tuv; col = b.Col; idx = b.Idx;
            }
            else if (!clipped && !idxFiltered && attachment is RegionAttachment)
            {
                for (int v = 0, vi = 0; v < 4; v++, vi += 2)
                {
                    _quadPos[v] = new SKPoint(vertices[vi], vertices[vi + 1]);
                    _quadTuv[v] = new SKPoint(uvs[vi], uvs[vi + 1]);
                    _quadCol[v] = tint;
                }
                pos = _quadPos; tuv = _quadTuv; col = _quadCol; idx = QuadTriangles16;
            }
            else
            {
                // clipped or band-culled path: counts vary — exact-size scratch
                pos = new SKPoint[verticesCount];
                tuv = new SKPoint[verticesCount];
                col = new SKColor[verticesCount];
                idx = new ushort[indicesCount];
                for (int v = 0, vi = 0; v < verticesCount; v++, vi += 2)
                {
                    pos[v] = new SKPoint(vertices[vi], vertices[vi + 1]);
                    tuv[v] = new SKPoint(uvs[vi], uvs[vi + 1]);
                    col[v] = tint;
                }
                for (int t = 0; t < indicesCount; t++) idx[t] = (ushort)indices[t];
            }

            if (CountersOn) { C_Calls++; C_Tris += indicesCount / 3; }
            DumpCall?.Invoke((SKPoint[])pos.Clone(), (SKPoint[])tuv.Clone(), (SKColor[])col.Clone(),
                (ushort[])idx.Clone(), texture.Width, texture.Height, BlendOf(slot.Data.BlendMode), canvas.TotalMatrix);
            var flat = FlatColorForSlot?.Invoke(slot);
            if (flat != null)
            {
                paint.Shader = null;
                paint.Color = flat.Value;
                paint.BlendMode = SKBlendMode.SrcOver;
                for (int v = 0; v < verticesCount; v++) col[v] = SKColors.White; // don't tint the id color
                canvas.DrawVertices(SKVertexMode.Triangles, pos, tuv, col, idx, paint);
            }
            else
            {
                paint.Shader = ShaderFor(texture);
                paint.BlendMode = DisableBlend ? SKBlendMode.SrcOver : BlendOf(slot.Data.BlendMode);
                if (CountersOn)
                {
                    _swT ??= System.Diagnostics.Stopwatch.StartNew();
                    _swT.Restart();
                    canvas.DrawVertices(SKVertexMode.Triangles, pos, tuv, col, idx, paint);
                    _swT.Stop();
                    C_DrawMs += _swT.Elapsed.TotalMilliseconds;
                }
                else
                {
                    canvas.DrawVertices(SKVertexMode.Triangles, pos, tuv, col, idx, paint);
                }
            }

            _clipper.ClipEnd(slot);
        }
        _clipper.ClipEnd();
    }

}
