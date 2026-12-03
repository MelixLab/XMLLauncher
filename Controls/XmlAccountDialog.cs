using LinxLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LinxLauncher.Controls;

/// <summary>向导、云操作与设置共用的 XML 登录、注册和邮箱验证流程。</summary>
public sealed class XmlAccountDialog
{
    private string _username = "";
    private string _email = "";
    public static Task<XmlPrincipal?> SignInAsync(XamlRoot root, CancellationToken ct) =>
        new XmlAccountDialog().ShowAsync(root, false, ct);

    public async Task<XmlPrincipal?> ShowAsync(XamlRoot root, bool register, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return null;
        (long Id, Uri Root) attempt;
        try { attempt = LinxAccountService.BeginLogin(); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or UriFormatException)
        {
            var unavailable = new ContentDialog { XamlRoot = root, Title = "无法登录 XML 服务", CloseButtonText = "返回",
                Content = "请检查服务地址与配置目录，再从原操作重试。" };
            FontService.ApplyToDialog(unavailable);
            using var close = ct.Register(() => unavailable.DispatcherQueue.TryEnqueue(() => unavailable.Hide()));
            await unavailable.ShowAsync();
            return null;
        }
        var recovery = LinxAccountService.GetSignInRecovery();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = lifetime.Token;
        XmlPrincipal? principal = null;
        bool challenge = false, busy = false;
        var user = new TextBox { Header = "用户名", MaxLength = 24, Text = !register && _username.Length == 0 ? recovery?.PreviousUser ?? "" : _username };
        var pass = new PasswordBox { Header = "密码" };
        var email = new TextBox { Header = "邮箱", Text = _email };
        var code = new TextBox { Header = "邮箱验证码", MaxLength = 6 };
        var send = new Button { Content = "发送验证码" };
        var status = new TextBlock { Text = register ? "" : recovery?.Message ?? "", TextWrapping = TextWrapping.Wrap };
        var form = new StackPanel { Spacing = 12, Children = { user, pass, email, code, send, status } };
        var dialog = new ContentDialog { XamlRoot = root, CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary,
            Content = new ScrollViewer { Content = form, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled } };
        FontService.ApplyToDialog(dialog);
        var nextSend = DateTimeOffset.MinValue;
        var timer = dialog.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += (_, _) => Update();
        void Update()
        {
            dialog.Title = register ? "注册 XML 账户" : "登录 XML 账户";
            dialog.PrimaryButtonText = register ? "注册并登录" : "登录";
            dialog.IsPrimaryButtonEnabled = !busy;
            user.IsEnabled = pass.IsEnabled = email.IsEnabled = code.IsEnabled = !busy;
            email.Visibility = send.Visibility = register ? Visibility.Visible : Visibility.Collapsed;
            code.Visibility = register || challenge ? Visibility.Visible : Visibility.Collapsed;
            var remaining = (int)Math.Ceiling((nextSend - DateTimeOffset.UtcNow).TotalSeconds);
            send.IsEnabled = !busy && remaining <= 0;
            send.Content = remaining > 0 ? $"重发（{remaining}s）" : "发送验证码";
            if (remaining <= 0) timer.Stop();
        }
        void ResetChallenge()
        {
            if (busy || !challenge) return;
            challenge = false;
            code.Text = status.Text = "";
            Update();
        }
        user.TextChanged += (_, _) => ResetChallenge();
        pass.PasswordChanged += (_, _) => ResetChallenge();
        Task pending = Task.CompletedTask;
        send.Click += (_, _) => { if (!busy) pending = SubmitAsync(true); };
        dialog.PrimaryButtonClick += (_, args) => { args.Cancel = true; if (!busy) pending = SubmitAsync(false); };
        dialog.Closing += (_, _) => lifetime.Cancel();
        Update();
        using var dismiss = ct.Register(() => dialog.DispatcherQueue.TryEnqueue(() => dialog.Hide()));
        try { await dialog.ShowAsync(); }
        finally
        {
            lifetime.Cancel();
            timer.Stop();
            _username = user.Text;
            _email = email.Text;
            pass.Password = code.Text = "";
            await pending;
        }
        return !ct.IsCancellationRequested && principal != null && LinxAccountService.IsCurrent(principal) ? principal : null;

        async Task SubmitAsync(bool sendOnly)
        {
            busy = true;
            Update();
            string username = user.Text.Trim(), password = pass.Password;
            try
            {
                LinxAccountService.CheckAttempt(attempt, token);
                if (register && !email.Text.Contains('@')) { status.Text = "请填写有效邮箱。"; return; }
                if (sendOnly)
                {
                    status.Text = "正在发送验证码…";
                    var result = await LinxAccountService.SendEmailCodeAsync(attempt.Root, email.Text.Trim(), "register", token);
                    LinxAccountService.CheckAttempt(attempt, token);
                    status.Text = result.Message;
                    if (result.DebugCode != null) code.Text = result.DebugCode;
                    nextSend = DateTimeOffset.UtcNow.AddSeconds(60);
                    timer.Start();
                    return;
                }
                if (username.Length < 3 || password.Length < 6) { status.Text = "用户名至少 3 位，密码至少 6 位。"; return; }
                if ((register || challenge) && code.Text.Trim().Length < 4) { status.Text = "请输入邮件中的验证码。"; return; }
                if (register)
                {
                    status.Text = "正在注册…";
                    await LinxAccountService.RegisterAsync(attempt.Root, username, password, email.Text.Trim(), code.Text.Trim(), token);
                    LinxAccountService.CheckAttempt(attempt, token);
                    register = false;
                    code.Text = "";
                    Update();
                    status.Text = "注册成功，正在登录…";
                }
                else status.Text = "正在登录…";
                var login = await LinxAccountService.LoginAsync(attempt, username, password, challenge ? code.Text.Trim() : null, token);
                token.ThrowIfCancellationRequested();
                if (login.NeedCode)
                {
                    challenge = true;
                    status.Text = login.Hint;
                }
                else if (login.Principal is { } active && LinxAccountService.IsCurrent(active))
                {
                    principal = active;
                    dialog.Hide();
                }
            }
            catch (OperationCanceledException) { if (!token.IsCancellationRequested) dialog.Hide(); }
            catch (Exception ex) { if (!token.IsCancellationRequested) status.Text = ex is IOException2 ? ex.Message : "操作未完成，请重试。"; }
            finally
            {
                busy = false;
                if (!token.IsCancellationRequested) { Update(); if (challenge) code.Focus(FocusState.Programmatic); }
            }
        }
    }
}
