using LinxLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LinxLauncher.Views;

public enum InstanceMigrationAction { Clone, Rename, Export, Template, Isolation, Move }

public static class InstanceMigrationDialog
{
    private static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private static StackPanel Form() => new() { Spacing = 8 };
    private static async Task<bool> Ask(XamlRoot root, string title, UIElement content, string action, CheckBox? required = null)
    {
        var dialog = new ContentDialog { XamlRoot = root, Title = title, PrimaryButtonText = action, CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close, Content = new ScrollViewer { Content = content, MaxHeight = Math.Max(120, root.Size.Height * .55) } };
        if (required != null)
        {
            dialog.IsPrimaryButtonEnabled = required.IsChecked == true;
            required.Click += (_, _) => dialog.IsPrimaryButtonEnabled = required.IsChecked == true;
        }
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private static async Task<string?> PickFolder()
    {
        var picker = new Windows.Storage.Pickers.FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Instance!));
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    public static async Task<InstanceTarget?> ShowAsync(XamlRoot xamlRoot, InstanceTarget target, InstanceMigrationAction action)
    {
        if (action == InstanceMigrationAction.Rename)
        {
            var name = new TextBox { Header = "实例显示名", Text = target.DisplayName };
            if (!await Ask(xamlRoot, "重命名实例", name, "保存")) return null;
            return AppState.Instances.RenameDisplay(target.InstanceId, name.Text);
        }
        var source = new ImportInstance(target, target.VersionId + ".json", "XML 实例登记", AppState.Instances.GetOverrides(target));
        var intent = action switch
        {
            InstanceMigrationAction.Clone => ImportAction.Clone, InstanceMigrationAction.Move => ImportAction.Move,
            InstanceMigrationAction.Export => ImportAction.Export, InstanceMigrationAction.Template => ImportAction.Template,
            InstanceMigrationAction.Isolation => ImportAction.CopyData, _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        var library = target.LibraryRoot;
        if (intent == ImportAction.CopyData)
        {
            var choice = Choice("下次启动使用的数据", ["复制所选内容到新的独立目录", "创建空的独立目录", "使用库的共享数据", "使用版本目录中的已有数据"]);
            var form = Form();
            form.Children.Add(Label($"当前　{target.GameRoot.FullPath}\n共享目录　{target.LibraryRoot.FullPath}\n版本目录　{target.VersionRoot.FullPath}"));
            form.Children.Add(choice);
            if (!await Ask(xamlRoot, "修改实例隔离", form, "下一步")) return null;
            intent = choice.SelectedIndex switch { 0 => ImportAction.CopyData, 1 => ImportAction.Fresh, 2 => ImportAction.Share, _ => ImportAction.UseVersion };
        }
        if (ImportService.IsPackage(intent) || intent == ImportAction.Move)
        {
            var dest = await PickFolder();
            if (dest == null) return null;
            library = RootAccess.Inspect(dest);
        }
        return await Configure(xamlRoot, source, library, intent, []);
    }

    internal static async Task<InstanceTarget?> MoveInstalledAsync(XamlRoot root)
    {
        var available = AppState.Instances.List().Where(i => i.VersionRoot.Status == RootStatus.Available).ToArray();
        if (available.Length == 0) throw new IOException("没有可搬迁的已登记实例。");
        var choice = Choice("实例与游戏库", available.Select(i => $"{i.DisplayName} · {i.LibraryRoot.FullPath}").ToArray());
        if (!await Ask(root, "搬迁已装实例", choice, "选择目标游戏库")) return null;
        return await ShowAsync(root, available[choice.SelectedIndex], InstanceMigrationAction.Move);
    }

    internal static async Task<InstanceTarget?> FromLauncherAsync(XamlRoot root)
    {
        string? dir = await PickFolder();
        if (dir == null) return null;
        var notices = new List<string>();
        var registered = await Task.Run(() => ImportOrigins.FindPclLibraries(dir, notices));
        PclLibrary? pclLibrary = null;
        if (registered.Count > 0)
        {
            var library = Choice("来源游戏库", [$"扫描所选目录 · {dir}", .. registered.Select(item => $"{item.Name} · {item.Path}"), "手动定位游戏库…"]);
            if (!await Ask(root, "选择 PCL 游戏库", library, "查看实例")) return null;
            if (library.SelectedIndex == registered.Count + 1)
            {
                var located = await PickFolder();
                if (located == null) return null;
                pclLibrary = new("手动定位", located);
            }
            else if (library.SelectedIndex > 0) pclLibrary = registered[library.SelectedIndex - 1];
        }
        Task<List<ImportInstance>> ReadInstances() => Working(root, "读取来源实例", "正在解析版本与隔离设置…", (_, ct) => Task.Run(() => ImportOrigins.Scan(dir, ct, notices, pclLibrary), ct));
        var candidates = await ReadInstances();
        while (candidates.Count == 0 && pclLibrary != null)
        {
            if (!await Ask(root, "游戏库未找到可用版本", Label(pclLibrary.Path), "重新定位游戏库")) return null;
            var located = await PickFolder();
            if (located == null) return null;
            pclLibrary = new(pclLibrary.Name, located);
            notices.Clear();
            candidates = await ReadInstances();
        }
        if (candidates.Count == 0) throw new IOException("没有找到可用版本，请选择对应游戏库。\n" + string.Join("\n", notices));
        var box = Choice("来源实例", candidates.Select(c => $"{c.Target.VersionId} · {c.Target.LibraryRoot.FullPath}").ToArray());
        var details = Label("");
        void Update()
        {
            if (box.SelectedIndex < 0) return;
            var c = candidates[box.SelectedIndex];
            details.Text = $"版本目录　{c.Target.VersionRoot.FullPath}\n游戏数据　{c.Target.GameRoot.FullPath}\n{c.Reason}";
        }
        box.SelectionChanged += (_, _) => Update();
        Update();
        var relocate = new CheckBox { Content = "手动定位实际游戏数据目录" };
        var onlyDefinition = new CheckBox { Content = "仅导入已找到的版本与依赖" };
        var mapping = Choice("目标实例的数据", ["复制所选分类到独立目录", "沿用来源数据目录", "关联另一份已有数据目录"]);
        var form = Form();
        foreach (var note in notices) form.Children.Add(Label(note));
        form.Children.Add(mapping);
        form.Children.Add(box); form.Children.Add(details); form.Children.Add(relocate); form.Children.Add(onlyDefinition);
        if (!await Ask(root, "从启动器或 XML 模板导入", form, "下一步")) return null;
        var source = candidates[box.SelectedIndex];
        if (relocate.IsChecked == true)
        {
            string? game = await PickFolder();
            if (game == null) return null;
            source = source with { Target = source.Target with { GameRoot = RootAccess.Inspect(game), Layout = InstanceLayout.Custom }, Reason = "手动指定实际读写目录" };
        }
        if (source.Target.GameRoot.Status != RootStatus.Available && onlyDefinition.IsChecked != true)
            throw new IOException("请手动定位实际游戏目录，或选择仅导入已找到的版本与依赖。");
        RootRef? linked = null;
        if (mapping.SelectedIndex == 1) linked = source.Target.GameRoot;
        if (mapping.SelectedIndex == 2)
        {
            string? existing = await PickFolder();
            if (existing == null) return null;
            linked = RootAccess.Inspect(existing);
        }
        return await Configure(root, source, RootAccess.Inspect(Paths.GameDir), ImportAction.Foreign,
            candidates.Select(c => c.Target).ToArray(), onlyDefinition.IsChecked == true || linked != null, linked);
    }

    private static ComboBox Choice(string title, string[] choices)
    {
        var combo = new ComboBox { Header = title, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var choice in choices) combo.Items.Add(choice);
        combo.SelectedIndex = 0;
        return combo;
    }

    private static async Task<InstanceTarget?> Configure(XamlRoot root, ImportInstance source, RootRef dest, ImportAction action, InstanceTarget[] candidates, bool definitionOnly = false, RootRef? linked = null)
    {
        var target = source.Target;
        bool isolation = ImportService.IsIsolation(action), package = ImportService.IsPackage(action);
        var others = candidates.Concat(AppState.Instances.List()).Where(i => i.GameRoot.RootId != Guid.Empty && i.GameRoot.RootId == target.GameRoot.RootId)
            .Select(i => i.DisplayName).Distinct().ToArray();
        var form = Form();
        form.Children.Add(Label($"来源库　{target.LibraryRoot.FullPath}\n版本目录　{target.VersionRoot.FullPath}\n游戏数据　{target.GameRoot.FullPath}\n目标库　{dest.FullPath}"));
        form.Children.Add(Label("版本　" + target.VersionId + (target.BaseVersionId != null && target.BaseVersionId != target.VersionId ? " · 基础版本 " + target.BaseVersionId : "") +
            (string.IsNullOrWhiteSpace(target.Loader) ? "" : " · " + target.Loader)));
        if (others.Length > 0) form.Children.Add(Label("使用同一数据目录的实例：" + string.Join("、", others)));
        if (target.GameRoot.RootId != target.VersionRoot.RootId && Directory.Exists(Path.Combine(target.VersionRoot.FullPath, "saves")))
            form.Children.Add(Label("版本目录另有存档。可返回并手动选择该目录。"));
        if (source.Settings is { } overrides)
        {
            var fields = new List<string>();
            if (overrides.MemoryMb is { } memory) fields.Add($"内存 {memory} MiB");
            if (overrides.Width is { } width) fields.Add($"宽度 {width}");
            if (overrides.Height is { } height) fields.Add($"高度 {height}");
            if (overrides.Fullscreen is { } fullscreen) fields.Add(fullscreen ? "全屏" : "窗口模式");
            if (fields.Count > 0) form.Children.Add(Label("实例设置　" + string.Join("、", fields)));
        }
        if (action == ImportAction.Move) form.Children.Add(Label("核验后把原实例登记切到目标库。源文件保留在原位置，可用于恢复。"));
        var name = new TextBox { Header = "目标显示名", Text = action == ImportAction.Clone ? target.DisplayName + " 副本" : target.DisplayName };
        var id = new TextBox { Header = package ? "导出文件夹名" : "目标版本目录名", Text = target.VersionId + (action == ImportAction.Clone ? "-copy" : "") };
        if (!isolation) { form.Children.Add(name); form.Children.Add(id); }
        var selected = new List<(CheckBox Box, ImportCategory Category)>();
        bool chooseData = action is not (ImportAction.Fresh or ImportAction.Share or ImportAction.UseVersion);
        CheckBox? supply = null;
        if (action == ImportAction.Foreign && File.Exists(Path.Combine(target.LibraryRoot.FullPath, "xml-instance.json")))
        {
            supply = new CheckBox { Content = "从我的组件目录补齐模板列出的文件（按 SHA-256 核验）" };
            form.Children.Add(supply);
        }
        if (chooseData)
        {
            foreach (var category in Enum.GetValues<ImportCategory>())
            {
                if (category == ImportCategory.Version || definitionOnly && category != ImportCategory.Dependencies) continue;
                if (category == ImportCategory.Dependencies && (package || isolation || dest.RootId == target.LibraryRoot.RootId)) continue;
                var label = new ImportGroup("", category).Name;
                if (package && category == ImportCategory.Mod) label += "（导出文件名与摘要）";
                var check = new CheckBox { Content = label, IsChecked = category is ImportCategory.Config or ImportCategory.Mod or ImportCategory.Dependencies };
                selected.Add((check, category)); form.Children.Add(check);
            }
        }
        if (!await Ask(root, action switch { ImportAction.Clone => "复制实例", ImportAction.Foreign => "导入实例", ImportAction.Export => "导出实例", ImportAction.Template => "创建实例模板", ImportAction.Move => "搬迁实例", _ => "切换游戏数据目录" }, form, "查看清单")) return null;
        var categories = selected.Where(item => item.Box.IsChecked == true).Select(item => item.Category).ToArray();
        string[]? worlds = null;
        if (categories.Contains(ImportCategory.World))
        {
            var available = await Task.Run(() =>
            {
                string path = RootAccess.Child(target.GameRoot, "saves");
                if (!Directory.Exists(path)) return Array.Empty<string>();
                using var pin = ImportDirectoryGuard.Pin(path);
                return Directory.EnumerateDirectories(path).Select(dir => Path.GetFileName(dir)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            });
            worlds = available;
            if (available.Length > 1)
            {
                var list = new ListView { ItemsSource = available, SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = Math.Max(120, root.Size.Height * .35) };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(list, "选择完整世界");
                var all = new Button { Content = "全选世界" };
                all.Click += (_, _) => list.SelectAll();
                var selection = Form();
                selection.Children.Add(all);
                selection.Children.Add(list);
                if (!await Ask(root, "选择要复制的完整世界", selection, "查看清单")) return null;
                worlds = list.SelectedItems.Cast<string>().Order(StringComparer.OrdinalIgnoreCase).ToArray();
            }
        }
        RootRef? componentSource = null;
        if (supply?.IsChecked == true)
        {
            var path = await PickFolder();
            if (path == null) return null;
            componentSource = RootAccess.Inspect(path);
        }
        var request = new ImportRequest(Guid.NewGuid(), isolation || action == ImportAction.Move ? target.InstanceId : Guid.NewGuid(), source, dest, name.Text.Trim(), id.Text.Trim(), action, categories, linked, componentSource, worlds);
        var plan = await Working(root, "准备迁移清单", "正在核对选中的文件、目录与摘要…", (_, ct) => Task.Run(() => ImportService.PlanMigration(request, ct), ct));
        string destination = plan.Folder.Length > 0 ? Path.Combine(dest.FullPath, plan.Folder) : action == ImportAction.Share ? dest.FullPath : target.VersionRoot.FullPath;
        var files = plan.Contents.Concat(plan.Dependencies).ToArray();
        var summary = Form();
        summary.Children.Add(Label($"目标　{destination}\n{files.Count(f => !f.Directory):N0} 个文件 · {files.Sum(f => f.Size):N0} 字节\n目标卷可用 {ImportDirectoryGuard.AvailableSpace(dest.FullPath):N0} 字节"));
        foreach (var group in files.Where(e => !e.Directory).GroupBy(e => ImportService.CategoryOf(plan, e)).OrderBy(g => g.Key))
            summary.Children.Add(Label($"{new ImportGroup("", group.Key).Name}　{group.Count():N0} 个文件 · {group.Sum(e => e.Size):N0} 字节"));
        foreach (var note in plan.Notes) summary.Children.Add(Label(note));
        AddFileList(summary, files);
        var stopped = new CheckBox { Content = Label("我已关闭使用这些目录的游戏，并暂停其他启动器的安装或同步。") };
        summary.Children.Add(stopped);
        if (!await Ask(root, "确认迁移清单", summary, package ? "导出" : "应用", stopped)) return null;
        return await Run(root, plan, destination);
    }

    private static void AddFileList(StackPanel form, ImportEntry[] files)
    {
        if (files.Length == 0) return;
        var text = Label("");
        var previous = new Button { Content = "上一页" };
        var next = new Button { Content = "下一页" };
        int page = 0;
        void Update()
        {
            text.Text = string.Join("\n", files.Skip(page * 20).Take(20).Select(e => (e.Directory ? "目录　" : "文件　") + e.Relative));
            previous.IsEnabled = page > 0; next.IsEnabled = (page + 1) * 20 < files.Length;
        }
        previous.Click += (_, _) => { page--; Update(); };
        next.Click += (_, _) => { page++; Update(); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(previous); buttons.Children.Add(next);
        form.Children.Add(text); form.Children.Add(buttons); Update();
    }

    private static async Task<InstanceTarget?> Run(XamlRoot root, MigrationPlan plan, string? destination = null)
    {
        try
        {
            var result = await Working(root, "正在迁移", "正在取得源和目标目录租约…",
                (progress, token) => ImportService.RunMigrationAsync(plan, progress, token), "暂停");
            if (destination != null) MainWindow.Instance?.Toast("已完成：" + destination);
            return result;
        }
        catch (OperationCanceledException)
        {
            MainWindow.Instance?.Toast("迁移已暂停，可在设置中查看待恢复的作业。");
            return null;
        }
    }

    private static async Task<T> Working<T>(XamlRoot root, string title, string initial, Func<IProgress<string>, CancellationToken, Task<T>> work,
        string closeButtonText = "取消")
    {
        using var cancel = new CancellationTokenSource();
        var status = Label(initial);
        var dialog = new ContentDialog { XamlRoot = root, Title = title, CloseButtonText = closeButtonText, Content = status };
        bool finished = false;
        dialog.Closing += (_, args) =>
        {
            if (finished) return;
            args.Cancel = true;
            if (closeButtonText.Length == 0 || cancel.IsCancellationRequested) return;
            cancel.Cancel();
            status.Text = $"已请求{closeButtonText}，正在等待当前步骤结束…";
        };
        var showing = dialog.ShowAsync();
        try { return await work(new Progress<string>(value => { if (!cancel.IsCancellationRequested) status.Text = value; }), cancel.Token); }
        finally { finished = true; dialog.Hide(); await showing; }
    }

    internal static async Task<InstanceTarget?> RecoverAsync(XamlRoot root)
    {
        var jobs = ImportService.MigrationHistory().Where(j => !j.Complete && !j.RolledBack).ToArray();
        if (jobs.Length == 0) { MainWindow.Instance?.Toast("没有待恢复的迁移"); return null; }
        var choice = Choice("作业与原目标", jobs.Select(j => $"{j.Plan.Request.Name} · {Path.Combine(j.Plan.Request.TargetLibrary.FullPath, j.Plan.Folder)} · {j.Plan.Request.Id:N}").ToArray());
        var action = Choice("处理方式", ["核对并继续", "撤回迁移并保留暂存副本"]);
        var form = Form(); form.Children.Add(choice); form.Children.Add(action);
        if (!await Ask(root, "恢复迁移", form, "下一步")) return null;
        var job = jobs[choice.SelectedIndex];
        if (action.SelectedIndex == 0) return await Run(root, job.Plan);
        string retained = Path.Combine(job.Plan.Request.TargetLibrary.FullPath, ".xml-migration-recovery-" + job.Plan.Request.Id.ToString("N"));
        if (!await Ask(root, "撤回此迁移", Label($"{job.Plan.Request.Name}\n保留源文件。已有暂存内容将保存在 {retained}。已核验的公共依赖保留供其他实例使用。"), "撤回")) return null;
        await Working(root, "正在撤回迁移", "正在保留副本并保存撤回记录，请等待完成…", async (_, token) =>
        {
            await ImportService.WithdrawMigrationAsync(job, token);
            return true;
        }, "");
        MainWindow.Instance?.Toast("已撤回迁移");
        return null;
    }
}
