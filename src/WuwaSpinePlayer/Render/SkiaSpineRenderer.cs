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
public sealed class SkiaSpineRenderer
{
    private static readonly int[] QuadTriangles = { 0, 1, 2, 2, 3, 0 };

    private readonly SkeletonClipping _clipper = new();
    private float[] _vertices = new float[8];

    /// <summary>Debug: when set, draw each slot flat with this color instead of
    /// texturing (slot-id visualization for isolating stray geometry).</summary>
    public Func<Slot, SKColor>? FlatColorForSlot;

    /// <summary>Debug: when set, only slots passing this filter are drawn.</summary>
    public Func<Slot, bool>? SlotFilter;

    /// <summary>Debug: disable SkeletonClipping entirely.</summary>
    public bool DisableClipping;

    private static SKBlendMode BlendOf(BlendMode mode) => mode switch
    {
        BlendMode.Additive => SKBlendMode.Plus,
        BlendMode.Multiply => SKBlendMode.Multiply,
        BlendMode.Screen => SKBlendMode.Screen,
        _ => SKBlendMode.SrcOver,
    };

    public void Draw(SKCanvas canvas, Skeleton skeleton)
    {
        var drawOrder = skeleton.DrawOrder.Items;
        float sR = skeleton.R, sG = skeleton.G, sB = skeleton.B, sA = skeleton.A;

        using var paint = new SKPaint { IsAntialias = true };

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

            if (_clipper.IsClipping && !DisableClipping)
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

            // CRITICAL: exact-size arrays per draw. The DrawVertices array overload
            // infers counts from array.Length; grow-only buffers left stale tail
            // entries that formed garbage triangles (previous mesh's verts+UVs with
            // THIS mesh's texture/blend) — white additive streaks across the canvas.
            var pos = new SKPoint[verticesCount];
            var tuv = new SKPoint[verticesCount];
            var col = new SKColor[verticesCount];
            var idx = new ushort[indicesCount];
            for (int v = 0, vi = 0; v < verticesCount; v++, vi += 2)
            {
                pos[v] = new SKPoint(vertices[vi], vertices[vi + 1]);
                tuv[v] = new SKPoint(uvs[vi], uvs[vi + 1]);
                col[v] = tint;
            }
            for (int t = 0; t < indicesCount; t++) idx[t] = (ushort)indices[t];

            // texture via local-matrix shader: UVs are normalized to the page
            var flat = FlatColorForSlot?.Invoke(slot);
            if (flat != null)
            {
                paint.Shader = null;
                paint.Color = flat.Value;
                paint.BlendMode = SKBlendMode.SrcOver;
                for (int v = 0; v < verticesCount; v++) col[v] = SKColors.White; // don't tint the id color
                canvas.DrawVertices(SKVertexMode.Triangles, pos, tuv, col, idx, paint);
            }
            else using (var shader = texture.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp,
                         SKMatrix.CreateScale(1f / texture.Width, 1f / texture.Height)))
            using (paint.Shader = shader)
            {
                paint.BlendMode = BlendOf(slot.Data.BlendMode);
                canvas.DrawVertices(SKVertexMode.Triangles, pos, tuv, col, idx, paint);
            }

            _clipper.ClipEnd(slot);
        }
        _clipper.ClipEnd();
    }

}
