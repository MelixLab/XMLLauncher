using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using LinxLauncher.Services;
using Windows.Storage.Pickers;

namespace LinxLauncher.Views;

public sealed partial class ModsPage
{
    private bool _busy;
    private static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private void SetActionStatus(string message)
    {
        ActionStatus.Text = message;
        ActionStatus.Visibility = Show(message.Length > 0);
    }

    private async Task Guard(Func<CancellationToken, Task> action)
    {
        if (_busy || _visit == null)
            return;
        var token = _visit.Token;
        _busy = true;
        TargetBox.IsEnabled = WorldBox.IsEnabled = ChannelBox.IsEnabled = false;
        try
        {
            await action(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                SetActionStatus(ex.Message);
        }
        finally
        {
            _busy = false;
            TargetBox.IsEnabled = WorldBox.IsEnabled = ChannelBox.IsEnabled = true;
        }
    }

    private void InitializeEntry()
    {
        _updatingFilters = true;
        try
        {
            _draft = null;
            if (_entry.DraftId is Guid draftId)
                _draft = ResourceLibrary.Load(draftId);
            DownloadPlan? returningPlan = _entry.TaskId is Guid returningId && DownloadTasks.HasPlan(returningId)
                ? DownloadTasks.ReadPlan(returningId) : null;
            if (returningPlan?.Kind == "files" && returningPlan.ReturnRoute == "modpacks" &&
                Guid.TryParse(returningPlan.SourceState, out var archiveDraft))
                _draft = ResourceLibrary.Load(archiveDraft);
            var last = ResourceLibrary.LastView(_entry.Route);
            if (_entry.LocalFile == null && _entry.TaskId == null &&
                (_entry.InstanceId == null || _entry.InstanceId == last?.Scope.Target?.InstanceId) &&
                (_entry.WorldId == null || _entry.WorldId == last?.Scope.WorldId)) _draft ??= last;
            _draft ??= ResourceLibrary.Recent(_entry.Route, _entry.InstanceId, _entry.WorldId);
            Guid? taskTarget = null;
            if (_entry.TaskId is Guid task && DownloadTasks.HasPlan(task))
                taskTarget = DownloadTasks.ReadPlan(task).Target?.InstanceId;
            var targetId = _entry.InstanceId ?? taskTarget ?? _draft?.Scope.Target?.InstanceId;
            var worldId = _entry.WorldId ?? _draft?.Scope.WorldId;
            _targets = AppState.Instances.List().Where(t => t.GameRoot.Status == RootStatus.Available).ToArray();
            UiList.Fill(TargetBox, _targets.Select(t => $"{t.DisplayName} · {t.GameRoot.FullPath}"));
            TargetBox.PlaceholderText = _targets.Length == 0 ? "暂无可选实例" : "选择目标实例";
            TargetBox.SelectedIndex = Array.FindIndex(_targets, t => t.InstanceId == targetId);
            FillWorlds(worldId);
            if (_draft?.Scope.Target?.InstanceId != Target?.InstanceId && _draft?.Items.Length > 0)
                _draft = null;
            _draft ??= new(Guid.NewGuid(), _entry.Route, "", "release", ResourceLibrary.Scope(Target, World), []);
            if (_draft.Items.Length == 0 || _entry.DraftId != null && _draft.Scope.Target == null)
                _draft = _draft with
                {
                    Scope = ResourceLibrary.Scope(Target, World)
                };
            _draft = _draft with
            {
                File = _entry.LocalFile ?? _draft.File,
                PackUpdate = _entry.Action == "update" ? Target?.InstanceId : _entry.LocalFile != null ? null : _draft.PackUpdate
            };
            SortBox.SelectedIndex = Math.Clamp(_draft.Sort, 0, 3);
            var route = _entry.Route;
            PageTitle.Text = ResourceLibrary.Label(route);
            SearchBox.Text = _draft.Query;
            SearchBox.PlaceholderText = route == "mods" ? "搜索 Mod" : "搜索" + PageTitle.Text;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SearchBox, SearchBox.PlaceholderText);
            SearchRow.Visibility = SortBox.Visibility = ChannelBox.Visibility = ResultsPanel.Visibility = LocalItem.Visibility = Show(route != "maps");
            WorldBox.Visibility = Show(route == "datapacks");
            MapActions.Visibility = SiteItem.Visibility = Show(route == "maps");
            ChannelBox.SelectedIndex = _draft.Channel switch
            {
                "beta" => 1,
                "alpha" => 2,
                _ => 0
            };
            SetActionStatus("");
            UpdateButtons();
            if (route == "maps")
            {
                UiList.Clear(ResultList);
            }
            else
                _ = SearchAsync(true, restoreView: true);
            if (IsLoaded)
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_opening)
                    {
                        _opening = false;
                        _ = Guard(OpenEntry);
                    }
                });
        }
        finally
        {
            _updatingFilters = false;
        }
    }

    private async Task OpenEntry(CancellationToken ct)
    {
        if (_entry.TaskId is Guid id)
        {
            var plan = DownloadTasks.ReadPlan(id);
            var state = DownloadTasks.List().FirstOrDefault(s => s.TaskId == id);
            if (state?.Phase != DownloadPhase.Completed)
            {
                SetActionStatus(state?.Detail ?? "请在下载管理继续原任务。");
                return;
            }

            if (plan.Kind == "mrpack")
            {
                var pack = ModpackService.Read(id);
                SetActionStatus("整合包已安装到 " + AppState.Instances.Capture(pack.Instance).GameRoot.FullPath);
                ResultInstance(pack.Instance);
            }
            else if (plan.Kind == "resources")
            {
                var scope = ResourceDownloadAdapter.Intent(plan).Scope;
                if (scope.WorldId is Guid world)
                    MainWindow.Instance?.NavigateTo("worlds", new WorldPageTarget(scope.Target!.InstanceId, world));
                else if (plan.ReturnRoute == "mods")
                    await ManageMods(ct);
                else
                {
                    SetActionStatus("文件已安装到 " + plan.Root.FullPath + "。请到游戏设置中选择。");
                    await Windows.System.Launcher.LaunchFolderPathAsync(Path.GetDirectoryName(RootAccess.Child(plan.Root, plan.Files[0].RelativePath))!);
                }
            }
            else if (plan.ReturnRoute == "modpacks" && plan.Files.Length == 1)
                await PreviewPack(RootAccess.Child(plan.Root, plan.Files[0].RelativePath), _draft?.Project, ct);
            return;
        }

        if (_entry.LocalFile != null)
        {
            await AddLocal(_entry.LocalFile, ct);
            return;
        }

        if (_entry.Action == "manage" && Target != null)
            await ManageMods(ct);
        if (_entry.Action == "update" && Target != null)
        {
            var baseline = ModpackService.Baseline(Target.InstanceId);
            if (baseline?.Project is { } project)
                await ChooseRelease(project, baseline.Name, ct);
            else
                SetActionStatus(baseline == null ? "此实例没有包基线。选择本地或在线整合包后将另建实例。" : "选择新版本 .mrpack 以比较本地修改。");
        }
    }

    private void ResultInstance(Guid id) => MainWindow.Instance?.NavigateTo("versions", id);
    private void UpdateButtons()
    {
        int count = _entry.Route is not ("modpacks" or "maps") && _draft is { Submitted: null } draft
            ? ResourceLibrary.Group(draft).Sum(d => d.Items.Length) : 0;
        CartButton.Visibility = Show(count > 0);
        CartButton.Content = $"待安装清单（{count}）";
        ManageItem.Visibility = Show(_entry.Route == "mods" && Target != null);
        string? resume = _draft switch
        {
            { Submitted: not null } => "查看安装任务",
            { File: not null } when _entry.Route == "modpacks" => "继续预览整合包",
            { File: not null } => "继续导入本地文件",
            { Project: not null } => "继续选择版本与文件",
            _ => null
        };
        ResumeItem.Text = resume ?? "";
        ResumeItem.Visibility = Show(resume != null);
    }

    private void FillWorlds(Guid? id)
    {
        _worlds = _entry.Route == "datapacks" && Target != null ? ResourceLibrary.Worlds(Target).ToArray() : [];
        UiList.Fill(WorldBox, _worlds.Select(w => $"{w.DisplayName} · {w.WorldRoot.FullPath}"));
        WorldBox.SelectedIndex = Array.FindIndex(_worlds, w => w.WorldId == id);
    }

    private void SaveView()
    {
        if (_draft == null)
            return;
        _draft = _draft with
        {
            Query = SearchBox.Text,
            Channel = Channel,
            Offset = _scroll?.VerticalOffset ?? _draft.Offset,
            Sort = SortBox.SelectedIndex,
            ResultCount = ResultList.Items.Count
        };
        ResourceLibrary.RememberView(_draft);
    }

    private void SwitchTarget(bool refill = true)
    {
        if (_draft == null)
            return;
        try
        {
            SaveView();
            _updatingFilters = true;
            if (refill)
                FillWorlds(null);
            var scope = ResourceLibrary.Scope(Target, World);
            var old = _draft;
            _draft = ResourceLibrary.Recent(_entry.Route, Target?.InstanceId, World?.WorldId) ?? new(Guid.NewGuid(), _entry.Route, old.Query, old.Channel, scope, [], old.Project, old.Version, File: old.File);
            _draft = _draft with
            {
                Scope = scope
            };
            SaveView();
            SetActionStatus("");
            UpdateButtons();
            _ = SearchAsync(true);
        }
        catch (Exception ex)
        {
            SetActionStatus(ex.Message);
        }
        finally
        {
            _updatingFilters = false;
        }
    }

    private void Create_Click(object sender, RoutedEventArgs e)
    {
        SaveView();
        MainWindow.Instance?.NavigateTo("versions", new ResourcePageTarget(_entry.Route, Target?.InstanceId, World?.WorldId, _draft?.Id));
    }

    private async void Site_Click(object sender, RoutedEventArgs e) => await Guard(async ct =>
    {
        await Windows.System.Launcher.LaunchUriAsync(new Uri("https://www.curseforge.com/minecraft/search?class=worlds"));
    });
    private async void Local_Click(object sender, RoutedEventArgs e) => await Guard(async ct =>
    {
        var picker = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Instance!));
        foreach (var extension in _entry.Route switch
        {
            "mods" => new[]
            {
                ".jar"
            },
            "modpacks" => new[]
            {
                ".mrpack",
                ".zip"
            },
            _ => new[]
            {
                ".zip"
            }
        })
            picker.FileTypeFilter.Add(extension);
        var file = await picker.PickSingleFileAsync();
        ct.ThrowIfCancellationRequested();
        if (file != null)
            await AddLocal(file.Path, ct);
    });
    private async Task AddLocal(string path, CancellationToken ct)
    {
        _draft = _draft! with
        {
            File = path,
            Project = null,
            Version = null
        };
        SaveView();
        UpdateButtons();
        if (_entry.Route == "modpacks")
        {
            await PreviewPack(path, null, ct);
            return;
        }

        var t = Target ?? throw new IOException("已保留文件，请选择或创建目标实例。");
        if (_entry.Route == "maps")
        {
            var hash = await ResourceLibrary.Digest(path, ct);
            ct.ThrowIfCancellationRequested();
            MainWindow.Instance?.NavigateTo("worlds", new WorldMapImportRequest(t, path, hash));
            return;
        }

        var asset = await ResourceLibrary.Local(path, _entry.Route, ct);
        if (_entry.Route == "mods")
        {
            var awaitedHash = await ResourceLibrary.Digest(path, ct, true);
            ResourceRelease? match;
            try
            {
                match = await ModrinthService.Identify(path, ct);
            }
            catch (HttpRequestException)
            {
                match = null;
            }

            if (match != null && match.Files.FirstOrDefault(f => string.Equals(f.Sha512, awaitedHash, StringComparison.OrdinalIgnoreCase)) is { } exact)
            {
                await ChooseRelease(match.Project, Path.GetFileName(path), ct, match.Id, exact.Name, path);
                return;
            }
        }

        bool saveOnly = _entry.Route == "shaders" && !ResourceCompatibility.HasRenderer(t);
        var status = await Task.Run(() => ResourceCompatibility.Check(_entry.Route, path, t, saveOnly), ct);
        if (await Ask("添加本地文件", Text($"{asset.Name}\n{status}\n{TargetLocation()}"), saveOnly ? "仅保存文件" : "加入清单", ct))
            Add([new(_entry.Route, asset, [], SaveOnly: saveOnly)]);
    }

    private string TargetLocation() => _entry.Route == "datapacks" ? World?.WorldRoot.FullPath ?? "尚未选择世界" : Target?.GameRoot.FullPath ?? "尚未选择实例";
    private void Worlds_Click(object sender, RoutedEventArgs e) => MainWindow.Instance?.NavigateTo("worlds", Target?.InstanceId);
    private async void Resume_Click(object sender, RoutedEventArgs e) => await Guard(async ct =>
    {
        if (_draft?.Submitted is Guid task)
        {
            if (_entry.Route == "modpacks" && !DownloadTasks.HasPlan(task))
                await ModpackService.ExecuteAsync(ModpackService.Read(task), null, ct);
            var state = DownloadTasks.List().FirstOrDefault(s => s.TaskId == task);
            if (state?.Phase == DownloadPhase.Completed)
                MainWindow.Instance?.NavigateTo(_entry.Route, new ResourcePageTarget(_entry.Route, Target?.InstanceId, World?.WorldId, TaskId: task));
            else
                MainWindow.Instance?.NavigateTo("downloads");
            return;
        }

        if (_draft?.File is string f && _entry.Route == "modpacks")
            await PreviewPack(f, _draft.Project, ct);
        else if (_draft?.File is string localFile)
            await AddLocal(localFile, ct);
        else if (_draft?.Project is string p)
            await ChooseRelease(p, p, ct, _draft.Version);
    });
    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ModHit hit)
            await Guard(ct => ChooseRelease(hit.ProjectId, hit.Title, ct));
    }

    private static TextBlock Text(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true
    };
    private async Task<bool> Ask(string title, FrameworkElement content, string yes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = new ScrollViewer
            {
                Content = content,
                MaxHeight = Math.Max(140, Math.Min(480, ActualHeight * .60)),
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            },
            PrimaryButtonText = yes,
            CloseButtonText = "返回",
            DefaultButton = ContentDialogButton.Close
        };
        using var registration = ct.Register(() => DispatcherQueue.TryEnqueue(() => dialog.Hide()));
        var result = await dialog.ShowAsync();
        ct.ThrowIfCancellationRequested();
        return result == ContentDialogResult.Primary;
    }

    private async Task ChooseRelease(string project, string title, CancellationToken ct, string? version = null, string? filename = null, string? local = null)
    {
        string route = _entry.Route;
        if (_draft?.Project == project)
        {
            version ??= _draft.Version;
            filename ??= _draft.SelectedFile;
        }

        _draft = _draft! with
        {
            Project = project,
            Version = version,
            File = local,
            SelectedFile = filename
        };
        SaveView();
        UpdateButtons();
        var target = Target;
        var versions = await ModrinthService.Releases(route, project, SelectedLoader(), target == null || route == "modpacks" ? null : ResourceLibrary.Game(target), Channel, ct);
        if (versions.Length == 0)
            throw new IOException("当前目标和渠道没有兼容版本。已保留作品，可切换目标或渠道。");
        var versionsBox = new ComboBox
        {
            Header = "作品版本",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        UiList.Fill(versionsBox, versions.Select(v => v.Number + " · " + v.Channel));
        var files = new ComboBox
        {
            Header = "具体文件",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var notes = Text("");
        var choices = new StackPanel
        {
            Spacing = 4
        };
        var panel = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                versionsBox,
                files,
                notes,
                choices
            }
        };
        void SelectVersion()
        {
            var v = versions[versionsBox.SelectedIndex];
            UiList.Fill(files, v.Files.Select(f => $"{f.Name} · {f.Size:N0} 字节"));
            files.SelectedIndex = Math.Max(0, Array.FindIndex(v.Files, f => f.Name == filename));
            notes.Text = v.Notes.Length > 1800 ? v.Notes[..1800] + "…" : v.Notes;
            choices.Children.Clear();
            foreach (var d in v.Dependencies.Where(d => d.Kind == "optional"))
                choices.Children.Add(new CheckBox { Content = "可选依赖 · " + (d.Project ?? d.Version), Tag = d.Project ?? d.Version });
            _draft = _draft! with
            {
                Version = v.Id
            };
            SaveView();
        }

        versionsBox.SelectionChanged += (_, _) =>
        {
            if (versionsBox.SelectedIndex >= 0)
                SelectVersion();
        };
        versionsBox.SelectedIndex = Math.Max(0, Array.FindIndex(versions, v => v.Id == version));
        var proceed = await Ask(title, panel, route == "modpacks" ? "查看包清单" : "预览安装", ct);
        _draft = _draft! with
        {
            SelectedFile = versions[versionsBox.SelectedIndex].Files[files.SelectedIndex].Name
        };
        SaveView();
        if (!proceed)
            return;
        var release = versions[versionsBox.SelectedIndex];
        var asset = release.Files[files.SelectedIndex];
        if (local != null && filename == asset.Name && version == release.Id)
            asset = asset with
            {
                Local = local
            };
        if (route == "modpacks")
        {
            var archive = await FetchPack(asset, ct);
            await PreviewPack(archive, project, ct);
            return;
        }

        if (target == null)
            throw new IOException("已保留作品和版本。请选择或创建目标实例后继续。");
        if (route == "datapacks" && World == null)
            throw new IOException("已保留数据包，请选择世界。世界生成包需在创建世界时核对。");
        var optional = choices.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToHashSet();
        var items = await ModrinthService.Resolve(route, release, release.Files[files.SelectedIndex], target, Channel, _draft!.Items, optional, ct);
        bool only = route == "shaders" && !ResourceCompatibility.HasRenderer(target);
        var resourceRoot = ResourceLibrary.Root(_draft.Scope, route == "datapacks");
        var registry = ResourceLibrary.Registry(resourceRoot);
        for (int i = 0; i < items.Length; i++)
        {
            var s = items[i];
            if (s.Asset.Project == asset.Project)
                s = s with
                {
                    Asset = asset,
                    SaveOnly = only
                };
            var previous = registry.Files.Values.SingleOrDefault(e => e.Asset.Project == s.Asset.Project && e.Route == s.Route);
            if (previous != null && File.Exists(RootAccess.Child(resourceRoot, previous.Path)))
                s = s with
                {
                    Destination = Path.GetFileName(previous.Path),
                    OldHash = await ResourceLibrary.Digest(RootAccess.Child(resourceRoot, previous.Path), ct)
                };
            if (_updatePath != null && s.Asset.Project == asset.Project)
                s = s with
                {
                    Destination = Path.GetFileName(_updatePath),
                    OldHash = await ResourceLibrary.Digest(_updatePath, ct)
                };
            items[i] = s;
        }

        var shared = AppState.Instances.List().Where(t => t.GameRoot.RootId == target.GameRoot.RootId).Select(t => t.DisplayName);
        var detail = TargetLocation() + "\n实例：" + string.Join("、", shared) + "\n" + string.Join("\n", items.Select(i => ResourceLibrary.Relative(i) + " · " + i.Asset.Version)) + (only ? "\n缺少 Iris / OptiFine，仅保存文件。" : "");
        if (await Ask("安装清单", Text(detail), "加入清单", ct))
            Add(items);
    }

    private void Add(ResourceSelection[] selections)
    {
        var items = _draft!.Items.ToList();
        foreach (var s in selections)
        {
            var prior = items.FirstOrDefault(i => i.Asset.Project == s.Asset.Project || ResourceLibrary.Relative(i).Equals(ResourceLibrary.Relative(s), StringComparison.OrdinalIgnoreCase));
            if (prior != null && prior.Asset != s.Asset)
                throw new IOException("清单已有另一版本或同名文件：" + s.Asset.Name);
            if (prior == null)
                items.Add(s);
        }

        _draft = _draft with
        {
            Items = items.ToArray(),
            Submitted = null
        };
        SaveView();
        UpdateButtons();
        SetActionStatus("已加入清单 · " + TargetLocation());
    }

    private async void Cart_Click(object sender, RoutedEventArgs e) => await Guard(async ct =>
    {
        if (_draft == null)
            return;
        var group = ResourceLibrary.Group(_draft);
        var frozen = ResourceLibrary.Combine(group);
        var preview = ResourceLibrary.Plan(frozen, Guid.NewGuid());
        var paths = string.Join("\n", preview.Files.Select(f => RootAccess.Child(preview.Root, f.RelativePath)));
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "待安装清单",
            Content = new ScrollViewer
            {
                MaxHeight = 360,
                Content = Text(paths)
            },
            PrimaryButtonText = "确认安装",
            SecondaryButtonText = "移出清单",
            CloseButtonText = "返回"
        };
        var answer = await dialog.ShowAsync();
        ct.ThrowIfCancellationRequested();
        if (answer == ContentDialogResult.Secondary)
        {
            foreach (var d in group)
                ResourceLibrary.Save(d with { Items = [] });
            _draft = _draft with
            {
                Items = []
            };
            SaveView();
            UpdateButtons();
            SetActionStatus("");
            return;
        }

        if (answer != ContentDialogResult.Primary)
            return;
        var id = await ResourceLibrary.Submit(frozen, ct);
        foreach (var d in group)
            ResourceLibrary.Save(d with { Submitted = id });
        _draft = _draft with
        {
            Submitted = id
        };
        SaveView();
        UpdateButtons();
        MainWindow.Instance?.NavigateTo("downloads");
        await DownloadTasks.RunAsync(id);
    });
    private async Task<string> FetchPack(ResourceAsset asset, CancellationToken ct)
    {
        var dir = Path.Combine(ResourceLibrary.Store, "packs", "online");
        Directory.CreateDirectory(dir);
        var root = RootAccess.Inspect(dir);
        var name = asset.Sha512 + ".mrpack";
        var path = RootAccess.Child(root, name);
        var file = new TaskFile(asset.Project + "/" + asset.Version, name, asset.Url, asset.Size, asset.Sha1, asset.Sha512);
        if (await VerifiedTransfer.MatchesAsync(path, file, ct)) return path;

        // The archive download and the later package commit have separate TaskIds.
        var draft = _draft!;
        Guid taskId = draft.Submitted is Guid previous && DownloadTasks.HasPlan(previous) &&
            DownloadTasks.ReadPlan(previous) is { Kind: "files", Files: [var prior] } && prior == file &&
            DownloadTasks.List().Any(task => task.TaskId == previous && task.Phase != DownloadPhase.Canceled)
            ? previous : Guid.NewGuid();
        if (!DownloadTasks.HasPlan(taskId))
            DownloadTasks.Enqueue(new(taskId, "files", asset.Name, root, null, [file], "modpacks", draft.Id.ToString("D")));
        _draft = draft with { Submitted = taskId };
        SaveView();
        UpdateButtons();
        await DownloadTasks.RunAsync(taskId);
        ct.ThrowIfCancellationRequested();
        return path;
    }
}
