using System.Globalization;
using WuwaSpinePlayer.Render;

namespace WuwaSpinePlayer.Export;

public static class ExportOptions
{
    /// <summary>
    /// Native-scale factor (cgplayer.html L744-753): spine layers are authored
    /// at texel size then shrunk by the prefab (e.g. worldScale 0.8), so
    /// exporting at 1/worldScale restores source texel : output pixel 1:1.
    /// worldScale is bucketed to 2 decimals, the mode bucket wins,
    /// nativeK = round(100/bucket)/100 (JS Math.round = away-from-zero).
    /// </summary>
    public static double NativeK(LayerGraph graph)
    {
        var freq = new Dictionary<string, int>();
        foreach (var L in graph.Drawable)
        {
            if (L.Kind != LayerKind.Spine) continue;
            float s = L.Wsx;
            if (s <= 0.01f || s >= 1f) continue;
            var key = s.ToString("0.00", CultureInfo.InvariantCulture);
            freq[key] = freq.TryGetValue(key, out var n) ? n + 1 : 1;
        }
        if (freq.Count == 0) return 1.0;
        double bucket = double.Parse(freq.OrderByDescending(kv => kv.Value).First().Key,
                                     CultureInfo.InvariantCulture);
        return Math.Round(100.0 / bucket, MidpointRounding.AwayFromZero) / 100;
    }

    /// <summary>
    /// Default export length in seconds (cgplayer.html L898-903): max duration
    /// of the chosen animation across spine layers, ceiled to 0.1s; 5s fallback
    /// when no spine layer has an animation.
    /// </summary>
    public static double MaxDur(AssetStore store, LayerGraph graph)
    {
        double max = 0;
        foreach (var L in graph.Drawable)
        {
            if (L.Kind != LayerKind.Spine) continue;
            var data = store.LoadSkeleton(L.Skel!, L.Atlas);
            var name = Offscreen.PickAnim(L, data);
            if (name == null) continue;
            var anim = data.FindAnimation(name);
            if (anim != null) max = Math.Max(max, anim.Duration);
        }
        return max > 0 ? Math.Ceiling(max * 10) / 10 : 5;
    }
}
