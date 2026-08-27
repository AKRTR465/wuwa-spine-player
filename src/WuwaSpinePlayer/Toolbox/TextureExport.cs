using AssetRipper.TextureDecoder.Bc;
using AssetRipper.TextureDecoder.Rgb.Formats;
using CUE4Parse.UE4.Assets.Exports.Texture;
using SkiaSharp;

namespace WuwaSpinePlayer;

/// <summary>
/// Texture2D -> PNG: AssetRipper.TextureDecoder for BC/DXT/ASTC formats,
/// Skia for encoding (replaces the old hand-rolled PngWriter).
/// Covers the formats wuwa UI textures use.
/// </summary>
internal static class TextureExport
{
    public static (int W, int H) DecodeToPng(UTexture2D tex, string outPath)
    {
        var pd = tex.PlatformData ?? throw new Exception("PlatformData null");
        var mip = pd.Mips[0];
        if (mip.BulkData == null || mip.BulkData.Data == null)
            mip.EnsureValidBulkData(tex.MipDataProvider, 0);
        int w = mip.SizeX, h = mip.SizeY;
        var data = mip.BulkData?.Data ?? throw new Exception("mip bulk data unavailable");
        var fmt = tex.Format;
        if (fmt == EPixelFormat.PF_Unknown && !string.IsNullOrEmpty(pd.PixelFormat))
            fmt = Enum.Parse<EPixelFormat>(pd.PixelFormat);

        byte[] bgra = fmt switch
        {
            EPixelFormat.PF_B8G8R8A8 => data,
            EPixelFormat.PF_R8G8B8A8 => SwapRb(data),
            EPixelFormat.PF_DXT1 => Dxt1(data, w, h),
            EPixelFormat.PF_DXT3 => Dxt3(data, w, h),
            EPixelFormat.PF_DXT5 => Dxt5(data, w, h),
            EPixelFormat.PF_BC4 => Bc4d(data, w, h),
            EPixelFormat.PF_BC5 => Bc5d(data, w, h),
            EPixelFormat.PF_BC7 => Bc7d(data, w, h),
            _ => throw new NotSupportedException($"pixel format {fmt} not supported"),
        };
        EncodePng(w, h, bgra, outPath);
        return (w, h);
    }

    private static byte[] Dxt1(byte[] d, int w, int h)
    { AssetRipper.TextureDecoder.Dxt.DxtDecoder.DecompressDXT1<ColorBGRA<byte>, byte>(d, w, h, out var o); return o; }
    private static byte[] Dxt3(byte[] d, int w, int h)
    { AssetRipper.TextureDecoder.Dxt.DxtDecoder.DecompressDXT3<ColorBGRA<byte>, byte>(d, w, h, out var o); return o; }
    private static byte[] Dxt5(byte[] d, int w, int h)
    { AssetRipper.TextureDecoder.Dxt.DxtDecoder.DecompressDXT5<ColorBGRA<byte>, byte>(d, w, h, out var o); return o; }
    private static byte[] Bc4d(byte[] d, int w, int h)
    { Bc4.Decompress<ColorBGRA<byte>, byte>(d, w, h, out var o); return o; }
    private static byte[] Bc5d(byte[] d, int w, int h)
    { Bc5.Decompress<ColorBGRA<byte>, byte>(d, w, h, out var o); return o; }
    private static byte[] Bc7d(byte[] d, int w, int h)
    { Bc7.Decompress<ColorBGRA<byte>, byte>(d, w, h, out var o); return o; }

    private static unsafe void EncodePng(int w, int h, byte[] bgra, string outPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        using var bm = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        fixed (byte* p = bgra)
        {
            // SetPixels wraps the buffer without copy; InstallPixels copies when
            // pixels are marked immutable. Use the copy path so bm owns its data.
            using var src = new SKPixmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul), (nint)p);
            bm.InstallPixels(src); // SKBitmap.InstallPixels copies when reference-counted
        }
        using var img = SKImage.FromBitmap(bm);
        using var png = img.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(outPath);
        png.SaveTo(fs);
    }

    private static byte[] SwapRb(byte[] rgba)
    {
        var r = new byte[rgba.Length];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            r[i] = rgba[i + 2]; r[i + 1] = rgba[i + 1];
            r[i + 2] = rgba[i]; r[i + 3] = rgba[i + 3];
        }
        return r;
    }

    private static byte[] Astc(byte[] data, int w, int h, string fmtName)
    {
        // PF_ASTC_4x4[_HDR|_NORM_RG] -> block dims
        var core = fmtName["PF_ASTC_".Length..];
        var us = core.IndexOf('_');
        if (us > 0) core = core[..us];
        var parts = core.Split('x');
        int bw = int.Parse(parts[0]), bh = int.Parse(parts[1]);
        AssetRipper.TextureDecoder.Astc.AstcDecoder.DecodeASTC<ColorBGRA<byte>, byte>(data, w, h, bw, bh, out byte[] output);
        return output;
    }
}
