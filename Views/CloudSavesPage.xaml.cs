using LinxLauncher.Controls;
using LinxLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LinxLauncher.Views;

public sealed partial class CloudSavesPage : Page
{
    private CancellationTokenSource? _page;
    private CancellationTokenSource? _operation;
    private XmlPrincipal? _owner;
    private int _refresh;

    public CloudSavesPage()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            Deactivate();
            var page = _page = new();
            LinxAccountService.PrincipalChanged += PrincipalChanged;
            FontService.Apply(this);
            try
            {
                var notices = await Task.Run(() => { WorldTransferFiles.Reclaim(); return WorldRestoreService.RecoverAsync(page.Token); }, page.Token);
                if (_page != page) return;
                await RefreshAsync();
                if (_page == page && notices.Count > 0 && _operation == null) CloudSubtitle.Text = string.Join("\n", notices);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (_page == page) CloudSubtitle.Text = ex.Message; }
        };
        Unloaded += (_, _) => Deactivate();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e) { Deactivate(); base.OnNavigatedFrom(e); }

    private void Deactivate()
    {
        LinxAccountService.PrincipalChanged -= PrincipalChanged;
        _page?.Cancel();
        _page?.Dispose();
        _page = null;
        _operation?.Cancel();
        _operation = null;
        _owner = null;
        ++_refresh;
    }

    private void PrincipalChanged() => DispatcherQueue.TryEnqueue(async () =>
    {
        if (_page == null) return;
        if (_owner != null && !LinxAccountService.IsCurrent(_owner)) _operation?.Cancel();
        await RefreshAsync();
    });

    private void CloudHeader_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool narrow = e.NewSize.Width < 720;
        Grid.SetRow(SyncActions, narrow ? 1 : 0);
        Grid.SetColumn(SyncActions, narrow ? 0 : 1);
        Grid.SetColumnSpan(SyncActions, narrow ? 2 : 1);
        SyncActions.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    private async Task RefreshAsync()
    {
        if (_page == null) return;
        var who = LinxAccountService.CapturePrincipal();
        var token = _page.Token;
        int request = ++_refresh;
        SaveList.Children.Clear();
        EmptyHint.Visibility = Visibility.Collapsed;
        QuotaText.Text = "";
        QuotaBar.Value = 0;
        if (_operation == null) ShowBusy(false);
        if (who == null) { CloudSubtitle.Text = "选择云存档操作后可登录 XML 账号。"; return; }
        try
        {
            var cloud = new WorldCloudService(who, token);
            var list = await cloud.ListAsync();
            cloud.Check();
            if (request != _refresh) return;
            if (_operation == null) CloudSubtitle.Text = $"XML 账号 · {who.UserName}";
            QuotaText.Text = list.Quota > 0 ? $"可用 {Size(Math.Max(0, list.Quota - list.Used))} · 已用 {Size(list.Used)} / {Size(list.Quota)}" : "云空间配额未知";
            QuotaBar.Value = list.Quota > 0 ? Math.Clamp(100.0 * list.Used / list.Quota, 0, 100) : 0;
            EmptyHint.Visibility = list.Items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var revision in list.Items) Render(who, revision);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (request == _refresh && !token.IsCancellationRequested) CloudSubtitle.Text = "读取云存档失败：" + ex.Message; }
    }

    private void Render(XmlPrincipal owner, CloudWorldRevision save)
    {
        var row = new Grid { Padding = new Thickness(16, 12, 16, 12), ColumnSpacing = 12, CornerRadius = new CornerRadius(8),
            Background = ThemeService.Brush("CardBackgroundBrush"), BorderBrush = ThemeService.Brush("DividerBrush"), BorderThickness = new Thickness(1) };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.Children.Add(new StackPanel { Spacing = 3, Children = { Text(save.World), Text(RevisionText(save)) } });
        var download = new Button { Content = "下载" };
        var delete = new Button { Content = "删除" };
        download.Click += async (_, _) => await RunAsync(c => DownloadAsync(c, save), owner);
        delete.Click += async (_, _) => await RunAsync(async c =>
        {
            if (!await Confirm(c, "删除云端存档", $"XML 账号 {owner.UserName}\n{save.World}\n{RevisionText(save)}", "删除")) return null;
            await c.DeleteAsync(save);
            return "已删除云端存档。";
        }, owner);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { download, delete } };
        Grid.SetColumn(actions, 1);
        row.Children.Add(actions);
        SaveList.Children.Add(row);
    }

    private void ShowBusy(bool busy)
    {
        foreach (var command in SyncActions.Children.OfType<Button>()) command.IsEnabled = !busy;
        ProtectionButton.IsEnabled = SaveList.IsHitTestVisible = !busy;
        UploadProgressPanel.Visibility = CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        UploadBar.Value = 0;
        UploadBar.IsIndeterminate = busy;
        UploadText.Text = "";
    }

    private async Task RunAsync(Func<WorldCloudService, Task<string?>> action, XmlPrincipal? expected = null)
    {
        var page = _page;
        if (page == null || _operation != null) return;
        using var op = CancellationTokenSource.CreateLinkedTokenSource(page.Token);
        _operation = op;
        ShowBusy(true);
        string? message = null;
        try
        {
            var who = LinxAccountService.CapturePrincipal();
            if (expected != null && !LinxAccountService.IsCurrent(expected)) throw new IOException("列表所属账号已改变，请重新选择存档。");
            who ??= await XmlAccountDialog.SignInAsync(XamlRoot, op.Token);
            op.Token.ThrowIfCancellationRequested();
            if (who == null) return;
            _owner = who;
            var cloud = new WorldCloudService(who, op.Token);
            cloud.Check();
            message = await action(cloud);
            op.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { message = "操作已取消。"; }
        catch (Exception ex) { message = ex.Message; }
        finally
        {
            if (_operation == op)
            {
                var owner = _owner;
                _owner = null;
                _operation = null;
                ShowBusy(false);
                await RefreshAsync();
                if (_page == page && _operation == null && (owner == null || LinxAccountService.IsCurrent(owner)) && message != null) CloudSubtitle.Text = message;
            }
        }
    }

    // 只重试未提交的操作。重新登录后按原服务和用户名核对，并再次展示已冻结的目标。
    private async Task<(WorldCloudService Cloud, T Value)> WithLogin<T>(WorldCloudService c, Func<WorldCloudService, Task<T>> step, string? frozen = null)
    {
        try { return (c, await step(c)); }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            c.Check();
            if (!await Confirm(c, "重新登录 XML 账号", $"登录已过期：{c.Principal.UserName}\n{frozen}", "登录", false)) throw new OperationCanceledException();
            _owner = null;
            var renewed = await XmlAccountDialog.SignInAsync(XamlRoot, c.Token);
            c.Token.ThrowIfCancellationRequested();
            if (renewed == null || renewed.ServiceId != c.Principal.ServiceId || renewed.UserName != c.Principal.UserName)
                throw new OperationCanceledException("原云操作已取消。");
            _owner = renewed;
            c = new WorldCloudService(renewed, c.Token);
            if (frozen != null && !await Confirm(c, "继续原操作", frozen, "继续")) throw new OperationCanceledException();
            return (c, await step(c));
        }
    }

    private static TextBlock Text(string value) => new() { Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontFamily = FontService.BodyFont };

    private async Task<ContentDialogResult> Ask(WorldCloudService c, string title, object content, string primary, string? secondary = null, bool destructive = false)
    {
        c.Check();
        var result = await Ask(c.Token, title, content, primary, secondary, destructive);
        c.Check();
        return result;
    }

    private async Task<ContentDialogResult> Ask(CancellationToken token, string title, object content, string primary, string? secondary = null, bool destructive = false)
    {
        token.ThrowIfCancellationRequested();
        var d = new ContentDialog { XamlRoot = XamlRoot, Title = title, Content = content, PrimaryButtonText = primary,
            SecondaryButtonText = secondary ?? "", CloseButtonText = "取消", DefaultButton = destructive ? ContentDialogButton.Close : ContentDialogButton.Primary };
        FontService.ApplyToDialog(d);
        using var registration = token.Register(() => DispatcherQueue.TryEnqueue(() => d.Hide()));
        var result = await d.ShowAsync();
        token.ThrowIfCancellationRequested();
        return result;
    }

    private async Task<bool> Confirm(WorldCloudService c, string title, string details, string action, bool destructive = true) =>
        await Ask(c, title, Text(details), action, destructive: destructive) == ContentDialogResult.Primary;

    private static ComboBox Choices(string header, IEnumerable<string> choices)
    {
        var box = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch, MaxWidth = 460 };
        foreach (string item in choices) box.Items.Add(item);
        if (box.Items.Count > 0) box.SelectedIndex = 0;
        return box;
    }

    private async void SyncDown_Click(object sender, RoutedEventArgs e) => await RunAsync(async c =>
    {
        (c, var listing) = await WithLogin(c, current => current.ListAsync());
        var list = listing.Items.OrderBy(s => s.World).ToArray();
        if (list.Length == 0) return "云端还没有存档。";
        var choose = Choices("云存档", list.Select(s => $"{s.World} · {RevisionText(s)}"));
        if (await Ask(c, "从云端同步", choose, "选择目标") != ContentDialogResult.Primary) return null;
        return await DownloadAsync(c, list[choose.SelectedIndex]);
    });

    private async Task<string?> DownloadAsync(WorldCloudService c, CloudWorldRevision revision)
    {
        (c, _) = await WithLogin(c, async current => { await current.VerifyAsync(revision); return true; }, RevisionText(revision));
        var roots = await Task.Run(WorldRestoreService.Roots, c.Token);
        var choose = Choices("目标实例与物理位置", roots.Select(r => $"{r.Label} · {r.Parent}").Append("选择其他文件夹…"));
        if (await Ask(c, $"恢复「{revision.World}」", choose, "下一步") != ContentDialogResult.Primary) return null;
        WorldRoot root;
        if (choose.SelectedIndex == roots.Count)
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Instance));
            picker.FileTypeFilter.Add("*");
            var folder = await picker.PickSingleFolderAsync();
            c.Check();
            if (folder == null) return null;
            var physical = RootAccess.Inspect(folder.Path);
            if (physical.Status != RootStatus.Available) throw new IOException("所选目录不可用。");
            var registered = roots.FirstOrDefault(r => RootAccess.Inspect(r.Parent).PhysicalKey == physical.PhysicalKey);
            if (registered == null)
            {
                var appKey = RootAccess.Inspect(Paths.AppData).PhysicalKey;
                for (string? dir = physical.FullPath; dir != null; dir = Path.GetDirectoryName(dir))
                {
                    var key = RootAccess.Inspect(dir).PhysicalKey;
                    if (roots.Any(r => r.Root.PhysicalKey == key) || key == appKey)
                        throw new IOException("此目录属于已有实例或启动器。请选择已登记的存档目录或独立文件夹。");
                }
            }
            root = registered ?? new WorldRoot(physical, [], true);
        }
        else root = roots[choose.SelectedIndex];
        IReadOnlyList<LocalWorld> worlds = root.External ? [] : await Task.Run(() => WorldRestoreService.Worlds(root), c.Token);
        var name = new TextBox { Header = "另存为", Text = WorldRestoreService.CopyName(root, revision.World) };
        var local = Choices("覆盖已有世界", worlds.Select(w => $"{w.Name} · {w.Info?.Version}"));
        int match = worlds.ToList().FindIndex(w => w.Name.Equals(revision.World, StringComparison.OrdinalIgnoreCase));
        local.SelectedIndex = match;
        var panel = new StackPanel { Spacing = 10, Children = { Text(root.Parent), name } };
        if (worlds.Count > 0) panel.Children.Add(local);
        var mode = await Ask(c, "选择恢复方式", panel, "另存为新世界", worlds.Count > 0 ? "选择覆盖" : null);
        if (mode == ContentDialogResult.None) return null;
        LocalWorld? old = null;
        if (mode == ContentDialogResult.Secondary)
        {
            if (local.SelectedIndex < 0) throw new IOException("请选择要覆盖的世界。");
            old = worlds[local.SelectedIndex];
            if (!WorldArchive.SupportsGameLock(old.Path, old.Info))
            {
                if (!await Confirm(c, "这个世界无法验证原位覆盖", $"可另存到 {Path.Combine(root.Parent, name.Text)}", "改为另存", false)) return null;
                old = null;
            }
        }
        var leaf = old?.Name ?? name.Text;
        RestoreTarget target;
        using (await root.Lock(c.Token))
            target = await Task.Run(() => WorldRestoreService.Freeze(root, leaf, old, c.Token), c.Token);
        var details = $"XML 账号 {c.Principal.UserName}\n云存档 {revision.World} · {RevisionText(revision)}\n\n{root.Label}\n{target.Path}";
        if (old != null) details += $"\n\n本地展开 {Size(target.Before!.Bytes)} · {target.Before.Files} 个文件\n覆盖前保护副本将保存在 {WorldRestoreService.Store}。";
        if (!await Confirm(c, old == null ? "确认另存" : "保护并覆盖世界", details, old == null ? "下载副本" : "保护并覆盖", old != null)) return null;
        using var lease = await root.Lock(c.Token);
        c.Check();
        (c, _) = await WithLogin(c, async current => { await current.VerifyAsync(revision); return true; }, details);
        WorldRestoreService.OutsideWorld(WorldRestoreService.Store, root);
        using var transfer = new WorldTransferFiles();
        CloudSubtitle.Text = "正在下载云存档…";
        (c, _) = await WithLogin(c, async current => { await current.DownloadAsync(revision, transfer.Archive, Progress(current)); return true; }, details);
        c.Check();
        CloudSubtitle.Text = "正在校验并恢复世界…";
        (c, var result) = await WithLogin(c, current => Task.Run(() => WorldRestoreService.RestoreAsync(target, transfer.Archive,
            () => current.VerifyAsync(revision), current.Check, current.Token, commitIfCurrent: current.Commit), current.Token), details);
        c.Check();
        try { c.Mark(result.WorldId, revision, result.Snapshot.Digest); }
        catch (IOException ex) { return $"世界已恢复到 {result.Path}。同步记录待核对：{ex.Message}\n{result.Protection}"; }
        return $"已恢复到 {result.Path}" + (result.Protection == null ? "" : $"\n覆盖前保护副本：{result.Protection}");
    }

    private async void Upload_Click(object sender, RoutedEventArgs e) => await RunAsync(c => ChooseUpload(c, false));
    private async void SyncCheck_Click(object sender, RoutedEventArgs e) => await RunAsync(c => ChooseUpload(c, true));

    private async Task<string?> ChooseUpload(WorldCloudService c, bool compare)
    {
        (c, var list) = await WithLogin(c, current => current.ListAsync());
        var worlds = await Task.Run(() => WorldRestoreService.Roots().SelectMany(WorldRestoreService.Worlds).ToArray(), c.Token);
        if (worlds.Length == 0) return "已登记实例中没有本地世界。";
        var labels = new List<string>();
        var candidates = new List<LocalWorld>();
        foreach (var world in worlds)
        {
            string label = $"{world.Name} · {world.Root.Label} · {world.Path}";
            if (compare)
            {
                try
                {
                    using var lease = await world.Root.Lock(c.Token);
                    var snapshot = await Task.Run(() => WorldRestoreService.Freeze(world.Root, world.Name, world, c.Token), c.Token);
                    var state = c.State(world, list, snapshot.Before!.Digest);
                    if (state is "本地已更改" or "尚无共同修订") candidates.Add(world);
                    label = state + " · " + label;
                }
                catch (IOException ex) { label = $"待核对（{ex.Message}） · {label}"; }
            }
            labels.Add(label);
        }
        var choose = Choices("本地世界与位置", labels);
        var action = await Ask(c, compare ? "检查同步" : "上传存档", choose, "查看上传内容",
            candidates.Count > 1 ? $"逐项上传（{candidates.Count}）" : null);
        if (action == ContentDialogResult.None) return null;
        if (action == ContentDialogResult.Secondary)
        {
            int completed = 0;
            foreach (var candidate in candidates)
            {
                c.Check();
                if (await UploadAsync(c, candidate, list) == null) break;
                completed++;
            }
            return $"已核对 {completed} / {candidates.Count} 个上传结果。";
        }
        return await UploadAsync(c, worlds[choose.SelectedIndex], list);
    }

    private async Task<string?> UploadAsync(WorldCloudService c, LocalWorld world, CloudWorldList list)
    {
        var prior = list.Named(world.Name);
        using var lease = await world.Root.Lock(c.Token);
        using var hold = WorldArchive.HoldStopped(world.Path);
        if (RootAccess.Inspect(world.Path).PhysicalKey != world.Key) throw new IOException("来源世界已更换，请重新选择。");
        WorldRestoreService.OutsideWorld(WorldRestoreService.Store, world.Root);
        using var transfer = new WorldTransferFiles();
        CloudSubtitle.Text = "正在校验本地归档…";
        var snapshot = await Task.Run(() =>
        {
            var before = WorldArchive.Inspect(world.Path, c.Token);
            return WorldArchive.Create(world.Path, transfer.Archive, before, true, c.Token);
        }, c.Token);
        var versions = world.Root.Instances.ToArray();
        var choice = Choices("上传关联实例", versions.Select(v => $"{v.DisplayName} · {v.VersionId}"));
        var details = $"XML 账号 {c.Principal.UserName}\n{world.Path}\n{snapshot.Files} 个文件 · 上传 {Size(new FileInfo(transfer.Archive).Length)}\n" +
            (prior == null ? "将在云端新建同名存档。" : $"将替换云存档 {prior.World} · {RevisionText(prior)}");
        if (snapshot.Files < 3 || snapshot.Bytes < 4096) details += "\n本地文件很少，请确认世界进度完整。";
        var panel = new StackPanel { Spacing = 10, Children = { Text(details), choice } };
        if (await Ask(c, "确认上传存档", panel, "上传", destructive: prior != null) != ContentDialogResult.Primary) return null;
        string version = versions[choice.SelectedIndex].VersionId;
        details += $"\n上传版本：{version}";
        if (await Task.Run(() => WorldArchive.Inspect(world.Path, c.Token), c.Token) != snapshot) throw new IOException("打包后本地世界已变化。");
        CloudSubtitle.Text = "正在上传…";
        world.Root.Validate();
        (c, _) = await WithLogin(c, async current => { await current.UploadAsync(world.Name, version, transfer.Archive, prior, Progress(current)); return true; }, details);
        c.Check();
        CloudSubtitle.Text = "上传已发送，正在读回云端副本…";
        try
        {
            var remote = (await c.ListAsync()).Named(world.Name) ?? throw new IOException("云端尚未返回新记录。");
            await c.DownloadAsync(remote, transfer.Readback);
            if (await Task.Run(() => WorldArchive.Read(transfer.Readback, null, c.Token), c.Token) != snapshot) throw new IOException("云端副本与所传快照不符。");
            await c.VerifyAsync(remote);
            world.Root.Validate();
            c.Mark(world.WorldId, remote, snapshot.Digest);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw new IOException("上传已发送，云端结果待核对：" + ex.Message, ex); }
        return $"已上传并读回「{world.Name}」。";
    }

    private async void Protection_Click(object sender, RoutedEventArgs e)
    {
        if (_page == null || _operation != null) return;
        using var op = CancellationTokenSource.CreateLinkedTokenSource(_page.Token);
        _operation = op;
        ShowBusy(true);
        string? outcome = null;
        try
        {
            var backups = await Task.Run(WorldRestoreService.Protections, op.Token);
            if (backups.Count == 0) { outcome = "尚无覆盖前保护副本。"; return; }
            var choose = Choices("保护副本", backups.Select(b => $"{b.Name} · {b.Created.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {b.OriginalRoot}"));
            if (await Ask(op.Token, "恢复保护副本", choose, "选择目标") != ContentDialogResult.Primary) return;
            var backup = backups[choose.SelectedIndex];
            var roots = await Task.Run(WorldRestoreService.Roots, op.Token);
            if (roots.Count == 0) { outcome = $"请先连接实例目录。保护归档位于 {backup.Archive}"; return; }
            var picker = Choices("目标实例与位置", roots.Select(r => $"{r.Label} · {r.Parent}"));
            picker.SelectedIndex = roots.ToList().FindIndex(r => r.Root.PhysicalKey == backup.RootKey);
            if (await Ask(op.Token, "将原世界恢复为独立副本", picker, "下一步") != ContentDialogResult.Primary || picker.SelectedIndex < 0) return;
            var root = roots[picker.SelectedIndex];
            using var lease = await root.Lock(op.Token);
            var name = WorldRestoreService.CopyName(root, backup.Name);
            var target = WorldRestoreService.Freeze(root, name, null, op.Token);
            if (await Ask(op.Token, "确认恢复保护副本", Text($"{backup.Archive}\n\n恢复到 {target.Path}"), "恢复副本") != ContentDialogResult.Primary) return;
            var result = await Task.Run(() => WorldRestoreService.RestoreAsync(target, backup.Archive, () => Task.CompletedTask,
                op.Token.ThrowIfCancellationRequested, op.Token, backup.Digest), op.Token);
            outcome = $"保护副本已恢复到 {result.Path}";
        }
        catch (OperationCanceledException) { outcome = "操作已取消。"; }
        catch (Exception ex) { outcome = ex.Message; }
        finally
        {
            if (_operation == op)
            {
                _operation = null;
                ShowBusy(false);
                if (outcome != null) CloudSubtitle.Text = outcome;
            }
        }
    }

    private IProgress<(long, long)> Progress(WorldCloudService c)
    {
        long previous = 0;
        return new Progress<(long Done, long Total)>(p =>
        {
            if (c.Token.IsCancellationRequested || _owner != c.Principal || p.Done < previous + 1048576 && p.Done != p.Total) return;
            previous = p.Done;
            UploadBar.IsIndeterminate = false;
            UploadBar.Value = p.Total > 0 ? 100.0 * p.Done / p.Total : 0;
            UploadText.Text = $"{Size(p.Done)} / {Size(p.Total)}";
        });
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _operation?.Cancel();
    private static string Size(long bytes) => bytes >= 1073741824 ? $"{bytes / 1073741824d:F2} GiB" : bytes >= 1048576 ? $"{bytes / 1048576d:F1} MiB" : bytes >= 1024 ? $"{bytes / 1024d:F1} KiB" : $"{bytes} B";
    private static string RevisionText(CloudWorldRevision r) => $"#{r.Id} · {r.Version} · {Size(r.Size)} · {DateTimeOffset.FromUnixTimeSeconds(r.UpdatedAt).ToLocalTime():yyyy-MM-dd HH:mm:ss}";
}
