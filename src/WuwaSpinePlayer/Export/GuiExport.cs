using SkiaSharp;
using WuwaSpinePlayer.Render;

namespace WuwaSpinePlayer.Export;

/// <summary>
/// GUI export (导出帧 / 导出视频): offscreen renders of the recipe on stage,
/// mirroring the old reader's footer buttons. Shares the stage's AssetStore
/// and LayerGraph — read-only by export time (every skeleton/atlas was cached
/// during the stage load, LoadImage locks, LoadAtlas/LoadSkeleton lock) — so
/// current layer visibility (Hidden, e.g. the default-hidden matte sprites)
/// is honored and no second copy of the atlases is decoded. Runs on a worker
/// thread with its own skeletons, compositor and raster; never touches the
/// stage's skeletons or Avalonia's GRContext. Output goes to
/// &lt;exeDir&gt;\exports\ (the old reader's WebView2 download dir).
/// </summary>
public static class GuiExport
{
    /// <summary>config.json 的 ExportDir（设置面板可改，默认 exe 旁的 exports\）。</summary>
    public static string ExportDir()
    {
        var dir = Config.Load().ExportDir; // WithDefaultOutput guarantees non-empty
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>stage _seqT wrap (StageContent.Advance): gates only see seqT % SeqLen.</summary>
    private static double Wrap(SequenceGates gates, double seqT)
        => !double.IsInfinity(gates.SeqLen) && gates.SeqLen > 0 && seqT > gates.SeqLen
            ? seqT % gates.SeqLen : seqT;

    /// <summary>Single frame at seqT as PNG (CPU raster: deterministic, one frame).
    /// Returns the output path.</summary>
    public static string Frame(AssetStore store, LayerGraph graph, SequenceGates gates,
                               string recipe, double t, bool native)
    {
        double k = native ? ExportOptions.NativeK(graph) : 1.0;
        int w = Math.Max(1, (int)Math.Round(graph.RW * k));
        int h = Math.Max(1, (int)Math.Round(graph.RH * k));
        using var live = Offscreen.CreateLive(store, graph);
        Offscreen.Advance(live, (float)t);
        using var compositor = new Compositor();
        using var img = Offscreen.Frame(store, graph, gates, live, Wrap(gates, t), w, h, true, compositor);
        var outPng = Path.Combine(ExportDir(), $"{recipe}_{w}x{h}.png");
        using var png = img.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(outPng);
        png.SaveTo(fs);
        return outPng;
    }

    /// <summary>Video from seqT for dur seconds (GPU with CPU fallback, same
    /// MfH264Writer as the CLI mp4 command). Progress(i,total) per frame on the
    /// worker thread. Returns the output path.</summary>
    public static string Video(AssetStore store, LayerGraph graph, SequenceGates gates,
                               string recipe, double t, double dur, int fps, bool native,
                               IProgress<(int i, int total)> progress)
    {
        double k = native ? ExportOptions.NativeK(graph) : 1.0;
        int w = Math.Max(2, (int)Math.Round(graph.RW * k) & ~1);
        int h = Math.Max(2, (int)Math.Round(graph.RH * k) & ~1);
        if (dur <= 0) dur = ExportOptions.MaxDur(store, graph);
        int total = Math.Max(1, (int)Math.Round(fps * dur));
        int bitrate = Math.Min(60, (int)Math.Ceiling(12 * k * k)) * 1_000_000; // cgplayer L808
        var outPath = Path.Combine(ExportDir(), $"{recipe}_{w}x{h}.mp4");
        using var live = Offscreen.CreateLive(store, graph);
        using var compositor = new Compositor();
        // own D3D12 device + GRContext (headless path, same as the CLI); never
        // the stage's lease context
        using var raster = GpuRaster.TryCreate();
        if (raster != null) raster.SetCacheBudgetFrom(store.TextureBytes);
        using var writer = new MfH264Writer(outPath, w, h, fps, bitrate);
        for (int i = 0; i < total; i++)
        {
            Offscreen.Advance(live, i == 0 ? (float)t : 1f / fps);
            double seqT = Wrap(gates, t + (double)i / fps);
            using var img = Offscreen.Frame(store, graph, gates, live, seqT, w, h, true, compositor, raster?.Context);
            writer.WriteFrame(img);
            progress.Report((i + 1, total));
        }
        return outPath;
    }
}
