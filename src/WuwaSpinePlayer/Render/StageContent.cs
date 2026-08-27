using System.Text.Json;
using SkiaSharp;
using Spine;

namespace WuwaSpinePlayer.Render;

/// <summary>
/// Live stage content: one recipe composed through LayerGraph + SequenceGates
/// + Compositor (the drawFrame port). Shared by both AppStage backends (GPU
/// canvas lease / CPU raster surface); ComposeSmoke uses the same objects, so
/// on-screen output matches the offline renderer.
///
/// Time model (cgplayer.html L915-935): single seqT axis driven by wall-clock
/// dt (clamped to 1/15s, scaled by Speed, wrapped at seqLen); each spine layer
/// keeps its own AnimationState clock. Pause freezes both.
///
/// Threading: AppStage advances time on the UI thread; the GPU draw op runs on
/// the render thread. Advance/Draw/control writes are serialized with Sync so
/// the skeletons are never posed mid-draw.
/// </summary>
public sealed class StageContent : IDisposable
{
    /// <summary>Per-spine-layer runtime state (panel reads Animations for its dropdown).</summary>
    public sealed class SpineEntry
    {
        public Layer Layer = null!;
        public Skeleton Skel = null!;
        public AnimationState State = null!;
        public List<string> Animations = new();
        public string? CurrentAnim;
    }

    private readonly AssetStore _store;
    private readonly Compositor _compositor = new();
    private readonly object _sync = new();
    private LayerGraph _graph = null!;
    private SequenceGates _gates = null!;
    private readonly List<SpineEntry> _spine = new();
    private readonly Dictionary<int, Skeleton> _skeletons = new();
    private double _seqT;
    private Export.StripedCpu? _striped; // per-worker compositors/surfaces for DrawStriped

    private StageContent(AssetStore store) { _store = store; }

    public object Sync => _sync;
    public string Status { get; private set; } = "";
    // read-only export access (GUI 导出帧/导出视频 renders the same graph on a
    // worker thread with its own skeletons/compositor; Hidden flags included)
    public AssetStore Store => _store;
    public LayerGraph Graph => _graph;
    public SequenceGates Gates => _gates;
    public IReadOnlyList<Layer> Layers => _graph.Drawable;
    public IReadOnlyList<SpineEntry> SpineLayers => _spine;
    public int SpineLayerCount => _spine.Count;
    public int DrawableLayerCount => _graph?.Drawable.Count ?? 0;
    public double Time => _seqT;

    public bool Paused;
    public float Speed = 1f;
    public float Zoom = 1f;

    /// <summary>Load a recipe's layers; null when nothing drawable.</summary>
    public static StageContent? Load(AssetStore store, string recipeName)
    {
        var recipePath = Path.Combine(store.Root, "recipes", recipeName + ".json");
        if (!File.Exists(recipePath)) return null;
        var c = new StageContent(store);
        var doc = JsonDocument.Parse(File.ReadAllText(recipePath)).RootElement;
        c._graph = LayerGraph.Build(doc);
        c._gates = SequenceGates.Load(store.Root, c._graph.SeqPaths,
            msg => c.Status += msg + "; ");

        foreach (var L in c._graph.Drawable)
        {
            if (L.Kind != LayerKind.Spine) continue;
            SkeletonData data;
            try { data = store.LoadSkeleton(L.Skel!, L.Atlas); }
            catch (Exception e) { c.Status += $"skip {L.Name}: {e.Message}; "; continue; }

            var skeleton = new Skeleton(data);
            var state = new AnimationState(new AnimationStateData(data));
            // anim priority (L513-516): recipe animation > close-overlay holds
            // setup pose > first animation
            string? animName = L.Animation != null && data.FindAnimation(L.Animation) != null ? L.Animation
                : L.CloseOverlay ? null
                : data.Animations.Count > 0 ? data.Animations.Items[0].Name : null;
            if (animName != null) state.SetAnimation(0, animName, L.Loop);

            var entry = new SpineEntry
            {
                Layer = L,
                Skel = skeleton,
                State = state,
                Animations = data.Animations.Select(a => a.Name).ToList(),
                CurrentAnim = animName,
            };
            c._spine.Add(entry);
            c._skeletons[L.Index] = skeleton;
        }
        if (c._graph.Drawable.Count == 0) { c.Dispose(); return null; }
        return c;
    }

    /// <summary>Advance seqT and all spine states by dt seconds (UI thread, under Sync).</summary>
    public void Advance(double dt)
    {
        if (Paused || dt <= 0) return;
        lock (_sync)
        {
            float fdt = (float)Math.Min(dt, 1.0 / 15) * Speed;
            _seqT += fdt;
            if (_seqT > _gates.SeqLen) _seqT %= _gates.SeqLen; // no-op when SeqLen=Infinity
            foreach (var e in _spine)
            {
                e.State.Update(fdt);
                e.State.Apply(e.Skel);
                e.Skel.UpdateWorldTransform();
            }
        }
    }

