using LinxLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage.Pickers;

namespace LinxLauncher.Views;

public sealed partial class PlayHistoryPage : Page
{
    private PlayHistoryPreview? _preview;
    private bool _refreshing;
    private int _generation;
    private Guid? _selected;
    private bool _loaded;
    private IReadOnlyList<SessionRecord> _records = [];
    private string? _recordWarning;
    public PlayHistoryPage() => InitializeComponent();

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.NavigationMode == NavigationMode.Back && _loaded)
        {
            if (_preview == null) await Reload(refresh: true);
            return;
        }
        var route = e.Parameter as PlayingRoute;
        _loaded = false;
        _inspectDay = null;
        _selected = route?.SessionId;
        _refreshing = true;
        try { FromDate.Date = ThroughDate.Date = null; }
        finally { _refreshing = false; }
        await Load(new(route?.AccountId, route?.InstanceId), refresh: true, revealSelection: true);
    }
    protected override void OnNavigatedFrom(NavigationEventArgs e) { ++_generation; base.OnNavigatedFrom(e); }
    private static void Fill(ComboBox box, string all, IEnumerable<(string Id, string Name)> values, string? selected)
    {
        box.Items.Clear(); box.Items.Add(new ComboBoxItem { Content = all });
        var choices = values.DistinctBy(v => v.Id).ToArray();
        var duplicateNames = choices.GroupBy(v => v.Name).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        foreach (var value in choices)
            box.Items.Add(new ComboBoxItem { Content = duplicateNames.Contains(value.Name) ? $"{value.Name} · {value.Id}" : value.Name, Tag = value.Id });
        if (selected != null && !box.Items.OfType<ComboBoxItem>().Any(i => Equals(i.Tag, selected))) box.Items.Add(new ComboBoxItem { Content = selected, Tag = selected });
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, selected)) ?? box.Items[0];
    }
    private PlayHistoryScope Scope() => new((Accounts.SelectedItem as ComboBoxItem)?.Tag as string,
        Guid.TryParse((Instances.SelectedItem as ComboBoxItem)?.Tag as string, out var id) ? id : null,
        FromDate.Date is { } a ? DateOnly.FromDateTime(a.DateTime) : null, ThroughDate.Date is { } b ? DateOnly.FromDateTime(b.DateTime) : null);
    private async Task Reload(bool refresh = false)
    {
        if (_refreshing) return;
        _selected = SessionIdOf(Sessions.SelectedItem) ?? _selected;
        await Load(Scope(), refresh || !_loaded);
    }

    private async Task Load(PlayHistoryScope scope, bool refresh, bool revealSelection = false)
    {
        int generation = ++_generation;
        var snapshot = (_records, _recordWarning);
        BeginRead();
        UpdateFilterLabel(scope);
        try
        {
            var (rows, warning, preview) = await Task.Run(() =>
            {
                var (records, readWarning) = refresh ? ReadSessions() : snapshot;
                return (records, readWarning, PlayHistoryService.Summarize(records, scope));
            });
            if (generation != _generation) return;
            if (refresh)
            {
                _refreshing = true;
                try
                {
                    Fill(Accounts, "全部角色", rows.Where(r => r.Identity != null).Select(r => (r.Identity!.AccountId, r.Identity.Name)), scope.AccountId);
                    Fill(Instances, "全部实例", rows.Where(r => r.Target != null).Select(r => (r.Target!.InstanceId.ToString(), r.Target.DisplayName)), scope.InstanceId?.ToString());
                }
                finally { _refreshing = false; }
                _records = rows;
                _recordWarning = warning;
                _loaded = true;
            }
            Apply(preview);
            if (revealSelection && Sessions.SelectedItem != null) Sessions.ScrollIntoView(Sessions.SelectedItem);
        }
        catch (Exception ex)
        {
            if (generation != _generation) return;
            _loaded = false;
            BeginRead();
            HistoryStateText.Text = "无法读取游玩记录";
            HistoryStateIcon.Glyph = "\uE7BA";
            ReadError.Text = ex.Message;
            ReadError.Visibility = Visibility.Visible;
        }
    }
    private static (IReadOnlyList<SessionRecord>, string?) ReadSessions()
    {
        // Recent 会略过损坏的记录。列表需要保留其余可读记录，并明确告知哪些数据没能读到。
        string folder = Path.Combine(Paths.AppData, "sessions");
        if (WorldArchive.Attributes(folder) == null) return ([], null);
        var records = new List<SessionRecord>();
        int failed = 0;
        string? firstError = null;
        foreach (var directory in Directory.EnumerateDirectories(folder))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out var id)) continue;
            try
            {
                if (SessionHistory.Read(id) is { } record) records.Add(record);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                failed++;
                firstError ??= ex.Message;
            }
        }
        return (records.OrderByDescending(r => r.RequestedUtc).ToArray(), failed == 0 ? null : $"有 {failed} 条记录读取失败。{firstError}");
    }

    private void BeginRead()
    {
        _preview = null;
        Sessions.Visibility = ReadError.Visibility = Visibility.Collapsed;
        UpdateRangeActions(null);
        HistoryState.Visibility = Visibility.Visible;
        HistoryStateText.Text = "正在读取游玩记录…";
        HistoryStateIcon.Glyph = "\uE81C";
        Sessions.Items.Clear();
        Dashboard.Visibility = Visibility.Collapsed;
    }
    private void Apply(PlayHistoryPreview preview)
    {
        _preview = preview; Sessions.Items.Clear();
        UpdateFilterLabel(preview.Scope);
        if (preview.Rows.Count == 0)
        {
            if (_recordWarning != null)
            {
                HistoryStateText.Text = "部分游玩记录无法读取";
                HistoryStateIcon.Glyph = "\uE7BA";
                ReadError.Text = _recordWarning;
                ReadError.Visibility = Visibility.Visible;
            }
            else HistoryStateText.Text = preview.Scope == new PlayHistoryScope() ? "暂无游玩记录" : "所选范围暂无游玩记录";
            return;
        }
        HistoryState.Visibility = Visibility.Collapsed;
        Sessions.Visibility = Visibility.Visible;
        ShowDashboard(preview);
        Summary.Text = $"{preview.Rows.Count} 次启动 · {preview.ActiveDays} 个活跃日 · 已观察 {PlayHistoryService.Elapsed(preview.Duration)}";
        if (_recordWarning != null) Summary.Text += "\n" + _recordWarning;
        foreach (var row in preview.Rows)
        {
            var r = row.Record;
            string days = string.Join("、", row.Slices.Select(s => s.Day?.ToString("MM-dd") ?? "日期待核").Distinct());
            string details = $"{r.RequestedUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {r.Identity?.Name ?? "未知角色"} · {r.Stage}";
            if (days.Length != 0) details += $"\n{days} · {PlayHistoryService.Elapsed(row.Duration)}";
            if (r.ObservationInterrupted) details += " · 有未观测时段";
            if (r.Destination is { } d) details += "\n请求 · " + (d.Kind == LaunchDestinationKind.Room ? "联机房间" : d.Value);
            foreach (var entry in (r.Entries ?? []).Where(e => preview.Scope.Includes(PlayHistoryService.LocalDay(r, e.AtUtc))).OrderBy(e => e.AtUtc))
                details += $"\n{entry.AtUtc.ToLocalTime():HH:mm} 已进入 · " + (entry.Kind == LaunchDestinationKind.Room ? "联机房间" : PlayHistoryService.Destination(r, entry)?.Value ?? entry.Id);
            var item = new TextBlock
            {
                Text = $"{r.Target?.DisplayName ?? r.VersionId}\n{details}",
                TextWrapping = TextWrapping.Wrap,
                Tag = r.SessionId.ToString("D")
            };
            Sessions.Items.Add(item);
            if (r.SessionId == _selected) Sessions.SelectedItem = item;
        }
        UpdateRangeActions(preview);
    }

    private void UpdateRangeActions(PlayHistoryPreview? preview)
    {
        Export.Visibility = preview is { Rows.Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        Clear.Visibility = preview?.Rows.Any(row => row.Record.Terminal) == true ? Visibility.Visible : Visibility.Collapsed;
        // 此面板跳过折叠的子项。范围异步载入后，按当前宽度重新测量并排列按钮。
        HistoryActions.InvalidateMeasure();
        HistoryActions.InvalidateArrange();
    }
    private void UpdateFilterLabel(PlayHistoryScope scope)
    {
        var filters = new List<string>();
        if (scope.AccountId != null) filters.Add($"角色 · {(Accounts.SelectedItem as ComboBoxItem)?.Content}");
        if (scope.InstanceId != null) filters.Add($"实例 · {(Instances.SelectedItem as ComboBoxItem)?.Content}");
        if (scope.From.HasValue || scope.Through.HasValue)
            filters.Add($"{scope.From?.ToString("yyyy-MM-dd") ?? "不限"} 至 {scope.Through?.ToString("yyyy-MM-dd") ?? "不限"}");
        FilterText.Text = string.Join("　", filters);
        FilterText.Visibility = filters.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        FilterButton.Content = filters.Count == 0 ? "筛选" : $"筛选 ({filters.Count})";
    }
    private async void ResetFilters_Click(object sender, RoutedEventArgs e)
    {
        _refreshing = true;
        try
        {
            Accounts.SelectedIndex = Instances.SelectedIndex = 0;
            FromDate.Date = ThroughDate.Date = null;
        }
        finally { _refreshing = false; }
        await Reload();
    }
    private async void FilterChanged(object sender, SelectionChangedEventArgs e) => await Reload();
    private async void DateChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args) => await Reload();
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await Reload(refresh: true);
    private static Guid? SessionIdOf(object? item) =>
        item is TextBlock { Tag: string key } && Guid.TryParseExact(key, "D", out var id) ? id : null;

    private void Session_Click(object sender, ItemClickEventArgs e)
    {
        if (SessionIdOf(e.ClickedItem) is not Guid id) return;
        _selected = id;
        GameSession.ShowDetails(id);
    }
    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_preview is not { } preview) return;
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = "Minecraft-游玩记录" };
            picker.FileTypeChoices.Add("JSON", new List<string> { ".json" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Instance!));
            var file = await picker.PickSaveFileAsync(); if (file == null) return;
            using var transaction = await file.OpenTransactedWriteAsync();
            transaction.Stream.Size = 0;
            using var output = transaction.Stream.AsStreamForWrite();
            var result = await PlayHistoryService.ExportAsync(preview, output, default); await output.FlushAsync(); await transaction.CommitAsync();
            MainWindow.Instance?.Toast($"已导出 {result.Exported} 条会话记录。");
        }
        catch (Exception ex) { MainWindow.Instance?.Toast(ex.Message); }
    }
    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (_preview is not { } preview) return;
        var terminal = preview.Rows.Where(s => s.Record.Terminal).ToList();
        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(new TextBlock { Text = $"清除 {terminal.Count} 条已结束会话的本地记录。运行中 {preview.Rows.Count-terminal.Count} 条将保留。游戏文件和本次输出日志保留。", TextWrapping = TextWrapping.Wrap });
        foreach (var row in terminal.Where(r => r.CrossesRange)) body.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
            Text = $"跨范围整局 · {row.Record.VersionId} · {row.Record.RequestedUtc.ToLocalTime():g} 至 {row.Record.ExitUtc?.ToLocalTime().ToString("g") ?? "结束未知"}" });
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "清理所选范围？", Content = new ScrollViewer { Content = body, MaxHeight = 320 }, PrimaryButtonText = "清理整局记录", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try { var result = await PlayHistoryService.ClearAsync(preview, default); MainWindow.Instance?.Toast($"已清理 {result.Cleared} 条，跳过 {result.Skipped} 条。"); }
        catch (Exception ex) { MainWindow.Instance?.Toast(ex.Message); }
        await Reload(refresh: true);
    }
}
