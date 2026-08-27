using System.Text.Json;

namespace WuwaSpinePlayer.Render;

/// <summary>
/// LevelSequence bIsUIActive gates. Direct port of cgplayer.html L413-499:
/// each recipe's *start* sequence JSON (fmodel export) is parsed for
/// MovieSceneBoolTrack tracks whose PropertyBinding.PropertyName is
/// 'bIsUIActive'; the bool curves gate layers by actor name, AND-ed along the
/// layer's ancestor chain (parentOf). Float/transform tracks are not
/// evaluated. A missing seq file means no curves -> layer visible (matches
/// the old player in production, where these files were never exported).
/// </summary>
public sealed class SequenceGates
{
    private sealed class Curve
    {
        public double[] T = Array.Empty<double>();
        public bool[] V = Array.Empty<bool>();
        public bool? Def;
    }

    private const string ZeroGuid = "00000000-00000000-00000000-00000000";

    /// <summary>min PlaybackRange.UpperBound/tickRes across loaded files; Infinity when none.</summary>
    public double SeqLen { get; private set; } = double.PositiveInfinity;

    /// <summary>actor name -> curves (an actor may appear in several sections).</summary>
    private readonly Dictionary<string, List<Curve>> _gates = new(StringComparer.Ordinal);

    public int FileCount { get; private set; }

    /// <summary>Diagnostics (WUWA_GATEDUMP): registered gate actor names.</summary>
    public IEnumerable<string> GateKeys => _gates.Keys;

    /// <summary>Any non-hidden drawable layer gate-visible at seqT?</summary>
    public bool AnyVisible(LayerGraph graph, double seqT)
    {
        foreach (var L in graph.Drawable)
            if (!L.Hidden && IsActive(graph, L.Index, seqT)) return true;
        return false;
    }

    /// <summary>First time any non-hidden drawable layer is gate-visible
    /// (candidate = 0.5s after each curve's False→True edge). Storybook recipes
    /// park every shot black until its sequence window, so a blind t=2
    /// thumbnail is black; used by shot --t-auto. Returns fallback when
    /// nothing is ever visible.</summary>
    public double FirstVisibleTime(LayerGraph graph, double fallback)
    {
        if (_gates.Count == 0) return fallback;
        var cands = new SortedSet<double>();
        foreach (var curves in _gates.Values)
            foreach (var c in curves)
                for (int k = 0; k < c.T.Length && k < c.V.Length; k++)
                    if (c.V[k]) cands.Add(c.T[k] + 0.5);
        foreach (var t in cands)
            if (AnyVisible(graph, t)) return t;
        return fallback;
    }

    /// <summary>Diagnostics (WUWA_GATEDUMP): "name: def=x t0=v0 t1=v1 …" per curve.</summary>
    public IEnumerable<string> DumpCurves()
    {
        foreach (var (name, curves) in _gates)
            foreach (var c in curves)
                yield return $"{name}: def={(c.Def?.ToString() ?? "null")} " +
                             string.Join(' ', c.T.Select((t, i) => $"{t:0.##}={(i < c.V.Length ? c.V[i] : false)}"));
    }

    public static SequenceGates Load(string rootDir, IEnumerable<string> seqPkgPaths, Action<string>? log = null)
    {
        var g = new SequenceGates();
        foreach (var pkg in seqPkgPaths)
        {
            var path = Path.Combine(rootDir, pkg.Replace('/', Path.DirectorySeparatorChar) + ".json");
            if (!File.Exists(path)) { log?.Invoke($"sequence missing: {pkg}"); continue; }
            try { g.ParseFile(path); }
            catch (Exception e) { log?.Invoke($"sequence parse fail {pkg}: {e.Message}"); }
        }
        return g;
    }

    private void ParseFile(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
        var objs = doc.RootElement.EnumerateArray().ToArray();

        JsonElement? ms = null;
        var objByName = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var o in objs)
        {
            var type = Str(o, "Type");
            if (type == "MovieScene") ms = o;
            var name = Str(o, "Name");
            if (name != null && !objByName.ContainsKey(name)) objByName[name] = o;
        }
        if (ms == null) return;
        FileCount++;

        var props = ms.Value.GetProperty("Properties");
        double tickRes = Prop(props, "TickResolution") is JsonElement tr && tr.ValueKind == JsonValueKind.Object &&
                         tr.TryGetProperty("Numerator", out var num) && num.ValueKind == JsonValueKind.Number
                         ? num.GetDouble() : 24000;
        var ub = Prop(props, "PlaybackRange") is JsonElement pbr && pbr.ValueKind == JsonValueKind.Object &&
                 Prop(pbr, "Value") is JsonElement pbrv && pbrv.ValueKind == JsonValueKind.Object &&
                 Prop(pbrv, "UpperBound") is JsonElement u && u.ValueKind == JsonValueKind.Object &&
                 Prop(u, "Value") is JsonElement uv && uv.ValueKind == JsonValueKind.Object &&
                 uv.TryGetProperty("Value", out var uvv) && uvv.ValueKind == JsonValueKind.Number
                 ? uvv.GetDouble() : (double?)null;
        if (ub is double ubv) SeqLen = Math.Min(SeqLen, ubv / tickRes);