    /// <summary>Draw current frame into the canvas (any backend, under Sync).</summary>
    public void Draw(SKCanvas canvas, int w, int h)
    {
        lock (_sync) DrawImpl(canvas, w, h, 0, null, _compositor);
    }

    /// <summary>Draw via the striped parallel raster (CPU stage path). Same
    /// output as Draw (shared DrawImpl transform, integer band translate;
    /// ~0.006% AA-edge rounding differences, see StripedCpu) at a fraction of
    /// the wall time on heavy recipes. Falls back to serial Draw when
    /// striping is disabled or the stage is tiny. The h>=128 gate matters:
    /// the adaptive-resolution floor (0.35 × 798 ≈ 279 rows) must stay
    /// stripeable, or the EMA controller walks scale down into the regime
    /// where striping turns off and pins itself at the floor (measured:
    /// steady 0.35/34ms serial instead of settling higher).
    /// Caller owns the canvas — typically the WriteableBitmap back buffer.</summary>
    public void DrawStriped(SKCanvas dst, int w, int h)
    {
        if (!Export.StripedCpu.Enabled || h < 128) { Draw(dst, w, h); return; }
        _striped ??= new Export.StripedCpu();
        lock (_sync)
        {
            _striped.RenderBands(dst, w, h, new SKColor(0x04, 0x07, 0x0c), _compositor,
                (canvas, y0, bh, comp) => DrawImpl(canvas, w, h, y0, new SKRect(0, 0, w, bh), comp));
        }
    }

    /// <summary>One frame, bandable. bandY0>0 renders only the band's rows
    /// (integer device translate + cull rect) with identical per-pixel math
    /// to the full draw — the single source of truth for the stage transform,
    /// shared by Draw (serial) and DrawStriped (banded) so the two can never
    /// drift. Must be called under Sync.</summary>
    private void DrawImpl(SKCanvas canvas, int w, int h, int bandY0, SKRect? cull, Compositor comp)
    {
        // CRITICAL: wrap the whole frame in Save/Restore. The canvas persists
        // across ticks (CPU raster surface / GPU lease), so Translate+Scale
        // left on it would accumulate — after N frames the content collapses
        // to a sub-pixel dot (the "black stage" bug). Do NOT ResetMatrix
        // instead: the GPU lease canvas carries Avalonia's DIP->physical
        // render scaling, which must compose with our fit transform.
        canvas.Save();
        if (bandY0 > 0) canvas.Translate(0, -bandY0); // integer rows: same pixel math as serial
        // BG_VIEW, cgplayer L531. DrawRect, NOT Clear: on the GPU lease
        // canvas Clear floods the entire window render target (it ignores
        // the op's bounds) and erases the surrounding UI bars; DrawRect
        // respects the canvas matrix and stays inside the op region.
        using var bgPaint = new SKPaint { Color = new SKColor(0x04, 0x07, 0x0c) };
        canvas.DrawRect(new SKRect(0, 0, w, h), bgPaint);
        float fitS = Math.Min(w / _graph.RW, h / _graph.RH);
        canvas.Translate((w - _graph.RW * fitS) / 2f, (h - _graph.RH * fitS) / 2f);
        canvas.Scale(fitS);
        comp.Draw(canvas, _graph, _gates, _seqT, _skeletons, _store, Zoom, cull);
        canvas.Restore();
    }

    /// <summary>Visibility toggle from the layer panel (bool write; Draw reads under Sync).</summary>
    public void SetLayerHidden(Layer layer, bool hidden) => layer.Hidden = hidden;

    /// <summary>恢复默认图层状态（设置面板"恢复默认配置"）：可见性回默认
    /// （sprite 黑场转场层隐藏、其余显示，同 RebuildPanel 的加载规则），spine
    /// 层动画回配方默认（Load 的优先级：recipe animation > close-overlay 定姿 >
    /// 第一个动画）。</summary>
    public void ResetLayersToDefaults()
    {
        lock (_sync)
        {
            foreach (var L in _graph.Drawable) L.Hidden = L.Kind == LayerKind.Sprite;
            foreach (var e in _spine)
            {
                string? anim = e.Layer.Animation != null && e.Skel.Data.FindAnimation(e.Layer.Animation) != null
                    ? e.Layer.Animation
                    : e.Layer.CloseOverlay ? null
                    : e.Animations.Count > 0 ? e.Animations[0] : null;
                if (anim != null && anim != e.CurrentAnim)
                {
                    e.State.SetAnimation(0, anim, true);
                    e.CurrentAnim = anim;
                }
            }
        }
    }

    /// <summary>Switch a spine layer's animation (panel dropdown).</summary>
    public void SetLayerAnimation(SpineEntry entry, string animName)
    {
        lock (_sync)
        {
            if (entry.Skel.Data.FindAnimation(animName) == null) return;
            entry.State.SetAnimation(0, animName, true);
            entry.CurrentAnim = animName;
        }
    }

    public void Dispose()
    {
        _striped?.Dispose(); // worker compositors + band surfaces
        _compositor.Renderer.Dispose(); // cached SKShader native objects; store is caller-owned
    }
}
