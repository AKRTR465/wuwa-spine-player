using System.Text.Json;

namespace WuwaSpinePlayer;

/// <summary>
/// App config, persisted as config.json next to the exe.
/// AES key is the only secret; stored locally in plain text (same as FModel does).
/// </summary>
internal sealed class DynamicKeyEntry
{
    public string Guid { get; set; } = "";
    public string Key { get; set; } = "";
}

internal sealed class Config
{
    public string PaksDir { get; set; } = "";
    public string OutputDir { get; set; } = "";
    /// <summary>GUI 导出帧/导出视频的输出目录（默认 exe 旁的 exports\）。</summary>
    public string ExportDir { get; set; } = "";
    public string UeVersion { get; set; } = "GAME_WutheringWaves";
    public string? AesKey { get; set; }
    public string? MappingsFile { get; set; }
    /// <summary>Per-pak GUID keys (wuwa has hundreds). Optional; inline list…</summary>
    public List<DynamicKeyEntry>? DynamicKeys { get; set; }
    /// <summary>…or a path to a JSON file holding the same list.</summary>
    public string? DynamicKeysFile { get; set; }

    public static string ConfigPath => Path.Combine(AppContext.BaseDirectory, "config.json");

    public bool IsUsable =>
        !string.IsNullOrWhiteSpace(PaksDir) && Directory.Exists(PaksDir) &&
        !string.IsNullOrWhiteSpace(AesKey) &&
        !string.IsNullOrWhiteSpace(OutputDir);

    // Load/Save are hand-rolled JsonDocument/Utf8JsonWriter code, NOT
    // JsonSerializer reflection: under PublishTrimmed the reflection serializer
    // silently loses properties (setters stripped) and Config falls back to
    // defaults — the trimmed publish exe "forgot" config.json entirely
    // (caught by running e2e against the publish artifact). Hand-written
    // parsing behaves identically at every trim level.
    public static Config Load()
    {
        var cfg = new Config();
        try
        {
            if (!File.Exists(ConfigPath)) return WithDefaultOutput(cfg);
            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath));
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return WithDefaultOutput(cfg);
            foreach (var p in r.EnumerateObject())
            {
                switch (p.Name.ToLowerInvariant())
                {
                    case "paksdir" when p.Value.ValueKind == JsonValueKind.String:
                        cfg.PaksDir = p.Value.GetString() ?? ""; break;
                    case "outputdir" when p.Value.ValueKind == JsonValueKind.String:
                        cfg.OutputDir = p.Value.GetString() ?? ""; break;
                    case "exportdir" when p.Value.ValueKind == JsonValueKind.String:
                        cfg.ExportDir = p.Value.GetString() ?? ""; break;
                    case "ueversion" when p.Value.ValueKind == JsonValueKind.String:
                        cfg.UeVersion = p.Value.GetString() ?? cfg.UeVersion; break;
                    case "aeskey" when p.Value.ValueKind == JsonValueKind.String:
                        cfg.AesKey = p.Value.GetString(); break;
                    case "mappingsfile" when p.Value.ValueKind == JsonValueKind.String:
                        cfg.MappingsFile = p.Value.GetString(); break;
                    case "dynamickeysfile" when p.Value.ValueKind == JsonValueKind.String:
                        cfg.DynamicKeysFile = p.Value.GetString(); break;
                    case "dynamickeys" when p.Value.ValueKind == JsonValueKind.Array:
                        cfg.DynamicKeys = p.Value.EnumerateArray()
                            .Where(e => e.ValueKind == JsonValueKind.Object)
                            .Select(e => new DynamicKeyEntry
                            {
                                Guid = e.TryGetProperty("Guid", out var g) ? g.GetString() ?? "" : "",
                                Key = e.TryGetProperty("Key", out var k) ? k.GetString() ?? "" : "",
                            })
                            .ToList();
                        break;
                }
            }
            return WithDefaultOutput(cfg);
        }
        catch { /* malformed file -> defaults */ }
        return WithDefaultOutput(cfg);
    }

    private static Config WithDefaultOutput(Config cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.OutputDir))
            cfg.OutputDir = Path.Combine(AppContext.BaseDirectory, "Output");
        if (string.IsNullOrWhiteSpace(cfg.ExportDir))
            cfg.ExportDir = Path.Combine(AppContext.BaseDirectory, "exports");
        return cfg;
    }

    public void Save()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("PaksDir", PaksDir);
            w.WriteString("OutputDir", OutputDir);
            w.WriteString("ExportDir", ExportDir);
            w.WriteString("UeVersion", UeVersion);
            if (AesKey != null) w.WriteString("AesKey", AesKey);
            if (MappingsFile != null) w.WriteString("MappingsFile", MappingsFile);
            if (DynamicKeysFile != null) w.WriteString("DynamicKeysFile", DynamicKeysFile);
            if (DynamicKeys != null)
            {
                w.WriteStartArray("DynamicKeys");
                foreach (var dk in DynamicKeys)
                {
                    w.WriteStartObject();
                    w.WriteString("Guid", dk.Guid);
                    w.WriteString("Key", dk.Key);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();
        }
        File.WriteAllText(ConfigPath, System.Text.Encoding.UTF8.GetString(ms.ToArray()));
    }
}
