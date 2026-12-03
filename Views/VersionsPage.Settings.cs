using System.Globalization;
using LinxLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LinxLauncher.Views;

public sealed partial class VersionsPage
{
    private static string EffectiveText(InstanceSettings values, AppSettings global)
    {
        static string Render(string? value, string globalValue, string blank) =>
            $"{(string.IsNullOrEmpty(value ?? globalValue) ? blank : value ?? globalValue)}（{(value == null ? "全局" : "实例")}）";
        return $"Java　{Render(values.JavaHome, global.JavaHome ?? "", "自动选择")}\n" +
            $"内存　{Render(values.MemoryMb?.ToString(), global.MemoryMb.ToString(), "")} MB\n" +
            $"窗口　{Render(values.Width?.ToString(), global.GameWidth.ToString(), "")} × {Render(values.Height?.ToString(), global.GameHeight.ToString(), "")}　" +
            $"{Render(values.Fullscreen.HasValue ? (values.Fullscreen.Value ? "全屏" : "窗口化") : null, global.Fullscreen ? "全屏" : "窗口化", "")}\n" +
            $"JVM 参数　{Render(values.ExtraJvmArgs, global.ExtraJvmArgs ?? "", "无")}\n游戏参数　{Render(values.ExtraGameArgs, global.ExtraGameArgs ?? "", "无")}";
    }

    private async void EditSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_target is not { } target) return;
        try
        {
            var saved = AppState.Instances.GetOverrides(target) ?? new();
            var global = AppState.Settings;
            var form = new StackPanel { Spacing = 10 };
            Func<string?> Field(string name, string? value, string inherited)
            {
                var useGlobal = new CheckBox { Content = $"{name}使用全局设置", IsChecked = value == null };
                var box = new TextBox { Header = name, IsEnabled = value != null, Text = value ?? inherited };
                string local = value ?? inherited;
                useGlobal.Checked += (_, _) => { local = box.Text; box.Text = inherited; box.IsEnabled = false; };
                useGlobal.Unchecked += (_, _) => { box.Text = local; box.IsEnabled = true; };
                form.Children.Add(useGlobal); form.Children.Add(box);
                return () => useGlobal.IsChecked == true ? null : box.Text;
            }
            var memory = Field("内存 (MB)", saved.MemoryMb?.ToString(), global.MemoryMb.ToString());
            var width = Field("窗口宽度", saved.Width?.ToString(), global.GameWidth.ToString());
            var height = Field("窗口高度", saved.Height?.ToString(), global.GameHeight.ToString());
            var screen = new ComboBox { Header = "窗口模式" };
            foreach (var option in new[] { $"继承全局（{(global.Fullscreen ? "全屏" : "窗口化")}）", "窗口化", "全屏" }) screen.Items.Add(option);
            screen.SelectedIndex = saved.Fullscreen == null ? 0 : saved.Fullscreen == true ? 2 : 1;
            form.Children.Add(screen);
            var java = Field("Java 目录（留空自动选择）", saved.JavaHome, global.JavaHome ?? "");
            var jvm = Field("额外 JVM 参数", saved.ExtraJvmArgs, global.ExtraJvmArgs ?? "");
            var game = Field("额外游戏参数", saved.ExtraGameArgs, global.ExtraGameArgs ?? "");
            var issue = new TextBlock { TextWrapping = TextWrapping.Wrap };
            form.Children.Add(issue);
            var dialog = new ContentDialog { Title = target.DisplayName + " · 启动设置", XamlRoot = XamlRoot, PrimaryButtonText = "保存", CloseButtonText = "放弃更改",
                Content = new ScrollViewer { MaxHeight = Math.Max(180, XamlRoot.Size.Height * .58), Content = form } };
            FontService.ApplyToDialog(dialog);
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                var deferral = args.GetDeferral();
                try
                {
                    static int? Number(string? raw, int low, int high, string name)
                    {
                        if (raw == null) return null;
                        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value >= low && value <= high) return value;
                        throw new InvalidDataException($"{name}须在 {low} 至 {high} 之间。");
                    }
                    var home = java()?.Trim();
                    var change = new InstanceSettings { MemoryMb = Number(memory(), 256, 1048576, "内存"), Width = Number(width(), 320, 16384, "宽度"),
                        Height = Number(height(), 240, 16384, "高度"), Fullscreen = screen.SelectedIndex == 0 ? null : screen.SelectedIndex == 2,
                        JavaHome = home, ExtraJvmArgs = jvm(), ExtraGameArgs = game(), Isolated = saved.Isolated };
                    if (!string.IsNullOrEmpty(home) && home != saved.JavaHome)
                    {
                        var resolved = await AppState.Versions.ResolveAsync(target, default);
                        var check = await Task.Run(() => JavaService.Select(JavaService.Requirement(resolved.Detail, target.Loader), home));
                        change.JavaHome = check.Runtime?.Home ?? throw new IOException(check.Message);
                    }
                    InstanceCatalog.ValidateCurrent(target);
                    InstanceCatalog.Edit(registry =>
                    {
                        if (!registry.Rows.TryGetValue(target.InstanceId, out var row) || InstanceCatalog.Pending(registry, target.InstanceId) || row.Target.PathRevision != target.PathRevision)
                            throw new IOException("实例已移动或移除，请重新打开设置。");
                        var latest = row.Settings ?? new InstanceSettings { Isolated = row.Target.Layout == InstanceLayout.Isolated };
                        static T Merge<T>(T original, T edited, T current)
                        {
                            var comparer = EqualityComparer<T>.Default;
                            if (comparer.Equals(original, edited)) return current;
                            if (!comparer.Equals(current, original) && !comparer.Equals(current, edited)) throw new IOException("此项已由另一个窗口更改，请重新打开设置后核对。");
                            return edited;
                        }
                        latest.MemoryMb = Merge(saved.MemoryMb, change.MemoryMb, latest.MemoryMb);
                        latest.Width = Merge(saved.Width, change.Width, latest.Width);
                        latest.Height = Merge(saved.Height, change.Height, latest.Height);
                        latest.Fullscreen = Merge(saved.Fullscreen, change.Fullscreen, latest.Fullscreen);
                        latest.JavaHome = Merge(saved.JavaHome, change.JavaHome, latest.JavaHome);
                        latest.ExtraJvmArgs = Merge(saved.ExtraJvmArgs, change.ExtraJvmArgs, latest.ExtraJvmArgs);
                        latest.ExtraGameArgs = Merge(saved.ExtraGameArgs, change.ExtraGameArgs, latest.ExtraGameArgs);
                        registry.Rows[target.InstanceId] = row with { Settings = latest };
                        return true;
                    });
                    SettingsService.BindInstances();
                    if (_target?.InstanceId == target.InstanceId) LoadInstance(target);
                }
                catch (Exception ex) { issue.Text = FirstLine(ex.Message); args.Cancel = true; }
                finally { deferral.Complete(); }
            };
            await dialog.ShowAsync();
        }
        catch (Exception ex) { MainWindow.Instance?.Toast(FirstLine(ex.Message), true); }
    }
}