        // possessable nodes: Guid -> node (for ParentGuid climb)
        var nodes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (Prop(props, "Possessables") is JsonElement poss && poss.ValueKind == JsonValueKind.Array)
            foreach (var n in poss.EnumerateArray())
                if (Str(n, "Guid") is string guid) nodes[guid] = n;

        string? ActorOf(string? guid)
        {
            var g = guid;
            int hops = 0;
            while (g != null && nodes.TryGetValue(g, out var n) && hops++ < 32)
            {
                var parent = Str(n, "ParentGuid");
                if (parent == null || parent == ZeroGuid) return Str(n, "Name");
                g = parent;
            }
            return null;
        }

        if (Prop(props, "ObjectBindings") is not JsonElement bindings || bindings.ValueKind != JsonValueKind.Array) return;
        foreach (var b in bindings.EnumerateArray())
        {
            var aname = ActorOf(Str(b, "ObjectGuid")) ?? Str(b, "BindingName");
            if (aname == null) continue;
            if (Prop(b, "Tracks") is not JsonElement tracks || tracks.ValueKind != JsonValueKind.Array) continue;
            foreach (var tref in tracks.EnumerateArray())
            {
                var on = Str(tref, "ObjectName");
                if (on == null) continue;
                var tname = on.Split('.').Last().Replace("'", "");
                if (!objByName.TryGetValue(tname, out var track)) continue;
                if (Str(track, "Type") != "MovieSceneBoolTrack") continue;
                if (Prop(track, "Properties") is not JsonElement trp ||
                    Prop(trp, "PropertyBinding") is not JsonElement pb ||
                    Str(pb, "PropertyName") != "bIsUIActive") continue;
                foreach (var o in objs)
                {
                    if (Str(o, "Type") != "MovieSceneBoolSection") continue;
                    // section names repeat across tracks; disambiguate via Outer (= track).
                    // Outer is "...MovieScene_0.MovieSceneBoolTrack_14'" — a plain Contains
                    // mis-assigns sections of Track_10..14 to Track_1 (substring!), so the
                    // match must be exact or dot-boundaried, quote-stripped
                    if (Prop(o, "Outer") is not JsonElement outer) continue;
                    var outerName = (Str(outer, "ObjectName") ?? "").Replace("'", "");
                    if (outerName != tname && !outerName.EndsWith("." + tname, StringComparison.Ordinal)) continue;
                    if (Prop(o, "Properties") is not JsonElement sp ||
                        Prop(sp, "BoolCurve") is not JsonElement bc ||
                        Prop(bc, "Times") is not JsonElement times || times.ValueKind != JsonValueKind.Array) continue;
                    var curve = new Curve();
                    var tl = new List<double>();
                    foreach (var t in times.EnumerateArray())
                        tl.Add(t.ValueKind == JsonValueKind.Object && t.TryGetProperty("Value", out var tv) &&
                               tv.ValueKind == JsonValueKind.Number ? tv.GetDouble() / tickRes : 0);
                    curve.T = tl.ToArray();
                    if (Prop(bc, "Values") is JsonElement values && values.ValueKind == JsonValueKind.Array)
                        curve.V = values.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.True).ToArray();
                    // fmodel omits false-valued DefaultValue; absence under
                    // bHasDefaultValue therefore means false
                    if (Prop(bc, "bHasDefaultValue") is JsonElement hd && hd.ValueKind == JsonValueKind.True)
                        curve.Def = Prop(bc, "DefaultValue") is JsonElement dv && dv.ValueKind == JsonValueKind.True;
                    if (!_gates.TryGetValue(aname, out var list)) _gates[aname] = list = new List<Curve>();
                    list.Add(curve);
                }
            }
        }
    }

    /// <summary>layer (+ all ancestors via parentOf) active at seqT? (L488-499).
    /// Hop-guarded: parentName trees can in principle cycle on junk data.</summary>
    public bool IsActive(LayerGraph graph, int allIndex, double seqT)
    {
        for (int j = allIndex, hops = 0; j >= 0 && hops++ < 64; j = graph.ParentOf[j])
            if (!NameActive(graph.All[j].Name, seqT)) return false;
        return true;
    }

    /// <summary>All curves registered for one actor name, AND-ed at seqT.</summary>
    public bool NameActive(string name, double seqT)
    {
        if (!_gates.TryGetValue(name, out var curves)) return true;
        foreach (var c in curves)
        {
            bool val = c.Def ?? (c.V.Length > 0 && c.V[0] || c.V.Length == 0);
            for (int k = 0; k < c.T.Length; k++)
            {
                if (seqT + 1e-9 >= c.T[k]) { if (k < c.V.Length) val = c.V[k]; }
                else break;
            }
            if (!val) return false;
        }
        return true;
    }

    private static string? Str(JsonElement e, string key)
        => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static JsonElement? Prop(JsonElement e, string key)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) ? v : null;
}
