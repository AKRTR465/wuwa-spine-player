using System.Text.Json;
using SkiaSharp;

namespace WuwaSpinePlayer.Render;

/// <summary>
/// Recipe -> typed layer graph. Direct port of cgplayer.html load()'s
/// structural part (L262-300):
/// - classification by field presence (no type field): skel -> spine; else
///   actorClass UISpriteActor -> solid sprite / UITextureActor+texture ->
///   image / UITextActor+text -> text; niagara & unknown classes skipped
/// - effAlpha: own alpha multiplied up the parentName chain (guard 32,
///   first occurrence wins for duplicate names)
/// - parentOf: explicit parentName tree (first occurrence wins; cycles
///   hop-guarded at evaluation), used ONLY by sequence gating (ancestors
///   must all be active); no transform inheritance
/// - close-overlay: spine layer without `animation` whose name/parentName is
///   a recipe-level levelSequences slot mapped to a *Close* sequence ->
///   hold setup pose (don't auto-play a white/black fade loop)
/// </summary>
public enum LayerKind { Spine, Sprite, Texture, Text }

/// <summary>Any recipe layer (drawable or not) — needed for the gate tree.</summary>
public sealed class LayerInfo
{
    public string Name = "";
    public string? ParentName;
    public int Depth;
}

public sealed class Layer
{
    public int Index;                 // index into LayerGraph.All (gate lookup)
    public string Name = "";
    public LayerKind Kind;
    public string? ParentName;
    public int DrawOrder;
    public float Wx, Wy, Wsx = 1, Wsy = 1;
    public float SizeW, SizeH;        // defaulted to root size
    public float PivotX = 0.5f, PivotY = 0.5f;
    public float Alpha = 1, EffAlpha = 1;
    public string Blend = "normal";
    public bool Hidden;
    // spine
    public string? Skel, Atlas, Animation;
    public bool Loop = true;
    public bool CloseOverlay;
    // texture
    public string? TexturePath;
    // sprite + text
    public SKColor Color;
    public bool HasColor;
    public string? Text;
    public float FontSize = 40;

    public string KindLabel => Kind switch
    {
        LayerKind.Spine => "spine", LayerKind.Sprite => "sprite",
        LayerKind.Texture => "texture", _ => "text",
    };
}

public sealed class LayerGraph
{
    public float RW = 2560, RH = 1440;
    public List<LayerInfo> All { get; private set; } = new();
    public int[] ParentOf { get; private set; } = Array.Empty<int>();
    public List<Layer> Drawable { get; private set; } = new();
    public List<Layer> RenderOrder { get; private set; } = new();
    public List<string> SeqPaths { get; private set; } = new();
    public string Status { get; private set; } = "";

    private static float F(JsonElement e, string key, float def)
        => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : def;

    private static string? S(JsonElement e, string key)
        => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>"/Game/X/Y.Z" -> "Client/Content/X/Y" (cgplayer seqUrl, L427-432).</summary>
    public static string SeqPkgPath(string raw)
    {
        var s = raw;
        int dot = s.LastIndexOf('.');
        if (dot > 0) s = s[..dot];
        if (s.StartsWith("/Game/")) s = "Client/Content/" + s["/Game/".Length..];
        return s;
    }

    public static LayerGraph Build(JsonElement doc)
    {
        var g = new LayerGraph();
        if (doc.TryGetProperty("rootSize", out var rs))
        {
            if (rs.TryGetProperty("w", out var rw) && rw.ValueKind == JsonValueKind.Number) g.RW = rw.GetSingle();
            if (rs.TryGetProperty("h", out var rh) && rh.ValueKind == JsonValueKind.Number) g.RH = rh.GetSingle();
        }

        // raw layers (isActive filter) — All keeps JS indexing for parentOf/gates
        var raw = new List<JsonElement>();
        foreach (var l in doc.GetProperty("layers").EnumerateArray())
        {
            if (l.TryGetProperty("isActive", out var ia) && ia.ValueKind == JsonValueKind.False) continue;
            raw.Add(l);
        }
        foreach (var l in raw)
            g.All.Add(new LayerInfo
            {
                Name = S(l, "name") ?? "",
                ParentName = S(l, "parentName"),
                Depth = (int)F(l, "depth", 0),
            });

        // parent links from the parentName field = the actual prefab hierarchy
        // (first occurrence wins for duplicate names, same rule as effAlpha).
        // cgplayer's depth-stack heuristic is NOT trustworthy: some recipes
        // (UiItem_CG1_4chun) carry monotonically increasing depth junk that
        // nests every shot inside the previous one — ancestor-AND gating then
        // hides every layer forever (all-black storybook recipes).
        g.ParentOf = new int[g.All.Count];
        {
            var firstIdx = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < g.All.Count; i++)
                if (!firstIdx.ContainsKey(g.All[i].Name)) firstIdx[g.All[i].Name] = i;
            for (int i = 0; i < g.All.Count; i++)
            {
                var p = g.All[i].ParentName;
                g.ParentOf[i] = p != null && firstIdx.TryGetValue(p, out var pi) && pi != i ? pi : -1;
            }
        }

        // recipe-level levelSequences: slot name -> path (close-overlay lookup +
        // start-seq collection, L413/L424-426)
        var recipeSeq = new Dictionary<string, string>(StringComparer.Ordinal);
        void CollectSeq(JsonElement owner, bool isRecipeMap)
        {
            if (!owner.TryGetProperty("levelSequences", out var m) || m.ValueKind != JsonValueKind.Object) return;
            foreach (var kv in m.EnumerateObject())
            {
                if (kv.Value.ValueKind != JsonValueKind.String) continue;
                var path = kv.Value.GetString()!;
                if (isRecipeMap) recipeSeq[kv.Name] = path;
                if (path.Length > 0 && kv.Name.Contains("start", StringComparison.OrdinalIgnoreCase))
                {
                    var pkg = SeqPkgPath(path);
                    if (!g.SeqPaths.Contains(pkg, StringComparer.OrdinalIgnoreCase)) g.SeqPaths.Add(pkg);
                }
            }
        }
        CollectSeq(doc, isRecipeMap: true);
        foreach (var l in raw) CollectSeq(l, isRecipeMap: false);

