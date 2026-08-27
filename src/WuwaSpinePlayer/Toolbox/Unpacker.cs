using CUE4Parse.Compression;
using CUE4Parse.Encryption.Aes;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Objects.Core.Misc;
using CUE4Parse.UE4.Versions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaSpinePlayer;

/// <summary>
/// Pak mounting + wuwa UiCG extraction:
///   SpineSkeletonDataAsset.rawData -> .skel
///   SpineAtlasAsset.rawData        -> .atlas (+ page Texture2D -> .png)
///   UiItem_*.uasset (PrefabAsset)  -> recipes/<name>.json via RecipeBuilder
/// Everything lands under OutputDir mirroring the package path (same layout as
/// the proven wuwa_unpacked tree the viewer already understands).
/// </summary>
internal static class Unpacker
{
    public const string SpineRoot = "Client/Content/Aki/UI/UIResources/UiCG/Spine/";
    public const string PrefabRoot = "Client/Content/Aki/UI/UIResources/UiCG/Prefabs/";

    public sealed record Report(int Skels, int Atlases, int Textures, int Recipes, List<string> Failures);

    // --- mount ---------------------------------------------------------------

    public static DefaultFileProvider Mount(Config cfg)
    {
        EnsureOodle();
        var provider = new DefaultFileProvider(cfg.PaksDir, SearchOption.AllDirectories,
            new VersionContainer(EGame.GAME_WutheringWaves), StringComparer.OrdinalIgnoreCase);
        provider.Initialize();
        var key = (cfg.AesKey ?? "").Trim();
        provider.SubmitKey(new FGuid(), key.Length > 0 ? new FAesKey(key) : new FAesKey(new byte[32]));

        foreach (var dk in LoadDynamicKeys(cfg))
        {
            try { provider.SubmitKey(new FGuid(dk.Guid), new FAesKey(dk.Key)); }
            catch { /* skip malformed entry */ }
        }

        provider.PostMount();
        provider.LoadVirtualPaths();
        return provider;
    }

