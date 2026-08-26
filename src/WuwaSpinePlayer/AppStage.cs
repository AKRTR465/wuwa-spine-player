using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using SkiaSharp;

namespace WuwaSpinePlayer;

/// <summary>
/// M0 audit stage: animated Skia test pattern on both backends.
///   GPU path: GpuDrawControl.Render -> ICustomDrawOperation into the render
///             loop's SKCanvas (Panel.Render is sealed since Avalonia 11, so
///             the hook is a plain Control child of this Grid)
///   CPU path: raster SKSurface -> WriteableBitmap -> child Image
/// Backend chosen at attach (ForceCpu from --cpu); GPU demotes itself when the
/// first Render finds no Skia lease (render thread -> UI thread post).
/// </summary>
public class AppStage : Grid
{
    public static bool ForceCpu;
    /// <summary>Recipe shown on the stage (Program --r; default = golden M2 recipe).</summary>
    public static string RecipeName = "UiItem_CG1_3Anke_F";

    public event Action<string>? BackendChanged;
    public event Action<double>? FpsChanged;
    /// <summary>Raised after a recipe (re)load so the UI can rebuild the layer panel.</summary>
    public event Action? ContentChanged;

    private readonly Image _cpuImage = new() { IsVisible = false, Stretch = Stretch.Fill };
    private readonly GpuDrawControl _gpuDraw = new();
    private WriteableBitmap? _wb;
    private bool _gpu;
    private bool _attached;

    // M3: composed recipe content (falls back to the M0 test pattern when the
    // config/recipe is unavailable). Shared by both backends.
    private global::WuwaSpinePlayer.Render.AssetStore? _store;
    private global::WuwaSpinePlayer.Render.StageContent? _content;
    private double _lastContentT = -1;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private int _frames;
    private double _lastFpsT;
    // CPU fallback adaptive render scale (see Tick): 1.0 = full res
    private double _cpuScale = 1.0;
    private double _drawMsEma = -1;

    public AppStage()
    {
        _gpuDraw.IsVisible = false;
        Children.Add(_cpuImage);
        Children.Add(_gpuDraw);
    }

    /// <summary>Current content (null when the test pattern is showing).</summary>
    public global::WuwaSpinePlayer.Render.StageContent? Content => _content;

    /// <summary>Switch the recipe (layer panel dropdown). Safe before attach
    /// (only sets the name) and after (rebuilds the content).</summary>
    public void LoadRecipe(string name)
    {
        RecipeName = name;
        if (_store == null) return;
        lock (_content?.Sync ?? _syncSwap)
        {
            _content?.Dispose();
            _content = global::WuwaSpinePlayer.Render.StageContent.Load(_store, name);
            _lastContentT = -1;
        }
        BackendChanged?.Invoke((_gpu ? "gpu(canvas lease)" : "cpu(writeablebitmap)") +
            (_content != null ? $" · recipe {name} ({_content.DrawableLayerCount} layers)" : " · test pattern"));
        ContentChanged?.Invoke();
    }

