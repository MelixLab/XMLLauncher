using System;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using LinxLauncher.Services;

namespace LinxLauncher.Controls;

/// <summary>
/// 首次登录向导。全部用 WinUI 自带控件，不自绘对话框：
///   · 每一步设置 = ContentDialog（和启动器其它对话框长得一模一样）
///   · 页面介绍   = TeachingTip（系统自带的气泡，带指向箭头，就是「VOS3 那种气泡」）
///
/// 流程：欢迎 → 登录方式（离线 / 正版）→ XML 账号 → 可用页面的气泡巡览 → 完成。
/// 游戏安装由玩家在版本库确认。
/// </summary>
public sealed class OnboardingFlow
{
    private sealed record TourStep(string Tag, string Title, string Body);

    /// <summary>巡览步骤：点「下一步」自动切到对应页面，气泡指到侧栏那一项上。</summary>
    private static readonly TourStep[] TourSteps =
    [
        new("overview", "概览", "查看当前游戏角色的皮肤、最近玩过的实例和服务器。首次游玩可从这里安装第一个实例。"),
        new("versions", "版本库", "在「获取版本」里选游戏版本和加载器。「已安装实例」可以打开或管理已有实例。"),
        new("downloads", "下载管理", "安装开始后，在这里查看进度、处理暂停的任务或打开安装结果。"),
        new("history", "游玩记录", "按角色、实例或日期查看已观察到的游玩时间，也可以把选中的记录导出到本机。"),
        new("servers", "游戏服务器", "收藏服务器地址，选中后可以查人数和延迟，或选择实例进入。"),
        new("relay", "联机", "用 XML 账号创建或加入房间。访客连接隧道后，选择用于进入房间的游戏实例。"),
        new("settings", "设置", "在常规设置中选择 Java 和游戏目录，在外观设置中调整布局。"),
    ];

    private readonly MainWindow _window;

    public OnboardingFlow(MainWindow window) => _window = window;

    private XamlRoot Root => _window.Content.XamlRoot;

    public async Task RunAsync()
    {
        // 已经设好的步骤不重复问：这是「重新开始向导」最常见的用法
        if (AccountService.IsMicrosoft)
        {
            if (!LinxAccountService.IsLoggedIn) await ShowXmlAsync();
            await RunTourAsync();
            await ShowDoneAsync();
            return;
        }

        if (!await ShowWelcomeAsync()) return;

        await ShowAccountAsync();
        if (!LinxAccountService.IsLoggedIn) await ShowXmlAsync();
        await RunTourAsync();
        await ShowDoneAsync();
    }

    // ================= 1. 欢迎 =================

    private async Task<bool> ShowWelcomeAsync()
    {
        var panel = new StackPanel { Spacing = 12, MaxWidth = 440 };
        panel.Children.Add(Text(
            "接下来会问你两件事：用什么身份进游戏、要不要登录 XML 账号，然后介绍启动器里的常用页面。设置随时能改，也能在「设置 → 新手向导」里重新开始。",
            13.5, 21));
        panel.Children.Add(Banner(
            "版本库用于选择和安装游戏，安装进度可以在下载管理中查看。"));

        // 用户体验改进计划：默认开启，这一页就能取消
        var telemetryBox = new CheckBox
        {
            Content = "参与用户体验改进计划",
            IsChecked = AppState.Settings.TelemetryEnabled,
            Margin = new Thickness(0, 4, 0, 0)
        };
        panel.Children.Add(telemetryBox);
        panel.Children.Add(Text(
            "上报启动器的启动、开游戏、异常退出这些事件，附带版本号、系统信息和随机设备号；不含账号密码、存档内容和文件路径。随时能在「设置」里关掉。",
            12.5, 18));

        var dialog = Dialog("欢迎使用 XML 启动器", panel, primary: "开始设置", close: "跳过");
        var result = await SafeShowAsync(dialog);

        AppState.Settings.TelemetryEnabled = telemetryBox.IsChecked == true;
        SettingsService.Save();
        if (AppState.Settings.TelemetryEnabled) Telemetry.Start();
        else Telemetry.Stop();

        return result == ContentDialogResult.Primary;
    }

    // ================= 2. 登录方式 =================

