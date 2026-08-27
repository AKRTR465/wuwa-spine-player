using System.Text.Json;

namespace WuwaSpinePlayer;

/// <summary>
/// Golden test: run RecipeBuilder over every prefab export JSON in the unpacked
/// tree and semantic-diff against the vendored golden recipes in tests/golden/.
///
/// Usage: WuwaSpinePlayer recipe-test [singlePrefabName] [--unpack <dir>] [--golden <dir>]
/// Exit code 0 = all matched.
/// </summary>
internal static class RecipeGoldenTest
{
    // repo layout defaults; overridable for CI / other machines.
    // BaseDirectory = <repo>/src/WuwaSpinePlayer/bin/<cfg>/<tfm>/ -> up 5 = repo,
    // up 6 = repo parent (sibling wuwa_unpacked fmodel tree).
    private static string UnpackRoot { get; set; } =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "wuwa_unpacked"));
    private static string GoldenDir { get; set; } =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tests", "golden", "recipes"));
    private static string PrefabList { get; set; } =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tests", "golden", "prefab_list.txt"));

    public static int Run(IReadOnlyList<string> args)
    {
        // optional --unpack/--golden/--list overrides
        var consumed = new HashSet<int>(); // value slots, so they are not mistaken for onlyName
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] == "--unpack" && i + 1 < args.Count) { UnpackRoot = Path.GetFullPath(args[++i]); consumed.Add(i); }
            else if (args[i] == "--golden" && i + 1 < args.Count) { GoldenDir = Path.GetFullPath(args[++i]); consumed.Add(i); }
            else if (args[i] == "--list" && i + 1 < args.Count) { PrefabList = Path.GetFullPath(args[++i]); consumed.Add(i); }
        }
        var onlyName = args.Where((a, i) => !a.StartsWith("--") && !consumed.Contains(i)).FirstOrDefault();
        return RunInner(onlyName);
    }

    private static int RunInner(string? onlyName)
    {
        var pkgs = File.ReadAllLines(PrefabList)
            .Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (onlyName != null)
            pkgs = pkgs.Where(p => p.EndsWith("/" + onlyName + ".uasset")).ToList();

        int pass = 0, fail = 0, miss = 0;
        foreach (var pkg in pkgs)
        {
            var name = pkg[..^".uasset".Length].Split('/').Last();
            var exportJson = Path.Combine(UnpackRoot, pkg[..^".uasset".Length] + ".json");
            var goldenPath = Path.Combine(GoldenDir, name + ".json");
            if (!File.Exists(exportJson)) { Console.WriteLine($"MISS-EXPORT {name}"); miss++; continue; }
            if (!File.Exists(goldenPath)) { Console.WriteLine($"MISS-GOLDEN {name}"); miss++; continue; }
            try
            {
                var actual = RecipeBuilder.BuildFromFile(exportJson);
                var diff = FirstDiff(actual, File.ReadAllText(goldenPath));
                if (diff == null) { pass++; }
                else { fail++; Console.WriteLine($"FAIL {name}: {diff}"); }
            }
            catch (Exception e)
            {
                fail++;
                Console.WriteLine($"ERR  {name}: {e.Message}");
            }
        }
        Console.WriteLine($"== pass={pass} fail={fail} miss={miss} total={pkgs.Count}");
        return fail == 0 && miss == 0 ? 0 : 1;
    }

    /// <summary>Semantic JSON diff: key-order insensitive, float tolerance 1e-4. Returns null when equal.</summary>
    public static string? FirstDiff(string actualJson, string expectedJson)
    {
        using var a = JsonDocument.Parse(actualJson);
        using var e = JsonDocument.Parse(expectedJson);
        return DiffElem(a.RootElement, e.RootElement, "$");
    }

    private static string? DiffElem(JsonElement a, JsonElement e, string path)
    {
        // numbers compare with tolerance regardless of int/float flavor
        if (a.ValueKind == JsonValueKind.Number && e.ValueKind == JsonValueKind.Number)
        {
            var da = a.GetDouble(); var de = e.GetDouble();
            if (Math.Abs(da - de) > 1e-4 * Math.Max(1, Math.Abs(de)))
                return $"{path}: {da} != {de}";
            return null;
        }
        if (a.ValueKind != e.ValueKind)
            return $"{path}: kind {a.ValueKind} != {e.ValueKind}";
        switch (a.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                {
                    if (!a.TryGetProperty(p.Name, out var av)) return $"{path}.{p.Name}: missing in actual";
                    var d = DiffElem(av, p.Value, path + "." + p.Name);
                    if (d != null) return d;
                }
                foreach (var p in a.EnumerateObject())
                    if (!e.TryGetProperty(p.Name, out _)) return $"{path}.{p.Name}: extra in actual";
                return null;
            case JsonValueKind.Array:
                if (a.GetArrayLength() != e.GetArrayLength())
                    return $"{path}: len {a.GetArrayLength()} != {e.GetArrayLength()}";
                for (int i = 0; i < a.GetArrayLength(); i++)
                {
                    var d = DiffElem(a[i], e[i], $"{path}[{i}]");
                    if (d != null) return d;
                }
                return null;
            case JsonValueKind.String:
                return a.GetString() == e.GetString() ? null : $"{path}: \"{a.GetString()}\" != \"{e.GetString()}\"";
            default:
                return a.GetRawText() == e.GetRawText() ? null : $"{path}: {a.GetRawText()} != {e.GetRawText()}";
        }
    }
}
