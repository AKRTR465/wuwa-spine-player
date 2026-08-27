using System.Text.Json;
using SkiaSharp;
using WuwaSpinePlayer.Render;

namespace WuwaSpinePlayer.Export;

/// <summary>
/// mp4: offscreen video export —
/// `mp4 --r X [--t 0] [--dur N] [--fps 30] [--scale 1|native] [--cpu] [--out x.mp4]`.
/// GPU (D3D12) by default with CPU fallback (`--cpu` forces CPU), frames fed
/// to MfH264Writer. Duration defaults to MaxDur (longest chosen spine
/// animation, 5s floor); size is k× root, forced even for the H.264 encoder.
/// </summary>
public static class Mp4Command
{
    public static int Run(IReadOnlyList<string> args)
    {
        string? recipe = null, outPath = null, scale = "1";
        double t = 0, dur = -1;
        int fps = 30;
        bool diag = false;
        string? only = null, skip = null;
        bool noclip = false, noblend = false, noaa = false, flat = false;
        long cacheMb = 0;
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--r" or "--recipe" when i + 1 < args.Count: recipe = args[++i]; break;
                case "--t" when i + 1 < args.Count: t = double.Parse(args[++i]); break;
                case "--dur" when i + 1 < args.Count: dur = double.Parse(args[++i]); break;
                case "--fps" when i + 1 < args.Count: fps = int.Parse(args[++i]); break;
                case "--scale" when i + 1 < args.Count: scale = args[++i]; break;
                case "--out" when i + 1 < args.Count: outPath = args[++i]; break;
                case "--diag": diag = true; break;
                // slow-path isolation switches (hidden, diagnostics only)
                case "--noclip": noclip = true; break;
                case "--noblend": noblend = true; break;
                case "--noaa": noaa = true; break;
                case "--flat": flat = true; break;
                case "--cache-mb" when i + 1 < args.Count: cacheMb = long.Parse(args[++i]); break;
                case "--only" when i + 1 < args.Count: only = args[++i]; break;
                case "--skip" when i + 1 < args.Count: skip = args[++i]; break;
            }
        }
        if (recipe == null)
        {
            Console.Error.WriteLine("usage: mp4 --r <recipe> [--t sec] [--dur sec] [--fps 30] [--scale 1|native] [--cpu] [--out x.mp4]");
            return 2;
        }

        var cfg = Config.Load();
        using var store = new AssetStore(cfg.OutputDir);
        var recipePath = Path.Combine(store.Root, "recipes", recipe + ".json");
        var doc = JsonDocument.Parse(File.ReadAllText(recipePath)).RootElement;
        var graph = LayerGraph.Build(doc);
        var gates = SequenceGates.Load(store.Root, graph.SeqPaths);

        double k = scale == "native" ? ExportOptions.NativeK(graph) : 1.0;
        int w = Math.Max(2, (int)Math.Round(graph.RW * k) & ~1);
        int h = Math.Max(2, (int)Math.Round(graph.RH * k) & ~1);
        if (dur <= 0) dur = ExportOptions.MaxDur(store, graph);
        outPath ??= Path.GetFullPath($"{recipe}_{w}x{h}.mp4");
        int total = Math.Max(1, (int)Math.Round(fps * dur));
        int bitrate = Math.Min(60, (int)Math.Ceiling(12 * k * k)) * 1_000_000; // cgplayer L808

        using var live = Offscreen.CreateLive(store, graph);
        using var compositor = new Compositor();
        if (noclip) compositor.Renderer.DisableClipping = true;
        if (noblend) compositor.Renderer.DisableBlend = true;
        if (noaa) compositor.Renderer.DisableAA = true;
        if (flat) compositor.Renderer.FlatColorForSlot = _ => new SKColor(255, 255, 255);
        if (Enum.TryParse(only, true, out LayerKind onlyKind)) compositor.DiagOnlyKind = onlyKind;
        if (Enum.TryParse(skip, true, out LayerKind skipKind)) compositor.DiagSkipKind = skipKind;
        // GPU default, CPU fallback (TryCreate warns + returns null); --cpu forces CPU
        using var raster = AppStage.ForceCpu ? null : GpuRaster.TryCreate();
        if (raster != null)
        {
            // avoid per-frame texture evict+re-upload on heavy recipes (see GpuRaster)
            raster.SetCacheBudgetFrom(store.TextureBytes);
            if (cacheMb > 0) raster.Context.SetResourceCacheLimit(cacheMb * 1024 * 1024); // diag override
        }
        using var writer = new MfH264Writer(outPath, w, h, fps, bitrate);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        double sumPoseMs = 0, sumDrawMs = 0, sumReadMs = 0, sumFlipMs = 0, sumWriteMs = 0;
        for (int i = 0; i < total; i++)
        {
            var swp = System.Diagnostics.Stopwatch.StartNew();
            Offscreen.Advance(live, i == 0 ? (float)t : 1f / fps);
            double seqT = t + (double)i / fps;
            swp.Stop();
            var swd = System.Diagnostics.Stopwatch.StartNew();
            using var img = Offscreen.Frame(store, graph, gates, live, seqT, w, h, true, compositor, raster?.Context);
            swd.Stop(); // CPU submit only — GPU exec lands in the next ReadPixels
            writer.WriteFrame(img);
            sumPoseMs += swp.Elapsed.TotalMilliseconds;
            sumDrawMs += swd.Elapsed.TotalMilliseconds;
            sumReadMs += writer.LastReadMs;
            sumFlipMs += writer.LastFlipMs;
            sumWriteMs += writer.LastWriteMs;
            if ((i + 1) % fps == 0 || i + 1 == total)
                Console.WriteLine($"  {i + 1}/{total} frames");
        }
        if (diag)
            Console.WriteLine($"diag: pose={sumPoseMs / total:0.0}ms draw(submit)={sumDrawMs / total:0.0}ms read(gpu-sync)={sumReadMs / total:0.0}ms flip={sumFlipMs / total:0.0}ms encode={sumWriteMs / total:0.0}ms (avg/frame)");
        Console.WriteLine($"mp4 {recipe} t={t:0.###} dur={dur:0.###} k={k:0.##} fps={fps} backend={(raster != null ? $"gpu(d3d12, {raster.AdapterName})" : "cpu")} -> {outPath} ({w}x{h}, {total} frames, {sw.Elapsed.TotalSeconds:0.#}s)");
        return 0;
    }
}
