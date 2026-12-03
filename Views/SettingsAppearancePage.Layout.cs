using LinxLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace LinxLauncher.Views;

public sealed partial class SettingsAppearancePage
{
    private bool _populating;
    private string? _wallpaperFile;
    private int _previewVersion;
    private bool _decoded;

    private void LoadLayoutEditors()
    {
        _populating = true;
        var s = AppState.Settings;
        DensityBox.SelectedIndex = Math.Clamp(s.LayoutDensity + 1, 0, 2);
        MotionBox.SelectedIndex = Math.Clamp(s.AnimationLevel, 0, 2);
        MotionSlider.Value = Math.Clamp(s.AnimationStrength, 0, 100);
        RadiusSlider.Value = WindowAppearance.Radius;
        SyncRadiusPreset();
        _populating = false;
        LoadWallpaperEditors();
    }

    private void LoadWallpaperEditors()
    {
        _populating = true;
        var wallpaper = AppState.Settings.Wallpaper ?? new();
        _wallpaperFile = wallpaper.File;
        WallpaperFill.SelectedIndex = Math.Clamp(wallpaper.Fill, 0, 2);
        WallpaperOpacity.Value = Math.Clamp(wallpaper.Opacity, 0, 100);
        WallpaperNavigation.IsOn = wallpaper.IncludeNavigation;
        WallpaperInactive.IsOn = wallpaper.DimWhenInactive;
        _populating = false;
        _ = PreviewDraftAsync();
    }

    private void SyncRadiusPreset() => RadiusPreset.SelectedIndex = RadiusSlider.Value switch { 0 => 0, 4 => 1, 8 => 2, 16 => 3, _ => 4 };

    private void LayoutOption_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _populating) return;
        if (ReferenceEquals(sender, RadiusPreset) && RadiusPreset.SelectedIndex is >= 0 and <= 3)
        {
            _populating = true;
            RadiusSlider.Value = new[] { 0, 4, 8, 16 }[RadiusPreset.SelectedIndex];
            _populating = false;
        }
        SaveLayoutOptions();
    }

    private void LayoutValue_Changed(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loading || _populating) return;
        if (ReferenceEquals(sender, RadiusSlider)) { _populating = true; SyncRadiusPreset(); _populating = false; }
        SaveLayoutOptions();
    }

    private void SaveLayoutOptions()
    {
        var s = AppState.Settings;
        s.LayoutDensity = DensityBox.SelectedIndex - 1;
        s.AnimationLevel = MotionBox.SelectedIndex;
        s.AnimationStrength = MotionSlider.Value;
        s.GlobalCornerRadius = RadiusSlider.Value;
        MotionSlider.IsEnabled = s.AnimationLevel > 0;
        ApplyTheme();
    }

    private WallpaperSettings WallpaperDraft() => new(_wallpaperFile, WallpaperFill.SelectedIndex,
        WallpaperOpacity.Value, WallpaperNavigation.IsOn, WallpaperInactive.IsOn);

    private async Task PreviewDraftAsync()
    {
        if (!IsLoaded || _loading || _populating || MainWindow.Instance is not { } window) return;
        var version = ++_previewVersion;
        var draft = WallpaperDraft();
        WallpaperFile.Text = draft.File == null ? "未选择壁纸" : Path.GetFileName(draft.File);
        WallpaperSave.IsEnabled = false;
        WallpaperDiscard.IsEnabled = draft != (AppState.Settings.Wallpaper ?? new());
        var decoded = await window.PreviewWallpaperAsync(draft);
        if (!IsLoaded || version != _previewVersion) return;
        _decoded = decoded;
        if (!_decoded) WallpaperFile.Text += " · 无法读取图片，请重新选择";
        WallpaperSave.IsEnabled = _decoded && WallpaperDiscard.IsEnabled;
    }

    private async void WallpaperPick_Click(object sender, RoutedEventArgs e)
    {
        if (MainWindow.Instance is not { } window) return;
        var visit = _previewVersion;
        var picker = new FileOpenPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
        foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".bmp", ".webp" }) picker.FileTypeFilter.Add(ext);
        try
        {
            if (await picker.PickSingleFileAsync() is { } file && IsLoaded && visit == _previewVersion)
            { _wallpaperFile = file.Path; await PreviewDraftAsync(); }
        }
        catch (Exception ex) { window.Toast("无法选择壁纸：" + ex.Message, true); }
    }

    private void WallpaperClear_Click(object sender, RoutedEventArgs e) { _wallpaperFile = null; _ = PreviewDraftAsync(); }
    private void WallpaperChoice_Changed(object sender, SelectionChangedEventArgs e) => _ = PreviewDraftAsync();
    private void WallpaperValue_Changed(object sender, RangeBaseValueChangedEventArgs e) => _ = PreviewDraftAsync();
    private void Wallpaper_Toggled(object sender, RoutedEventArgs e) => _ = PreviewDraftAsync();
    private void WallpaperDiscard_Click(object sender, RoutedEventArgs e) => LoadWallpaperEditors();
    private void WallpaperSave_Click(object sender, RoutedEventArgs e)
    {
        if (!_decoded || !WallpaperSave.IsEnabled) return;
        var s = AppState.Settings;
        var previous = s.Wallpaper;
        s.Wallpaper = WallpaperDraft();
        if (!SettingsService.TrySave()) { s.Wallpaper = previous; MainWindow.Instance?.Toast("壁纸设置保存失败，可重试或放弃。", true); return; }
        LoadWallpaperEditors();
    }
}