    private async Task ShowAccountAsync()
    {
        var choices = new RadioButtons { SelectedIndex = 0 };
        choices.Items.Add(Choice(
            "离线模式",
            "用本地角色玩单机，服务器可能要求正版登录。"));
        choices.Items.Add(Choice(
            "Microsoft 正版账号",
            "已购买 Minecraft: Java Edition 就用这个。会打开网页让你输一串代码，登录完自动继续。"));

        var nameBox = new TextBox
        {
            Header = "游戏里的名字",
            Text = AccountService.Current?.Name ?? AppState.Settings.PlayerName,
            MaxLength = 16,
            PlaceholderText = "1–16 个字符，可以中文",
            Margin = new Thickness(0, 8, 0, 0)
        };

        var panel = new StackPanel { Spacing = 10, MaxWidth = 440 };
        panel.Children.Add(StepLabel("第 1 步 / 共 3 步"));
        panel.Children.Add(Text("这一步只决定游戏里显示的名字、以及能不能进正版服务器。以后可以到游戏账号页更换默认角色。", 13, 20));
        panel.Children.Add(choices);
        panel.Children.Add(nameBox);

        choices.SelectionChanged += (_, _) =>
            nameBox.Visibility = choices.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;

        var dialog = Dialog("用什么身份进游戏？", panel, primary: "继续", close: "跳过");
        while (await SafeShowAsync(dialog) == ContentDialogResult.Primary)
        {
            if (choices.SelectedIndex == 1)
            {
                if (await GameAccountDialog.SignInAsync(Root, null, default) == null) continue;
            }
            else
            {
                try { AccountService.AddOffline(nameBox.Text); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _window.Toast("保存角色失败，请检查配置目录后重试。", true); continue; }
            }
            _window.RefreshAccountUi();
            return;
        }
    }

    private async Task ShowXmlAsync()
    {
        var login = new XmlAccountDialog();
        var dialog = Dialog("XML 服务账号", Text(LinxAccountService.GetSignInRecovery()?.Message ?? "云存档、联机和社区使用 XML 账号。", 13, 20),
            primary: "登录", secondary: "注册", close: "先跳过");
        while (true)
        {
            var choice = await SafeShowAsync(dialog);
            if (choice == ContentDialogResult.None) return;
            if (await login.ShowAsync(Root, choice == ContentDialogResult.Secondary, default) != null)
            {
                _window.RefreshAccountUi();
                return;
            }
        }
    }

    // ================= 4. 巡览（系统 TeachingTip 气泡） =================

    private async Task RunTourAsync()
    {
        var steps = TourSteps.Where(step => MainWindow.IsRouteAvailable(step.Tag)).ToArray();
        int index = 0;
        while (index >= 0 && index < steps.Length)
        {
            int move = await ShowTourStepAsync(steps, index);
            if (move == 0) return;     // 跳过导览
            index += move;
        }
    }

    /// <summary>返回 1 = 下一步，-1 = 上一步，0 = 结束。</summary>
    private Task<int> ShowTourStepAsync(TourStep[] steps, int index)
    {
        var step = steps[index];
        var completion = new TaskCompletionSource<int>();

        _window.NavigateTo(step.Tag);
        var anchor = _window.GetNavItemAnchor(step.Tag);
        var title = anchor is NavigationViewItem { Content: string label } ? label : step.Title;

        var tip = new TeachingTip
        {
            Target = anchor,
            PreferredPlacement = TeachingTipPlacementMode.Right,
            // TeachingTip 的 Title / Subtitle 都是纯文本，进度写在标题前缀里
            Title = $"{index + 1} / {steps.Length} · {title}",
            Subtitle = step.Body,
            IsLightDismissEnabled = false,
            ActionButtonContent = index == steps.Length - 1 ? "看完了" : "下一步",
            CloseButtonContent = "跳过导览"   // 系统气泡只有一个次要按钮位，写「上一步」容易被当成关闭
        };

        tip.ActionButtonClick += (_, _) => completion.TrySetResult(1);
        tip.CloseButtonClick += (_, _) => completion.TrySetResult(0);

        // 收起动画走完再从视觉树里摘掉，不然气泡会「啪」地消失
        tip.Closed += (_, _) =>
        {
            _window.RemoveTransientLayer(tip);
            completion.TrySetResult(0);
        };

        _window.AddTransientLayer(tip);

        // 气泡是系统控件，默认用系统字体；这里让它跟「设置 → 外观」的字体开关一致，
        // 等这一帧布局完再打开，否则 Target 还没量出位置。
        tip.FontFamily = FontService.BodyFont;
        tip.Loaded += (_, _) =>
        {
            FontService.Apply(tip);
            tip.IsOpen = true;
        };

        return AwaitStepAsync();

        async Task<int> AwaitStepAsync()
        {
            int move = await completion.Task;
            try { tip.IsOpen = false; } catch { }
            await Task.Delay(180);
            return move;
        }
    }

    // ================= 5. 完成 =================

