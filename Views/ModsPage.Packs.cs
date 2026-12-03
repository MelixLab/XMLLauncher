using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using LinxLauncher.Services;

namespace LinxLauncher.Views;

public sealed partial class ModsPage
{
    private async Task PreviewPack(string path, string? project, CancellationToken ct)
    {
        var draftId = _draft?.Id;
        ResourceDraft? CurrentDraft() =>
            _active && !ct.IsCancellationRequested && _visit?.Token == ct && _draft is { } current && current.Id == draftId
                ? current : null;

        if (CurrentDraft() is not { } original)
            return;
        var requested = _entry.Action == "update" || Target?.InstanceId == original.PackUpdate ? Target : null;
        var preview = await Task.Run(() => ModpackService.PreviewAsync(path, requested, project, ct), ct);
        if (CurrentDraft() is not { } draft)
            return;
        var remembered = draft.PackHash == preview.ArchiveHash ? draft.PackOptions ?? new() : new Dictionary<string, bool>();
        var pack = preview.Pack;
        var name = new TextBox
        {
            Header = "实例目录名",
            Text = preview.Update?.VersionId ?? draft.PackName ?? pack.Name,
            IsEnabled = preview.Update == null
        };
        var panel = new StackPanel
        {
            Spacing = 8
        };
        panel.Children.Add(Text($"{pack.Name} {pack.Version} · Minecraft {pack.Minecraft} · {pack.Loader} {pack.LoaderVersion}"));
        panel.Children.Add(Text(preview.Update?.GameRoot.FullPath ?? $"将在 {preview.Library.FullPath} 的 versions 下另建独立实例。"));
        panel.Children.Add(name);
        if (preview.Update != null)
            panel.Children.Add(Text("更新前将在同一游戏库创建可独立启动的旧版副本，包括世界、配置和额外 Mod。"));
        if (requested != null && preview.Update == null)
            panel.Children.Add(Text("原实例缺少匹配的基线或运行环境，此次另建实例。"));
        panel.Children.Add(Text("勾选可选文件和需要采用包版的冲突项。世界、按键、服务器及地图标记保留。"));
        var selections = new Dictionary<string, CheckBox>();
        void Remember(ResourceDraft current)
        {
            _draft = current with
            {
                PackOptions = selections.ToDictionary(k => k.Key, k => k.Value.IsChecked == true),
                PackHash = preview.ArchiveHash,
                PackName = name.Text,
                File = path,
                Project = project
            };
            SaveView();
        }

        void ChoiceChanged(object sender, RoutedEventArgs e)
        {
            if (CurrentDraft() is { } current)
                Remember(current);
        }

        void Choice(string key, string label, bool initial)
        {
            var box = new CheckBox
            {
                Content = Text(label),
                IsChecked = remembered.GetValueOrDefault(key, initial)
            };
            selections.Add(key, box);
            panel.Children.Add(box);
            box.Checked += ChoiceChanged;
            box.Unchecked += ChoiceChanged;
        }

        foreach (var row in preview.Rows)
        {
            var first = row.Old == null ? "无" : row.Old[..12];
            var disk = row.Disk == null ? "无" : row.Disk[..12];
            var next = row.Incoming?.Hash[..12] ?? "无";
            panel.Children.Add(Text($"{row.Path} · {row.Reason}\n旧 {first} / 本地 {disk} / 新 {next}"));
            if (row.Action == "protect")
                continue;
            if (row.Optional)
                Choice("optional/" + row.Path, "安装此可选文件", !row.WasSkipped);
            if (row.Action is "conflict" or "keep" || row.KeptLocal && row.Disk != row.Incoming?.Hash)
                Choice("replace/" + row.Path, row.Incoming == null ? "采用包版（移除此文件）" : "采用包版", false);
        }

        bool confirm;
        try
        {
            confirm = await Ask("整合包文件比较", panel, preview.Update == null ? "创建实例" : "应用所选更新", ct);
        }
        finally
        {
            foreach (var box in selections.Values)
            {
                box.Checked -= ChoiceChanged;
                box.Unchecked -= ChoiceChanged;
            }
        }
        if (CurrentDraft() is not { } reviewed)
            return;
        Remember(reviewed);
        UpdateButtons();
        if (!confirm)
            return;
        var rows = preview.Rows.Select(row =>
        {
            bool include = !row.Optional || selections.GetValueOrDefault("optional/" + row.Path)?.IsChecked == true;
            bool replace = selections.GetValueOrDefault("replace/" + row.Path)?.IsChecked == true;
            return ModpackService.Choose(row, include, replace);
        }).ToArray();
        var instanceName = name.Text.Trim();
        await ModpackService.CacheArchive(path, preview.ArchiveHash, ct);
        if (CurrentDraft() is not { } submitting)
            return;
        var intent = ModpackService.Prepare(preview, instanceName, rows, null);
        AtomicJsonStore.Update(ModpackService.IntentPath(intent.Id), ResourceJson.Default.PackIntent, _ => intent);
        _draft = submitting with
        {
            Submitted = intent.Id
        };
        SaveView();
        UpdateButtons();
        // Persist the intent before navigating away. Navigation cancels only the page's metadata requests.
        var job = ModpackService.ExecuteAsync(intent, null, CancellationToken.None);
        MainWindow.Instance?.NavigateTo("downloads");
        try
        {
            await job;
            MainWindow.Instance?.Toast("整合包已登记：" + intent.Name);
        }
        catch (Exception ex)
        {
            MainWindow.Instance?.Toast(ex.Message, true);
        }
    }