        // drawable classification (L295-300)
        var byName = new Dictionary<string, Layer>(StringComparer.Ordinal);
        for (int i = 0; i < raw.Count; i++)
        {
            var l = raw[i];
            var L = new Layer { Index = i, Name = g.All[i].Name, ParentName = g.All[i].ParentName };
            L.DrawOrder = (int)F(l, "drawOrder", 0);
            L.Wx = F(l, "worldPos", 0, 0); L.Wy = F(l, "worldPos", 0, 1);
            L.Wsx = F(l, "worldScale", 1, 0); L.Wsy = F(l, "worldScale", 1, 1);
            L.SizeW = F(l, "size", g.RW, 0); L.SizeH = F(l, "size", g.RH, 1);
            L.PivotX = F(l, "pivot", 0.5f, 0); L.PivotY = F(l, "pivot", 0.5f, 1);
            L.Alpha = F(l, "alpha", 1);
            L.Blend = S(l, "blend") ?? "normal";
            if (l.TryGetProperty("color", out var col) && col.ValueKind == JsonValueKind.Array && col.GetArrayLength() >= 3)
            {
                L.Color = new SKColor((byte)col[0].GetInt32(), (byte)col[1].GetInt32(), (byte)col[2].GetInt32());
                L.HasColor = true;
            }

            var skel = S(l, "skel");
            var actorClass = S(l, "actorClass") ?? "";
            if (skel != null)
            {
                L.Kind = LayerKind.Spine;
                L.Skel = skel;
                L.Atlas = S(l, "atlas") ?? skel;
                L.Animation = S(l, "animation");
                if (l.TryGetProperty("loop", out var lp) && lp.ValueKind == JsonValueKind.False) L.Loop = false;
                // close-overlay (L503-504): recipe-level seq slot named like this
                // layer (or its parent) pointing at a *Close* sequence
                if (L.Animation == null)
                {
                    foreach (var n in new[] { L.Name, L.ParentName })
                        if (n != null && recipeSeq.TryGetValue(n, out var p) &&
                            p.Contains("close", StringComparison.OrdinalIgnoreCase))
                        { L.CloseOverlay = true; break; }
                }
            }
            else if (actorClass == "UISpriteActor")
            {
                L.Kind = LayerKind.Sprite;
                // name fallback (L579-583): ^black -> black, ^white -> white
                if (!L.HasColor)
                {
                    if (L.Name.StartsWith("black", StringComparison.OrdinalIgnoreCase)) { L.Color = new SKColor(0, 0, 0); L.HasColor = true; }
                    else if (L.Name.StartsWith("white", StringComparison.OrdinalIgnoreCase)) { L.Color = new SKColor(255, 255, 255); L.HasColor = true; }
                }
            }
            else if (actorClass == "UITextureActor" && S(l, "texture") is string tex)
            {
                L.Kind = LayerKind.Texture;
                L.TexturePath = tex;
            }
            else if (actorClass == "UITextActor" && S(l, "text") is string txt)
            {
                L.Kind = LayerKind.Text;
                L.Text = txt;
                L.FontSize = F(l, "fontSize", 40);
            }
            else continue; // container / niagara / unknown: not drawable

            g.Drawable.Add(L);
            if (L.Name.Length > 0 && !byName.ContainsKey(L.Name)) byName[L.Name] = L;
        }

        // effAlpha (L278-282): own alpha up the parentName chain; byName holds
        // only drawable layers, but alpha lives on containers too — build a
        // parallel raw-name -> alpha map (first occurrence wins)
        var rawAlpha = new Dictionary<string, (float alpha, string? parent)>(StringComparer.Ordinal);
        for (int i = 0; i < raw.Count; i++)
        {
            var n = g.All[i].Name;
            if (n.Length > 0 && !rawAlpha.ContainsKey(n))
                rawAlpha[n] = (F(raw[i], "alpha", 1), g.All[i].ParentName);
        }
        foreach (var L in g.Drawable)
        {
            float a = L.Alpha;
            string? p = L.ParentName;
            int guard = 0;
            while (p != null && rawAlpha.TryGetValue(p, out var par) && guard++ < 32)
            {
                a *= par.alpha;
                p = par.parent;
            }
            L.EffAlpha = a;
        }

        // render order (L533-539): spine group first, then sprite/texture/text
        // concatenated, THEN stable sort by drawOrder — ties keep group order
        // (a spine layer with the same drawOrder always precedes aux layers)
        g.RenderOrder = g.Drawable.Where(L => L.Kind == LayerKind.Spine)
            .Concat(g.Drawable.Where(L => L.Kind == LayerKind.Sprite))
            .Concat(g.Drawable.Where(L => L.Kind == LayerKind.Texture))
            .Concat(g.Drawable.Where(L => L.Kind == LayerKind.Text))
            .OrderBy(L => L.DrawOrder) // LINQ OrderBy is stable
            .ToList();
        return g;
    }

    private static float F(JsonElement e, string key, float def, int idx)
    {
        if (!e.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Array || v.GetArrayLength() <= idx)
            return def;
        var el = v[idx];
        return el.ValueKind == JsonValueKind.Number ? el.GetSingle() : def;
    }
}
