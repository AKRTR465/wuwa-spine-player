using SkiaSharp;

namespace WuwaSpinePlayer.Export;

/// <summary>
/// tri-bench: replay micro-benchmark for the striped CPU raster's cost model.
/// History (2026-08-27): synthetic band-clamping tests showed Skia clamps
/// triangle scanlines to the surface (spanning tris on a 23-row surface cost
/// 3% of full extent) while the app paid ~28ms/tri — replaying the app's real
/// dumped calls (tri-dump) isolated the gap to lazy FromEncodedData textures
/// (200.3s) vs eager decode (0.70s), 287x. Replay mode is the tool that made
/// that diagnosis; it's what remains here.
///
/// usage: tri-bench --replay <calls.bin> [--h 23] [--real <atlas-dir>]
///   (--real "!"): eager SKBitmap.Decode instead of lazy FromEncodedData
/// </summary>
public static class TriBench
{
    public static int Run(IReadOnlyList<string> args)
    {
        int surfH = 23;
        string? replayPath = null, realDir = null;
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--h" when i + 1 < args.Count: surfH = int.Parse(args[++i]); break;
                case "--replay" when i + 1 < args.Count: replayPath = args[++i]; break;
                case "--real" when i + 1 < args.Count: realDir = args[++i]; break;
            }
        }
        if (replayPath == null)
        {
            Console.Error.WriteLine("usage: tri-bench --replay <calls.bin> [--h 23] [--real <dir|dir!>]");
            return 2;
        }
        return Replay(replayPath, surfH, realDir);
    }

    /// <summary>Replay calls dumped by tri-dump onto a w×surfH surface with a
    /// −y0 translate per iteration (the striped-raster band setup) and time
    /// them. This reproduces the app's exact per-call inputs; any remaining
    /// gap vs the in-app measurement is in the environment, not the calls.</summary>
    private static int Replay(string path, int surfH, string? realDir = null)
    {
        var calls = new List<(SKPoint[] pos, SKPoint[] tuv, SKColor[] col, ushort[] idx, int tw, int th, SKBlendMode bm, SKMatrix ctm)>();
        using (var fs = File.OpenRead(path))
        using (var br = new BinaryReader(fs))
        {
            while (br.BaseStream.Position < br.BaseStream.Length)
            {
                int vc = br.ReadInt32();
                var pos = new SKPoint[vc]; var tuv = new SKPoint[vc]; var col = new SKColor[vc];
                for (int i = 0; i < vc; i++) pos[i] = new SKPoint(br.ReadSingle(), br.ReadSingle());
                for (int i = 0; i < vc; i++) tuv[i] = new SKPoint(br.ReadSingle(), br.ReadSingle());
                for (int i = 0; i < vc; i++) col[i] = new SKColor(br.ReadUInt32());
                int ic = br.ReadInt32();
                var idx = new ushort[ic];
                for (int i = 0; i < ic; i++) idx[i] = br.ReadUInt16();
                int tw = br.ReadInt32(), th = br.ReadInt32();
                var bm = (SKBlendMode)br.ReadInt32();
                var ctm = new SKMatrix(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(),
                    br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), 0, 0, 1);
                calls.Add((pos, tuv, col, idx, tw, th, bm, ctm));
            }
        }
        int w = 2560, h = 1440;
        Console.WriteLine($"replay: {calls.Count} calls from {path}{(realDir != null ? $" real={realDir}" : "")}");

        var shaders = new Dictionary<(int, int), SKShader>();
        var pageRotation = new Dictionary<(int, int), List<SKShader>>();
        var loaded = new List<IDisposable>();
        if (realDir != null)
        {
            // real atlas pages by size: one shader PER PAGE, round-robin per
            // call like the app (6 pages of 4096² interleaved across the
            // frame). --real-decoded forces eager raster decode first — the
            // A/B that separates lazy-codec costs from raw memory thrash.
            bool eager = realDir.EndsWith("!");
            var dir = eager ? realDir[..^1] : realDir;
            IEnumerable<SKImage?> imgs = Directory.GetFiles(dir, "*.png").Select(SKImage.FromEncodedData);
            if (eager)
                imgs = Directory.GetFiles(dir, "*.png").Select(p =>
                {
                    using var bm = SKBitmap.Decode(p);
                    return (SKImage?)SKImage.FromBitmap(bm);
                });
            var pages = imgs.Where(i => i != null).ToList();
            loaded.AddRange(pages!);
            foreach (var g in pages!.GroupBy(p => (p!.Width, p.Height)))
            {
                var arr = g.Cast<SKImage>().ToArray();
                pageRotation[g.Key] = arr.Select(p => p.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp,
                    SKMatrix.CreateScale(1f / g.Key.Width, 1f / g.Key.Height))).ToList();
                shaders[g.Key] = pageRotation[g.Key][0];
            }
        }
        foreach (var (tw, th) in calls.Select(c => (c.tw, c.th)).Distinct())
        {
            if (shaders.ContainsKey((tw, th))) continue;
            var bi = new SKImageInfo(tw, th, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var b = new SKBitmap(bi);
            var rng = new Random(7);
            var px = b.Pixels;
            for (int i = 0; i < px.Length; i++) px[i] = new SKColor((uint)rng.Next());
            b.Pixels = px;
            using var im = SKImage.FromBitmap(b);
            shaders[(tw, th)] = im.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp,
                SKMatrix.CreateScale(1f / tw, 1f / th));
        }

        void Run(int bandY0, int bandH)
        {
            using var surf = SKSurface.Create(new SKImageInfo(w, bandH, SKColorType.Bgra8888, SKAlphaType.Premul));
            var canvas = surf.Canvas;
            canvas.Clear(SKColors.Transparent);
            using var paint = new SKPaint { IsAntialias = true };
            int nT = 0;
            foreach (var c in calls) nT += c.idx.Length / 3;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int rr = 0;
            foreach (var (pos, tuv, col, idx, tw, th, bm, ctm) in calls)
            {
                var key = (tw, th);
                if (pageRotation.TryGetValue(key, out var list) && list.Count > 0)
                    paint.Shader = list[rr++ % list.Count];
                else
                    paint.Shader = shaders[key];
                paint.BlendMode = bm;
                canvas.Save();
                canvas.SetMatrix(ctm.PostConcat(SKMatrix.CreateTranslation(0, -bandY0)));
                canvas.DrawVertices(SKVertexMode.Triangles, pos, tuv, col, idx, paint);
                canvas.Restore();
            }
            sw.Stop();
            Console.WriteLine($"  band y0={bandY0,4} h={bandH,4}: {sw.Elapsed.TotalMilliseconds,8:0.0} ms " +
                              $"({nT} tris, {sw.Elapsed.TotalMilliseconds / Math.Max(1, nT):0.00} ms/tri)");
            using var png = surf.Snapshot().Encode(SKEncodedImageFormat.Png, 90);
            using var f2 = File.Create($"/tmp/replay_y{bandY0}.png");
            png.SaveTo(f2);
        }

        Run(0, h);          // full frame = the serial render (reference)
        Run(720, surfH);    // the heavy middle band on a short surface
        Run(0, surfH);      // a sky band (mostly culled content) on a short surface
        foreach (var s in shaders.Values) s.Dispose();
        foreach (var d in loaded) d.Dispose();
        return 0;
    }
}
