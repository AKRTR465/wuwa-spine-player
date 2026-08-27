using System.Diagnostics;
using SkiaSharp;
using WuwaSpinePlayer.Render;

namespace WuwaSpinePlayer.Export;

/// <summary>
/// stage-bench: headless replication of the GUI stage's CPU frame pump
/// (AppStage.Tick else-branch) to measure real-world fps — DrawStriped +
/// adaptive resolution EMA + WriteableBitmap-equivalent full-frame buffer.
/// The HUD fps counter measures UI-thread tick rate; this bench measures the
/// same thing without a window (the 15ms pump delay is folded into the
/// frame-time target, see --pump).
///
/// usage: stage-bench --r <recipe> [--sec 5] [--w 1406] [--h 798] [--serial]
///   (--serial: Draw() instead of DrawStriped — the A/B for the striped fix)
/// </summary>
public static class StageBench
{
    public static int Run(IReadOnlyList<string> args)
    {
        string? recipe = null;
        double sec = 5;
        int w = 1406, h = 798; // measured maximized-window stage size (handoff doc)
        bool serial = false;
        double scalePin = 0; // >0: pin adaptive scale (isolate resolution)
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--r" or "--recipe" when i + 1 < args.Count: recipe = args[++i]; break;
                case "--sec" when i + 1 < args.Count: sec = double.Parse(args[++i]); break;
                case "--w" when i + 1 < args.Count: w = int.Parse(args[++i]); break;
                case "--h" when i + 1 < args.Count: h = int.Parse(args[++i]); break;
                case "--serial": serial = true; break;
                case "--scale" when i + 1 < args.Count: scalePin = double.Parse(args[++i]); break;
            }
        }
        if (recipe == null)
        {
            Console.Error.WriteLine("usage: stage-bench --r <recipe> [--sec 5] [--w 1406] [--h 798] [--serial] [--scale 0.5]");
            return 2;
        }

        var store = new AssetStore(Config.Load().OutputDir);
        var content = StageContent.Load(store, recipe);
        if (content == null) { Console.Error.WriteLine($"load failed: {recipe}"); return 1; }

        // WriteableBitmap back-buffer equivalent: one BGRA allocation, drawn
        // into via SKSurface.Create(info, address, rowbytes) like AppStage.
        var buf = new byte[w * h * 4];
        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        unsafe
        {
            fixed (byte* p = buf)
            {
                double cpuScale = scalePin > 0 ? scalePin : 1.0, ema = -1;
                bool adapt = scalePin <= 0;
                int frames = 0;
                var sw = Stopwatch.StartNew();
                double nextTick = 0;
                var frameMs = new List<double>();
                while (sw.Elapsed.TotalSeconds < sec)
                {
                    // pump cadence: GUI pumps every ~15ms; if a frame took
                    // longer the next tick is just late (no catch-up burst)
                    nextTick += 0.015;
                    content.Advance(0.015);

                    int cw = Math.Max(1, (int)(w * cpuScale)), ch = Math.Max(1, (int)(h * cpuScale));
                    var ci = new SKImageInfo(cw, ch, SKColorType.Bgra8888, SKAlphaType.Premul);
                    using var surface = SKSurface.Create(ci, (IntPtr)p, cw * 4);
                    var t0 = sw.Elapsed.TotalMilliseconds;
                    if (serial) content.Draw(surface.Canvas, cw, ch);
                    else content.DrawStriped(surface.Canvas, cw, ch);
                    double ms = sw.Elapsed.TotalMilliseconds - t0;
                    frameMs.Add(ms);

                    ema = ema < 0 ? ms : ema * 0.9 + ms * 0.1;
                    if (adapt)
                    {
                        if (ema > 30 && cpuScale > 0.35) cpuScale = Math.Max(0.35, cpuScale * 0.85);
                        else if (ema < 14 && cpuScale < 1.0) cpuScale = Math.Min(1.0, cpuScale * 1.15);
                    }
                    frames++;
                    if (frames % 10 == 0)
                        Console.Error.WriteLine($"  f{frames} scale={cpuScale:0.00} last={ms:0.0}ms ema={ema:0.0}ms");
                }
                double wall = sw.Elapsed.TotalSeconds;
                frameMs.Sort();
                double p50 = frameMs[frameMs.Count / 2], p95 = frameMs[(int)(frameMs.Count * 0.95)];
                Console.WriteLine($"stage-bench [{(serial ? "serial" : "striped")}] {recipe} {w}x{h} {sec:0.#}s: " +
                    $"frames={frames} fps={frames / wall:0.0} draw-p50={p50:0.0}ms p95={p95:0.0}ms " +
                    $"endScale={cpuScale:0.00}{(adapt ? "" : " (pinned)")}");
            }
        }
        content.Dispose();
        store.Dispose();
        return 0;
    }
}
