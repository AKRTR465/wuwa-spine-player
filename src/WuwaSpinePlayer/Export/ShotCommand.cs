using System.Text.Json;
using SkiaSharp;
using WuwaSpinePlayer.Render;

namespace WuwaSpinePlayer.Export;

/// <summary>
/// shot: deterministic offscreen still —
/// `shot --r X [--t 0] [--scale 1|native] [--bg view|shot] [--cpu] --out x.png`.
/// GPU (D3D12) by default with automatic CPU fallback; `--cpu` forces the CPU
/// raster (e2e baseline). Both backends are byte-identical run-to-run on the
/// same machine; --scale native uses the NativeK mode heuristic.
/// </summary>
public static class ShotCommand
{
    public static int Run(IReadOnlyList<string> args)
    {
        string? recipe = null, outPng = null, scale = "1";
        double t = 0;
        bool viewBg = true;
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--r" or "--recipe" when i + 1 < args.Count: recipe = args[++i]; break;
                case "--t" when i + 1 < args.Count: t = double.Parse(args[++i]); break;
                case "--out" when i + 1 < args.Count: outPng = args[++i]; break;
                case "--scale" when i + 1 < args.Count: scale = args[++i]; break;
                case "--bg" when i + 1 < args.Count: viewBg = args[++i] != "shot"; break;
            }
        }
        if (recipe == null || outPng == null)
        {
            Console.Error.WriteLine("usage: shot --r <recipe> [--t sec] [--scale 1|native] [--bg view|shot] [--cpu] --out x.png");
            return 2;
        }

        var cfg = Config.Load();
        using var store = new AssetStore(cfg.OutputDir);
        var recipePath = Path.Combine(store.Root, "recipes", recipe + ".json");
        var doc = JsonDocument.Parse(File.ReadAllText(recipePath)).RootElement;
        var graph = LayerGraph.Build(doc);
        var gates = SequenceGates.Load(store.Root, graph.SeqPaths);

        double k = scale == "native" ? ExportOptions.NativeK(graph) : 1.0;
        int w = Math.Max(1, (int)Math.Round(graph.RW * k));
        int h = Math.Max(1, (int)Math.Round(graph.RH * k));
        using var live = Offscreen.CreateLive(store, graph);
        Offscreen.Advance(live, (float)t);
        using var compositor = new Compositor();
        // GPU default, CPU fallback (TryCreate warns + returns null); --cpu forces CPU
        using var raster = AppStage.ForceCpu ? null : GpuRaster.TryCreate();
        if (raster != null) raster.SetCacheBudgetFrom(store.TextureBytes); // avoid texture-cache thrash
        using var img = Offscreen.Frame(store, graph, gates, live, t, w, h, viewBg, compositor, raster?.Context);
        using var png = img.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(outPng);
        png.SaveTo(fs);
        Console.WriteLine($"shot {recipe} t={t:0.###} k={k:0.##} backend={(raster != null ? $"gpu(d3d12, {raster.AdapterName})" : "cpu")} -> {outPng} ({img.Width}x{img.Height})");
        return 0;
    }
}
