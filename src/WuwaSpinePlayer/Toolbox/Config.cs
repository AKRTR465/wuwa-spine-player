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

    public static Config Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var cfg = System.Text.Json.JsonSerializer.Deserialize<Config>(File.ReadAllText(ConfigPath),
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (cfg != null)
                {
                    if (string.IsNullOrWhiteSpace(cfg.OutputDir))
                        cfg.OutputDir = Path.Combine(AppContext.BaseDirectory, "Output");
                    return cfg;
                }
            }
        }
        catch { /* fall through to defaults */ }
        return new Config { OutputDir = Path.Combine(AppContext.BaseDirectory, "Output") };
    }

    public void Save()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(this,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(ConfigPath, json);
    }
}