    private async Task ShowDoneAsync()
    {
        while (true)
        {
            bool empty = AppState.Instances.List().Count == 0;
            var summary = new StackPanel { Spacing = 10, MaxWidth = 440 };
            summary.Children.Add(StepLabel("第 3 步 / 共 3 步"));
            summary.Children.Add(Text(
                "可在「游戏账户」管理角色，或到「设置 → 高级 → 新手向导」重新开始。",
                13, 20));
            summary.Children.Add(SummaryRow(
                "游戏身份",
                AccountService.CaptureCurrent() is { } role ? $"{(role.IsMicrosoft ? "正版" : "离线")} · {role.Name}" : "未选择角色"));
            summary.Children.Add(SummaryRow(
                "XML 账号",
                LinxAccountService.IsLoggedIn
                    ? $"已登录 · {LinxAccountService.DisplayName}"
                    : "未登录 · 可在设置的 XML 账户页登录"));
            summary.Children.Add(SummaryRow(
                "游戏实例", empty ? "还没有实例，可前往版本库安装。" : "可从概览选择实例或继续游玩。"));

            var dialog = Dialog("可以开始了", summary, primary: empty ? "安装第一个实例" : "返回概览",
                secondary: "再看一遍页面介绍", close: empty ? "先去概览" : null);
            var result = await SafeShowAsync(dialog);
            if (result == ContentDialogResult.Secondary) { await RunTourAsync(); continue; }
            if (result == ContentDialogResult.Primary && empty) _window.NavigateTo("versions", "first-install");
            else _window.NavigateTo("overview");
            return;
        }
    }

    // ================= 小工具 =================

    private ContentDialog Dialog(string title, object content, string? primary = null,
        string? secondary = null, string? close = null)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Root,
            Title = title,
            Content = content,
            DefaultButton = ContentDialogButton.Primary
        };

        if (!string.IsNullOrEmpty(primary)) dialog.PrimaryButtonText = primary;
        if (!string.IsNullOrEmpty(secondary)) dialog.SecondaryButtonText = secondary;
        if (!string.IsNullOrEmpty(close)) dialog.CloseButtonText = close;

        // 字体跟着「设置 → 外观」里的正文开关走：标题、按钮这些不是 TextBlock，
        // 只靠 FontService.Apply 遍历不到，所以整只对话框先继承一次字体。
        dialog.FontFamily = FontService.BodyFont;
        FontService.ApplyToDialog(dialog);
        return dialog;
    }

    /// <summary>
    /// 开对话框。正常情况下不会失败；万一撞上「只能同时开一个对话框」，
    /// 也不该把整个向导带崩 —— 记一条日志，当作这一步被跳过。
    /// </summary>
    private static async Task<ContentDialogResult> SafeShowAsync(ContentDialog dialog)
    {
        try
        {
            return await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            Log.Error("OnboardingDialog", ex);
            await Task.Delay(420);
            return ContentDialogResult.None;
        }
    }

    private static Style AccentStyle => (Style)Application.Current.Resources["AccentButtonStyle"];

    private static Brush Res(string key) => ThemeService.Brush(key);

    private static TextBlock Text(string text, double size, double lineHeight) => new()
    {
        Text = text,
        FontSize = size,
        LineHeight = lineHeight,
        TextWrapping = TextWrapping.Wrap,
        Foreground = Res("SecondaryTextBrush")
    };

    private static TextBlock StepLabel(string text) => new()
    {
        Text = text,
        FontSize = 11,
        FontWeight = FontWeights.SemiBold,
        Foreground = Res("BrandBrush")
    };

    private static Border Banner(string text)
    {
        var banner = new Border
        {
            Background = Res("BrandSoftBrush"),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 10),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 12.5,
                LineHeight = 19,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Res("PrimaryTextBrush")
            }
        };
        CardAppearance.SetIsCard(banner, true);
        return banner;
    }

    private static StackPanel Choice(string title, string description)
    {
        var panel = new StackPanel { Spacing = 3 };
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            Foreground = Res("PrimaryTextBrush")
        });
        panel.Children.Add(new TextBlock
        {
            Text = description,
            FontSize = 12.5,
            LineHeight = 18,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("SecondaryTextBrush")
        });
        return panel;
    }

    private static UIElement SummaryRow(string label, string value)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        grid.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 13,
            Foreground = Res("SecondaryTextBrush")
        });

        var valueText = new TextBlock
        {
            Text = value,
            FontSize = 13,
            LineHeight = 20,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("PrimaryTextBrush")
        };
        Grid.SetColumn(valueText, 1);
        grid.Children.Add(valueText);

        return grid;
    }
}
