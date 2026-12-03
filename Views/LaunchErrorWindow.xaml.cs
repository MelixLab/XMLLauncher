using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using LinxLauncher.Services;

namespace LinxLauncher.Views;

/// <summary>
/// 游戏异常退出窗口。是**独立窗口**：游戏跑起来之后启动器已经最小化到托盘了，
/// 挂在主窗口上的 ContentDialog 根本看不见。
/// 同一会话的详情窗口可重用。
/// </summary>
public sealed partial class LaunchErrorWindow : Window
{
    private static readonly Dictionary<Guid, LaunchErrorWindow> Open = new();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private readonly LaunchErrorInfo _info;
    private bool _sized;

    public LaunchErrorWindow(LaunchErrorInfo info)
    {
        InitializeComponent();
        _info = info;

        Title = HeadingText.Text = info.Title;
        SummaryText.Text = string.IsNullOrWhiteSpace(info.Summary)
            ? "游戏进程没有正常结束。"
            : info.Summary;

        // 崩溃原因：能从 crash-report / 日志里解析出来就展示，解析不出来就整块不出现
        var crash = info.CrashDetail?.Trim();
        var advice = info.Advice?.Trim();

        if (!string.IsNullOrEmpty(crash) || !string.IsNullOrEmpty(advice))
        {
            CrashBlock.Visibility = Visibility.Visible;
            CrashText.Text = string.IsNullOrEmpty(crash) ? "没能从日志里解析出具体原因。" : crash!;

            if (!string.IsNullOrEmpty(advice))
            {
                AdviceText.Text = "建议：" + advice;
                AdviceText.Visibility = Visibility.Visible;
            }
        }

        VersionValue.Text = string.IsNullOrWhiteSpace(info.VersionId) ? "—" : info.VersionId!;
        ExitValue.Text = info.ExitCode is { } code ? $"{code}  ({DescribeExitCode(code)})" : "未取得";
        LogPathValue.Text = string.IsNullOrWhiteSpace(info.LogFile) ? "—" : info.LogFile!;

        LogText.Text = Preview(info);
        InstanceButton.Visibility = info.InstanceId.HasValue ? Visibility.Visible : Visibility.Collapsed;
        ExportButton.IsEnabled = info.SessionId != Guid.Empty;
        OpenLogButton.IsEnabled = File.Exists(info.LogFile);

        // 尺寸要等窗口激活后再设，否则会被 WinUI 的默认 1024×768 盖掉。
        Activated += (_, _) =>
        {
            if (_sized) return;
            _sized = true;
            ApplyWindowSize();

            // 这是独立窗口，主窗口的字体遍历扫不到它，自己套一遍
            FontService.Apply(Content as DependencyObject);
            // 日志保留等宽排版，避免正文的 Noto 切换覆盖诊断信息的列对齐。
            LogText.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas");

            var fix = DispatcherQueue.CreateTimer();
            fix.Interval = TimeSpan.FromMilliseconds(220);
            fix.IsRepeating = false;
            fix.Tick += (_, _) => { fix.Stop(); ApplyWindowSize(); };
            fix.Start();
        };

        Closed += (_, _) =>
        {
            if (Open.GetValueOrDefault(info.SessionId) == this) Open.Remove(info.SessionId);
        };
    }

    private void ApplyWindowSize()
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

            // 和主窗口一样：优先用 XamlRoot 的缩放比，GetDpiForWindow 在窗口刚建好时可能是 96
            double scale = 0;
            if (Content?.XamlRoot is { } root && root.RasterizationScale > 0)
                scale = root.RasterizationScale;
            if (scale <= 0.1)
            {
                var dpi = GetDpiForWindow(hwnd);
                scale = dpi > 0 ? dpi / 96.0 : 1.0;
            }

            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;

            int w = Math.Min((int)Math.Round(660 * scale), area.Width - 60);
            int h = Math.Min((int)Math.Round(640 * scale), area.Height - 60);

