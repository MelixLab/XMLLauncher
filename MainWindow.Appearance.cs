using LinxLauncher.Controls;
using LinxLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.UI.ViewManagement;

namespace LinxLauncher;

public sealed partial class MainWindow
{
    private readonly NavigationPaneBackground _paneBackground;
    private readonly UISettings _wallpaperSystem = new();
    private WallpaperSettings _wallpaper = new();
    private string? _imagePath;
    private Task<BitmapImage>? _imageLoad;
    private long _wallpaperRequest;
    private bool _inactive;

    private void InitializeWallpaper()
    {
        Activated += (_, e) => { _inactive = e.WindowActivationState == WindowActivationState.Deactivated; ApplyWallpaperSurface(); };
        _wallpaperSystem.ColorValuesChanged += WallpaperColorsChanged;
        Closed += (_, _) => { ++_wallpaperRequest; _wallpaperSystem.ColorValuesChanged -= WallpaperColorsChanged; };
        _ = PreviewWallpaperAsync(AppState.Settings.Wallpaper ?? new());
    }

    private void WallpaperColorsChanged(UISettings sender, object args) => DispatcherQueue.TryEnqueue(ApplyWallpaperSurface);

    internal async Task<bool> PreviewWallpaperAsync(WallpaperSettings settings)
    {
        long request = ++_wallpaperRequest;
        _wallpaper = settings;
        try
        {
            if (_imagePath != settings.File || _imageLoad?.IsFaulted == true)
            {
                _imagePath = settings.File;
                _imageLoad = string.IsNullOrWhiteSpace(_imagePath) ? null : LoadWallpaperAsync(_imagePath);
                ContentWallpaper.Source = null;
            }
            ApplyWallpaperSurface();
            var image = _imageLoad == null ? null : await _imageLoad;
            if (request != _wallpaperRequest || _windowLifetime.IsCancellationRequested) return false;
            ContentWallpaper.Source = image;
            ApplyWallpaperSurface();
            return true;
        }
        catch (Exception ex)
        {
            if (request == _wallpaperRequest) Log.Warn("壁纸读取失败：" + ex.Message);
            return false;
        }
    }

    private static async Task<BitmapImage> LoadWallpaperAsync(string path)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        using var stream = await file.OpenReadAsync();
        var image = new BitmapImage { DecodePixelWidth = 2560 };
        await image.SetSourceAsync(stream);
        return image;
    }

    private void ApplyWallpaperSurface()
    {
        var stretch = _wallpaper.Fill switch { 1 => Stretch.Uniform, 2 => Stretch.Fill, _ => Stretch.UniformToFill };
        double opacity = WindowAppearance.HighContrast ? 0 : Math.Clamp(_wallpaper.Opacity, 0, 100) / 100;
        if (_inactive && _wallpaper.DimWhenInactive) opacity *= .35;
        ContentWallpaper.Stretch = stretch;
        ContentWallpaper.Opacity = opacity;
        ContentWallpaper.Visibility = ContentWallpaper.Source != null && opacity > 0 ? Visibility.Visible : Visibility.Collapsed;
        _paneBackground.SetWallpaper(_wallpaper.IncludeNavigation ? ContentWallpaper.Source : null, stretch, opacity);
    }
}
