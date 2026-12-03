using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using LinxLauncher.Services;

namespace LinxLauncher.Views;

public sealed partial class SettingsGeneralPage : Page
{
    private sealed class JavaOption
    {
        public JavaInfo? Info { get; init; }
        public string? ConfiguredHome { get; init; }
        public bool Discovered { get; init; }
        public string? Home => ConfiguredHome ?? Info?.Home;
        public override string ToString() => Info is not null ? $"Java {Info.Major} · {Info.Arch} · {Home}"
            : Home is null ? "自动选择（按版本需求）" : $"已配置（无法验证） · {Home}";

        public bool Matches(string setting, string? probedHome)
        {
            var comparison = StringComparison.OrdinalIgnoreCase;
            if (string.Equals(Home, setting, comparison)) return true;
            if (Info is null) return false;
            var path = setting.Trim().Trim('"').Replace('/', '\\').TrimEnd('\\');
            return string.Equals(Info.Home, probedHome ?? path, comparison)
                || string.Equals(Path.Combine(Info.Home, "bin", "java.exe"), path, comparison)
                || string.Equals(Path.Combine(Info.Home, "bin", "javaw.exe"), path, comparison);
        }
    }

    private bool _loading = true;
    private int _javaRefresh;
    private List<JavaOption> _javaOptions = [new()];
    private string _savedPlayerName = "";
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _saveTimer;
    private bool _savePending;

    public SettingsGeneralPage()
    {
        InitializeComponent();
        var s = AppState.Settings;
        UpdateDirectorySummary();
        PlayerNameBox.Text = s.PlayerName;
        _savedPlayerName = PlayerName(s.PlayerName);
        MemorySlider.Value = Math.Clamp(s.MemoryMb, 1024, 16384);
        ThreadSlider.Value = Math.Clamp(s.DownloadThreads, 2, 24);
        MemoryValue.Text = $"{MemorySlider.Value:0} MB";
        ThreadValue.Text = $"{ThreadSlider.Value:0}";
        MirrorSwitch.IsOn = s.UseMirror;
        WidthBox.Value = s.GameWidth;
        HeightBox.Value = s.GameHeight;
        FullscreenSwitch.IsOn = s.Fullscreen;
        LaunchPolicy.SelectedIndex = (int)s.AfterLaunchPolicy;
        BeforeBackup.IsChecked = s.BackupBeforeLaunch;
        AfterBackup.IsChecked = s.BackupAfterNormalExit;
        BackupCount.Value = Math.Max(1, s.AutoBackupsToKeep);
        _loading = false;
        Loaded += async (_, _) => await RefreshJavaListAsync();
        Unloaded += (_, _) =>
        {
            _javaRefresh++;
            FlushPendingSave();
        };
    }

    private void EnvironmentCards_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wide = e.NewSize.Width >= 640;
        EnvironmentCards.ColumnSpacing = wide ? 12 : 0;
        EnvironmentCards.ColumnDefinitions[1].Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(JavaCard, wide ? 1 : 0);
        Grid.SetRow(JavaCard, wide ? 0 : 1);

