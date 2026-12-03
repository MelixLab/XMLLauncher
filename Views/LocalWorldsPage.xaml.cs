using LinxLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage.Pickers;

namespace LinxLauncher.Views;

public sealed record WorldPageTarget(Guid InstanceId, Guid? WorldId = null);
public sealed record WorldMapImportRequest(InstanceTarget Instance, string ArchivePath, string Sha256)
{
    public Action<WorldPageTarget>? Imported { get; init; }
}

public sealed partial class LocalWorldsPage : Page
{
    private CancellationTokenSource? _page;
    private CancellationTokenSource? _work;
    private IReadOnlyList<WorldRoot> _roots = [];
    private IReadOnlyList<LocalWorld> _worlds = [];
    private Guid? _instanceId, _worldId;
    private Guid? _resourceInstance;
    private WorldMapImportRequest? _map;
    private int _listing;
    private bool _loading;
    private WorldRoot SelectedRoot => RootPicker.SelectedIndex >= 0 && RootPicker.SelectedIndex < _roots.Count ? _roots[RootPicker.SelectedIndex] : throw new IOException("请选择可用的实例目录。");
    private LocalWorld SelectedWorld => WorldList.SelectedIndex >= 0 && WorldList.SelectedIndex < _worlds.Count ? _worlds[WorldList.SelectedIndex] : throw new IOException("请选择世界。");

