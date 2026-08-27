using SkiaSharp;
using WuwaSpinePlayer.Render;

namespace WuwaSpinePlayer.Export;

/// <summary>
/// Striped parallel CPU raster for heavy recipes. The 2026-08-27 diagnosis:
/// Brant_qte costs ~21s/frame on the CPU backend with the cost fully in
/// textured DrawVertices shading (overdraw from 5 spines × 16 layers) —
/// --noclip/--noblend/--noaa change nothing, --flat is 60x faster. The only
/// lever left is cores: the frame is split into integer-row bands, each band
/// rendered as the FULL scene translated/clipped to its rows, then blitted.
///
/// Pixel-exactness: band boundaries are integer rows and the band transform
/// is an integer translate in device space, so every pixel center maps to the
/// same device position as in a single-threaded render. The output is
/// byte-identical run-to-run (same partitioning every time). It is NOT
/// byte-identical to the serial render: Skia clips triangle edges to the
/// surface bounds in fixed point, so an edge entering the band above row 0
/// gets a slightly different subpixel phase than in a full-height render —
/// ~0.006% of edge pixels differ by AA rounding (Brant_qte: 217/3.7M).
///
/// Partitioning: W workers (cores), W*4 interleaved bands (w handles w, w+W,
/// w+2W…) so vertical content imbalance (character center, empty sky) evens
/// out. Each worker owns a persistent Compositor + surface — SkiaSpineRenderer
/// is stateful (clipper/mesh buffers), so instances cannot be shared across
/// threads. Skeletons are read-only during Draw (safe concurrent reads);
/// AssetStore.LoadImage locks internally.
/// </summary>
internal sealed class StripedCpu : IDisposable
{
    private sealed class Worker
    {
        public required Compositor Comp;
        public SKSurface? Surf;   // reused across frames of the same band height
        public int SurfH;         // band height Surf was allocated for
    }

    private readonly Worker[] _workers;
    private static readonly SKSamplingOptions Nearest = new(SKFilterMode.Nearest);

    public static bool Enabled
        => Environment.GetEnvironmentVariable("WUWA_NOSTRIP") != "1"
           && Environment.ProcessorCount >= 2;

    /// <summary>Tunable worker count (WUWA_STRIPWORKERS env; default cores
    /// clamped to 16) — used to measure the parallel-vs-serial breakdown.</summary>
    public static int WorkerCount
    {
        get
        {
            if (int.TryParse(Environment.GetEnvironmentVariable("WUWA_STRIPWORKERS"), out var n) && n >= 1)
                return Math.Min(n, 64);
            return Math.Min(Environment.ProcessorCount, 16);
        }
    }

    public StripedCpu() : this(WorkerCount) { }

    private StripedCpu(int workers)
    {
        _workers = new Worker[workers];
    }

    public void Dispose()
    {
        foreach (var w in _workers)
        {
            w?.Comp.Dispose();
            w?.Surf?.Dispose();
        }
    }

    /// <summary>Render the whole frame into bands and stitch; returns an
    /// immutable w×h image (same contract as Offscreen.Frame's CPU path).
    /// Stretch fit (RW×RH → w×h), no letterbox — the export pipeline's
    /// transform. Flags on <paramref name="template"/> are copied to every
    /// worker each call, so diagnostic switches keep working.</summary>
    public SKImage Render(AssetStore store, LayerGraph graph, SequenceGates gates,
                          IReadOnlyDictionary<int, Spine.Skeleton> skeletons,
                          double seqT, int w, int h, bool viewBg, Compositor template)
    {
        using var final = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        RenderBands(final.Canvas, w, h,
            viewBg ? new SKColor(0x04, 0x07, 0x0c) : SKColors.Transparent, template,
            (canvas, y0, bh, comp) =>
            {
                // Device-space pipeline, exact: integer Translate(-y0) then
                // Scale(RW→w); off-surface rows are never written (surface
                // bounds clip writes), so no explicit clip is needed. Save/
                // Restore resets the CTM — worker surfaces are reused.
                canvas.Save();
                canvas.Translate(0, -y0);
                canvas.Scale(w / graph.RW, h / graph.RH);
                // Cull rect in DEVICE space AFTER the band translate (the
                // renderer reads canvas.TotalMatrix): this band's exact rows.
                comp.Draw(canvas, graph, gates, seqT, skeletons, store, 1f, new SKRect(0, 0, w, bh));
                canvas.Restore();
            });
        return final.Snapshot();
    }

