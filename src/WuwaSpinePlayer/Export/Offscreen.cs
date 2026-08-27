using SkiaSharp;
using Spine;
using WuwaSpinePlayer.Render;

namespace WuwaSpinePlayer.Export;

/// <summary>
/// Headless offscreen frame pipeline shared by compose-smoke and the M4
/// shot/MP4 export commands. CreateLive mirrors cgplayer.html renderFrames
/// (L775-796): one fresh AnimationState per spine layer, animation chosen
/// once, then stepped by Advance(dt) per frame. Pure CPU raster — identical
/// inputs give identical pixels.
/// </summary>
public static class Offscreen
{
    /// <summary>Per-layer live skeleton+state for a (multi-)frame render.
    /// Disposable since the striped CPU raster parks per-worker compositors
    /// (mesh buffers, surfaces) here, reused across frames.</summary>
    public sealed class Live : IDisposable
    {
        public readonly Dictionary<int, (Skeleton Skel, AnimationState? State)> Spine = new();
        internal StripedCpu? Striped;

        public void Dispose() { Striped?.Dispose(); }
    }

    /// <summary>Spine animation choice shared by CreateLive and MaxDur
    /// (cgplayer.html L739: L.Animation if valid, else first, none for CloseOverlay).</summary>
    public static string? PickAnim(Layer L, SkeletonData data)
        => L.Animation != null && data.FindAnimation(L.Animation) != null ? L.Animation
            : L.CloseOverlay ? null
            : data.Animations.Count > 0 ? data.Animations.Items[0].Name : null;

    /// <summary>Fresh skeleton + AnimationState per spine layer; animation chosen
    /// once (L.Animation if valid, else first animation, none for CloseOverlay).</summary>
    public static Live CreateLive(AssetStore store, LayerGraph graph)
    {
        var live = new Live();
        foreach (var L in graph.Drawable)
        {
            if (L.Kind != LayerKind.Spine) continue;
            var data = store.LoadSkeleton(L.Skel!, L.Atlas);
            var skeleton = new Skeleton(data);
            AnimationState? state = null;
            string? animName = PickAnim(L, data);
            if (animName != null)
            {
                state = new AnimationState(new AnimationStateData(data));
                state.SetAnimation(0, animName, L.Loop);
            }
            live.Spine[L.Index] = (skeleton, state);
        }
        return live;
    }

    /// <summary>Step every state by dt and pose the skeletons (state-less layers
    /// just get UpdateWorldTransform on the fresh skeleton).</summary>
    public static void Advance(Live live, float dt)
    {
        foreach (var (skel, state) in live.Spine.Values)
        {
            if (state != null)
            {
                state.Update(dt);
                state.Apply(skel);
            }
            skel.UpdateWorldTransform();
        }
    }

    /// <summary>
    /// Render one frame into a w×h surface. Compositor draws in root
    /// coordinates, so the canvas is pre-scaled by (w/RW, h/RH) — the same
    /// pattern the stage uses (fitS scale, then Draw). `gpu` selects a GPU
    /// render-target surface instead of the default CPU raster; the CPU path
    /// uses the striped parallel raster on big frames (deterministic; a tiny
    /// fraction of AA edge pixels differs from serial, see StripedCpu).
    /// Caller disposes the returned image.
    /// </summary>
    public static SKImage Frame(AssetStore store, LayerGraph graph, SequenceGates gates, Live live,
                                double seqT, int w, int h, bool viewBg, Compositor compositor,
                                GRContext? gpu = null)
    {
        var skeletons = new Dictionary<int, Skeleton>(live.Spine.Count);
        foreach (var (idx, pair) in live.Spine) skeletons[idx] = pair.Skel;
        if (gpu == null && StripedCpu.Enabled && h >= 384)
        {
            live.Striped ??= new StripedCpu();
            return live.Striped.Render(store, graph, gates, skeletons, seqT, w, h, viewBg, compositor);
        }
        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = gpu != null ? SKSurface.Create(gpu, false, info) : SKSurface.Create(info);
        var canvas = surface.Canvas;
        if (viewBg) canvas.Clear(new SKColor(0x04, 0x07, 0x0c)); // BG_VIEW
        else canvas.Clear(SKColors.Transparent);
        canvas.Scale(w / graph.RW, h / graph.RH);
        compositor.Draw(canvas, graph, gates, seqT, skeletons, store);
        if (gpu != null) surface.Canvas.Flush();
        return surface.Snapshot();
    }
}