            AppWindow.ResizeClient(new SizeInt32(w, h));
            AppWindow.Move(new PointInt32(
                area.X + (area.Width - w) / 2,
                area.Y + (area.Height - h) / 2));
        }
        catch (Exception ex)
        {
            Log.Error("LaunchErrorWindow", ex);
        }
    }

    /// <summary>弹出报错窗口（UI 线程调用）。</summary>
    public static void ShowError(LaunchErrorInfo info)
    {
        try
        {
            if (Open.TryGetValue(info.SessionId, out var previous)) previous.Close();

            var win = new LaunchErrorWindow(info);
            Open[info.SessionId] = win;
            win.Activate();
        }
        catch (Exception ex)
        {
            Log.Error("LaunchErrorWindow", ex);
        }
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var file = _info.LogFile;
            if (!string.IsNullOrWhiteSpace(file) && File.Exists(file))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file}\"") { UseShellExecute = true });
                return;
            }

            OpenLogButton.IsEnabled = false;
        }
        catch (Exception ex)
        {
            Log.Error("LaunchErrorWindow", ex);
        }
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(LogText.Text);
            Clipboard.SetContent(package);

            CopyButton.Content = "已复制";
        }
        catch (Exception ex)
        {
            Log.Error("LaunchErrorWindow", ex);
            CopyButton.Content = "复制失败";
        }
    }

    private void Instance_Click(object sender, RoutedEventArgs e)
    {
        if (_info.InstanceId is not Guid id || MainWindow.Instance == null) return;
        try
        {
            var target = AppState.Instances.Capture(id);
            if (target.LibraryRoot.Status != RootStatus.Available || target.VersionRoot.Status != RootStatus.Available ||
                target.GameRoot.Status != RootStatus.Available) throw new IOException();
            TrayService.ShowMainWindow();
            MainWindow.Instance.NavigateTo("versions", id);
            Close();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        { InstanceButton.Content = "原实例已移除或暂不可用"; }
    }

    private static string Preview(LaunchErrorInfo info) => info.Header + info.LogTail;

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var input = await Task.Run(_info.OpenExport);
            long length = input.Length;
            var preview = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                Height = 260, FontFamily = LogText.FontFamily, Header = "导出内容" };
            var previous = new Button { Content = "上一页" };
            var next = new Button { Content = "下一页" };
            const int pageSize = 16384;
            long page = 0;
            void ShowPage()
            {
                long Boundary(long offset)
                {
                    if (offset >= length) return length;
                    input.Position = offset;
                    while (offset < length && (input.ReadByte() & 0xC0) == 0x80) offset++;
                    return offset;
                }
                var start = Boundary(page * pageSize);
                int count = (int)(Boundary((page + 1) * pageSize) - start);
                var bytes = new byte[count];
                input.Position = start;
                input.ReadExactly(bytes);
                preview.Text = Encoding.UTF8.GetString(bytes);
                previous.IsEnabled = page > 0;
                next.IsEnabled = start + count < length;
            }
            previous.Click += (_, _) => { page--; ShowPage(); };
            next.Click += (_, _) => { page++; ShowPage(); };
            var navigation = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            navigation.Children.Add(previous); navigation.Children.Add(next);
            var panel = new StackPanel { Spacing = 8 }; panel.Children.Add(preview);
            if (length > pageSize) panel.Children.Add(navigation);
            ShowPage();
            var confirm = new ContentDialog { XamlRoot = Content.XamlRoot, Title = "预览本次日志", Content = panel,
                PrimaryButtonText = "选择导出位置", CloseButtonText = "取消" };
            FontService.ApplyToDialog(confirm);
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = $"session-{_info.SessionId:N}" };
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            picker.FileTypeChoices.Add("文本日志", [".txt"]);
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;
            var historyRoot = Path.GetFullPath(Path.Combine(Paths.AppData, "sessions")) + Path.DirectorySeparatorChar;
            if (Path.GetFullPath(file.Path).StartsWith(historyRoot, StringComparison.OrdinalIgnoreCase))
            { ExportButton.Content = "请选择记录目录外的位置"; return; }
            using var transaction = await file.OpenTransactedWriteAsync();
            using var output = transaction.Stream.AsStreamForWrite();
            output.SetLength(0);
            input.Position = 0;
            await input.CopyToAsync(output);
            await output.FlushAsync();
            await transaction.CommitAsync();
            ExportButton.Content = "已导出";
        }
        catch (Exception ex) { ExportButton.Content = "导出失败"; Log.Warn("导出本次日志：" + ex.GetType().Name); }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>退出码翻成人话（只认常见的几个，认不出来就报十六进制）。</summary>
    private static string DescribeExitCode(int code) => code switch
    {
        -1073741819 => "0xC0000005 访问冲突",
        -1073740791 => "0xC0000409 栈溢出 / 安全异常",
        -1073740940 => "0xC0000374 堆损坏",
        -1073741571 => "0xC00000FD 栈溢出",
        -1073741515 => "0xC0000135 缺少 DLL",
        -1 => "0xFFFFFFFF",
        1 => "一般错误",
        _ => $"0x{code:X}"
    };
}