    /// <summary>Parallel band core shared by the export pipeline (stretch
    /// fit) and the GUI stage (letterbox fit, StageContent.DrawStriped):
    /// W workers × W*4 interleaved bands, each band rendered by
    /// <paramref name="drawBand"/> on a reused worker surface (pre-cleared
    /// to <paramref name="bg"/>), then stitched onto <paramref name="dst"/>
    /// with nearest-neighbor blits (integer rows). The callback receives the
    /// worker's own Compositor (diag flags copied from template) — it must
    /// apply the band translate and scene transform itself and pass a
    /// device-space cull rect of (0,0,w,bh). Call under the caller's scene
    /// lock: workers only read skeletons concurrently.</summary>
    public void RenderBands(SKCanvas dst, int w, int h, SKColor bg, Compositor template,
                            Action<SKCanvas, int, int, Compositor> drawBand)
    {
        int bands = _workers.Length * 4;
        if (int.TryParse(Environment.GetEnvironmentVariable("WUWA_STRIPBANDS"), out var nb) && nb >= 1)
            bands = Math.Min(nb, 256);
        int bandH = (h + bands - 1) / bands;
        var results = new SKImage?[bands];
        string? diagEnv = Environment.GetEnvironmentVariable("WUWA_STRIPDIAG");
        bool diag = diagEnv == "1" || diagEnv == "2" || diagEnv == "3";
        WuwaSpinePlayer.Render.SkiaSpineRenderer.CountersOn = diagEnv == "3";
        var workerMs = new double[_workers.Length];
        var bandMs = new double[bands];
        var swAll = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var tasks = new Task[_workers.Length];
            for (int wIdx = 0; wIdx < _workers.Length; wIdx++)
            {
                int lo = wIdx;
                tasks[wIdx] = Task.Run(() =>
                {
                    var wk = _workers[lo] ??= new Worker { Comp = new Compositor() };
                    wk.Comp.CopyDiagFrom(template);
                    var swW = System.Diagnostics.Stopwatch.StartNew();
                    for (int b = lo; b < bands; b += _workers.Length)
                    {
                        var swB = System.Diagnostics.Stopwatch.StartNew();
                        WuwaSpinePlayer.Render.SkiaSpineRenderer.C_Calls = 0;
                        WuwaSpinePlayer.Render.SkiaSpineRenderer.C_Tris = 0;
                        WuwaSpinePlayer.Render.SkiaSpineRenderer.C_AreaQ = 0;
                        WuwaSpinePlayer.Render.SkiaSpineRenderer.C_DrawMs = 0;
                        int y0 = b * bandH;
                        int bh = Math.Min(bandH, h - y0);
                        if (bh <= 0) break;
                        if (wk.Surf == null || wk.SurfH != bh)
                        {
                            wk.Surf?.Dispose();
                            wk.Surf = SKSurface.Create(new SKImageInfo(w, bh, SKColorType.Bgra8888, SKAlphaType.Premul));
                            wk.SurfH = bh;
                        }
                        wk.Surf.Canvas.Clear(bg);
                        drawBand(wk.Surf.Canvas, y0, bh, wk.Comp);
                        results[b] = wk.Surf.Snapshot();
                        swB.Stop();
                        bandMs[b] = swB.Elapsed.TotalMilliseconds;
                        if (diagEnv == "3")
                            Console.WriteLine($"band {b,2} y0={y0,4} bh={bh,3} ms={swB.Elapsed.TotalMilliseconds,8:0} " +
                                $"drawms={WuwaSpinePlayer.Render.SkiaSpineRenderer.C_DrawMs,8:0} calls={WuwaSpinePlayer.Render.SkiaSpineRenderer.C_Calls,5} " +
                                $"tris={WuwaSpinePlayer.Render.SkiaSpineRenderer.C_Tris,7} devarea={WuwaSpinePlayer.Render.SkiaSpineRenderer.C_AreaQ / (256.0 * w * bh),7:0.0}x");
                    }
                    swW.Stop();
                    lock (workerMs) workerMs[lo] = swW.Elapsed.TotalMilliseconds;
                });
            }
            Task.WaitAll(tasks);
            swAll.Stop();

            if (diag)
            {
                double max = workerMs.Length == 0 ? 0 : workerMs.Max();
                double sum = workerMs.Sum();
                Console.WriteLine($"stripdiag: workers={_workers.Length} bands={bands} bandH={bandH} " +
                                  $"wall={swAll.Elapsed.TotalMilliseconds:0}ms workersum={sum:0}ms maxworker={max:0}ms " +
                                  $"perworker[{string.Join(",", workerMs.Select(m => (int)m))}] cpu-util={(sum / Math.Max(1, max * _workers.Length) * 100):0}%");
                if (diagEnv == "2")
                    Console.WriteLine("bandms: " + string.Join(",", bandMs.Select(m => (int)m)));
            }

            for (int b = 0; b < bands; b++)
                if (results[b] is { } img) dst.DrawImage(img, 0, b * bandH, Nearest);
        }
        finally
        {
            for (int b = 0; b < bands; b++) results[b]?.Dispose();
        }
    }
}
