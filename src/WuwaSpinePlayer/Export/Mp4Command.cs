using System.Text.Json;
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

        var live = Offscreen.CreateLive(store, graph);
        using var compositor = new Compositor();
        // GPU default, CPU fallback (TryCreate warns + returns null); --cpu forces CPU
        using var raster = AppStage.ForceCpu ? null : GpuRaster.TryCreate();
        using var writer = new MfH264Writer(outPath, w, h, fps, bitrate);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < total; i++)
        {
            Offscreen.Advance(live, i == 0 ? (float)t : 1f / fps);
            double seqT = t + (double)i / fps;
            using var img = Offscreen.Frame(store, graph, gates, live, seqT, w, h, true, compositor, raster?.Context);
            writer.WriteFrame(img);
            if ((i + 1) % fps == 0 || i + 1 == total)
                Console.WriteLine($"  {i + 1}/{total} frames");
        }
        Console.WriteLine($"mp4 {recipe} t={t:0.###} dur={dur:0.###} k={k:0.##} fps={fps} backend={(raster != null ? $"gpu(d3d12, {raster.AdapterName})" : "cpu")} -> {outPath} ({w}x{h}, {total} frames, {sw.Elapsed.TotalSeconds:0.#}s)");
        return 0;
    }
}
