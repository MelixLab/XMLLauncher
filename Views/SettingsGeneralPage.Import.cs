using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LinxLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LinxLauncher.Views;

public sealed partial class SettingsGeneralPage
{
    private ImportPlan? _importPlan;
    private readonly HashSet<ImportGroup> _importGroups = new();
    private ImportFile[] _selectedFiles = [];
    private CancellationTokenSource? _importCancellation;
    private int _importPage;
    private bool _needsPreview;
    private string? _importSource;

    private async void MigrateInstance_Click(object sender, RoutedEventArgs e) => await OpenMigrationAsync(InstanceMigrationDialog.FromLauncherAsync);
    private async void RecoverMigration_Click(object sender, RoutedEventArgs e) => await OpenMigrationAsync(InstanceMigrationDialog.RecoverAsync);

    private async void MoveInstalled_Click(object sender, RoutedEventArgs e) => await OpenMigrationAsync(InstanceMigrationDialog.MoveInstalledAsync);

    private async Task OpenMigrationAsync(Func<XamlRoot, Task<InstanceTarget?>> open)
    {
        if (_importCancellation != null) return;
        ImportSources.Visibility = Visibility.Collapsed;
        try
        {
            var result = await open(XamlRoot);
            if (result != null) { AppState.RefreshInstalled(); ImportStatus.Text = $"已登记 {result.DisplayName}\n{result.GameRoot.FullPath}"; }
        }
        catch (OperationCanceledException) { ImportStatus.Text = "迁移已暂停，可从恢复迁移作业继续。"; }
        catch (Exception ex) { ImportStatus.Text = "迁移未完成：" + ex.Message; }
        finally { ImportSources.Visibility = Visibility.Visible; }
    }

    private void RefreshImport_Click(object sender, RoutedEventArgs e)
    {
        ImportHost.Children.Clear();
        var candidates = ImportService.DetectCandidates();
        foreach (var path in candidates)
        {
            var button = new Button { Content = ImportText(path), HorizontalAlignment = HorizontalAlignment.Stretch };
            button.Click += async (_, _) => await PreviewImportAsync(path);
            ImportHost.Children.Add(button);
        }
        if (candidates.Count == 0) ImportStatus.Text = "未检测到常见游戏目录，请选择来源目录。";
    }

    private static TextBlock ImportText(string value) => new() { Text = value, TextWrapping = TextWrapping.Wrap };

