using SkiaSharp;
using Spine;

namespace WuwaSpinePlayer.Render;

/// <summary>
/// drawFrame() port (cgplayer.html L553-673): draws one composed frame in
/// ROOT coordinates — the caller has already fitted the canvas (letterbox +
/// scale) and cleared the background, so `zoom` is the only scale applied here
/// (JS folds cv.width/RW into fitS; our canvas pre-transform makes it 1).
///
/// Per-layer: hidden / seq-inactive skipped; sprite = fillRect(layerRect),
/// texture = drawImage stretched to layerRect (no source crop), text =
/// centered label, spine = Y-flipped transform + SkiaSpineRenderer.
/// Layer alpha/blend apply ONLY to sprite/texture/text: spine-canvas
/// overrides globalAlpha/globalCompositeOperation per slot
/// (SkeletonRenderer.ts:93,112,151,161), so spine layers ignore both —
/// replicated by not applying them here (matches the M2 golden diff).
/// </summary>
public sealed class Compositor : IDisposable
{
    private readonly SkiaSpineRenderer _renderer = new();

    /// <summary>Direct access for diagnostic flags (filters, clipping toggles).</summary>
    public SkiaSpineRenderer Renderer => _renderer;

    /// <summary>Diagnostic: draw only layers of this kind (e.g. isolate spine).</summary>
    public LayerKind? DiagOnlyKind;

    /// <summary>Diagnostic: skip layers of this kind.</summary>
    public LayerKind? DiagSkipKind;

    /// <summary>Copy the diagnostic switches onto another instance (the
    /// striped CPU raster draws with per-worker compositors that must honor
    /// the flags set on the caller's template).</summary>
    public void CopyDiagFrom(Compositor t)
    {
        DiagOnlyKind = t.DiagOnlyKind;
        DiagSkipKind = t.DiagSkipKind;
        Renderer.DisableClipping = t.Renderer.DisableClipping;
        Renderer.DisableBlend = t.Renderer.DisableBlend;
        Renderer.DisableAA = t.Renderer.DisableAA;
        Renderer.FlatColorForSlot = t.Renderer.FlatColorForSlot;
        Renderer.SlotFilter = t.Renderer.SlotFilter;
    }

    /// <summary>Releases the cached renderer (shaders, mesh buffers).</summary>
    public void Dispose() => _renderer.Dispose();

    private static readonly SKSamplingOptions Sampling = new(SKFilterMode.Linear);

    private static SKBlendMode BlendOf(string blend) => blend switch
    {
        "additive" => SKBlendMode.Plus,
        "multiply" => SKBlendMode.Multiply,
        "screen" => SKBlendMode.Screen,
        _ => SKBlendMode.SrcOver,
    };

    public void Draw(SKCanvas canvas, LayerGraph graph, SequenceGates gates, double seqT,
                     IReadOnlyDictionary<int, Skeleton> spineSkeletons, AssetStore store, float zoom = 1f,
                     SKRect? cullDeviceRect = null)
    {
        float rw = graph.RW, rh = graph.RH;
        foreach (var L in graph.RenderOrder)
        {
            if (L.Hidden || !gates.IsActive(graph, L.Index, seqT)) continue;
            if (DiagOnlyKind != null && L.Kind != DiagOnlyKind.Value) continue;
            if (DiagSkipKind != null && L.Kind == DiagSkipKind.Value) continue;

            switch (L.Kind)
            {
                case LayerKind.Spine:
                {
                    if (!spineSkeletons.TryGetValue(L.Index, out var skel)) break;
                    canvas.Save();
                    canvas.Translate(rw / 2f + L.Wx * zoom, rh / 2f - L.Wy * zoom);
                    canvas.Scale(L.Wsx * zoom, -L.Wsy * zoom);
                    _renderer.Draw(canvas, skel, cullDeviceRect);
                    canvas.Restore();
                    break;
                }
                case LayerKind.Sprite:
                {
                    if (!L.HasColor) break; // uncolored sprite without ^black/^white name
                    using var paint = LayerPaint(L);
                    canvas.DrawRect(LayerRect(graph, L, zoom), paint);
                    break;
                }
                case LayerKind.Texture:
                {
                    // engine default 1x1 white placeholder: the real look comes
                    // from a CustomUIMaterial we cannot reproduce (L589-592)
                    if (L.TexturePath == null || L.TexturePath.EndsWith("T_CommonDefault_UI")) break;
                    var img = store.LoadImage(L.TexturePath);
                    if (img == null) break;
                    using var paint = LayerPaint(L);
                    // UITextureActor color tint (in-game semantic, both old players
                    // miss this): the recipe's heidi/heise backing layers carry
                    // color [0,0,0] — they exist to render BLACK, the texture is
                    // just the coverage shape. Modulate multiplies texel RGB by
                    // the tint; white layers stay untouched. (36 recipes affected,
                    // all black backings.)
                    if (L.HasColor && (L.Color.Red != 255 || L.Color.Green != 255 || L.Color.Blue != 255))
                        paint.ColorFilter = SKColorFilter.CreateBlendMode(
                            new SKColor(L.Color.Red, L.Color.Green, L.Color.Blue, 255), SKBlendMode.Modulate);
                    canvas.DrawImage(img, LayerRect(graph, L, zoom), Sampling, paint);
                    break;
                }
                case LayerKind.Text:
                {
                    if (L.Text == null) break;
                    var rect = LayerRect(graph, L, zoom);
                    float fs = L.FontSize * L.Wsy * zoom;
                    var color = L.HasColor ? L.Color : new SKColor(255, 255, 255);
                    using var paint = LayerPaint(L, color);
                    using var font = new SKFont(SKFontManager.Default.MatchFamily("Microsoft YaHei") ?? SKTypeface.Default, fs);
                    float w = font.MeasureText(L.Text, paint);
                    // canvas 2D textAlign=center textBaseline=middle at rect center
                    var m = font.Metrics;
                    float baseline = rect.MidY - (m.Ascent + m.Descent) / 2f;
                    canvas.DrawText(L.Text, rect.MidX - w / 2f, baseline, font, paint);
                    break;
                }
            }
        }
    }

    /// <summary>paint with layer effAlpha + blend (the canvas-2D globalAlpha /
    /// globalCompositeOperation pair, L565-569).</summary>
    private static SKPaint LayerPaint(Layer L, SKColor? colorOverride = null)
    {
        var c = colorOverride ?? L.Color;
        return new SKPaint
        {
            IsAntialias = true,
            Color = c.WithAlpha((byte)(Math.Clamp(L.EffAlpha, 0f, 1f) * 255)),
            BlendMode = BlendOf(L.Blend),
        };
    }

    /// <summary>layerRect in root coords (L541-550 with fitS=1):
    /// size defaults to root size, pivot to [0.5,0.5]; Y is up-positive.</summary>
    private static SKRect LayerRect(LayerGraph g, Layer L, float zoom)
    {
        float pw = L.SizeW * L.Wsx * zoom, ph = L.SizeH * L.Wsy * zoom;
        float px = g.RW / 2f + L.Wx * zoom - L.PivotX * pw;
        float py = g.RH / 2f - L.Wy * zoom - (1f - L.PivotY) * ph;
        return new SKRect(px, py, px + pw, py + ph);
    }
}
