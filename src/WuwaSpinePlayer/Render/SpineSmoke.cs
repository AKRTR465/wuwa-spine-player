using System.Text.Json;
using SkiaSharp;
using Spine;

namespace WuwaSpinePlayer.Render;

/// <summary>
/// M2 smoke: render one recipe's spine layers offscreen (CPU raster,
/// deterministic) to PNG. Transform math replicates cgplayer.drawFrame's
/// spine branch: translate to layer origin, scale by worldScale with Y flip.
/// </summary>
internal static class SpineSmoke
{
    private static readonly HashSet<string> Watch = new()
        { "a5", "guang5", "nv1", "a1" };

    public static int Run(IReadOnlyList<string> args)
    {
        string? recipe = null, outPng = null, only = null, onlyslot = null, skipslot = null;
        double t = 0;
        int upto = -1;
        bool dump = false, slotviz = false, noclip = false, texdump = false, stage = false;
        int frames = 1;
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--r" or "--recipe" when i + 1 < args.Count: recipe = args[++i]; break;
                case "--t" when i + 1 < args.Count: t = double.Parse(args[++i]); break;
                case "--out" when i + 1 < args.Count: outPng = args[++i]; break;
                case "--only" when i + 1 < args.Count: only = args[++i]; break;
                case "--onlyslot" when i + 1 < args.Count: onlyslot = args[++i]; break;
                case "--skipslot" when i + 1 < args.Count: skipslot = args[++i]; break;
                case "--upto" when i + 1 < args.Count: upto = int.Parse(args[++i]); break;
                case "--frames" when i + 1 < args.Count: frames = int.Parse(args[++i]); break;
                case "--noclip": noclip = true; break;
                case "--texdump": texdump = true; break;
                case "--dump": dump = true; break;
                case "--slotviz": slotviz = true; break;
                case "--stage": stage = true; break;
            }
        }
        if (recipe == null) { Console.Error.WriteLine("usage: spine-smoke --r <recipe name> [--t sec] [--out x.png] [--only substr] [--dump]"); return 2; }

        var cfg = Config.Load();
        var store = new AssetStore(cfg.OutputDir);
        using (store)
        {
            var recipePath = Path.Combine(cfg.OutputDir, "recipes", recipe + ".json");
            var doc = JsonDocument.Parse(File.ReadAllText(recipePath)).RootElement;
            float RW = doc.TryGetProperty("rootSize", out var rs) && rs.TryGetProperty("w", out var rw) ? rw.GetSingle() : 2560;
            float RH = doc.TryGetProperty("rootSize", out var rs2) && rs2.TryGetProperty("h", out var rh) ? rh.GetSingle() : 1440;

            var info = new SKImageInfo(stage ? 1280 : (int)RW, stage ? 800 : (int)RH, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info);
            var canvas = surface.Canvas;

            var renderer = new SkiaSpineRenderer();
            if (noclip) renderer.DisableClipping = true;
            if (onlyslot != null) renderer.SlotFilter = s => string.Equals(s.Data.Name, onlyslot, StringComparison.OrdinalIgnoreCase);
            if (skipslot != null) renderer.SlotFilter = s => !string.Equals(s.Data.Name, skipslot, StringComparison.OrdinalIgnoreCase);

            // load phase: per-layer skeleton/state persist across frames
            var layers = new List<(Skeleton skel, AnimationState state, float wx, float wy, float wsx, float wsy)>();
            foreach (var layer in doc.GetProperty("layers").EnumerateArray())
            {
                if (!layer.TryGetProperty("skel", out var skelTok) || skelTok.ValueKind != JsonValueKind.String) continue;
                var name = layer.TryGetProperty("name", out var nm) ? nm.GetString() : "";
                if (only != null && !(name ?? "").Contains(only, StringComparison.OrdinalIgnoreCase)) continue;

                var skel = skelTok.GetString()!;
                var atlasPkg = layer.TryGetProperty("atlas", out var at) && at.ValueKind == JsonValueKind.String ? at.GetString() : skel;
                SkeletonData data;
                try { data = store.LoadSkeleton(skel, atlasPkg); }
                catch (Exception e) { Console.Error.WriteLine($"skip {name}: {e.Message}"); continue; }

                if (texdump)
                {
                    foreach (var pg in store.LoadAtlas(atlasPkg).Pages)
                    {
                        if (pg.rendererObject is not SKImage ti) continue;
                        // read back raw stored bytes (dst alphaType matches the image -> no conversion)
                        var bi = new SKImageInfo(ti.Width, ti.Height, SKColorType.Bgra8888, ti.AlphaType);
                        using var back = new SKBitmap(bi);
                        ti.ReadPixels(bi, back.GetPixels(), back.RowBytes);
                        Console.Error.WriteLine($"TEXDUMP page={pg.name} {ti.Width}x{ti.Height} alphaType={ti.AlphaType}");
                        int[][] pts = { new[] { 1850, 450 }, new[] { 1900, 500 }, new[] { 2000, 600 }, new[] { 1850, 800 }, new[] { 2100, 700 } };
                        unsafe
                        {
                            var p = (byte*)back.GetPixels();
                            foreach (var pt in pts)
                            {
                                var q = p + pt[1] * back.RowBytes + pt[0] * 4;
                                Console.Error.WriteLine($"  px({pt[0]},{pt[1]}) BGRA=({q[0]},{q[1]},{q[2]},{q[3]})");
                            }
                        }
                    }
                }

                var skeleton = new Skeleton(data);
                var state = new AnimationState(new AnimationStateData(data));
                var animName = layer.TryGetProperty("animation", out var an) ? an.GetString() : null;
                if (animName != null && data.Animals(animName)) state.SetAnimation(0, animName, true);
                else if (data.Animations.Count > 0) state.SetAnimation(0, data.Animations.Items[0].Name, true);

                // cgplayer spine transform: origin at canvas center + worldPos, Y flipped
                float wx = layer.TryGetProperty("worldPos", out var wp) ? wp[0].GetSingle() : 0;
                float wy = layer.TryGetProperty("worldPos", out var wp2) ? wp2[1].GetSingle() : 0;
                float wsx = layer.TryGetProperty("worldScale", out var ws) ? ws[0].GetSingle() : 1;
                float wsy = layer.TryGetProperty("worldScale", out var ws2) ? ws2[1].GetSingle() : 1;
                layers.Add((skeleton, state, wx, wy, wsx, wsy));
            }

            // frame phase: --frames N replicates the live stage (N incremental
            // advances of t/N with a full clear+redraw per frame)
            float fdt = (float)(t / frames);
            int drawn = 0;
            for (int frame = 0; frame < frames; frame++)
            {
                canvas.ResetMatrix();
                canvas.Clear(stage ? new SKColor(0x14, 0x14, 0x18) : SKColors.White);
                if (stage)
                {
                    // replicate StageContent.Draw's fit transform exactly
                    float fitS = Math.Min(1280f / RW, 800f / RH);
                    canvas.Translate((1280 - RW * fitS) / 2f, (800 - RH * fitS) / 2f);
                    canvas.Scale(fitS);
                }
                bool lastFrame = frame == frames - 1;
                foreach (var (skeleton, state, wx, wy, wsx, wsy) in layers)
                {
                state.Update(fdt);
                state.Apply(skeleton);
                skeleton.UpdateWorldTransform();

                if (lastFrame && upto >= 0)
                {
                    var keep = new HashSet<Slot>();
                    for (int i = 0; i < Math.Min(upto, skeleton.DrawOrder.Count); i++) keep.Add(skeleton.DrawOrder.Items[i]);
                    renderer.SlotFilter = s => keep.Contains(s);
                }

                if (lastFrame && slotviz)
                {
                    // unique id per draw-order slot: R = 2*i+1 encodes index exactly
                    var idx = new Dictionary<Slot, int>();
                    for (int i = 0; i < skeleton.DrawOrder.Count; i++) idx[skeleton.DrawOrder.Items[i]] = i;
                    renderer.FlatColorForSlot = slot =>
                    {
                        int i = idx[slot];
                        return new SKColor((byte)(2 * i + 1), (byte)((i * 37 + 80) % 256), (byte)((i * 91 + 160) % 256));
                    };
                    foreach (var kv in idx)
                        Console.Error.WriteLine($"SLOTVIZ {kv.Value,3} {kv.Key.Data.Name}");
                }

                if (lastFrame && (dump || slotviz))
                {
                    foreach (var slot in skeleton.DrawOrder)
                    {
                        var att = slot.Attachment;
                        if (att == null) { Console.Error.WriteLine($"  {slot.Data.Name,-24} <null>"); continue; }
                        string regionName = (att as IHasTextureRegion)?.Region is AtlasRegion ar ? ar.name : "-";
                        float effA = skeleton.A * slot.A * (att is RegionAttachment ra ? ra.A : att is MeshAttachment ma ? ma.A : 1);
                        string c = "";
                        // screen-space bbox (same transform as below) for every textured slot
                        string bbox = "";
                        if (att is MeshAttachment bm)
                        {
                            int wvl2 = bm.WorldVerticesLength;
                            var wv2 = new float[wvl2];
                            bm.ComputeWorldVertices(slot, wv2);
                            float minx = 1e9f, maxx = -1e9f, miny = 1e9f, maxy = -1e9f;
                            for (int i = 0; i < wvl2; i += 2) { minx = Math.Min(minx, wv2[i]); maxx = Math.Max(maxx, wv2[i]); miny = Math.Min(miny, wv2[i + 1]); maxy = Math.Max(maxy, wv2[i + 1]); }
                            bbox = $" bbox=({RW / 2f + wx + minx:0},{RH / 2f - wy - maxy:0})-({RW / 2f + wx + maxx:0},{RH / 2f - wy - miny:0})";
                        }
                        if (slotviz && renderer.FlatColorForSlot != null)
                        {
                            var fc = renderer.FlatColorForSlot(slot);
                            c = $" #{fc.Red:X2}{fc.Green:X2}{fc.Blue:X2}";
                        }
                        Console.Error.WriteLine($"  {slot.Data.Name,-24} {att.GetType().Name,-16} {att.Name,-28} blend={slot.Data.BlendMode,-9} a={effA:0.###} region={regionName}{bbox}{c}");
                        if (att is MeshAttachment watch && Watch.Contains(slot.Data.Name) && watch.Region is AtlasRegion war)
                        {
                            var u = watch.UVs;
                            Console.Error.WriteLine($"    uvs[0..8]: {string.Join(',', u.Take(8).Select(v => v.ToString("0.####")))}  region u,v,u2,v2: {war.u:0.####},{war.v:0.####},{war.u2:0.####},{war.v2:0.####} deg={war.degrees}");
                            Console.Error.WriteLine($"    uvlen {u.Length} tris {watch.Triangles.Length} worldVertsLen {watch.WorldVerticesLength}");
                            Console.Error.WriteLine("    UVS=" + string.Join(',', u.Select(v => v.ToString("0.000000"))));
                            Console.Error.WriteLine("    TRIS=" + string.Join(',', watch.Triangles));
                            int wvl = watch.WorldVerticesLength;
                            var wv = new float[wvl];
                            watch.ComputeWorldVertices(slot, wv);
                            float minx = 1e9f, maxx = -1e9f, miny = 1e9f, maxy = -1e9f;
                            for (int i = 0; i < wvl; i += 2) { minx = Math.Min(minx, wv[i]); maxx = Math.Max(maxx, wv[i]); miny = Math.Min(miny, wv[i + 1]); maxy = Math.Max(maxy, wv[i + 1]); }
                            Console.Error.WriteLine($"    world bbox: x {minx:0.#}..{maxx:0.#}  y {miny:0.#}..{maxy:0.#}");
                            Console.Error.WriteLine("    WV=" + string.Join(',', wv.Select(v => v.ToString("0.00"))));
                        }
                    }
                }

                canvas.Save();
                canvas.Translate(RW / 2f + wx, RH / 2f - wy);
                canvas.Scale(wsx, -wsy);
                renderer.Draw(canvas, skeleton);
                canvas.Restore();
                drawn++;
                }
            }

            outPng ??= $"smoke_{recipe}_{t:0.##}.png";
            using var img = surface.Snapshot();
            using var png = img.Encode(SKEncodedImageFormat.Png, 100);
            using var fs = File.Create(outPng);
            png.SaveTo(fs);
            Console.WriteLine($"drew {layers.Count} spine layers x {frames} frames -> {outPng} ({info.Width}x{info.Height})");
            return drawn > 0 ? 0 : 1;
        }
    }
}

internal static class SkeletonDataExt
{
    /// <summary>Case-sensitive animation lookup (spine-csharp FindAnimation is name-based).</summary>
    public static bool Animals(this SkeletonData data, string name)
        => data.FindAnimation(name) != null;
}
