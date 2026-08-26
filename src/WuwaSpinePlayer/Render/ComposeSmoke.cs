using System.Text.Json;
using SkiaSharp;
using Spine;

namespace WuwaSpinePlayer.Render;

/// <summary>
/// compose-smoke: render one composed frame (all layer kinds, seq gates at
/// time t) to PNG via the same LayerGraph+Compositor path the live stage
/// uses — the M4 `shot` CLI's precursor. `--all` renders every recipe once
/// (the M3 "browse all 227 without error" acceptance).
/// Posing replicates the old shot mode: each spine layer gets a fresh
/// AnimationState and a single Update(t) fast-forward (deterministic).
/// </summary>
internal static class ComposeSmoke
{
    public static int Run(IReadOnlyList<string> args)
    {
        string? recipe = null, outPng = null;
        double t = 0;
        bool all = false, viewBg = true;
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--r" or "--recipe" when i + 1 < args.Count: recipe = args[++i]; break;
                case "--t" when i + 1 < args.Count: t = double.Parse(args[++i]); break;
                case "--out" when i + 1 < args.Count: outPng = args[++i]; break;
                case "--all": all = true; break;
                case "--bg" when i + 1 < args.Count: viewBg = args[++i] != "shot"; break;
            }
        }
        if (recipe == null && !all)
        {
            Console.Error.WriteLine("usage: compose-smoke --r <recipe> [--t sec] [--out x.png] [--bg view|shot] | --all [--t sec]");
            return 2;
        }

        var cfg = Config.Load();
        var store = new AssetStore(cfg.OutputDir);
        using (store)
        {
            var names = all ? RecipeIndex.Names(cfg.OutputDir) : new List<string> { recipe! };
            if (names.Count == 0) { Console.Error.WriteLine("no recipes under " + cfg.OutputDir); return 2; }
            int pass = 0, fail = 0;
            foreach (var name in names)
            {
                try
                {
                    RenderOne(store, name, t, all ? null : (outPng ?? $"compose_{name}_{t:0.##}.png"), viewBg);
                    pass++;
                    if (all) Console.WriteLine($"ok {name}");
                }
                catch (Exception e)
                {
                    fail++;
                    Console.Error.WriteLine($"FAIL {name}: {e.Message}");
                }
            }
            if (all) Console.WriteLine($"compose-smoke --all: pass={pass} fail={fail}");
            return fail == 0 ? 0 : 1;
        }
    }

    private static void RenderOne(AssetStore store, string recipeName, double t, string? outPng, bool viewBg)
    {
        var recipePath = Path.Combine(store.Root, "recipes", recipeName + ".json");
        var doc = JsonDocument.Parse(File.ReadAllText(recipePath)).RootElement;
        var graph = LayerGraph.Build(doc);
        var gates = SequenceGates.Load(store.Root, graph.SeqPaths);

        // pose each spine layer shot-style: fresh state, one Update(t) (L710-722)
        var skeletons = new Dictionary<int, Skeleton>();
        foreach (var L in graph.Drawable)
        {
            if (L.Kind != LayerKind.Spine) continue;
            var data = store.LoadSkeleton(L.Skel!, L.Atlas);
            var skeleton = new Skeleton(data);
            var state = new AnimationState(new AnimationStateData(data));
            string? animName = L.Animation != null && data.FindAnimation(L.Animation) != null ? L.Animation
                : L.CloseOverlay ? null
                : data.Animations.Count > 0 ? data.Animations.Items[0].Name : null;
            if (animName != null)
            {
                state.SetAnimation(0, animName, L.Loop);
                state.Update((float)t);
                state.Apply(skeleton);
            }
            skeleton.UpdateWorldTransform();
            skeletons[L.Index] = skeleton;
        }

        var info = new SKImageInfo((int)graph.RW, (int)graph.RH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;
        if (viewBg) canvas.Clear(new SKColor(0x04, 0x07, 0x0c)); // BG_VIEW
        else canvas.Clear(SKColors.Transparent); // shot mode
        new Compositor().Draw(canvas, graph, gates, t, skeletons, store);

        if (outPng == null) return; // --all: draw alone is the smoke
        using var img = surface.Snapshot();
        using var png = img.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(outPng);
        png.SaveTo(fs);
        Console.WriteLine($"drew {graph.Drawable.Count} layers ({graph.Drawable.Count(l => l.Kind == LayerKind.Spine)} spine) -> {outPng} ({info.Width}x{info.Height})");
    }
}