        double editorWidth = e.NewSize.Width < 600 ? 220 : 300;
        ThreadEditor.Width = Math.Min(260, editorWidth);
        MemoryEditor.Width = editorWidth;
        PlayerNameEditor.Width = editorWidth;
        WindowSizeEditor.Width = editorWidth;
    }

    private void UpdateDirectorySummary()
    {
        GameDirBox.Text = Paths.GameDir;
        ToolTipService.SetToolTip(GameDirBox, Paths.GameDir);
        DirectoryStatus.Text = Directory.Exists(Paths.GameDir) ? "目录已就绪" : "目录不可访问";
    }

    private void InfoCardSurface_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 大图标只是装饰，裁切在卡片边界内，不参与前景控件的交互。
        ((Grid)sender).Clip = new RectangleGeometry
        {
            Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height)
        };
    }

    private async Task RefreshJavaListAsync(bool scan = true, bool notify = false)
    {
        int refresh = ++_javaRefresh;
        var home = AppState.Settings.JavaHome;
        JavaBox.IsEnabled = false;
        JavaStatus.Text = "正在检测 Java…";
        try
        {
            var (detected, runtime) = await Task.Run(() => (scan ? JavaService.Detect(true) : null, JavaService.Probe(home)));
            if (refresh != _javaRefresh) return;

            if (detected is not null)
            {
                _javaOptions = [new()];
                _javaOptions.AddRange(detected.Select(j => new JavaOption { Info = j, Discovered = true }));
            }
            var selected = _javaOptions[0];
            if (!string.IsNullOrWhiteSpace(home))
            {
                int index = _javaOptions.FindIndex(option => option.Matches(home, runtime?.Home));
                selected = new JavaOption
                {
                    ConfiguredHome = home,
                    Info = runtime,
                    Discovered = index >= 0 && _javaOptions[index].Discovered
                };
                if (index >= 0) _javaOptions[index] = selected;
                else _javaOptions.Add(selected);
            }

            bool wasLoading = _loading;
            _loading = true;
            try
            {
                UiList.Fill(JavaBox, _javaOptions);
                JavaBox.SelectedItem = selected;
            }
            finally { _loading = wasLoading; }
            UpdateJavaSummary();
            if (notify)
            {
                int count = _javaOptions.Count(option => option.Info is not null);
                MainWindow.Instance?.Toast(count > 0 ? $"检测到 {count} 个 Java 运行时" : "没有检测到 Java");
            }
        }
        catch (Exception ex)
        {
            if (refresh != _javaRefresh) return;
            JavaSummary.Text = string.IsNullOrWhiteSpace(home) ? "按版本自动选择" : "自定义运行时";
            JavaDetails.Text = "";
            JavaPath.Text = home ?? "";
            ToolTipService.SetToolTip(JavaPath, JavaPath.Text);
            JavaStatus.Text = $"Java 检测失败：{ex.Message}";
        }
        finally
        {
            if (refresh == _javaRefresh) JavaBox.IsEnabled = true;
        }
    }

    private void UpdateJavaSummary()
    {
        var selected = JavaBox.SelectedItem as JavaOption;
        if (selected?.Home is null)
        {
            var detected = _javaOptions.Where(o => o.Discovered).Select(o => o.Info).OfType<JavaInfo>().ToList();
            JavaSummary.Text = "按版本自动选择";
            JavaDetails.Text = detected.Count == 0
                ? "根据游戏要求匹配合适的运行时。"
                : "已发现 " + string.Join(" / ", detected.Select(j => $"Java {j.Major}").Distinct());
            JavaPath.Text = "启动时按游戏版本确定运行时与路径。";
            JavaStatus.Text = detected.Count == 0 ? "尚未检测到 Java" : $"已检测到 {detected.Count} 个运行时";
        }
        else
        {
            var info = selected.Info;
            JavaSummary.Text = info is null ? "自定义运行时" : $"Java {info.Major}";
            JavaDetails.Text = info is null ? "保留已配置的 Java 路径。" : $"{info.Version} · {info.Arch}";
            JavaPath.Text = selected.Home;
            JavaStatus.Text = info is null ? "无法验证此 Java，请检查路径及 bin\\java.exe" : "已验证此运行时";
        }
        ToolTipService.SetToolTip(JavaPath, JavaPath.Text);
    }

    private void Memory_Changed(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (MemoryValue is null) return;
        MemoryValue.Text = $"{e.NewValue:0} MB";
        if (_loading) return;
        AppState.Settings.MemoryMb = (int)e.NewValue;
        ScheduleSave();
    }

    private void Thread_Changed(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (ThreadValue is null) return;
        ThreadValue.Text = $"{e.NewValue:0}";
        if (_loading) return;
        AppState.Settings.DownloadThreads = (int)e.NewValue;
        ScheduleSave();
    }

    private void Mirror_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Endpoints.UseMirror = MirrorSwitch.IsOn;
        AppState.Settings.UseMirror = MirrorSwitch.IsOn;
        ScheduleSave();
    }

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker,
                WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Instance));

            var folder = await picker.PickSingleFolderAsync();
            if (folder is null || _importCancellation != null) return;

            var oldDirectory = Paths.GameDir;
            var oldSetting = AppState.Settings.GameDir;
            try
            {
                Paths.GameDir = folder.Path;
                AppState.Settings.GameDir = Paths.GameDir;
                if (!SettingsService.TrySave()) throw new IOException("无法保存游戏目录设置。");
            }
            catch
            {
                AppState.Settings.GameDir = oldSetting;
                Paths.GameDir = oldDirectory;
                throw;
            }
            ClearImportPreview();
            ImportHost.Children.Clear();
            AppState.RefreshInstalled();
            UpdateDirectorySummary();
            MainWindow.Instance?.Toast("已切换游戏目录");
        }
        catch (Exception ex)
        {
            MainWindow.Instance?.Toast("选择目录失败：" + ex.Message, true);
        }
    }

    private async void RescanJava_Click(object sender, RoutedEventArgs e)
    {
        if (JavaBox.IsEnabled) await RefreshJavaListAsync(notify: true);
    }

    private static string PlayerName(string text) => string.IsNullOrWhiteSpace(text) ? "Steve" : text.Trim();

    private void PlayerName_Changed(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        PlayerNameSaveButton.IsEnabled = PlayerName(PlayerNameBox.Text) != _savedPlayerName;
    }

    private void SavePlayerName_Click(object sender, RoutedEventArgs e)
    {
        var s = AppState.Settings;
        string previous = s.PlayerName;
        s.PlayerName = PlayerName(PlayerNameBox.Text);
        if (!SettingsService.TrySave())
        {
            s.PlayerName = previous;
            MainWindow.Instance?.Toast("保存失败，请检查配置目录权限后重试。", true);
            return;
        }
        _savedPlayerName = s.PlayerName;
        AccountService.RenameCurrentOffline(s.PlayerName);
        MainWindow.Instance?.RefreshAccountUi();
        PlayerNameSaveButton.IsEnabled = false;
        MainWindow.Instance?.Toast("已保存");
    }

    private async void Java_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || JavaBox.SelectedItem is not JavaOption selected) return;
        AppState.Settings.JavaHome = selected.Home;
        ScheduleSave();
        if (selected.Home is null) UpdateJavaSummary();
        else await RefreshJavaListAsync(scan: false);
    }

    private void Fullscreen_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        AppState.Settings.Fullscreen = FullscreenSwitch.IsOn;
        ScheduleSave();
    }

    private void WindowSize_Changed(NumberBox sender, NumberBoxValueChangedEventArgs e)
    {
        if (_loading || double.IsNaN(e.NewValue)) return;
        if (sender == WidthBox) AppState.Settings.GameWidth = (int)e.NewValue;
        else AppState.Settings.GameHeight = (int)e.NewValue;
        ScheduleSave();
    }

    private void PolicyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || LaunchPolicy.SelectedIndex < 0) return;
        var settings = AppState.Settings;
        var previous = settings.AfterLaunchPolicy;
        var selected = (AfterLaunchPolicy)LaunchPolicy.SelectedIndex;
        if (selected == previous) return;
        settings.AfterLaunchPolicy = selected;
        if (SettingsService.TrySave()) return;
        settings.AfterLaunchPolicy = previous;
        LaunchPolicy.SelectedIndex = (int)previous;
        MainWindow.Instance?.Toast("无法保存启动偏好，请检查配置目录权限。", true);
    }

    private void BackupChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        AppState.Settings.BackupBeforeLaunch = BeforeBackup.IsChecked == true;
        AppState.Settings.BackupAfterNormalExit = AfterBackup.IsChecked == true;
        ScheduleSave();
    }

    private void BackupCount_Changed(NumberBox sender, NumberBoxValueChangedEventArgs e)
    {
        if (_loading) return;
        int count = double.IsFinite(e.NewValue) ? (int)Math.Clamp(Math.Round(e.NewValue), 1, int.MaxValue) : Math.Max(1, AppState.Settings.AutoBackupsToKeep);
        sender.Value = count;
        AppState.Settings.AutoBackupsToKeep = count;
        ScheduleSave();
    }

    private void ScheduleSave()
    {
        _savePending = true;
        if (_saveTimer is null)
        {
            _saveTimer = DispatcherQueue.CreateTimer();
            _saveTimer.Interval = TimeSpan.FromMilliseconds(250);
            _saveTimer.IsRepeating = false;
            _saveTimer.Tick += (_, _) => FlushPendingSave();
        }
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void FlushPendingSave()
    {
        if (!_savePending) return;
        _saveTimer?.Stop();
        _savePending = !SettingsService.TrySave();
        if (_savePending)
            MainWindow.Instance?.Toast("保存失败，请检查配置目录权限后重试。", true);
    }
}