    public LocalWorldsPage()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            _page = new();
            var ct = _page.Token;
            RootPicker.IsEnabled = WorldList.IsEnabled = Commands.IsEnabled = false;
            StopButton.Visibility = Visibility.Collapsed;
            SetWorldState("正在读取本地世界…");
            Status.Text = "";
            FontService.Apply(this);
            try
            {
                var notices = await Task.Run(async () =>
                {
                    WorldTransferFiles.Reclaim();
                    return await WorldRestoreService.RecoverAsync(ct);
                }, ct);
                ct.ThrowIfCancellationRequested();
                await Reload();
                ct.ThrowIfCancellationRequested();
                RootPicker.IsEnabled = WorldList.IsEnabled = Commands.IsEnabled = true;
                if (_map is { } map)
                {
                    _map = null;
                    await Run(async token =>
                    {
                        InstanceCatalog.ValidateCurrent(map.Instance);
                        if (string.IsNullOrEmpty(map.Sha256)) throw new InvalidDataException("地图任务缺少 ZIP 摘要。");
                        return await ImportZip(new WorldRoot(map.Instance.GameRoot, [map.Instance]), map.ArchivePath, null, token,
                            archiveSha256: map.Sha256, imported: id => map.Imported?.Invoke(new(map.Instance.InstanceId, id)));
                    });
                }
                if (!ct.IsCancellationRequested && notices.Count > 0) Status.Text = string.Join("\n", notices.Append(Status.Text).Where(s => s.Length > 0));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    RootPicker.IsEnabled = Commands.IsEnabled = WorldList.IsEnabled = true;
                    SetWorldState("无法读取本地世界", error: true);
                    Status.Text = ex.Message;
                }
            }
        };
        Unloaded += (_, _) => { _page?.Cancel(); _page?.Dispose(); _page = null; _work?.Cancel(); _work = null; ++_listing; };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _map = e.NavigationMode == NavigationMode.New ? e.Parameter as WorldMapImportRequest : null;
        if (_map is { } map) { _instanceId = map.Instance.InstanceId; _worldId = null; }
        else if (e.Parameter is WorldPageTarget t) { _instanceId = t.InstanceId; _worldId = t.WorldId; }
        else if (e.Parameter is Guid id) { _instanceId = id; _worldId = null; }
        if (e.Parameter is WorldMapImportRequest or WorldPageTarget or Guid) _resourceInstance = _instanceId;
    }

    private async Task Reload()
    {
        if (_page == null) return;
        var ct = _page.Token;
        SetWorldState("正在读取本地世界…");
        IReadOnlyList<WorldRoot> roots;
        try { roots = await Task.Run(WorldRestoreService.Roots, ct); }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            SetWorldState("无法读取实例位置", error: true);
            throw;
        }
        ct.ThrowIfCancellationRequested();
        _roots = roots;
        _loading = true;
        try
        {
            RootPicker.Items.Clear();
            foreach (var r in _roots) RootPicker.Items.Add($"{r.Label} · {r.Root.FullPath}");
            var i = _roots.ToList().FindIndex(r => r.Instances.Any(t => t.InstanceId == _instanceId));
            RootPicker.SelectedIndex = _instanceId == null && _roots.Count > 0 ? 0 : i;
        }
        finally { _loading = false; }
        await ShowWorlds();
    }

    private async Task ShowWorlds()
    {
        if (_page == null) return;
        var ct = _page.Token;
        int request = ++_listing;
        var selected = _worldId;
        WorldList.Items.Clear(); _worlds = [];
        ExportButton.IsEnabled = BackupButton.IsEnabled = DataPackButton.IsEnabled = false;
        Status.Text = "";
        if (RootPicker.SelectedIndex < 0)
        {
            SetWorldState(_roots.Count == 0 ? "暂无可用的实例位置" : "请选择可用的实例位置");
            return;
        }
        SetWorldState("正在读取本地世界…");
        var root = SelectedRoot;
        IReadOnlyList<LocalWorld> list;
        try { list = await Task.Run(() => WorldRestoreService.Worlds(root), ct); }
        catch (Exception) when (!ct.IsCancellationRequested && request != _listing) { return; }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            SetWorldState("无法读取本地世界", error: true);
            throw;
        }
        ct.ThrowIfCancellationRequested();
        if (request != _listing) return;
        _worlds = list;
        foreach (var w in list)
        {
            var info = w.Info;
            string date = info?.LastPlayedUtc is DateTime d && d > DateTime.MinValue ? " · " + d.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "";
            string version = info?.Version is {Length: > 0} v ? v : info?.DataVersion is int data ? $"数据版本 {data}" : "版本未知";
            WorldList.Items.Add(new StackPanel { Margin = new Thickness(0, 6, 0, 6), Spacing = 2, Children =
                { Label(string.IsNullOrWhiteSpace(info?.Name) ? w.Name : info.Name), Label($"{version}{date} · {w.Path}") } });
        }
        int index = list.ToList().FindIndex(w => w.WorldId == selected);
        WorldList.SelectedIndex = index >= 0 ? index : selected == null && list.Count == 1 ? 0 : -1;
        SetWorldState(list.Count == 0 ? "这个实例还没有本地世界" : null);
        if (WorldList.SelectedItem != null) WorldList.ScrollIntoView(WorldList.SelectedItem);
        Status.Text = selected.HasValue && index < 0 ? "此前选择的世界当前不在这个实例目录中。" : "";
    }

    private void SetWorldState(string? message, bool error = false)
    {
        WorldState.Visibility = message == null ? Visibility.Collapsed : Visibility.Visible;
        WorldList.Visibility = message == null ? Visibility.Visible : Visibility.Collapsed;
        ExportButton.Visibility = BackupButton.Visibility = DataPackButton.Visibility = WorldList.Visibility;
        ImportButton.Visibility = RootPicker.SelectedIndex >= 0 && !error ? Visibility.Visible : Visibility.Collapsed;
        WorldStateText.Text = message ?? "";
        WorldStateIcon.Glyph = error ? "\uE7BA" : "\uE774";
    }

    private async void Root_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _page == null || RootPicker.SelectedIndex < 0) return;
        _instanceId = SelectedRoot.Instances[0].InstanceId; _worldId = null;
        _resourceInstance = null;
        try { await ShowWorlds(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (_page != null) Status.Text = ex.Message; }
    }

    private void World_Changed(object sender, SelectionChangedEventArgs e)
    {
        bool selected = WorldList.SelectedIndex >= 0 && WorldList.SelectedIndex < _worlds.Count;
        ExportButton.IsEnabled = BackupButton.IsEnabled = DataPackButton.IsEnabled = selected;
        if (selected) _worldId = SelectedWorld.WorldId;
    }

    private async Task Run(Func<CancellationToken, Task<string?>> action, bool refreshList = true)
    {
        if (_page == null || _work != null) return;
        using var work = CancellationTokenSource.CreateLinkedTokenSource(_page.Token);
        _work = work;
        RootPicker.IsEnabled = WorldList.IsEnabled = Commands.IsEnabled = false;
        StopButton.Visibility = Visibility.Visible;
        try
        {
            string? result = await action(work.Token);
            work.Token.ThrowIfCancellationRequested();
            if (refreshList) await ShowWorlds();
            if (result != null) Status.Text = result;
        }
        catch (OperationCanceledException) { if (_work == work) Status.Text = "操作已取消。"; }
        catch (Exception ex) { if (_work == work) Status.Text = ex.Message; }
        finally
        {
            if (_work == work)
            {
                _work = null;
                RootPicker.IsEnabled = WorldList.IsEnabled = Commands.IsEnabled = true;
                StopButton.Visibility = Visibility.Collapsed;
            }
        }
    }

    private static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontFamily = FontService.BodyFont };
    private static ComboBox Choose(string header, IEnumerable<string> values)
    {
        var box = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch, MaxWidth = 460 };
        foreach (var value in values) box.Items.Add(value);
        if (box.Items.Count > 0) box.SelectedIndex = 0;
        return box;
    }

    private async Task<ContentDialogResult> Ask(CancellationToken ct, string title, object content, string primary, string? secondary = null, bool replace = false)
    {
        ct.ThrowIfCancellationRequested();
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = title, Content = content, PrimaryButtonText = primary,
            SecondaryButtonText = secondary ?? "", CloseButtonText = "取消", DefaultButton = replace ? ContentDialogButton.Close : ContentDialogButton.Primary };
        FontService.ApplyToDialog(dialog);
        using var dismiss = ct.Register(() => DispatcherQueue.TryEnqueue(() => dialog.Hide()));
        var choice = await dialog.ShowAsync();
        ct.ThrowIfCancellationRequested();
        return choice;
    }

    private static async Task<string?> PickFolder(CancellationToken ct)
    {
        var picker = new FolderPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Instance));
        picker.FileTypeFilter.Add("*");
        var selected = await picker.PickSingleFolderAsync();
        ct.ThrowIfCancellationRequested();
        return selected?.Path;
    }

    private async Task<RestoreTarget?> Destination(WorldRoot root, string suggestion, string source, CancellationToken ct)
    {
        try { WorldArchive.Leaf(suggestion); } catch (InvalidDataException) { suggestion = "导入的世界"; }
        var name = new TextBox { Header = "新世界的目录名", Text = WorldRestoreService.CopyName(root, suggestion) };
        var worlds = await Task.Run(() => WorldRestoreService.Worlds(root), ct);
        var existing = Choose("覆盖目标", worlds.Select(w => $"{w.Name} · {w.Path}"));
        existing.SelectedIndex = worlds.ToList().FindIndex(w => w.WorldId == _worldId);
        var content = new StackPanel { Spacing = 8, Children = { Label(source), Label(root.Parent), name } };
        if (worlds.Count > 0) content.Children.Add(existing);
        var mode = await Ask(ct, "选择目标世界", content, "另存为", worlds.Count > 0 ? "覆盖…" : null);
        if (mode == ContentDialogResult.None) return null;
        LocalWorld? old = null;
        if (mode == ContentDialogResult.Secondary)
        {
            if (existing.SelectedIndex < 0) throw new IOException("请选择要覆盖的世界。");
            old = worlds[existing.SelectedIndex];
            if (!WorldArchive.SupportsGameLock(old.Path, old.Info))
            {
                if (await Ask(ct, "这个世界无法验证原位覆盖", Label($"可另存到 {Path.Combine(root.Parent, name.Text)}"), "改为另存") != ContentDialogResult.Primary) return null;
                old = null;
            }
        }
        string leaf = old?.Name ?? name.Text;
        RestoreTarget target;
        using (await WorldBackupService.WaitForLease(() => root.Lock(ct), ct))
            target = await Task.Run(() => WorldRestoreService.Freeze(root, leaf, old, ct), ct);
        string text = $"{source}\n\n{target.Path}" + (old == null ? "" : $"\n\n覆盖前将生成可读回的保护副本：{WorldRestoreService.Store}");
        return await Ask(ct, "确认写入世界", Label(text), old == null ? "另存世界" : "保护并覆盖", replace: old != null) == ContentDialogResult.Primary ? target : null;
    }

    private async Task<string?> ImportZip(WorldRoot root, string path, string? expectedDigest, CancellationToken ct, string? sourceFolder = null,
        string? archiveSha256 = null, Action<Guid>? imported = null)
    {
        using var location = RootAccess.Pin(path);
        using var sealedFile = File.OpenRead(path);
        if (archiveSha256 != null)
            await WorldResourceService.VerifyMapAsync(sealedFile, archiveSha256, ct);
        var choices = await Task.Run(() => WorldArchive.Choices(path, ct, rootOnly: expectedDigest != null), ct);
        var choice = choices[0];
        if (expectedDigest != null) choice = choices.Single(i => i.Prefix.Length == 0);
        else if (choices.Count > 1)
        {
            var picker = Choose("归档内的世界", choices.Select(i => $"{i.Info.Name} · {i.Prefix} · {i.Info.Version}"));
            if (await Ask(ct, "选择导入的世界", picker, "下一步") != ContentDialogResult.Primary) return null;
            choice = choices[picker.SelectedIndex];
        }
        string suggestion = choice.Prefix.Length > 0 ? choice.Prefix.TrimEnd('/') : string.IsNullOrWhiteSpace(choice.Info.Name) ? Path.GetFileNameWithoutExtension(path) : choice.Info.Name;
        string source = $"{choice.Info.Name} · {choice.Info.Version}\n{sourceFolder ?? path}{(choice.Prefix.Length == 0 ? "" : " → " + choice.Prefix)}";
        var target = await Destination(root, suggestion, source, ct);
        if (target == null) return null;
        Status.Text = "正在校验和恢复世界…";
        using var lease = await WorldBackupService.WaitForLease(() => root.Lock(ct), ct);
        var result = await Task.Run(() => WorldRestoreService.RestoreAsync(target, path, () => Task.CompletedTask,
            ct.ThrowIfCancellationRequested, ct, expectedDigest, archiveWorld: expectedDigest == null ? choice.Prefix : null), ct);
        if (!ct.IsCancellationRequested) _worldId = result.WorldId;
        string message = $"已恢复到 {result.Path}" + (result.Protection == null ? "" : $"\n原件保护副本：{result.Protection}");
        try { imported?.Invoke(result.WorldId); }
        catch (Exception ex) { return $"{message}\n完成入口未能登记：{ex.Message}"; }
        return message;
    }

    private async void Import_Click(object sender, RoutedEventArgs e) => await Run(async ct =>
    {
        var root = SelectedRoot;
        var mode = await Ask(ct, "导入世界", Label(root.Parent), "选择 ZIP", "选择文件夹");
        if (mode == ContentDialogResult.None) return null;
        if (mode == ContentDialogResult.Primary)
        {
            var picker = new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Instance));
            picker.FileTypeFilter.Add(".zip");
            var file = await picker.PickSingleFileAsync();
            ct.ThrowIfCancellationRequested();
            return file == null ? null : await ImportZip(root, file.Path, null, ct);
        }
        string? folder = await PickFolder(ct);
        if (folder == null) return null;
        using var directory = RootAccess.Pin(folder);
        var candidates = await Task.Run(() => Directory.EnumerateDirectories(folder).Where(p => !File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))
            .Prepend(folder).Where(p => File.Exists(Path.Combine(p, "level.dat"))).ToArray(), ct);
        if (candidates.Length == 0) throw new IOException("所选目录及其直接子目录中没有世界。");
        var selected = Choose("离线世界目录", candidates);
        if (await Ask(ct, "请先关闭写入来源世界的游戏或服务器", selected, "已停写，读取世界") != ContentDialogResult.Primary) return null;
        string source = candidates[selected.SelectedIndex];
        var sourceRoot = new WorldRoot(RootAccess.Inspect(source), [], true);
        WorldRestoreService.OutsideWorld(WorldRestoreService.Store, sourceRoot);
        using var transfer = new WorldTransferFiles();
        WorldArchive.Snapshot snapshot;
        using (await WorldBackupService.WaitForLease(() => sourceRoot.Lock(ct), ct))
        {
            snapshot = await Task.Run(() =>
            {
                using var pinnedSource = RootAccess.PinChild(sourceRoot.Root, "");
                using var hold = WorldArchive.HoldSnapshot(source, true);
                var state = WorldArchive.Inspect(source, ct);
                return WorldArchive.Create(source, transfer.Archive, state, false, ct);
            }, ct);
        }
        return await ImportZip(root, transfer.Archive, snapshot.Digest, ct, source);
    });

    private async void Export_Click(object sender, RoutedEventArgs e) => await Run(async ct =>
    {
        var world = SelectedWorld;
        var folder = await PickFolder(ct);
        if (folder == null) return null;
        var physical = RootAccess.Inspect(folder);
        var name = new TextBox { Header = "ZIP 文件名", Text = world.Name + ".zip" };
        var panel = new StackPanel { Spacing = 8, Children = { Label($"{world.Path}\n{physical.FullPath}"), name } };
        if (await Ask(ct, "请先关闭世界，再导出完整归档", panel, "已停写，导出") != ContentDialogResult.Primary) return null;
        var leaf = WorldArchive.Leaf(name.Text.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? name.Text : name.Text + ".zip");
        Status.Text = "等待世界停写并导出…";
        await WorldBackupService.ExportAsync(world, physical, leaf, true, ct);
        return $"已导出并核对 {Path.Combine(folder, leaf)}";
    });

    private async void Backup_Click(object sender, RoutedEventArgs e) => await Run(async ct =>
    {
        var world = SelectedWorld;
        if (await Ask(ct, "备份已停写的世界", Label($"请先关闭游戏或服务器。\n{world.Path}\n\n备份位置：{WorldRestoreService.Store}"), "已停写，备份") != ContentDialogResult.Primary) return null;
        Status.Text = "等待世界停写并创建备份…";
        return "已创建并核对备份：" + await WorldBackupService.ManualAsync(world, true, ct);
    });

    private async void DataPack_Click(object sender, RoutedEventArgs e) => await Run(async ct =>
    {
        var world = SelectedWorld;
        var instances = world.Root.Instances;
        var instance = instances.FirstOrDefault(t => t.InstanceId == _resourceInstance);
        if (instance == null && instances.Count > 1)
        {
            var picker = Choose("共享这个世界的实例", instances.Select(t => $"{t.DisplayName} · {t.VersionId}"));
            if (await Ask(ct, "选择数据包使用的实例", picker, "继续") != ContentDialogResult.Primary) return null;
            instance = instances[picker.SelectedIndex];
        }
        instance ??= instances.Single();
        var target = await Task.Run(() => WorldResourceService.ListWorlds(instance)
            .SingleOrDefault(t => t.WorldId == world.WorldId && t.WorldRoot.PhysicalKey == world.Key), ct);
        ct.ThrowIfCancellationRequested();
        if (target == null) throw new IOException("所选世界已更换，请刷新。");
        _resourceInstance = _instanceId = instance.InstanceId;
        MainWindow.Instance?.NavigateTo("datapacks", new ResourcePageTarget("datapacks", instance.InstanceId, target.WorldId));
        return null;
    });

    private async void Restore_Click(object sender, RoutedEventArgs e) => await Run(async ct =>
    {
        var backups = await Task.Run(() => WorldBackupService.List(), ct);
        if (backups.Count == 0) return "尚无备份。";
        var kinds = backups.Select(b => b.Kind).Distinct().ToArray();
        var category = Choose("备份类型", kinds.Select(Kind));
        var picker = Choose("恢复点", []);
        WorldProtection[] ordered = [];
        void ShowCategory()
        {
            ordered = backups.Where(b => b.Kind == kinds[category.SelectedIndex]).OrderByDescending(b => b.WorldId == _worldId).ToArray();
            picker.Items.Clear();
            foreach (var b in ordered)
            {
                string size = b.ArchiveBytes is long bytes ? $"{bytes:N0} 字节" : "归档未找到";
                picker.Items.Add($"{b.Name} · {b.Created.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {size} · {b.OriginalRoot}");
            }
            picker.SelectedIndex = 0;
        }
        ShowCategory();
        category.SelectionChanged += (_, _) => ShowCategory();
        var action = await Ask(ct, "从备份恢复", new StackPanel { Spacing = 8, Children = { category, picker } }, "选择目标", "打开备份位置");
        if (action == ContentDialogResult.None) return null;
        var chosen = ordered[picker.SelectedIndex];
        if (action == ContentDialogResult.Secondary)
        {
            string folder = Path.GetDirectoryName(chosen.Archive)!;
            WorldArchive.CheckPath(folder);
            if (!await Windows.System.Launcher.LaunchFolderAsync(await Windows.Storage.StorageFolder.GetFolderFromPathAsync(folder)))
                throw new IOException($"请打开备份位置：{folder}");
            return chosen.Archive;
        }
        return await ImportZip(SelectedRoot, chosen.Archive, chosen.Digest, ct);
    });

    private static string Kind(string kind) => kind switch { "automatic" => "自动备份", "manual" => "手动备份", _ => "覆盖前保护" };

    private async void Pending_Click(object sender, RoutedEventArgs e) => await Run(async ct =>
    {
        var jobs = await Task.Run(WorldBackupService.PendingTasks, ct);
        if (jobs.Count == 0) return "没有未完成的自动备份。";
        var choose = Choose("未完成的备份", jobs.Select(j => $"{(j.AfterExit ? "退出后" : "启动前")} · {j.SessionId} · {j.Reason}"));
        if (await Ask(ct, "重试将备份当前已停写的世界", choose, "已停写，重试") != ContentDialogResult.Primary) return null;
        var job = jobs[choose.SelectedIndex];
        var target = new InstanceCatalog().Capture(job.InstanceId);
        if (target.PathRevision != job.Revision || target.GameRoot.PhysicalKey != job.RootKey) throw new IOException("原实例位置已改变，请核对待办。");
        await WorldBackupService.AutoAsync(target, job.SessionId, job.AfterExit, SettingsService.Current.AutoBackupsToKeep, ct, true);
        return "已核对本次备份任务。";
    });

    private async void Settings_Click(object sender, RoutedEventArgs e) => await Run(async ct =>
    {
        var settings = SettingsService.Current;
        var before = new ToggleSwitch { Header = "启动前备份", IsOn = settings.BackupBeforeLaunch };
        var after = new ToggleSwitch { Header = "正常退出后备份", IsOn = settings.BackupAfterNormalExit };
        var keep = new NumberBox { Header = "每个世界保留的自动备份数", Minimum = 1, Value = settings.AutoBackupsToKeep };
        if (await Ask(ct, "世界备份设置", new StackPanel { Spacing = 10, Children = { before, after, keep } }, "保存") != ContentDialogResult.Primary) return null;
        if (!double.IsFinite(keep.Value) || keep.Value < 1 || keep.Value > int.MaxValue || keep.Value != Math.Truncate(keep.Value)) throw new IOException("请输入正整数。");
        var previous = (settings.BackupBeforeLaunch, settings.BackupAfterNormalExit, settings.AutoBackupsToKeep);
        settings.BackupBeforeLaunch = before.IsOn; settings.BackupAfterNormalExit = after.IsOn; settings.AutoBackupsToKeep = (int)keep.Value;
        if (!SettingsService.TrySave())
        {
            (settings.BackupBeforeLaunch, settings.BackupAfterNormalExit, settings.AutoBackupsToKeep) = previous;
            throw new IOException("备份设置未能保存，请重试。");
        }
        return "已保存备份设置。";
    });

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await Run(async ct => { await Reload(); return null; }, refreshList: false);
    private void Stop_Click(object sender, RoutedEventArgs e) => _work?.Cancel();
}
