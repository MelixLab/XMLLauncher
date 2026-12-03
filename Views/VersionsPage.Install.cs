using LinxLauncher.Controls;
using LinxLauncher.Models;
using LinxLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace LinxLauncher.Views;

public sealed partial class VersionsPage
{
    private void SaveDraft(VersionInstallDraft draft)
    {
        AtomicJsonStore.Update(DraftFile, VersionDraftJson.Default.VersionInstallDraft, _ => draft);
        _draft = draft;
        ResumeDraft.Visibility = _installedOnly ? Visibility.Collapsed : Visibility.Visible;
        ResumeDraft.Content = draft.ResultId != null ? "打开上次安装的实例" : "继续上次的安装选择";
    }

    private async void ResumeDraft_Click(object sender, RoutedEventArgs e)
    {
        if (_installing || _draft is not { } draft) return;
        try
        {
            if (draft.ResultId is Guid id) { OpenRoute(id); return; }
            if (draft.TaskId is Guid taskId && DownloadTasks.List().FirstOrDefault(t => t.TaskId == taskId) is { } task && task.Phase != DownloadPhase.Canceled)
            {
                if (task.Phase == DownloadPhase.Completed)
                {
                    var result = AppState.Installer.GetInstallResult(taskId);
                    OpenInstalledResult(FinishInstall(draft, result));
                }
                else MainWindow.Instance?.NavigateTo("downloads", taskId);
                return;
            }
            if (draft.TaskId is Guid saved && draft.ConfirmedRoot != null && !DownloadTasks.List().Any(t => t.TaskId == saved))
            {
                _installing = true;
                var generation = _detailGeneration;
                try
                {
                    var installed = await SubmitConfirmedAsync(draft);
                    if (_active && generation == _detailGeneration) OpenInstalledResult(installed);
                }
                finally { _installing = false; }
                return;
            }
            if (draft.ReinstallTarget is { } reinstall)
            {
                InstanceCatalog.ValidateCurrent(reinstall);
                OpenRoute(reinstall.InstanceId);
                return;
            }
            var visitGeneration = _detailGeneration;
            if (_manifest == null) await LoadManifestAsync();
            if (!_active || _installedOnly || visitGeneration != _detailGeneration) return;
            FilterBox.SelectedIndex = Math.Clamp(draft.Filter, 0, 2);
            SearchBox.Text = draft.Query;
            var version = _manifest?.Versions.FirstOrDefault(v => v.Id == draft.Game) ?? new VersionSummary { Id = draft.Game };
            ShowVersion(version, null, true);
        }
        catch (Exception ex) { MainWindow.Instance?.Toast(FirstLine(ex.Message), true); }
    }

    private static GameIdentity? DraftRole(VersionInstallDraft? draft)
    {
        if (draft?.AccountId == null) return null;
        var role = AccountService.Capture(draft.AccountId);
        return role != null && role.Generation == draft.AccountGeneration ? role : null;
    }