    private async void ChooseImportDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Instance!));
            picker.FileTypeFilter.Add("*");
            var folder = await picker.PickSingleFolderAsync();
            if (folder != null) await PreviewImportAsync(folder.Path);
        }
        catch (Exception ex) { ImportStatus.Text = "选择来源目录失败：" + ex.Message; }
    }

    private async void RepeatPreview_Click(object sender, RoutedEventArgs e)
    {
        if (_importSource != null) await PreviewImportAsync(_importSource);
    }

    private async Task PreviewImportAsync(string source)
    {
        if (_importCancellation != null) return;
        var previous = _importPlan != null && _importSource == source ? _importGroups.ToHashSet() : null;
        ClearImportPreview();
        _importSource = source;
        SetImportBusy(true);
        var token = _importCancellation!.Token;
        ImportStatus.Text = "正在扫描来源和目标目录…";
        try
        {
            var location = ImportLocation.Capture(source, Paths.GameDir);
            var plan = await Task.Run(() => ImportService.Preview(location, token), token);
            _importPlan = plan;
            ImportLocations.Text = $"来源　{location.Source.FullPath}\n目标　{location.Destination.FullPath}";
            foreach (var scope in plan.Files.GroupBy(f => f.Group.RelativeRoot).OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase))
            {
                var title = ImportText(location.Describe(scope.Key, false));
                title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                ImportGroups.Children.Add(title);
                string actual = Path.Combine(location.Destination.FullPath, scope.Key);
                var path = ImportText($"来源　{Path.Combine(location.Source.FullPath, scope.Key)}\n写入　{actual}\n{location.Describe(scope.Key, true)}");
                path.IsTextSelectionEnabled = true;
                ImportGroups.Children.Add(path);
                foreach (var group in scope.GroupBy(f => f.Group).OrderBy(g => g.Key.Category))
                {
                    var key = group.Key;
                    bool selected = previous?.Contains(key) ?? key.Category == ImportCategory.Version;
                    int conflicts = group.Count(f => f.Conflict != null);
                    string label = $"{key.Name} · {group.Count():N0} 项";
                    if (conflicts > 0) label += $" · 保留冲突 {conflicts:N0}";
                    var check = new CheckBox { Content = ImportText(label), IsChecked = selected };
                    if (selected) _importGroups.Add(key);
                    check.Click += (_, _) =>
                    {
                        if (check.IsChecked == true) _importGroups.Add(key); else _importGroups.Remove(key);
                        UpdateImportSelection();
                    };
                    ImportGroups.Children.Add(check);
                }
            }
            ImportPreview.Visibility = Visibility.Visible;
            ImportStatus.Text = plan.Files.Count == 0 ? "来源目录没有可识别的游戏文件。" : "";
            UpdateImportSelection();
        }
        catch (OperationCanceledException) { ImportStatus.Text = "已取消预览。"; }
        catch (Exception ex) { ImportStatus.Text = "预览失败：" + ex.Message; }
        finally { SetImportBusy(false); }
    }

    private void ClearImportPreview()
    {
        _importPlan = null;
        _importGroups.Clear();
        _selectedFiles = [];
        _needsPreview = false;
        _importSource = null;
        ImportGroups.Children.Clear();
        ImportPreview.Visibility = OpenImportTarget.Visibility = RepeatPreview.Visibility = Visibility.Collapsed;
        ImportStatus.Text = "";
        ShowExcluded.IsChecked = false;
    }

    private void SetImportBusy(bool busy)
    {
        if (busy) _importCancellation = new();
        else { _importCancellation?.Dispose(); _importCancellation = null; }
        BrowseGameDir.IsEnabled = RepeatPreview.IsEnabled = !busy;
        ImportSources.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        foreach (var check in ImportGroups.Children.OfType<CheckBox>()) check.IsEnabled = !busy;
        CancelImport.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (busy) CancelImport.Focus(FocusState.Programmatic);
        RepeatPreview.Visibility = !busy && _importSource != null ? Visibility.Visible : Visibility.Collapsed;
        CommitImport.IsEnabled = !busy && !_needsPreview && SelectionFits();
    }

    private void UpdateImportSelection()
    {
        if (_importPlan == null) return;
        _selectedFiles = _importPlan.Files.Where(f => _importGroups.Contains(f.Group)).ToArray();
        var pending = _selectedFiles.Where(f => f.Conflict == null).ToArray();
        ImportTotals.Text = $"目标可用 {_importPlan.AvailableBytes:N0} 字节。\n将复制 {pending.Count(f => !f.IsDirectory):N0} 个文件（个人文件 {pending.Count(f => f.Group.IsPersonal && !f.IsDirectory):N0}），共 {pending.Sum(f => f.Size):N0} 字节。\n" +
            $"同名冲突保留原件 {_selectedFiles.Length - pending.Length:N0} 个文件。另有 {_importPlan.Excluded.Count:N0} 项未纳入分类。";
        CommitImport.IsEnabled = _importCancellation == null && !_needsPreview && SelectionFits();
        _importPage = 0;
        UpdateImportFiles();
    }

    private bool SelectionFits() => _importPlan != null && _selectedFiles.Any(f => f.Conflict == null) &&
        _selectedFiles.Where(f => f.Conflict == null).Sum(f => f.Size) <= _importPlan.AvailableBytes;

    private void UpdateImportFiles()
    {
        if (_importPlan == null) return;
        const int pageSize = 16;
        bool excluded = ShowExcluded.IsChecked == true;
        int count = excluded ? _importPlan.Excluded.Count : _selectedFiles.Length;
        int pages = Math.Max(1, (count + pageSize - 1) / pageSize);
        _importPage = Math.Clamp(_importPage, 0, pages - 1);
        int first = _importPage * pageSize;
        var lines = excluded
            ? _importPlan.Excluded.Skip(first).Take(pageSize).Select(p => "排除 · " + p)
            : _selectedFiles.Skip(first).Take(pageSize).Select(f => f.Conflict != null
                ? $"保留 · {f.RelativePath}\n冲突位置：{f.Conflict}"
                : $"{(f.IsDirectory ? "空目录" : $"{f.Size:N0} 字节")} · {Path.Combine(_importPlan.Location.Destination.FullPath, f.RelativePath)}");
        ImportFileList.Text = count == 0 ? "没有符合条件的文件。" : string.Join("\n", lines);
        ImportPageNumber.Text = $"{_importPage + 1} / {pages}";
        ImportPrevious.IsEnabled = _importPage > 0;
        ImportNext.IsEnabled = _importPage + 1 < pages;
    }

    private void ImportListMode_Click(object sender, RoutedEventArgs e) { _importPage = 0; UpdateImportFiles(); }
    private void ImportPrevious_Click(object sender, RoutedEventArgs e) { _importPage--; UpdateImportFiles(); }
    private void ImportNext_Click(object sender, RoutedEventArgs e) { _importPage++; UpdateImportFiles(); }
    private void CancelImport_Click(object sender, RoutedEventArgs e) => _importCancellation?.Cancel();

    private async void CommitImport_Click(object sender, RoutedEventArgs e)
    {
        if (_importPlan is not { } plan || _importCancellation != null || _needsPreview) return;
        SetImportBusy(true);
        var operation = _importCancellation!;
        try
        {
            ImportStatus.Text = "正在取得目录访问权限…";
            var progress = new Progress<string>(value => { if (_importCancellation == operation) ImportStatus.Text = value; });
            var result = await ImportService.ExecuteAsync(plan, _importGroups.ToHashSet(), progress, operation.Token);
            ImportStatus.Text = $"{result.Summary}\n{result.Target}";
            OpenImportTarget.Visibility = Visibility.Visible;
            if (string.Equals(Paths.GameDir, plan.Location.Destination.FullPath, StringComparison.OrdinalIgnoreCase))
            {
                try { AppState.RefreshInstalled(); }
                catch (Exception refresh) { ImportStatus.Text += "\n刷新已装版本失败：" + refresh.Message; }
            }
        }
        catch (OperationCanceledException) { ImportStatus.Text = "已取消复制。"; }
        catch (Exception ex) { ImportStatus.Text = "导入未完成：" + ex.Message; }
        finally { _needsPreview = true; SetImportBusy(false); }
    }

    private async void OpenImportTarget_Click(object sender, RoutedEventArgs e)
    {
        if (_importPlan is not { } plan) return;
        try
        {
            var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(plan.Location.Destination.FullPath);
            if (!await Windows.System.Launcher.LaunchFolderAsync(folder)) ImportStatus.Text += "\n无法打开目标目录。";
        }
        catch (Exception ex) { ImportStatus.Text += "\n打开目录失败：" + ex.Message; }
    }
}