    private async void Manage_Click(object sender, RoutedEventArgs e) => await Guard(ManageMods);
    private async Task ManageMods(CancellationToken ct)
    {
        var t = Target ?? throw new IOException("请选择目标实例。");
        await ResourceMods.Recover(t, ct);
        var dir = RootAccess.Child(t.GameRoot, "mods");
        string[] files = Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir).Where(file => file.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
                file.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase).ToArray()
            : [];
        if (files.Length == 0)
        {
            SetActionStatus("此实例尚无 Mod。");
            return;
        }

        var registry = ResourceLibrary.Registry(t.GameRoot);
        var list = new ComboBox
        {
            Header = "已安装文件",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        UiList.Fill(list, files.Select(Path.GetFileName));
        list.SelectedIndex = 0;
        var op = new ComboBox
        {
            Header = "操作"
        };
        UiList.Fill(op, new[] { "检查各项更新", "启用 / 停用所选文件", "锁定 / 解锁所选版本" });
        op.SelectedIndex = 0;
        if (!await Ask("管理 Mod", new StackPanel { Spacing = 8, Children = { Text(dir), list, op } }, "继续", ct))
            return;
        string file = files[list.SelectedIndex];
        string relative = "mods/" + Path.GetFileName(file);
        var entry = registry.Files.GetValueOrDefault(relative.ToUpperInvariant());
        if (op.SelectedIndex == 1)
        {
            var impacted = registry.Files.Values.Where(i => entry != null && i.Requires.Contains(entry.Asset.Project)).Select(i => i.Asset.Name).ToArray();
            var info = impacted.Length == 0 ? "受管清单中未发现依赖此文件的项目。外部 Mod 的依赖关系可能未知。" : "依赖此文件：" + string.Join("、", impacted);
            if (await Ask("更改 Mod 状态", Text(file + "\n" + info), file.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ? "启用" : "停用", ct))
            {
                await ResourceMods.Toggle(t, relative, ct);
                SetActionStatus("已更改 " + Path.GetFileName(file) + " 的启用状态。");
            }

            return;
        }

        if (op.SelectedIndex == 2)
        {
            if (entry == null)
            {
                var match = await ModrinthService.Identify(file, ct) ?? throw new IOException("未识别此文件的发布版本。");
                var sha = await ResourceLibrary.Digest(file, ct, true);
                var asset = match.Files.Single(f => f.Sha512!.Equals(sha, StringComparison.OrdinalIgnoreCase));
                entry = new("mods", asset, relative, match.Dependencies.Where(d => d.Kind == "required" && d.Project != null).Select(d => d.Project!).ToArray(), false);
            }

            await ResourceMods.Lock(t, entry, ct);
            SetActionStatus(entry.Locked ? "已解除版本锁。" : "已锁定具体版本。");
            return;
        }

        var results = new List<string>();
        var updates = new List<(string file, ResourceRelease old, ResourceRelease next)>();
        foreach (var local in files)
        {
            ct.ThrowIfCancellationRequested();
            var label = Path.GetFileName(local);
            try
            {
                if (registry.Files.GetValueOrDefault(("mods/" + label).ToUpperInvariant())?.Locked == true)
                {
                    results.Add(label + " · 已锁定");
                    continue;
                }

                var previous = await ModrinthService.Identify(local, ct);
                if (previous == null)
                {
                    results.Add(label + " · 未识别");
                    continue;
                }

                var candidates = await ModrinthService.Releases("mods", previous.Project, ModrinthService.LoaderTag(t.Loader), ResourceLibrary.Game(t), Channel, ct);
                if (candidates.Length == 0)
                {
                    results.Add(label + " · 无兼容版本");
                    continue;
                }

                if (candidates[0].Id == previous.Id)
                {
                    results.Add(label + " · 已是最新");
                    continue;
                }

                results.Add(label + " · " + previous.Number + " → " + candidates[0].Number);
                updates.Add((local, previous, candidates[0]));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                results.Add(label + " · 检查失败：" + ex.Message);
            }
        }

        var details = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                Text(string.Join("\n", results))
            }
        };
        if (updates.Count == 0)
        {
            await Ask("Mod 检查结果", details, "完成", ct);
            return;
        }

        var selection = new ComboBox
        {
            Header = "选择要更新的项目"
        };
        UiList.Fill(selection, updates.Select(u => Path.GetFileName(u.file)));
        selection.SelectedIndex = 0;
        details.Children.Add(selection);
        if (await Ask("Mod 检查结果", details, "选择具体版本", ct))
        {
            var update = updates[selection.SelectedIndex];
            _updatePath = update.file;
            try
            {
                await ChooseRelease(update.old.Project, Path.GetFileName(update.file), ct, update.next.Id);
            }
            finally
            {
                _updatePath = null;
            }
        }
    }

    private string? _updatePath;
}
