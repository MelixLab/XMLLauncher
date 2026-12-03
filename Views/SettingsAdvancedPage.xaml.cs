using System;
using System.Diagnostics;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using LinxLauncher.Services;

namespace LinxLauncher.Views;

public sealed partial class SettingsAdvancedPage : Page
{
    private bool _loading = true;
    private string _savedJvmArgs = "";
    private string _savedGameArgs = "";

    public SettingsAdvancedPage()
    {
        InitializeComponent();
        Loaded += (_, _) => LoadNetworkSettings();
        var s = AppState.Settings;
        JvmArgsBox.Text = s.ExtraJvmArgs ?? "";
        GameArgsBox.Text = s.ExtraGameArgs ?? "";
        _savedJvmArgs = NormalizeArgs(s.ExtraJvmArgs);
        _savedGameArgs = NormalizeArgs(s.ExtraGameArgs);
        _loading = false;
        UpdateSaveButtons();
        AboutText.Text = $"XML Minecraft Launcher {RemoteService.DisplayVersion} · WinUI 3\n配置目录：{Paths.AppData}";
    }

    private bool _readingNetwork = true;

    private void LoadNetworkSettings()
    {
        _readingNetwork = true;
        try
        {
            DownloadSourceBox.SelectedIndex = Endpoints.UseMirror ? 1 : 0;
            DownloadLimitBox.Value = Http.TransferLimit;
            RefreshNetworkDiagnostics();
        }
        finally { _readingNetwork = false; }
    }

    private void DownloadSource_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_readingNetwork || DownloadSourceBox.SelectedIndex < 0) return;
        bool previous = AppState.Settings.UseMirror;
        AppState.Settings.UseMirror = DownloadSourceBox.SelectedIndex == 1;
        if (SettingsService.TrySave()) Endpoints.UseMirror = AppState.Settings.UseMirror;
        else { AppState.Settings.UseMirror = previous; MainWindow.Instance?.Toast("下载源未能保存。", true); }
        LoadNetworkSettings();
    }

    private void DownloadLimit_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_readingNetwork) return;
        if (double.IsFinite(args.NewValue))
        {
            int previous = AppState.Settings.DownloadThreads;
            AppState.Settings.DownloadThreads = Math.Clamp((int)Math.Round(args.NewValue), 1, 32);
            if (!SettingsService.TrySave()) { AppState.Settings.DownloadThreads = previous; MainWindow.Instance?.Toast("传输并发上限未能保存。", true); }
        }
        LoadNetworkSettings();
    }

    private void RefreshNetwork_Click(object sender, RoutedEventArgs e) => LoadNetworkSettings();

    private void RefreshNetworkDiagnostics()
    {
        var source = new Uri(Endpoints.ManifestUrl);
        string proxy;
        try
        {
            var configured = System.Net.Http.HttpClient.DefaultProxy;
            proxy = configured.IsBypassed(source) ? "直连" : configured.GetProxy(source)?.Host ?? "直连";
        }
        catch (Exception ex) { proxy = ex.Message; }
        NetworkDiagnostics.Text = $"版本清单来源　{source.Host}\n最近响应来源　{Http.LastHost ?? "尚无记录"}\n文件连接上限　{Http.TransferLimit}\n本机时间　{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}\n清单代理　{proxy}\n证书验证　系统信任链\n最近 TLS 错误　{Http.LastTlsProblem ?? "尚无记录"}";
    }

    private static string NormalizeArgs(string? text) => text?.Trim() ?? "";

    private void Args_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loading) UpdateSaveButtons();
    }

    private void UpdateSaveButtons()
    {
        JvmSaveButton.IsEnabled = NormalizeArgs(JvmArgsBox.Text) != _savedJvmArgs;
        GameSaveButton.IsEnabled = NormalizeArgs(GameArgsBox.Text) != _savedGameArgs;
    }

    private void SaveJvm_Click(object sender, RoutedEventArgs e) => SaveArgs(jvm: true);
    private void SaveGame_Click(object sender, RoutedEventArgs e) => SaveArgs(jvm: false);

    private void SaveArgs(bool jvm)
    {
        var settings = AppState.Settings;
        string text = NormalizeArgs(jvm ? JvmArgsBox.Text : GameArgsBox.Text);
        string? previous = jvm ? settings.ExtraJvmArgs : settings.ExtraGameArgs;
        string? value = text.Length == 0 ? null : text;
        if (jvm) settings.ExtraJvmArgs = value;
        else settings.ExtraGameArgs = value;

        if (!SettingsService.TrySave())
        {
            if (jvm) settings.ExtraJvmArgs = previous;
            else settings.ExtraGameArgs = previous;
            MainWindow.Instance?.Toast("保存失败，请检查配置目录权限后重试。", true);
            return;
        }
        if (jvm) _savedJvmArgs = text;
        else _savedGameArgs = text;
        UpdateSaveButtons();
        MainWindow.Instance?.Toast("已保存");
    }

    private void RestartWizard_Click(object sender, RoutedEventArgs e)
    {
        MainWindow.Instance?.ShowOnboarding(fromSettings: true);
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = Path.GetDirectoryName(Log.LogPath)!;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MainWindow.Instance?.Toast("打开失败：" + ex.Message, true);
        }
    }
}
