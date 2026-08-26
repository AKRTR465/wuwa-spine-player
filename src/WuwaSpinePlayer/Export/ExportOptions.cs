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
}
