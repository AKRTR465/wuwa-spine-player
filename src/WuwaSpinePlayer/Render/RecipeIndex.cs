namespace WuwaSpinePlayer.Render;

/// <summary>Recipe names on disk (OutputDir/recipes/*.json) — the old
/// /api/recipes endpoint inlined (rewrite-plan §6).</summary>
public static class RecipeIndex
{
    public static List<string> Names(string outputDir)
    {
        var dir = Path.Combine(outputDir, "recipes");
        if (!Directory.Exists(dir)) return new List<string>();
        return Directory.EnumerateFiles(dir, "*.json")
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .Where(n => n.Length > 0)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
