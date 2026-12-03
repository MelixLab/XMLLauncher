using LinxLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LinxLauncher.Views;

// 首页、收藏与房间共用同一次实例/角色确认；不修改全局选择。
internal static class PlayingLaunchPicker
{
    internal static async Task<(InstanceTarget Target, GameIdentity Identity)?> ChooseAsync(XamlRoot root, string title,
        string? detail = null, Guid? instanceId = null, string? accountId = null, string? requiredVersion = null, bool fixedInstance = false,
        Action? copyRoomAddress = null)
    {
        var targets = AppState.Instances.List().Where(i => i.GameRoot.Status == RootStatus.Available && i.VersionRoot.Status == RootStatus.Available &&
            (!fixedInstance || i.InstanceId == instanceId) && (string.IsNullOrEmpty(requiredVersion) ||
            i.VersionId == requiredVersion || i.BaseVersionId == requiredVersion)).ToList();
        var identities = AccountService.Store.Accounts.Select(a => AccountService.Capture(a.Id)).OfType<GameIdentity>().ToList();
        if (targets.Count == 0 || identities.Count == 0)
        {
            bool missing = targets.Count == 0;
            var prompt = new ContentDialog { XamlRoot = root, Title = missing ? "没有可用的匹配实例" : "选择游戏角色",
                Content = missing ? requiredVersion ?? "请核对实例目录或安装实例。" : "添加角色后可以返回继续。",
                PrimaryButtonText = missing ? "打开版本库" : "打开角色页", CloseButtonText = "返回" };
            if (copyRoomAddress != null) prompt.SecondaryButtonText = "复制地址，自己启动";
            var result = await prompt.ShowAsync();
            if (result == ContentDialogResult.Primary) MainWindow.Instance?.NavigateTo(missing ? "versions" : "accounts");
            if (result == ContentDialogResult.Secondary) copyRoomAddress?.Invoke();
            return null;
        }
        var instances = new ComboBox { Header = "游戏实例", HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = !fixedInstance };
        foreach (var i in targets) instances.Items.Add($"{i.DisplayName} · {i.VersionId} · {i.LibraryRoot.FullPath}");
        instances.SelectedIndex = Math.Max(0, targets.FindIndex(i => i.InstanceId == instanceId));
        var accounts = new ComboBox { Header = "仅本次使用的角色", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var a in identities) accounts.Items.Add($"{a.Name} · {(a.IsMicrosoft ? "Microsoft" : "离线")}");
        accounts.SelectedIndex = Math.Max(0, identities.FindIndex(a => a.AccountId == (accountId ?? AccountService.Store.CurrentId)));
        var body = new StackPanel { Spacing = 10 };
        if (!string.IsNullOrWhiteSpace(detail)) body.Children.Add(new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(instances); body.Children.Add(accounts);
        var dialog = new ContentDialog { XamlRoot = root, Title = title, Content = body, PrimaryButtonText = "启动所选实例", CloseButtonText = "取消" };
        FontService.ApplyToDialog(dialog);
        if (copyRoomAddress != null) dialog.SecondaryButtonText = "复制地址，自己启动";
        var confirmed = await dialog.ShowAsync();
        if (confirmed == ContentDialogResult.Secondary) copyRoomAddress?.Invoke();
        if (confirmed != ContentDialogResult.Primary) return null;
        var target = targets[instances.SelectedIndex]; var identity = identities[accounts.SelectedIndex];
        InstanceCatalog.ValidateCurrent(target);
        if (!AccountService.IsValid(identity)) throw new IOException("所选角色已变更，请重新确认。");
        return (target, identity);
    }
}
