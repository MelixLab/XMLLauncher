using LinxLauncher.Controls;
using LinxLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LinxLauncher.Views;

public sealed partial class SettingsAccountPage : Page
{
    private bool _loading = true;
    private readonly XmlAccountDialog _login = new();
    private CancellationTokenSource? _lifetime;
    private long _avatarRevision;

    public SettingsAccountPage()
    {
        InitializeComponent();
        TelemetrySwitch.IsOn = AppState.Settings.TelemetryEnabled;
        _loading = false;
        Loaded += (_, _) =>
        {
            _lifetime ??= new();
            LinxAccountService.PrincipalChanged += OnPrincipalChanged;
            RefreshXmlAccount();
        };
        Unloaded += (_, _) =>
        {
            LinxAccountService.PrincipalChanged -= OnPrincipalChanged;
            _lifetime?.Cancel();
            _lifetime?.Dispose();
            _lifetime = null;
        };
    }

    private void OnPrincipalChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!IsLoaded) return;
        SetXmlStatus("");
        RefreshXmlAccount();
    });

    private async void RefreshXmlAccount()
    {
        var principal = LinxAccountService.CapturePrincipal();
        long revision = ++_avatarRevision;
        XmlSignedOut.Visibility = principal == null ? Visibility.Visible : Visibility.Collapsed;
        XmlSignedIn.Visibility = principal == null ? Visibility.Collapsed : Visibility.Visible;
        var recovery = principal == null ? LinxAccountService.GetSignInRecovery() : null;
        XmlNameText.Text = principal?.UserName ?? (recovery == null ? "未登录" : $"{recovery.PreviousUser} · 需重新登录");
        if (recovery != null) SetXmlStatus(recovery.Message);
        XmlAvatarImage.Source = null;
        XmlAvatarImage.Visibility = Visibility.Collapsed;
        XmlAvatarInitial.Visibility = Visibility.Visible;
        XmlAvatarInitial.Text = principal?.UserName[..1].ToUpperInvariant() ?? "?";
        if (principal == null || _lifetime == null) return;
        var token = _lifetime.Token;
        bool Current() => !token.IsCancellationRequested && revision == _avatarRevision && LinxAccountService.IsCurrent(principal);
        try
        {
            var bytes = await LinxAccountService.GetAvatarBytesAsync(principal, token);
            if (bytes is not { Length: > 0 } || !Current()) return;
            var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
            using var stream = new MemoryStream(bytes);
            await bmp.SetSourceAsync(stream.AsRandomAccessStream());
            if (!Current()) return;
            XmlAvatarImage.Source = bmp;
            XmlAvatarImage.Visibility = Visibility.Visible;
            XmlAvatarInitial.Visibility = Visibility.Collapsed;
        }
        catch (Exception) { /* Keep the initial if the image cannot be decoded. */ }
    }

    private void SetXmlStatus(string text)
    {
        XmlStatusText.Text = text;
        XmlStatusText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Telemetry_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        AppState.Settings.TelemetryEnabled = TelemetrySwitch.IsOn;
        SettingsService.Save();
        if (TelemetrySwitch.IsOn) Telemetry.Start();
        else Telemetry.Stop();
    }

    private async void OpenLogin_Click(object sender, RoutedEventArgs e) => await ShowLoginAsync(false);
    private async void OpenRegister_Click(object sender, RoutedEventArgs e) => await ShowLoginAsync(true);
    private async Task ShowLoginAsync(bool register)
    {
        if (_lifetime == null) return;
        if (await _login.ShowAsync(XamlRoot, register, _lifetime.Token) is { } principal)
        {
            SetXmlStatus("");
            MainWindow.Instance?.RefreshAccountUi();
            MainWindow.Instance?.Toast($"已登录 XML 账户「{principal.UserName}」");
        }
    }

    private async void XmlAvatar_Click(object sender, RoutedEventArgs e)
    {
        var window = MainWindow.Instance;
        var principal = LinxAccountService.CapturePrincipal();
        if (window == null || principal == null || _lifetime == null) return;
        var token = _lifetime.Token;
        bool Current() => !token.IsCancellationRequested && LinxAccountService.IsCurrent(principal);
        var button = (Button)sender;
        button.IsEnabled = false;
        try
        {
            var path = await window.PickImageAsync("server-avatar-" + principal.Generation.ToString("N"));
            if (path == null || !Current()) return;
            LinxAccountService.CommitIfCurrent(principal, token, () =>
            {
                var previous = AppState.Settings.ServerAvatarPath;
                AppState.Settings.ServerAvatarPath = path;
                if (SettingsService.TrySave()) return;
                AppState.Settings.ServerAvatarPath = previous;
                throw new IOException("无法保存本机头像设置。");
            });
            window.RefreshAccountUi();
            SetXmlStatus("正在同步头像…");
            var uploaded = await LinxAccountService.UploadAvatarAsync(principal, path, token);
            if (!Current()) return;
            SetXmlStatus(uploaded ? "头像已同步。" : "头像已保存在本机，同步到服务器失败。");
            RefreshXmlAccount();
        }
        catch (OperationCanceledException) { }
        catch (IOException ex) { if (Current()) SetXmlStatus(ex.Message); }
        finally { button.IsEnabled = true; }
    }

    private void XmlManage_Click(object sender, RoutedEventArgs e) => MainWindow.Instance?.OpenServerWeb();
    private void XmlLogout_Click(object sender, RoutedEventArgs e)
    {
        try { LinxAccountService.Logout(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SetXmlStatus("退出失败，请检查配置目录后重试。"); return; }
        MainWindow.Instance?.RefreshAccountUi();
        SetXmlStatus("已退出 XML 账户。");
    }
}
