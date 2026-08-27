using SkiaSharp;
using Spine;

namespace WuwaSpinePlayer.Render;

/// <summary>
/// Loads spine assets from the extracted tree (OutputDir layout mirrors the
/// package path, same as the old wuwa_unpacked tree):
///   <pkg>.atlas / <pkg>.skel / page PNGs next to the atlas (or Textures/).
/// Atlas + skeleton are cached per package; page textures become SKImages
/// (premul via FromEncodedData, matching canvas 2D's draw-time premultiply).
/// Standalone layer images (UITextureActor) load through LoadImage (<pkg>.png).
/// </summary>
public sealed class AssetStore : IDisposable
{
    private readonly string _root;
    private readonly Dictionary<string, Atlas> _atlases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SkeletonData> _skels = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SKImage?> _layerImages = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SKImage> _images = new();

    public AssetStore(string root) { _root = root; }

    public string Root => _root;

    /// <summary>Total decoded texture bytes loaded so far (BGRA, 4 B/px) —
    /// basis for the Ganesh resource-cache budget (see GpuRaster).</summary>
    public long TextureBytes
    {
        get
        {
            long b = 0;
            foreach (var i in _images) b += (long)i.Width * i.Height * 4;
            return b;
        }
    }

    private string DiskPath(string pkgPath, string ext)
        => Path.Combine(_root, pkgPath.Replace('/', Path.DirectorySeparatorChar) + ext);

    /// <summary>spine.TextureLoader impl: page name -> SKImage on page.rendererObject.</summary>
    private sealed class SkiaTextureLoader : TextureLoader
    {
        private readonly AssetStore _store;
        public SkiaTextureLoader(AssetStore store) { _store = store; }

        public void Load(AtlasPage page, string path)
        {
            // candidates: dir/page.png (bundle root copy), dir/Textures/page.png
            var dir = Path.GetDirectoryName(path) ?? "";
            var name = Path.GetFileName(path);
            foreach (var cand in new[]
                     {
                         Path.Combine(dir, Path.GetFileNameWithoutExtension(name) + ".png"),
                         Path.Combine(dir, "Textures", Path.GetFileNameWithoutExtension(name) + ".png"),
                     })
            {
                if (!File.Exists(cand)) continue;
                // Canvas 2D (old player) draws straight-alpha PNGs premultiplied on the
                // fly; Skia's blend pipeline likewise expects premultiplied texels.
                // SKBitmap.Decode yields premul BGRA directly — matches the old
                // intensity exactly. (Do NOT "manually premultiply" on top: that
                // double-premultiplies and dims semi-transparent texels ~a/255
                // — killed the additive light shafts.)
                //
                // EAGER decode (was SKImage.FromEncodedData): the lazy encoded image
                // cannot serve direct pixels to the CPU raster pipeline's texture
                // gather, and with several atlas pages interleaved (Brant_qte: 6×
                // 4096²) every DrawVertices re-pays codec work — 2026-08-27 replay
                // A/B: 200.3s lazy vs 0.70s eager, same calls, same pages (287x).
                using var bm = SKBitmap.Decode(cand);
                if (bm == null) continue;
                var img = SKImage.FromBitmap(bm);
                _store._images.Add(img);
                page.rendererObject = img;
                return;
            }
            page.rendererObject = null; // missing page: attachment skipped by renderer
        }

        public void Unload(object texture) { /* freed with the store */ }
    }

    /// <summary>All cache mutations serialize on this: the GUI video export
    /// renders on a worker thread (cache hits) while a recipe switch loads a
    /// new recipe's atlas/skeleton (cache writes) — without the lock that's a
    /// concurrent Dictionary read+write race. LoadSkeleton nests LoadAtlas
    /// under the same lock (Monitor is reentrant); the texture loader's
    /// _images.Add runs inside LoadAtlas's lock.</summary>
    private readonly object _loadLock = new();

    public Atlas LoadAtlas(string pkgPath)
    {
        lock (_loadLock)
        {
            if (_atlases.TryGetValue(pkgPath, out var cached)) return cached;
            var atlasPath = DiskPath(pkgPath, ".atlas");
            var dir = Path.GetDirectoryName(atlasPath)!;
            var atlas = new Atlas(new StringReader(File.ReadAllText(atlasPath)), dir, new SkiaTextureLoader(this));
            _atlases[pkgPath] = atlas;
            return atlas;
        }
    }

    public SkeletonData LoadSkeleton(string pkgPath, string? atlasPkg = null)
    {
        lock (_loadLock)
        {
            if (_skels.TryGetValue(pkgPath, out var cached)) return cached;
            var atlas = LoadAtlas(atlasPkg ?? pkgPath);
            using var fs = File.OpenRead(DiskPath(pkgPath, ".skel"));
            var data = new SkeletonBinary(new AtlasAttachmentLoader(atlas)).ReadSkeletonData(fs);
            _skels[pkgPath] = data;
            return data;
        }
    }

    /// <summary>Standalone layer image (UITextureActor): <pkg>.png, cached;
    /// null (also cached) when the file is missing. Locked (see _loadLock):
    /// the striped CPU raster draws one frame from several threads and the GUI
    /// export renders on its own thread.</summary>
    public SKImage? LoadImage(string pkgPath)
    {
        lock (_loadLock)
        {
            if (_layerImages.TryGetValue(pkgPath, out var cached)) return cached;
            var path = DiskPath(pkgPath, ".png");
            // eager decode, same reason as atlas pages (see SkiaTextureLoader)
            SKImage? img = null;
            if (File.Exists(path))
            {
                using var bm = SKBitmap.Decode(path);
                img = bm == null ? null : SKImage.FromBitmap(bm);
            }
            if (img != null) _images.Add(img);
            _layerImages[pkgPath] = img;
            return img;
        }
    }

    public void Dispose()
    {
        foreach (var i in _images) i.Dispose();
        _images.Clear();
        foreach (var a in _atlases.Values) a.Dispose();
        _atlases.Clear();
        _skels.Clear();
    }
}
