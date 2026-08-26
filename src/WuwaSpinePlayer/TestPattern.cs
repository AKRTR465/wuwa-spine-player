using SkiaSharp;

namespace WuwaSpinePlayer;

/// <summary>
/// Animated test pattern exercising the exact Skia operations the compositor
/// needs: transforms, blend modes (Plus/Multiply/Screen), procedural texture
/// upload (SKBitmap -> DrawImage with alpha), and text. Used by the M0 audit
/// shell on both backends.
/// </summary>
public static class TestPattern
{
    private static SKBitmap? _tex;
    private static SKTypeface? _font;

    public static void Draw(SKCanvas canvas, int w, int h, double t)
    {
        canvas.Save();
        canvas.ClipRect(new SKRect(0, 0, w, h));
        canvas.Clear(new SKColor(0x0A, 0x10, 0x18));

        // background gradient sweep
        using (var grad = SKShader.CreateLinearGradient(
            new SKPoint(0, 0), new SKPoint(w, h),
            new[] { new SKColor(0x0A, 0x10, 0x18), new SKColor(0x14, 0x26, 0x36) },
            null, SKShaderTileMode.Clamp))
        using (var p = new SKPaint { Shader = grad })
        {
            canvas.DrawRect(0, 0, w, h, p);
        }

        // faint grid (the cgplayer look)
        using (var p = new SKPaint { Color = new SKColor(110, 231, 255, 10), StrokeWidth = 1 })
            for (int x = 0; x < w; x += 48) canvas.DrawLine(x, 0, x, h, p);
        using (var p = new SKPaint { Color = new SKColor(110, 231, 255, 10), StrokeWidth = 1 })
            for (int y = 0; y < h; y += 48) canvas.DrawLine(0, y, w, y, p);

        // rotating diamond, additive blend (spine fx layers use this)
        canvas.Save();
        canvas.Translate(w * 0.5f, h * 0.5f);
        canvas.RotateDegrees((float)(t * 40 % 360));
        using (var p = new SKPaint { Color = new SKColor(110, 231, 255, 200), IsStroke = true, StrokeWidth = 2, BlendMode = SKBlendMode.Plus })
            for (int i = 1; i <= 4; i++)
            {
                float r = 40 * i + 20;
                canvas.DrawLine(-r, -r, r, -r, p);
                canvas.DrawLine(r, -r, r, r, p);
                canvas.DrawLine(r, r, -r, r, p);
                canvas.DrawLine(-r, r, -r, -r, p);
            }
        canvas.Restore();

        // three overlapping circles: Multiply / Screen / Plus
        Span<SKBlendMode> modes = stackalloc SKBlendMode[3] { SKBlendMode.Multiply, SKBlendMode.Screen, SKBlendMode.Plus };
        for (int i = 0; i < 3; i++)
        {
            float cx = w * (0.25f + 0.1f * i) + (float)Math.Sin(t * 1.3 + i) * 40;
            float cy = h * 0.72f + (float)Math.Cos(t * 1.7 + i * 2) * 30;
            using var p = new SKPaint
            {
                Color = new SKColor((byte)(110 + i * 40), (byte)(231 - i * 30), 255, 120),
                BlendMode = modes[i],
            };
            canvas.DrawCircle(cx, cy, 60, p);
        }

        // procedural texture (64x64 radial alpha) drawn scaled — the texture-layer path
        _tex ??= MakeTexture();
        float tw = 180;
        float tx = (float)((Math.Sin(t * 0.7) * 0.5 + 0.5) * (w - tw));
        using (SKImage img = SKImage.FromBitmap(_tex))
            canvas.DrawImage(img, new SKRect(tx, h * 0.15f, tx + tw, h * 0.15f + tw),
                new SKSamplingOptions(SKFilterMode.Linear));

        // text: default UI font, verifies the text pipeline (SkiaSharp 4: SKFont)
        _font ??= SKTypeface.FromFamilyName("Microsoft YaHei") ?? SKTypeface.Default;
        using (var white = new SKPaint { Color = new SKColor(0xCF, 0xE6, 0xEF), IsAntialias = true })
        {
            using (var f = new SKFont(_font, 26))
                canvas.DrawText("鸣潮 CG · M0 双后端审计 shell", 24, 44, f, white);
            using (var f = new SKFont(_font, 16))
            {
                white.Color = new SKColor(0x5F, 0x7D, 0x8C);
                canvas.DrawText("transforms · Plus/Multiply/Screen · texture upload · text", 24, 70, f, white);
            }
        }

        canvas.Restore();
    }

    private static SKBitmap MakeTexture()
    {
        var bm = new SKBitmap(64, 64, SKColorType.Bgra8888, SKAlphaType.Premul);
        var px = bm.PeekPixels()!;
        var span = px.GetPixelSpan<SKColor>();
        for (int y = 0; y < 64; y++)
            for (int x = 0; x < 64; x++)
            {
                float dx = x - 31.5f, dy = y - 31.5f;
                float d = MathF.Sqrt(dx * dx + dy * dy) / 31.5f;
                byte a = (byte)Math.Clamp(255 * (1 - d) * (1 - d), 0, 255);
                span[y * 64 + x] = new SKColor(232, 200, 122, a); // gold glow
            }
        return bm;
    }
}
