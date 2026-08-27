using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using WuwaSpinePlayer.Render;

namespace WuwaSpinePlayer;

public partial class MainWindow : Window
{
    private AppStage? _stage;
    private bool _panelCollapsed;
    private string _status = "-";
    private bool _exporting;

    public MainWindow()
    {
        InitializeComponent();
    }

    private T? Find<T>(string name) where T : Control => this.FindControl<T>(name);

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
        _stage = Find<AppStage>("Stage");
        if (_stage == null) return;

        // backend/recipe + fps merged into one status line on the top-right
        _stage.BackendChanged += b =>
        {
            _status = b;
            var s = Find<TextBlock>("StatusLabel"); if (s != null) s.Text = b;
        };
        _stage.FpsChanged += f =>
        {
            var s = Find<TextBlock>("StatusLabel"); if (s != null) s.Text = $"{_status} · fps {f:F0}";
            var t = Find<TextBlock>("TimeLabel");
            if (t != null && _stage.Content != null) t.Text = $"t={_stage.Content.Time:0.0}";
        };
        _stage.ContentChanged += RebuildPanel;

        // recipe picker (independent of config failures: stage already guards)
        try
        {
            var box = Find<ComboBox>("RecipeBox");
            if (box != null)
            {
                var names = RecipeIndex.Names(Config.Load().OutputDir);
                box.ItemsSource = names;
                box.SelectedItem = names.Contains(AppStage.RecipeName) ? AppStage.RecipeName : names.FirstOrDefault();
                box.SelectionChanged += (_, _) =>
                {
                    if (box.SelectedItem is string n && n != AppStage.RecipeName)
                        _stage.LoadRecipe(n);
                };
            }
        }
        catch { /* no config: picker stays empty, stage shows the test pattern */ }

        var pause = Find<ToggleButton>("PauseButton");
        if (pause != null) pause.IsCheckedChanged += (_, _) =>
        {
            if (_stage.Content != null) _stage.Content.Paused = pause.IsChecked == true;
            pause.Content = pause.IsChecked == true ? "▶ 播放" : "⏸ 暂停";
        };
        var speed = Find<ComboBox>("SpeedBox");
        if (speed != null) speed.SelectionChanged += (_, _) =>
        {
            if (_stage.Content != null && float.TryParse(((ComboBoxItem)speed.SelectedItem!).Content!.ToString(), out var v))
                _stage.Content.Speed = v;
        };
        var zoom = Find<ComboBox>("ZoomBox");
        if (zoom != null) zoom.SelectionChanged += (_, _) =>
        {
            if (_stage.Content != null && float.TryParse(((ComboBoxItem)zoom.SelectedItem!).Content!.ToString(), out var v))
                _stage.Content.Zoom = v;
        };
        var collapse = Find<Button>("CollapseButton");
        if (collapse != null) collapse.Click += (_, _) =>
        {
            _panelCollapsed = !_panelCollapsed;
            var panel = Find<Border>("LayerPanel");
            // collapsed: show only the expand button, fully clickable
            if (panel != null) panel.Width = _panelCollapsed ? 48 : 300;
            var scroll = Find<ScrollViewer>("LayerScroll");
            if (scroll != null) scroll.IsVisible = !_panelCollapsed;
            var label = Find<TextBlock>("LayerCountLabel");
            if (label != null) label.IsVisible = !_panelCollapsed;
            collapse.Content = _panelCollapsed ? "+" : "—";
        };

        // export (old reader's footer): frame PNG + mp4 video on a worker thread
        var expFrame = Find<Button>("ExpFrameButton");
        if (expFrame != null) expFrame.Click += (_, _) => StartExport(video: false);
        var expVideo = Find<Button>("ExpVideoButton");
        if (expVideo != null) expVideo.Click += (_, _) => StartExport(video: true);

        // settings dialog (M5: old settings.html embedded; extract runs in
        // background, recipes refresh here when it finishes)
        var settings = Find<Button>("SettingsButton");
        if (settings != null) settings.Click += (_, _) =>
        {
            var dlg = new SettingsWindow();
            dlg.Closed += (_, _) => RefreshRecipePicker();
            dlg.ShowDialog(this);
        };

