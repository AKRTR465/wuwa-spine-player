using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace WuwaSpinePlayer;

/// <summary>
/// Embedded settings (old toolbox's settings.html, M5): edit config.json
/// fields (PaksDir / AES key / output dir / dynamic keys file), save, and
/// optionally run the pak extraction in the background with a progress bar —
/// the old page's "保存并开始解包" flow. Opens from MainWindow's 设置 button.
/// </summary>
public partial class SettingsWindow : Window
{
    private TextBox? _paks, _key, _out, _dkeys, _exp;
    private TextBlock? _msg;
    private ProgressBar? _bar;
    private Button? _go;

    // one shared job: reopening the window reattaches to a running extract
    private static ExtractJob _job = new();

    public SettingsWindow()
    {
        InitializeComponent();
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
        _paks = this.FindControl<TextBox>("PaksBox");
        _key = this.FindControl<TextBox>("KeyBox");
        _out = this.FindControl<TextBox>("OutBox");
        _exp = this.FindControl<TextBox>("ExpBox");
        _dkeys = this.FindControl<TextBox>("DkeysBox");
        _msg = this.FindControl<TextBlock>("MsgLabel");
        _bar = this.FindControl<ProgressBar>("Progress");
        _go = this.FindControl<Button>("GoButton");

        var cfg = Config.Load();
        if (_paks != null) _paks.Text = cfg.PaksDir ?? "";
        if (_key != null) _key.Text = cfg.AesKey ?? "";
        if (_out != null) _out.Text = cfg.OutputDir ?? "";
        if (_exp != null) _exp.Text = cfg.ExportDir ?? "";
        if (_dkeys != null) _dkeys.Text = cfg.DynamicKeysFile ?? "";

        _job.Changed += Refresh; // progress updates while open
        Refresh();
        if (_job.State == "running") SetBusy(true);
    }

    private void SetBusy(bool busy)
    {
        if (_go != null) _go.IsEnabled = !busy;
    }

    private void Refresh()
    {
        if (_msg != null)
        {
            _msg.Text = _job.Text;
            _msg.Foreground = new SolidColorBrush(Color.Parse(_job.State == "error" ? "#FF6A6A" : "#3A9DB8"));
        }
        if (_bar != null)
        {
            _bar.IsVisible = _job.State == "running";
            _bar.Value = _job.Frac * 100;
        }
        if (_job.State == "done") SetBusy(false);
    }

    private void OnSaveOnly(object? sender, RoutedEventArgs e) => Save();

    /// <summary>导出目录的"浏览…"：系统文件夹选择器，结果填回 ExpBox。</summary>
    private async void OnBrowseExport(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = "选择导出目录", AllowMultiple = false });
        if (folders.Count > 0 && _exp != null && folders[0].TryGetLocalPath() is string p)
            _exp.Text = p;
    }

    private void OnSaveAndExtract(object? sender, RoutedEventArgs e)
    {
        if (!Save()) return;
        if (_job.State == "running") return; // already going
        SetBusy(true);
        _job.Start();
    }

    private bool Save()
    {
        var cfg = Config.Load();
        cfg.PaksDir = _paks?.Text?.Trim() ?? "";
        cfg.AesKey = string.IsNullOrWhiteSpace(_key?.Text) ? null : _key.Text.Trim();
        cfg.OutputDir = string.IsNullOrWhiteSpace(_out?.Text) ? Path.Combine(AppContext.BaseDirectory, "Output") : _out.Text.Trim();
        cfg.ExportDir = string.IsNullOrWhiteSpace(_exp?.Text) ? Path.Combine(AppContext.BaseDirectory, "exports") : _exp.Text.Trim();
        cfg.DynamicKeysFile = string.IsNullOrWhiteSpace(_dkeys?.Text) ? null : _dkeys.Text.Trim();
        try
        {
            cfg.Save();
            if (_msg != null) { _msg.Text = "已保存 config.json"; _msg.Foreground = new SolidColorBrush(Color.Parse("#3A9DB8")); }
            return true;
        }
        catch (Exception ex)
        {
            if (_msg != null) { _msg.Text = "保存失败: " + ex.Message; _msg.Foreground = new SolidColorBrush(Color.Parse("#FF6A6A")); }
            return false;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _job.Changed -= Refresh;
        base.OnClosed(e);
    }

    // --- background extract (old AssetServer.StartExtract port) ---------------

    public sealed class ExtractJob
    {
        public string State = "idle"; // idle|running|done|error
        public double Frac;
        public string Text = "";
        public event Action? Changed;

        public void Start()
        {
            State = "running"; Frac = 0; Text = "挂载 pak…";
            var cfg = Config.Load();
            Changed?.Invoke();
            Task.Run(() =>
            {
                try
                {
                    var provider = Unpacker.Mount(cfg);
                    var report = Unpacker.ExtractAll(provider, cfg.OutputDir, null,
                        (f, t) => { Frac = f; Text = t; Changed?.Invoke(); });
                    State = "done"; Frac = 1;
                    Text = $"skel={report.Skels} atlas={report.Atlases} 贴图={report.Textures} recipes={report.Recipes}"
                        + (report.Failures.Count > 0 ? $"（{report.Failures.Count} 项失败，详见 CLI）" : "");
                }
                catch (Exception e)
                {
                    State = "error"; Text = e.Message;
                }
                Changed?.Invoke();
            });
        }
    }
}