    private readonly object _syncSwap = new();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_attached) return;
        _attached = true;

        try
        {
            var cfg = Config.Load();
            // stage needs only the extracted tree (recipes + assets), not paks/keys
            DebugLog($"attach: OutputDir={cfg.OutputDir} recipes={Directory.Exists(Path.Combine(cfg.OutputDir, "recipes"))} recipe={RecipeName}");
            if (Directory.Exists(Path.Combine(cfg.OutputDir, "recipes")))
            {
                _store = new global::WuwaSpinePlayer.Render.AssetStore(cfg.OutputDir);
                _content = global::WuwaSpinePlayer.Render.StageContent.Load(_store, RecipeName);
                DebugLog($"content loaded: {(_content == null ? "null" : _content.SpineLayerCount + " layers, status=" + _content.Status)}");
            }
        }
        catch (Exception ex)
        {
            _content = null;
            BackendChanged?.Invoke("content load failed: " + ex.Message);
        }

        _gpu = !ForceCpu;
        if (_gpu) _gpuDraw.IsVisible = true;
        BackendChanged?.Invoke((_gpu ? "gpu(canvas lease)" : "cpu(writeablebitmap)") +
            (_content != null ? $" · recipe {RecipeName} ({_content.DrawableLayerCount} layers)" : " · test pattern"));
        ContentChanged?.Invoke();

        // frame pump: background thread posting Tick to the UI thread ~60fps.
        // (A DispatcherTimer at Render priority never fired on Avalonia 12, and
        // the public CompositionTarget.Rendering event no longer exists.)
        _ = Task.Run(async () =>
        {
            DebugLog("pump started");
            while (_attached)
            {
                try { await Dispatcher.UIThread.InvokeAsync(Tick); }
                catch (Exception ex) { DebugLog("pump: " + ex.Message); await Task.Delay(200); }
                await Task.Delay(15);
            }
        });
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false; // stops the frame pump
        base.OnDetachedFromVisualTree(e);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var s = availableSize;
        return new Size(double.IsInfinity(s.Width) ? 800 : s.Width,
                        double.IsInfinity(s.Height) ? 600 : s.Height);
    }

    private static void DebugLog(string msg)
    {
        try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "stage_debug.log"),
            $"[{DateTime.Now:HH:mm:ss.fff}] {msg}\n"); } catch { }
    }

    private void Tick()
    {
        double t = _clock.Elapsed.TotalSeconds;

        if (_content != null)
        {
            double dt = _lastContentT < 0 ? 0 : t - _lastContentT;
            _lastContentT = t;
            _content.Advance(dt);
        }

        if (_gpu)
        {
            _gpuDraw.SetCacheBudget(_store?.TextureBytes ?? 0);
            _gpuDraw.SetFrame((int)Bounds.Width, (int)Bounds.Height, t,
                () => Dispatcher.UIThread.Post(DemoteToCpu));
            _gpuDraw.SetContent(_content);
            _gpuDraw.InvalidateVisual();
        }
        else
        {
            // adaptive resolution: raster cost scales with pixel count (measured:
            // 58ms @1406x798 -> 11ms @485x372), so render into a smaller bitmap
            // and let Image.Stretch upscale. Scale walks down while draw >18ms,
            // back up below 9ms — small windows stay full-res.
            EnsureCpuResources();
            int w = Math.Max(1, (int)(Bounds.Width * _cpuScale)), h = Math.Max(1, (int)(Bounds.Height * _cpuScale));
            var sw = Stopwatch.StartNew();
            // zero-copy: draw straight into the WriteableBitmap's back buffer
            // (was: raster SKSurface + full-frame memcpy upload every tick)
            using (var fb = _wb!.Lock())
            {
                var info = new SKImageInfo(fb.Size.Width, fb.Size.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
                using var surface = SKSurface.Create(info, fb.Address, fb.RowBytes);
                try
                {
                    if (_content != null) _content.Draw(surface.Canvas, w, h);
                    else TestPattern.Draw(surface.Canvas, w, h, t);
                }
                catch (Exception ex)
                {
                    DebugLog("Draw threw: " + ex);
                    _content = null; // fall back to the test pattern
                }
            }
            double ms = sw.Elapsed.TotalMilliseconds;
            _drawMsEma = _drawMsEma < 0 ? ms : _drawMsEma * 0.9 + ms * 0.1;
            if (_drawMsEma > 18 && _cpuScale > 0.35) _cpuScale = Math.Max(0.35, _cpuScale * 0.85);
            else if (_drawMsEma < 9 && _cpuScale < 1.0) _cpuScale = Math.Min(1.0, _cpuScale * 1.15);
            _cpuImage.InvalidateVisual();
        }

        _frames++;
        if (t - _lastFpsT >= 0.5)
        {
            double fps = _frames / (t - _lastFpsT);
            _frames = 0;
            _lastFpsT = t;
            Dispatcher.UIThread.Post(() => FpsChanged?.Invoke(fps));
        }
    }

    private void DemoteToCpu()
    {
        if (!_gpu) return;
        _gpu = false;
        _gpuDraw.IsVisible = false;
        BackendChanged?.Invoke("cpu(demoted: no lease)");
    }

    private void EnsureCpuResources()
    {
        int w = Math.Max(1, (int)(Bounds.Width * _cpuScale)), h = Math.Max(1, (int)(Bounds.Height * _cpuScale));
        if (_wb == null || _wb.PixelSize.Width != w || _wb.PixelSize.Height != h)
        {
            _wb?.Dispose();
            _wb = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888);
            _cpuImage.Source = _wb;
            _cpuImage.IsVisible = true;
        }
    }

    /// <summary>Custom-draw hook: Panel.Render is sealed, so GPU painting rides
    /// on this Control child participating in the normal render scene graph.</summary>
    private sealed class GpuDrawControl : Control
    {
        private volatile SkiaOp? _op;
        private global::WuwaSpinePlayer.Render.StageContent? _content;
        // Ganesh cache budget for the leased (Avalonia global) GRContext — same
        // texture-thrash fix as the export GpuRaster (see GpuRaster.BudgetFrom)
        private long _cacheBudget = Export.GpuRaster.BudgetFrom(0);
        private long _budgetApplied = -1;
        private GRContext? _budgetCtx;

        public void SetFrame(int w, int h, double t, Action onLeaseMissing)
            => _op = new SkiaOp(new Rect(0, 0, Math.Max(1, w), Math.Max(1, h)), t, onLeaseMissing, this);

        public void SetContent(global::WuwaSpinePlayer.Render.StageContent? content) => _content = content;

        public void SetCacheBudget(long textureBytes)
            => _cacheBudget = Export.GpuRaster.BudgetFrom(textureBytes);

        public override void Render(DrawingContext context)
        {
            var op = _op;
            if (op != null) context.Custom(op);
        }

        private sealed class SkiaOp : ICustomDrawOperation
        {
            private readonly Rect _bounds;
            private readonly double _t;
            private readonly Action _onLeaseMissing;
            private readonly GpuDrawControl _owner;
            public SkiaOp(Rect bounds, double t, Action onLeaseMissing, GpuDrawControl owner)
            { _bounds = bounds; _t = t; _onLeaseMissing = onLeaseMissing; _owner = owner; }
            public Rect Bounds => _bounds;

            public void Render(ImmediateDrawingContext context)
            {
                var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
                if (leaseFeature == null)
                {
                    // render backend exposes no Skia canvas: caller demotes to CPU
                    _onLeaseMissing();
                    return;
                }
                using var lease = leaseFeature.Lease();
                var gr = lease.GrContext;
                if (gr != null && (gr != _owner._budgetCtx || _owner._budgetApplied != _owner._cacheBudget))
                {
                    // apply once per context/budget change (recipe switches grow the set)
                    gr.SetResourceCacheLimit(_owner._cacheBudget);
                    _owner._budgetCtx = gr; _owner._budgetApplied = _owner._cacheBudget;
                    DebugLog($"ganesh cache budget -> {_owner._cacheBudget >> 20}MB");
                }
                var sw = Stopwatch.StartNew();
                var content = _owner._content;
                if (content != null) content.Draw(lease.SkCanvas, (int)_bounds.Width, (int)_bounds.Height);
                else TestPattern.Draw(lease.SkCanvas, (int)_bounds.Width, (int)_bounds.Height, _t);
                // render-thread draw probe (EMA, logged 1/s to stage_debug.log) — the
                // HUD fps counts UI-thread ticks and hides render-thread stalls.
                // Static: SkiaOp is recreated every tick, instance state wouldn't persist.
                double ms = sw.Elapsed.TotalMilliseconds;
                _drawEma = _drawEma < 0 ? ms : _drawEma * 0.9 + ms * 0.1;
                if (_t - _lastProbeT >= 1)
                {
                    _lastProbeT = _t;
                    DebugLog($"gpu draw ema={_drawEma:0.0}ms");
                }
            }

            private static double _drawEma = -1;
            private static double _lastProbeT;

            public bool HitTest(Point p) => false;
            public void Dispose() { }
            public bool Equals(ICustomDrawOperation? other) => false;
        }
    }
}
