using LinxLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace LinxLauncher.Controls;

/// <summary>游戏账号管理、首次向导、启动恢复与衣柜共用的 Microsoft 授权界面。</summary>
public static class GameAccountDialog
{
    public static async Task<GameIdentity?> SignInAsync(XamlRoot root, GameIdentity? expected, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && (expected == null || AccountService.IsValid(expected)))
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = lifetime.Token;
            var ticket = AccountService.Store.BeginLogin();
            GameIdentity? signedIn = null;
            var code = new TextBlock { FontSize = 26, IsTextSelectionEnabled = true };
            var status = new TextBlock { Text = "正在申请登录代码…", TextWrapping = TextWrapping.Wrap };
            var open = new Button { Content = "打开登录网页", IsEnabled = false };
            var dialog = new ContentDialog
            {
                XamlRoot = root, Title = expected == null ? "添加 Microsoft 游戏角色" : $"重新登录「{expected.Name}」",
                CloseButtonText = "取消", Content = new StackPanel { Spacing = 12, Children = { code, open, status } }
            };
            FontService.ApplyToDialog(dialog);
            dialog.Closing += (_, _) => lifetime.Cancel();
            using var dismiss = ct.Register(() => dialog.DispatcherQueue.TryEnqueue(() => dialog.Hide()));
            var showing = dialog.ShowAsync();
            var polling = AuthenticateAsync();
            var choice = await showing;
            lifetime.Cancel();
            await polling;
            if (signedIn != null && !ct.IsCancellationRequested && AccountService.IsValid(signedIn)) return signedIn;
            if (choice != ContentDialogResult.Primary) return null;

            async Task AuthenticateAsync()
            {
                try
                {
                    var info = await MsAuthService.RequestDeviceCodeAsync(token);
                    token.ThrowIfCancellationRequested();
                    code.Text = info.UserCode;
                    string deadline = info.Deadline.ToLocalTime().ToString("T");
                    status.Text = $"在登录网页输入此代码，有效至 {deadline}。";
                    var uri = new Uri(info.VerificationUri);
                    open.IsEnabled = true;
                    async Task OpenAsync()
                    {
                        try { await Launcher.LaunchUriAsync(uri); }
                        catch (Exception) { status.Text = $"请在浏览器中打开 {uri.Host} 的登录网页，有效至 {deadline}。"; }
                    }
                    open.Click += async (_, _) => await OpenAsync();
                    await OpenAsync();
                    var (access, refresh) = await MsAuthService.PollDeviceCodeAsync(info, null, token);
                    status.Text = "正在验证 Minecraft 角色…";
                    var ms = await MsAuthService.ChainAsync(access, refresh, token);
                    var account = AccountService.CompleteLogin(ticket, expected, ms, token);
                    signedIn = AccountService.IdentityOf(account);
                    dialog.Hide();
                }
                catch (OperationCanceledException) { if (!token.IsCancellationRequested) dialog.Hide(); }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested) return;
                    status.Text = ex is IOException or InvalidDataException ? ex.Message : "登录暂时无法完成，请重试。";
                    code.Text = "";
                    open.IsEnabled = false;
                    dialog.PrimaryButtonText = "重新申请代码";
                }
            }
        }
        return null;
    }

    public static async Task<GameCredentials?> ResolveForLaunchAsync(XamlRoot root, GameIdentity identity, CancellationToken ct)
    {
        try { return await AccountService.ResolveForLaunchAsync(identity, ct); }
        catch (OperationCanceledException) { return null; }
        catch (GameReauthenticationRequiredException ex)
        {
            if (ct.IsCancellationRequested || !AccountService.IsValid(identity)) return null;
            var offline = AccountService.Store.Accounts.Where(a => !a.IsMicrosoft).Select(AccountService.IdentityOf).ToList();
            var picker = new ComboBox { Header = "仅本次使用的离线角色", PlaceholderText = "选择离线角色" };
            foreach (var role in offline) picker.Items.Add(role.Name);
            var panel = new StackPanel { Spacing = 12 };
            panel.Children.Add(new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap });
            if (offline.Count > 0) panel.Children.Add(picker);
            var dialog = new ContentDialog
            {
                XamlRoot = root, Title = $"验证游戏角色「{identity.Name}」", Content = panel,
                PrimaryButtonText = "重新登录此角色", SecondaryButtonText = offline.Count > 0 ? "仅本次离线" : "",
                IsSecondaryButtonEnabled = false, CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
            };
            picker.SelectionChanged += (_, _) => dialog.IsSecondaryButtonEnabled = picker.SelectedIndex >= 0;
            FontService.ApplyToDialog(dialog);
            using var dismiss = ct.Register(() => dialog.DispatcherQueue.TryEnqueue(() => dialog.Hide()));
            var choice = await dialog.ShowAsync();
            if (ct.IsCancellationRequested || !AccountService.IsValid(identity)) return null;
            var target = choice switch
            {
                ContentDialogResult.Primary => await SignInAsync(root, identity, ct),
                ContentDialogResult.Secondary when picker.SelectedIndex >= 0 => offline[picker.SelectedIndex],
                _ => null
            };
            if (target == null) return null;
            try { return await AccountService.ResolveForLaunchAsync(target, ct); }
            catch (OperationCanceledException) { return null; }
        }
    }
}
