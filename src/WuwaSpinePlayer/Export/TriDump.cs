using System.Text.Json;
using SkiaSharp;
using WuwaSpinePlayer.Render;

namespace WuwaSpinePlayer.Export;

/// <summary>
/// tri-dump: capture the exact DrawVertices calls a real recipe frame issues
/// (serial render, no striping) into a binary file for tri-bench --replay —
/// the mechanical way to find which app property makes in-app calls ~70x
/// slower per triangle than any synthetic shape.
///
/// usage: tri-dump --r <recipe> --t 35 --max 200 --out calls.bin
/// </summary>
public static class TriDump
{
    public static int Run(IReadOnlyList<string> args)
    {
        string? recipe = null, outPath = null;
        double t = 35;
        int max = 200;
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--r" or "--recipe" when i + 1 < args.Count: recipe = args[++i]; break;
                case "--t" when i + 1 < args.Count: t = double.Parse(args[++i]); break;
                case "--max" when i + 1 < args.Count: max = int.Parse(args[++i]); break;
                case "--out" when i + 1 < args.Count: outPath = args[++i]; break;
            }
        }
        if (recipe == null || outPath == null)
        {
            Console.Error.WriteLine("usage: tri-dump --r <recipe> --t 35 --max 200 --out calls.bin");
            return 2;
        }

        var cfg = Config.Load();
        using var store = new AssetStore(cfg.OutputDir);
        var recipePath = Path.Combine(store.Root, "recipes", recipe + ".json");
        var doc = JsonDocument.Parse(File.ReadAllText(recipePath)).RootElement;
        var graph = LayerGraph.Build(doc);
        var gates = SequenceGates.Load(store.Root, graph.SeqPaths);
        int w = Math.Max(1, (int)Math.Round(graph.RW)), h = Math.Max(1, (int)Math.Round(graph.RH));
        using var live = Offscreen.CreateLive(store, graph);
        Offscreen.Advance(live, (float)t);

        int n = 0;
        var texSizes = new HashSet<(int, int)>();
        var dumpLock = new object();
        using var fs = File.Create(outPath);
        using var bw = new BinaryWriter(fs);
        SkiaSpineRenderer.DumpCall = (pos, tuv, col, idx, texW, texH, blend, ctm) =>
        {
            lock (dumpLock)
            {
                if (n >= max) return;
                bw.Write(pos.Length);
                foreach (var p in pos) { bw.Write(p.X); bw.Write(p.Y); }
                foreach (var p in tuv) { bw.Write(p.X); bw.Write(p.Y); }
                foreach (var c in col) bw.Write((uint)c);
                bw.Write(idx.Length);
                foreach (var i in idx) bw.Write(i);
                bw.Write(texW); bw.Write(texH); bw.Write((int)blend);
                bw.Write(ctm.ScaleX); bw.Write(ctm.SkewX); bw.Write(ctm.TransX);
                bw.Write(ctm.SkewY); bw.Write(ctm.ScaleY); bw.Write(ctm.TransY);
                texSizes.Add((texW, texH));
                n++;
            }
        };
        // Serial render (striping off): one dump of the frame's full call list
        Environment.SetEnvironmentVariable("WUWA_NOSTRIP", "1");
        Offscreen.Frame(store, graph, gates, live, t, w, h, false, new Compositor());
        SkiaSpineRenderer.DumpCall = null;
        Console.WriteLine($"tri-dump: {n} calls -> {outPath}; atlas pages: {string.Join(",", texSizes)}");
        return 0;
    }
}