    private static IEnumerable<DynamicKeyEntry> LoadDynamicKeys(Config cfg)
    {
        if (cfg.DynamicKeys != null)
            foreach (var dk in cfg.DynamicKeys) yield return dk;
        if (!string.IsNullOrWhiteSpace(cfg.DynamicKeysFile) && File.Exists(cfg.DynamicKeysFile))
        {
            // hand-rolled parsing (see Config.Load: reflection JsonSerializer
            // loses setters under PublishTrimmed and silently yields no keys)
            List<DynamicKeyEntry>? list = null;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(cfg.DynamicKeysFile));
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    list = new List<DynamicKeyEntry>();
                    foreach (var e in doc.RootElement.EnumerateArray())
                    {
                        if (e.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                        string guid = "", key = "";
                        foreach (var p in e.EnumerateObject())
                        {
                            if (p.Value.ValueKind != System.Text.Json.JsonValueKind.String) continue;
                            if (p.Name.Equals("Guid", StringComparison.OrdinalIgnoreCase)) guid = p.Value.GetString() ?? "";
                            else if (p.Name.Equals("Key", StringComparison.OrdinalIgnoreCase)) key = p.Value.GetString() ?? "";
                        }
                        list.Add(new DynamicKeyEntry { Guid = guid, Key = key });
                    }
                }
            }
            catch { /* malformed file -> ignore */ }
            if (list != null)
                foreach (var dk in list) yield return dk;
        }
    }

    // Oodle decompressor dll. CUE4Parse 1.2.2's built-in DownloadOodleDll() is
    // broken twice over: it fetches a bare <name>.dll from the OodleUE release
    // while upstream now ships zips only (404), and the hardcoded tag may age
    // out. We download the release zip ourselves and pull the dll out. The
    // legacy oo2core_9_win64.dll (old toolbox installs) exports the same
    // OodleLZ_* symbols — verified interchangeable — so an existing one is
    // used as-is.
    private const string OodleZipUrl =
        "https://github.com/WorkingRobot/OodleUE/releases/download/2026-06-04-1357/msvc-x64-release.zip";
    private const string OodleDllName = "oodle-data-shared.dll";

    private static void EnsureOodle()
    {
        // candidate locations: exe dir first, then CWD (old publish layouts)
        var dirs = new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() };
        foreach (var name in new[] { OodleDllName, "oo2core_9_win64.dll" })
            foreach (var d in dirs)
            {
                var p = Path.Combine(d, name);
                if (File.Exists(p)) { OodleHelper.Initialize(p); return; }
            }

        var dllPath = Path.Combine(AppContext.BaseDirectory, OodleDllName);
        try
        {
            using var http = new HttpClient();
            using var zip = new System.IO.Compression.ZipArchive(
                new MemoryStream(http.GetByteArrayAsync(OodleZipUrl).GetAwaiter().GetResult()));
            var entry = zip.GetEntry("bin/" + OodleDllName)
                ?? throw new Exception($"entry bin/{OodleDllName} not in zip");
            using (var src = entry.Open())
            using (var dst = File.Create(dllPath)) // dispose before Initialize: NativeLibrary.Load fails on a file we still hold open
                src.CopyTo(dst);
        }
        catch (Exception e)
        {
            throw new Exception(
                $"Oodle DLL missing and download failed ({e.Message}). " +
                $"Manually place {OodleDllName} or oo2core_9_win64.dll next to the exe.");
        }
        OodleHelper.Initialize(dllPath);
    }

    // --- extraction ------------------------------------------------------------

    public static Report ExtractAll(DefaultFileProvider provider, string outputDir,
        string? onlyCg = null, Action<double, string>? progress = null)
    {
        var spinePkgs = provider.Files.Keys
            .Where(k => k.StartsWith(SpineRoot, StringComparison.OrdinalIgnoreCase)
                     && k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase))
            .Where(k => onlyCg == null || k.Contains("/" + onlyCg + "/", StringComparison.OrdinalIgnoreCase)
                                         || k.Contains("/" + onlyCg, StringComparison.OrdinalIgnoreCase))
            .OrderBy(k => k).ToList();
        var prefabPkgs = provider.Files.Keys
            .Where(k => k.StartsWith(PrefabRoot, StringComparison.OrdinalIgnoreCase)
                     && k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)
                     && k.Contains("/UiItem_"))
            .Where(k => onlyCg == null || k.Contains("/" + onlyCg + "/", StringComparison.OrdinalIgnoreCase)
                                         || k.Contains("/" + onlyCg, StringComparison.OrdinalIgnoreCase))
            .OrderBy(k => k).ToList();

        int total = spinePkgs.Count + prefabPkgs.Count, done = 0;
        int skels = 0, atlases = 0, textures = 0, recipes = 0;
        var failures = new List<string>();
        var textureDone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Step(string text) => progress?.Invoke((double)++done / Math.Max(1, total),
            $"{text} · 贴图 {textures}");

        foreach (var key in spinePkgs)
        {
            var pkgPath = key[..^".uasset".Length];
            Step("spine: " + pkgPath.Split('/').Last());
            try
            {
                foreach (var export in provider.LoadPackage(pkgPath).GetExports())
                {
                    var json = JObject.Parse(JsonConvert.SerializeObject(export));
                    var props = json["Properties"] as JObject;
                    if (props == null) continue;
                    var type = export.ExportType;
                    if (type == "SpineSkeletonDataAsset")
                    {
                        var bytes = RawBytes(props["rawData"]);
                        var outPath = Path.Combine(outputDir, pkgPath + ".skel");
                        WriteAll(outPath, bytes);
                        skels++;
                    }
                    else if (type == "SpineAtlasAsset")
                    {
                        var bytes = RawBytes(props["rawData"]);
                        WriteAll(Path.Combine(outputDir, pkgPath + ".atlas"), bytes);
                        atlases++;
                        // atlas pages -> Texture2D packages -> png
                        foreach (var page in props["atlasPages"] ?? new JArray())
                        {
                            var objPath = page["ObjectPath"]?.ToString();
                            if (string.IsNullOrEmpty(objPath)) continue;
                            var texPkg = objPath.Split('.')[0]; // strip ".1" index
                            if (!textureDone.Add(texPkg)) continue;
                            try
                            {
                                var tex = provider.LoadPackageObject<UTexture2D>(texPkg);
                                var pngPath = Path.Combine(outputDir, texPkg + ".png");
                                TextureExport.DecodeToPng(tex, pngPath);
                                textures++;
                                // live per-image count (the package Step already
                                // fired; report without advancing done)
                                progress?.Invoke((double)done / Math.Max(1, total),
                                    $"已解包贴图 {textures} · {texPkg.Split('/').Last()}");
                                // parity copy at bundle root next to the .atlas
                                var pageName = page["ObjectName"]?.ToString(); // "Texture2D'citang01'"
                                if (!string.IsNullOrEmpty(pageName))
                                {
                                    var m = System.Text.RegularExpressions.Regex.Match(pageName, @"'([^']+)'");
                                    var baseName = m.Success ? m.Groups[1].Value : pageName;
                                    var bundleDir = Path.GetDirectoryName(Path.Combine(outputDir, pkgPath))!;
                                    var rootCopy = Path.Combine(bundleDir, baseName + ".png");
                                    if (!File.Exists(rootCopy)) File.Copy(pngPath, rootCopy);
                                }
                            }
                            catch (Exception e) { failures.Add($"tex {texPkg}: {e.Message}"); }
                        }
                    }
                }
            }
            catch (Exception e) { failures.Add($"pkg {pkgPath}: {e.Message}"); }
        }

        Directory.CreateDirectory(Path.Combine(outputDir, "recipes"));
        var layerTextures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in prefabPkgs)
        {
            var pkgPath = key[..^".uasset".Length];
            var name = pkgPath.Split('/').Last();
            Step("recipe: " + name);
            try
            {
                var exports = provider.LoadPackage(pkgPath).GetExports().ToArray();
                var doc = JToken.Parse(JsonConvert.SerializeObject(exports));
                var recipeJson = RecipeBuilder.BuildFromDocument(doc);
                File.WriteAllText(Path.Combine(outputDir, "recipes", name + ".json"), recipeJson);
                recipes++;
                // collect UITextureActor layer texture refs (enrich_recipes.py's textures_todo)
                foreach (var layer in JToken.Parse(recipeJson)["layers"] ?? new JArray())
                {
                    var t = layer["texture"]?.ToString();
                    if (!string.IsNullOrEmpty(t)) layerTextures.Add(t);
                }
            }
            catch (Exception e) { failures.Add($"recipe {name}: {e.Message}"); }
        }

        // texture-layer images (BgScene backgrounds etc.) referenced by recipes
        total += layerTextures.Count;
        foreach (var texPkg in layerTextures.OrderBy(t => t))
        {
            if (!textureDone.Add(texPkg)) continue;
            Step("layer tex: " + texPkg.Split('/').Last());
            try
            {
                var tex = provider.LoadPackageObject<UTexture2D>(texPkg);
                TextureExport.DecodeToPng(tex, Path.Combine(outputDir, texPkg + ".png"));
                textures++;
                // live per-image count (the Step for this package already fired)
                progress?.Invoke((double)done / Math.Max(1, total),
                    $"已解包贴图 {textures} · {texPkg.Split('/').Last()}");
            }
            catch (Exception e) { failures.Add($"layer tex {texPkg}: {e.Message}"); }
        }

        // LevelSequences referenced by recipe layers -> fmodel-style JSON under
        // the package path (the player's SequenceGates consumes these; the old
        // exe never exported them, so sequence gating only worked in dev mode).
        var seqPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in prefabPkgs)
        {
            var pkgPath = key[..^".uasset".Length];
            var name = pkgPath.Split('/').Last();
            var recipePath = Path.Combine(outputDir, "recipes", name + ".json");
            if (!File.Exists(recipePath)) continue;
            try
            {
                var recipe = JToken.Parse(File.ReadAllText(recipePath));
                void Collect(JToken? m)
                {
                    if (m is not JObject map) return;
                    foreach (var kv in map)
                    {
                        var p = kv.Value?.ToString();
                        if (string.IsNullOrEmpty(p)) continue;
                        // "/Game/X/Y.Z" -> "Client/Content/X/Y"
                        if (p.StartsWith("/Game/"))
                        {
                            var s = "Client/Content" + p["/Game".Length..];
                            seqPaths.Add(s.Split('.')[0]);
                        }
                        else seqPaths.Add(p.Split('.')[0]);
                    }
                }
                Collect(recipe["levelSequences"]);
                foreach (var layer in recipe["layers"] ?? new JArray())
                    Collect(layer["levelSequences"]);
            }
            catch { /* recipe already written; malformed is impossible here */ }
        }
        int seqs = 0;
        total += seqPaths.Count;
        foreach (var seqPath in seqPaths.OrderBy(n => n))
        {
            Step("sequence: " + seqPath.Split('/').Last());
            try
            {
                var exports = provider.LoadPackage(seqPath).GetExports().ToArray();
                var json = JsonConvert.SerializeObject(exports, Formatting.Indented);
                WriteAllText(Path.Combine(outputDir, seqPath + ".json"), json);
                seqs++;
            }
            catch (Exception e) { failures.Add($"sequence {seqPath}: {e.Message}"); }
        }

        progress?.Invoke(1, $"完成 skel={skels} atlas={atlases} tex={textures} recipes={recipes} seq={seqs} 失败={failures.Count}");
        return new Report(skels, atlases, textures, recipes, failures);
    }

    // --- raw export reader (dev: bulk-data extraction) ------------------------

    /// <summary>
    /// Fetch an export's raw serial span via provider.CreateReader. Used for
    /// assets CUE4Parse doesn't fully model (e.g. VectorFieldStatic bulk
    /// payloads, where we locate the FBulkData header in the raw bytes).
    /// </summary>
    public static byte[] ReadExportRaw(object pkg, object provider, string pkgPath, string? exportName = null)
    {
        var pkgType = pkg.GetType();
        dynamic? exportMap = pkgType.GetProperty("ExportMap")?.GetValue(pkg)
                             ?? pkgType.GetField("ExportMap")?.GetValue(pkg);
        if (exportMap == null) throw new Exception("ExportMap not reachable");

        dynamic? wanted = null;
        foreach (dynamic e in exportMap)
        {
            string n = e.ObjectName?.Text ?? e.ObjectName?.ToString() ?? "";
            Console.Error.WriteLine($"  exportmap: {n} @ {e.SerialOffset}+{e.SerialSize}");
            if (n == exportName || (!string.IsNullOrEmpty(exportName) && n.Contains(exportName)))
            { wanted = e; break; }
        }
        if (wanted == null) throw new Exception("export entry not found: " + exportName);

        long serialOffset = (long)wanted.SerialOffset;
        int serialSize = (int)wanted.SerialSize;

        var provType = provider.GetType();
        var createReader = provType.GetMethods()
            .FirstOrDefault(m => m.Name == "CreateReader" && m.GetParameters().Length == 1
                                 && m.GetParameters()[0].ParameterType == typeof(string))
            ?? provType.GetMethods().FirstOrDefault(m => m.Name == "CreateReader" && m.GetParameters().Length >= 1);
        if (createReader == null) throw new Exception("no CreateReader(path) on provider");
        object?[] args = createReader.GetParameters().Length switch
        {
            1 => new object?[] { pkgPath },
            2 => new object?[] { pkgPath, null },
            _ => new object?[] { pkgPath, null, StringComparison.OrdinalIgnoreCase },
        };
        dynamic reader = createReader.Invoke(provider, args)
            ?? throw new Exception("CreateReader returned null");
        // SerialOffset is package-absolute; the .uasset part only carries the
        // summary. Read past it via the .uexp sibling (export data starts at
        // uasset size, so the uexp-relative offset is serialOffset - uassetLen).
        dynamic uassetReader = createReader.Invoke(provider, args)!;
        long uassetLen = uassetReader.Length;
        if (serialOffset >= uassetLen)
        {
            object?[] uexpArgs = createReader.GetParameters().Length switch
            {
                1 => new object?[] { pkgPath + ".uexp" },
                2 => new object?[] { pkgPath + ".uexp", null },
                _ => new object?[] { pkgPath + ".uexp", null, StringComparison.OrdinalIgnoreCase },
            };
            dynamic uexpReader = createReader.Invoke(provider, uexpArgs)
                ?? throw new Exception("CreateReader(.uexp) returned null");
            return uexpReader.ReadBytesAt(serialOffset - uassetLen, serialSize);
        }
        return reader.ReadBytesAt(serialOffset, serialSize);
    }

    private static byte[] RawBytes(JToken? raw)
    {
        if (raw is JArray arr) return arr.Select(t => (byte)t!).ToArray();
        if (raw is JValue v && v.Type == JTokenType.String)
            return System.Text.Encoding.UTF8.GetBytes(v.ToString());
        throw new Exception("unexpected rawData shape: " + raw?.Type);
    }

    private static void WriteAll(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private static void WriteAllText(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    // --- CLI entry -------------------------------------------------------------

    public static int Run(Config cfg, string? only)
    {
        if (!cfg.IsUsable) { Console.Error.WriteLine("config.json 未配置 pak 目录 / AES key"); return 2; }
        var provider = Mount(cfg);
        Console.Error.WriteLine($"mounted {provider.Files.Count} files");
        var report = ExtractAll(provider, cfg.OutputDir, only,
            (f, t) => Console.Error.WriteLine($"[{f * 100,5:F1}%] {t}"));
        foreach (var f in report.Failures.Take(20)) Console.Error.WriteLine("FAIL " + f);
        // hand-rolled writer: reflection JsonSerializer is not trim-safe (see Config.Load)
        using (var ms = new MemoryStream())
        {
            using var w = new System.Text.Json.Utf8JsonWriter(ms);
            w.WriteStartObject();
            w.WriteNumber("Skels", report.Skels);
            w.WriteNumber("Atlases", report.Atlases);
            w.WriteNumber("Textures", report.Textures);
            w.WriteNumber("Recipes", report.Recipes);
            w.WriteStartArray("Failures");
            foreach (var f in report.Failures) w.WriteStringValue(f);
            w.WriteEndArray();
            w.WriteEndObject();
            w.Flush();
            Console.WriteLine(System.Text.Encoding.UTF8.GetString(ms.ToArray()));
        }
        return report.Failures.Count == 0 ? 0 : 1;
    }
}