    private async Task<GameIdentity?> ChooseRoleAsync(GameIdentity? preferred)
    {
        while (_active)
        {
            var roles = AccountService.Store.Accounts.Select(AccountService.IdentityOf).ToList();
            var picker = new ComboBox { Header = "游戏角色", HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var role in roles) picker.Items.Add($"{role.Name} · {(role.IsMicrosoft ? "Microsoft" : "离线")}");
            picker.Items.Add("添加离线角色"); picker.Items.Add("登录 Microsoft");
            var index = roles.FindIndex(r => r == preferred);
            picker.SelectedIndex = index >= 0 ? index : roles.Count == 0 ? 0 : -1;
            var name = new TextBox { Header = "离线角色名", Visibility = picker.SelectedIndex == roles.Count ? Visibility.Visible : Visibility.Collapsed };
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "选择本次游戏角色", PrimaryButtonText = "使用此角色", CloseButtonText = "返回",
                IsPrimaryButtonEnabled = picker.SelectedIndex >= 0, Content = new StackPanel { Spacing = 10, Children = { picker, name, error } } };
            picker.SelectionChanged += (_, _) => { name.Visibility = picker.SelectedIndex == roles.Count ? Visibility.Visible : Visibility.Collapsed; dialog.IsPrimaryButtonEnabled = picker.SelectedIndex >= 0; };
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (picker.SelectedIndex == roles.Count && !System.Text.RegularExpressions.Regex.IsMatch(name.Text.Trim(), @"^[A-Za-z0-9_]{1,16}$"))
                { error.Text = "离线角色名可含 1–16 个英文字母、数字或下划线。"; args.Cancel = true; }
            };
            FontService.ApplyToDialog(dialog);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
            if (picker.SelectedIndex < roles.Count)
            {
                var selected = roles[picker.SelectedIndex];
                if (AccountService.IsValid(selected)) return selected;
                continue;
            }
            if (picker.SelectedIndex == roles.Count) return AccountService.IdentityOf(AccountService.AddOffline(name.Text.Trim()));
            if (await GameAccountDialog.SignInAsync(XamlRoot, null, default) is { } signedIn) return signedIn;
        }
        return null;
    }

    private async void Play_Click(object sender, RoutedEventArgs e)
    {
        if (_target is not { } target) return;
        try
        {
            var role = _draft?.ResultId == target.InstanceId ? DraftRole(_draft) : AccountService.CaptureCurrent();
            role ??= await ChooseRoleAsync(null);
            if (role == null || !_active || target.InstanceId != _target?.InstanceId) return;
            InstanceCatalog.ValidateCurrent(target);
            await GameSession.StartAsync(target, role, XamlRoot);
        }
        catch (Exception ex) { MainWindow.Instance?.Toast(FirstLine(ex.Message), true); }
    }

    private async void Migration_Click(object sender, RoutedEventArgs e)
    {
        if (_target is not { } target || !Enum.TryParse<InstanceMigrationAction>((sender as Button)?.Tag as string, out var action)) return;
        try
        {
            if (await InstanceMigrationDialog.ShowAsync(XamlRoot, target, action) is { } result && _active)
            { AppState.RefreshInstalled(); OpenRoute(result.InstanceId); }
        }
        catch (Exception ex) { MainWindow.Instance?.Toast(FirstLine(ex.Message), true); }
    }

    private void Resource_Click(object sender, RoutedEventArgs e)
    {
        if (_target is not { } target || sender is not Button { Tag: string route } button) return;
        NavigateFromAction(button, route, new ResourcePageTarget(route, target.InstanceId, Action: route switch { "mods" => "manage", "modpacks" => "update", _ => null }));
    }

    private void InstancePage_Click(object sender, RoutedEventArgs e)
    {
        if (_target is not { } target || sender is not Button { Tag: string route } button) return;
        object parameter = route == "history" ? new PlayingRoute(SourceTag: "versions", InstanceId: target.InstanceId) : target.InstanceId;
        NavigateFromAction(button, route, parameter);
    }

    private void Mods_DragOver(object sender, DragEventArgs e)
    {
        if (_target != null && e.DataView.Contains(StandardDataFormats.StorageItems))
        { e.AcceptedOperation = DataPackageOperation.Copy; e.DragUIOverride.Caption = "添加到此实例的 mods 文件夹"; }
    }

    private async void Mods_Drop(object sender, DragEventArgs e)
    {
        if (_target is not { } target || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        try
        {
            var files = (await e.DataView.GetStorageItemsAsync()).OfType<StorageFile>().Where(f => f.FileType.Equals(".jar", StringComparison.OrdinalIgnoreCase)).ToList();
            if (files.Count == 0) return;
            using var lease = await RootAccess.AcquireAsync(Guid.NewGuid(), [target], [new(target.GameRoot, "mods", RootScope.Tree, RootAccessMode.Write)], default);
            var folder = RootAccess.Child(target.GameRoot, "mods");
            Directory.CreateDirectory(folder);
            int copied = 0;
            foreach (var file in files)
            {
                using var pin = RootAccess.PinChild(target.GameRoot, Path.Combine("mods", RootAccess.Segment(file.Name)), allowMissing: true);
                var dest = Path.Combine(folder, file.Name);
                if (File.Exists(dest)) continue;
                File.Copy(file.Path, dest, false); copied++;
            }
            MainWindow.Instance?.Toast($"已添加 {copied} 个 Mod，跳过 {files.Count - copied} 个同名文件。");
            if (_target?.InstanceId == target.InstanceId) LoadInstance(target);
        }
        catch (Exception ex) { MainWindow.Instance?.Toast(FirstLine(ex.Message), true); }
        finally { deferral.Complete(); }
    }

    private static long KnownBytes(VersionDetail detail)
    {
        var client = detail.Downloads?.GetValueOrDefault("client")?.Size ?? 0;
        var libs = (detail.Libraries ?? []).Where(l => VersionService.IsAllowed(l.Rules)).Sum(l => l.Downloads?.Artifact?.Size ?? 0L);
        return client + libs + (detail.AssetIndex?.TotalSize ?? 0);
    }

    private static string SpaceText(string path, long bytes)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!);
            return $"清单已知内容 {GameInstaller.FormatSize(bytes)} · 目标卷可用 {GameInstaller.FormatSize(drive.AvailableFreeSpace)}\n实际下载会复用已验证文件；加载器、临时文件的额外空间尚未计入。";
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return "目标卷可用空间待核对。"; }
    }

    private void OpenTask_Click(object sender, RoutedEventArgs e) => MainWindow.Instance?.NavigateTo("downloads", _draft?.TaskId);

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_installing || _selected == null || _detail == null) return;
        var detail = _detail;
        var target = _target;
        var kind = _loader;
        var game = _components?.Base ?? _selected.Id;
        var build = LoaderVersionBox.SelectedItem as LoaderVersion;
        if (_detailIssue != null || (kind != LoaderKind.Vanilla && build == null)) return;
        var generation = _detailGeneration;
        var source = _resourceSource;
        _installing = true;
        InstallButton.IsEnabled = false;
        try
        {
            var last = _draft?.Game == game && _draft.Loader == kind && _draft.Build == build?.Name && _draft.ResultId == null ? _draft : null;
            var role = DraftRole(last) ?? AccountService.CaptureCurrent();
            var name = new TextBox { Header = "实例显示名", Text = target?.DisplayName ?? last?.Name ?? (kind == LoaderKind.Vanilla ? game : $"{game} {KindName(kind)}"), IsReadOnly = target != null };
            var library = new TextBox { Header = "游戏库目录", Text = target?.LibraryRoot.FullPath ?? last?.Library ?? Paths.GameDir, IsReadOnly = true };
            var changeLibrary = new Button { Content = "选择其他游戏库", IsEnabled = target == null };
            var changeRole = new Button { Content = "选择游戏角色" };
            var roleText = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var javaStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            var space = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var knownBytes = KnownBytes(detail);
            var requirement = JavaService.Requirement(detail, KindName(kind));
            string? preferred = target == null ? last?.PreferredHome ?? AppState.Settings.JavaHome : AppState.Instances.GetOverrides(target)?.JavaHome ?? AppState.Settings.JavaHome;
            var preferredBefore = preferred;
            var recommended = new Button { Content = "改用推荐的 Java" };
            JavaSelection java = new(null, "");
            bool chooseRole = false;
            bool download = false;
            RootRef? frozenRoot = null;
            void CheckSpace() => space.Text = SpaceText(library.Text, knownBytes);
            VersionInstallDraft Draft() => new(game, kind, build?.Name, library.Text, name.Text.Trim(), role?.AccountId, role?.Generation, SearchBox.Text, _filter, PreferredHome: preferred, ReinstallTarget: target);
            while (_active && generation == _detailGeneration)
            {
                java = await Task.Run(() => JavaService.Select(requirement, preferred));
                if (!_active || generation != _detailGeneration) return;
                javaStatus.Text = java.Message;
                recommended.Visibility = !string.IsNullOrEmpty(preferred) && java.Runtime == null ? Visibility.Visible : Visibility.Collapsed;
                roleText.Text = role == null ? "尚未选择游戏角色" : $"{role.Name} · {(role.IsMicrosoft ? "Microsoft 游戏账号" : "离线角色")}";
                CheckSpace();
                var form = new StackPanel { Spacing = 10 };
                var issue = new TextBlock { TextWrapping = TextWrapping.Wrap };
                var javaRequirement = requirement.Major > 0 ? $"需要 Java {requirement.Major} {requirement.Architecture}" : "元数据尚未声明 Java 要求";
                if (target == null && kind != LoaderKind.Vanilla) javaRequirement += "（游戏元数据，加载器要求将在解析安装配置时核对）";
                var caption = new TextBlock { Text = $"Minecraft {game} · {KindName(kind)} {build?.Name}\n{javaRequirement}", TextWrapping = TextWrapping.Wrap };
                foreach (var control in new UIElement[] { caption, name, library, changeLibrary, roleText, changeRole, javaStatus, recommended, space, issue }) form.Children.Add(control);
                download = java.Runtime == null && string.IsNullOrEmpty(preferred) && requirement.Major > 0;
                var dialog = new ContentDialog { Title = target == null ? "安装预览" : "重新安装预览", XamlRoot = XamlRoot,
                    PrimaryButtonText = download ? $"获取 Java {requirement.Major} 并安装" : "确认安装", CloseButtonText = "返回",
                    IsPrimaryButtonEnabled = role != null && (java.Runtime != null || download),
                    Content = new ScrollViewer { MaxHeight = Math.Max(180, XamlRoot.Size.Height * .58), Content = form } };
                bool chooseLibrary = false, useRecommended = false;
                chooseRole = false;
                void PickRole(object s, RoutedEventArgs e) { chooseRole = true; dialog.Hide(); }
                void PickLibrary(object s, RoutedEventArgs e) { chooseLibrary = true; dialog.Hide(); }
                void PickJava(object s, RoutedEventArgs e) { useRecommended = true; dialog.Hide(); }
                changeRole.Click += PickRole; changeLibrary.Click += PickLibrary; recommended.Click += PickJava;
                dialog.PrimaryButtonClick += (_, args) =>
                {
                    try
                    {
                        if (string.IsNullOrWhiteSpace(name.Text) || name.Text.Trim().Length > 160) throw new IOException("请输入 1–160 个字符的实例名。");
                        frozenRoot = RootAccess.Inspect(library.Text);
                        if (frozenRoot.Status != RootStatus.Available || !InstanceCatalog.CanUseLibrary(frozenRoot.FullPath)) throw new IOException("游戏库不可用或其物理位置已变更。");
                        if (role == null || !AccountService.IsValid(role)) throw new IOException("游戏角色已失效，请重新选择。");
                        if (target != null) InstanceCatalog.ValidateCurrent(target);
                        SaveDraft(Draft());
                    }
                    catch (Exception ex) { issue.Text = FirstLine(ex.Message); args.Cancel = true; }
                };
                FontService.ApplyToDialog(dialog);
                var answer = await dialog.ShowAsync();
                changeRole.Click -= PickRole; changeLibrary.Click -= PickLibrary; recommended.Click -= PickJava;
                form.Children.Clear();
                if (answer == ContentDialogResult.Primary) break;
                if (chooseRole) { var picked = await ChooseRoleAsync(role); if (picked != null) role = picked; }
                else if (chooseLibrary)
                {
                    var picker = new FolderPicker(); picker.FileTypeFilter.Add("*");
                    WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Instance!));
                    if (await picker.PickSingleFolderAsync() is { } folder) library.Text = folder.Path;
                }
                else if (useRecommended) preferred = "";
                else { SaveDraft(Draft()); return; }
            }
            if (frozenRoot == null || role == null || !_active || generation != _detailGeneration) return;
            var old = target == null ? await FindSameAsync(frozenRoot, game, kind, build?.Name) : null;
            if (old != null)
            {
                var duplicate = new ContentDialog { XamlRoot = XamlRoot, Title = "此配置已安装", Content = $"{old.DisplayName}\n{old.VersionRoot.FullPath}", PrimaryButtonText = "打开实例", SecondaryButtonText = "另建副本", CloseButtonText = "返回" };
                FontService.ApplyToDialog(duplicate);
                var answer = await duplicate.ShowAsync();
                if (answer == ContentDialogResult.Primary) OpenInstalledResult(old);
                else if (answer == ContentDialogResult.Secondary && await InstanceMigrationDialog.ShowAsync(XamlRoot, old, InstanceMigrationAction.Clone) is { } clone) OpenRoute(clone.InstanceId);
                return;
            }
            if (!_active || generation != _detailGeneration) return;
            var confirmed = Draft() with { TaskId = Guid.NewGuid(), ConfirmedRoot = frozenRoot, InstallerUrl = build?.InstallerUrl,
                DownloadJava = download ? requirement.Major : 0, UpdateJavaOverride = preferred != preferredBefore };
            SaveDraft(confirmed);
            OpenTaskButton.Visibility = Visibility.Visible;
            var installed = await SubmitConfirmedAsync(confirmed);
            if (_active && generation == _detailGeneration)
            {
                if (source?.DraftId != null) MainWindow.Instance?.NavigateTo(source.Route, source with { InstanceId = installed.InstanceId });
                else OpenInstalledResult(installed);
            }
            MainWindow.Instance?.Toast($"已安装 {installed.DisplayName}（{installed.VersionId}）");
        }
        catch (OperationCanceledException) { MainWindow.Instance?.Toast("安装已中断，可从版本库恢复选择。"); }
        catch (Exception ex) { MainWindow.Instance?.Toast(FirstLine(ex.Message), true); }
        finally { _installing = false; if (_active) UpdateSummary(); }
    }

    private async Task<InstanceTarget> SubmitConfirmedAsync(VersionInstallDraft draft)
    {
        var library = draft.ConfirmedRoot ?? throw new IOException("请重新确认游戏库。");
        var id = draft.TaskId ?? throw new IOException("安装任务标识缺失。");
        if (RootAccess.Inspect(library.FullPath) != library) throw new IOException("目标游戏库已变更，请重新确认。");
        if (draft.DownloadJava > 0 && await JavaInstaller.EnsureAsync(draft.DownloadJava, null, default) == null)
            throw new IOException($"未找到可验证的 Java {draft.DownloadJava} 发行包。");
        if (DraftRole(draft) == null) throw new IOException("游戏角色已变更，请重新选择角色后确认安装。");
        if (draft.ReinstallTarget is { } target) InstanceCatalog.ValidateCurrent(target);
        var result = await AppState.Installer.InstallAsync(library, draft.Game, draft.Loader, draft.Build, draft.InstallerUrl,
            null, default, id, draft.Name, draft.ReinstallTarget);
        return FinishInstall(draft, result);
    }

    private InstanceTarget FinishInstall(VersionInstallDraft draft, GameInstallResult result)
    {
        var installed = AppState.Instances.Capture(result.InstanceId);
        if (result.TaskId != draft.TaskId || installed.VersionId != result.FinalId ||
            draft.ConfirmedRoot is { } library && installed.LibraryRoot.RootId != library.RootId ||
            draft.ReinstallTarget is { } target && (target.InstanceId != installed.InstanceId || target.VersionRoot.RootId != installed.VersionRoot.RootId))
            throw new IOException("安装结果与已确认的实例或目录不一致，请核对原任务。");
        if (draft.UpdateJavaOverride) SetJavaOverride(installed, draft.PreferredHome);
        SaveDraft(draft with { ResultId = installed.InstanceId });
        AppState.RefreshInstalled();
        return installed;
    }

    private static void SetJavaOverride(InstanceTarget target, string? home)
    {
        InstanceCatalog.Edit(registry =>
        {
            if (!registry.Rows.TryGetValue(target.InstanceId, out var row) || InstanceCatalog.Pending(registry, target.InstanceId) || row.Target.PathRevision != target.PathRevision)
                throw new IOException("实例登记已变更。");
            var settings = row.Settings ?? new InstanceSettings { Isolated = target.Layout == InstanceLayout.Isolated };
            settings.JavaHome = home;
            registry.Rows[target.InstanceId] = row with { Settings = settings };
            return true;
        });
    }

    private static async Task<InstanceTarget?> FindSameAsync(RootRef library, string game, LoaderKind kind, string? build)
    {
        foreach (var candidate in AppState.Instances.List().Where(t => t.LibraryRoot.RootId == library.RootId && (t.VersionId == game || t.BaseVersionId == game)))
        {
            var profile = InstalledComponents.Read(await AppState.Versions.ResolveAsync(candidate, default));
            if (profile.Issue == null && profile.Kind == kind && profile.Base == game && profile.Build == build) return candidate;
        }
        return null;
    }
}