        // 恢复默认（底栏）：只重置界面状态，不动 config.json 路径/密钥
        var reset = Find<Button>("ResetButton");
        if (reset != null) reset.Click += (_, _) => ResetUiDefaults();
    }

    /// <summary>恢复默认界面状态（底栏"恢复默认"）：播放中、速度/缩放 1x、
    /// 导出参数回默认（帧率 30、1x 设计、时长=全时长）、右侧图层面板展开、
    /// 图层眼睛与 spine 动画回默认。config.json 的路径/密钥不受影响。</summary>
    private void ResetUiDefaults()
    {
        var content = _stage?.Content;
        var pause = Find<ToggleButton>("PauseButton");
        if (pause != null) pause.IsChecked = false; // handler unpauses + resets label
        if (content != null) content.Paused = false;
        var speed = Find<ComboBox>("SpeedBox"); if (speed != null) speed.SelectedIndex = 2;
        var zoom = Find<ComboBox>("ZoomBox"); if (zoom != null) zoom.SelectedIndex = 2;
        if (content != null) { content.Speed = 1f; content.Zoom = 1f; }
        var expFps = Find<TextBox>("ExpFps"); if (expFps != null) expFps.Text = "30";
        var expScale = Find<ComboBox>("ExpScale"); if (expScale != null) expScale.SelectedIndex = 0;
        if (_panelCollapsed)
        {
            _panelCollapsed = false;
            var panel = Find<Border>("LayerPanel"); if (panel != null) panel.Width = 300;
            var scroll = Find<ScrollViewer>("LayerScroll"); if (scroll != null) scroll.IsVisible = true;
            var label = Find<TextBlock>("LayerCountLabel"); if (label != null) label.IsVisible = true;
            var collapse = Find<Button>("CollapseButton"); if (collapse != null) collapse.Content = "—";
        }
        content?.ResetLayersToDefaults();
        RebuildPanel(); // also refills 时长 with the recipe's full duration
    }

    /// <summary>Re-read recipe names from OutputDir (also after settings/extract).</summary>
    private void RefreshRecipePicker()
    {
        var box = Find<ComboBox>("RecipeBox");
        if (box == null) return;
        try
        {
            var names = RecipeIndex.Names(Config.Load().OutputDir);
            box.ItemsSource = names;
            box.SelectedItem = names.Contains(AppStage.RecipeName) ? AppStage.RecipeName : names.FirstOrDefault();
            // a newly available recipe (first extract) also loads onto the stage
            if (box.SelectedItem is string n && n != AppStage.RecipeName)
                _stage?.LoadRecipe(n);
        }
        catch { /* output dir gone/unreadable: keep current list */ }
    }

    /// <summary>导出帧/导出视频 (cgplayer.html footer L163-175): offscreen render
    /// of the current recipe on a worker thread — the stage keeps playing (own
    /// skeletons/compositor/raster, store+graph shared read-only, see GuiExport).
    /// Progress goes to ExpProg, the result to the merged status line. No-op
    /// while another export runs.</summary>
    private async void StartExport(bool video)
    {
        var content = _stage?.Content;
        if (content == null || _exporting) return;
        _exporting = true;
        var expFrame = Find<Button>("ExpFrameButton");
        var expVideo = Find<Button>("ExpVideoButton");
        var prog = Find<ProgressBar>("ExpProg");
        if (expFrame != null) expFrame.IsEnabled = false;
        if (expVideo != null) expVideo.IsEnabled = false;
        void St(string m) { _status = m; var s = Find<TextBlock>("StatusLabel"); if (s != null) s.Text = m; }
        try
        {
            bool native = Find<ComboBox>("ExpScale")?.SelectedIndex == 1;
            string name = AppStage.RecipeName;
            double t = content.Time;
            var store = content.Store; var graph = content.Graph; var gates = content.Gates;
            string outPath;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (!video)
            {
                St($"导出帧 {name}…");
                outPath = await Task.Run(() => Export.GuiExport.Frame(store, graph, gates, name, t, native));
            }
            else
            {
                // 留空/输错 = 全时长（GuiExport.Video treats dur<=0 as MaxDur）
                double dur = double.TryParse(Find<TextBox>("ExpDur")?.Text, out var d) ? Math.Clamp(d, 0, 600) : 0;
                int fps = int.TryParse(Find<TextBox>("ExpFps")?.Text, out var f) ? Math.Clamp(f, 1, 60) : 30;
                St($"导出视频 {name} ({(dur > 0 ? $"{dur:0.#}s" : "全时长")} @{fps}fps)…");
                if (prog != null) { prog.Value = 0; prog.IsVisible = true; }
                var progress = new Progress<(int i, int total)>(p =>
                { if (prog != null) prog.Value = (double)p.i / p.total; });
                outPath = await Task.Run(() => Export.GuiExport.Video(store, graph, gates, name, t, dur, fps, native, progress));
            }
            St($"导出完成 {Path.GetFileName(outPath)} ({sw.Elapsed.TotalSeconds:0.#}s)");
        }
        catch (Exception ex) { St("导出失败: " + ex.Message); }
        finally
        {
            _exporting = false;
            if (prog != null) prog.IsVisible = false;
            if (expFrame != null) expFrame.IsEnabled = true;
            if (expVideo != null) expVideo.IsEnabled = true;
        }
    }

    /// <summary>Rebuild the layer panel rows from the current content.</summary>
    private void RebuildPanel()
    {
        var items = Find<ItemsControl>("LayerItems");
        var count = Find<TextBlock>("LayerCountLabel");
        var content = _stage?.Content;
        if (items == null) return;
        if (content == null) { items.ItemsSource = null; if (count != null) count.Text = "图层"; return; }

        if (count != null) count.Text = $"图层 ({content.DrawableLayerCount})";
        // export duration prefills with the recipe's full animation length
        // (ExportOptions.MaxDur, CLI mp4's default); user can still overtype
        var durBox = Find<TextBox>("ExpDur");
        if (durBox != null)
            durBox.Text = Export.ExportOptions.MaxDur(content.Store, content.Graph).ToString("0.#");
        // matte sprites (White/Black quads under MatteCtrl, in-engine faded by
        // level sequences we don't play): default hidden so they don't cover
        // the CG; the eye can still bring them back
        foreach (var layer in content.Layers)
            if (layer.Kind == LayerKind.Sprite) layer.Hidden = true;
        var rows = new List<Control>();
        // panel shows draw order (top of list = drawn last = visually on top)
        foreach (var layer in content.Layers.OrderByDescending(l => l.DrawOrder))
            rows.Add(BuildRow(content, layer));
        items.ItemsSource = rows;
    }

    private Control BuildRow(StageContent content, Layer layer)
    {
        var eye = new ToggleButton
        {
            IsChecked = !layer.Hidden,
            Content = !layer.Hidden ? "◆" : "◇",
            Padding = new Avalonia.Thickness(6, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Avalonia.Thickness(0),
            Foreground = !layer.Hidden ? new SolidColorBrush(Color.Parse("#22D3EE")) : new SolidColorBrush(Color.Parse("#55636E")),
            VerticalAlignment = VerticalAlignment.Center,
        };
        eye.IsCheckedChanged += (_, _) =>
        {
            content.SetLayerHidden(layer, eye.IsChecked != true);
            eye.Content = eye.IsChecked == true ? "◆" : "◇";
            eye.Foreground = eye.IsChecked == true
                ? new SolidColorBrush(Color.Parse("#22D3EE")) : new SolidColorBrush(Color.Parse("#55636E"));
        };

        var name = new TextBlock
        {
            Text = $"{layer.Name}  [{layer.KindLabel}]",
            Foreground = new SolidColorBrush(Color.Parse("#D7E3EA")),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis,
        };
        var head = new DockPanel();
        DockPanel.SetDock(eye, Dock.Left);
        head.Children.Add(eye);
        head.Children.Add(name);

        var body = new StackPanel { Spacing = 2 };
        body.Children.Add(head);

        var spine = content.SpineLayers.FirstOrDefault(e => ReferenceEquals(e.Layer, layer));
        if (spine != null && spine.Animations.Count > 0)
        {
            var anims = new ComboBox
            {
                ItemsSource = spine.Animations,
                SelectedItem = spine.CurrentAnim,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                FontSize = 12,
            };
            anims.SelectionChanged += (_, _) =>
            {
                if (anims.SelectedItem is string a && a != spine.CurrentAnim)
                    content.SetLayerAnimation(spine, a);
            };
            body.Children.Add(anims);
        }

        body.Children.Add(new TextBlock
        {
            Text = $"#{layer.DrawOrder}  {layer.Blend}  α={layer.EffAlpha:0.###}  pos=({layer.Wx:0.#},{layer.Wy:0.#})",
            Foreground = new SolidColorBrush(Color.Parse("#6E7F8C")),
            FontSize = 11,
        });

        return new Border
        {
            Child = body,
            Padding = new Avalonia.Thickness(8, 5),
            BorderBrush = new SolidColorBrush(Color.Parse("#1E2A38")),
            BorderThickness = new Avalonia.Thickness(0, 0, 0, 1),
        };
    }
}
