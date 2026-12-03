using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace LinxLauncher.Services;

/// <summary>游戏角色的本机展示、静态缩略图和衣柜详情纹理。</summary>
public static class SkinService
{
    /// <summary>渲染结果缓存：同一张皮肤、同一个尺寸不用重复算。</summary>
    private static readonly Dictionary<string, ImageSource> Cache = new();

    public static Task<ImageSource?> GetDisplayBodyAsync(string accountId, int scale) =>
        GetDisplayAsync(accountId, (path, model) => RenderBodyAsync(path, model, false, scale));
    public static Task<ImageSource?> GetDisplayAvatarAsync(string accountId, int size) =>
        GetDisplayAsync(accountId, (path, model) => RenderAvatarAsync(path, size, model));
    internal static Task<SkinRenderer3D.SkinImage?> GetDisplaySkinAsync(string accountId) =>
        GetDisplayAsync<SkinRenderer3D.SkinImage>(accountId, LoadSkinImageAsync);

    private static async Task<T?> GetDisplayAsync<T>(string accountId, Func<string?, string, Task<T?>> load) where T : class
    {
        var target = AccountService.Capture(accountId);
        var account = AccountService.Store.FindById(accountId);
        if (target is null || account is null) return null;
        var book = WardrobeService.Read();
        var look = WardrobeService.Bound(accountId, book);
        string? path = null;
        if (look is null && !book.Migrated.ContainsKey(accountId))
        {
            try { path = WardrobeService.LegacyPath(account); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { path = null; }
        }
        if (look is not null)
        {
            path = WardrobeService.PathOf(look);
            if (!File.Exists(path)) return null;
        }
        var model = look?.Model ?? account.SkinModel;
        var image = await load(path, model);
        return AccountService.IsValid(target) && WardrobeService.Bound(accountId, WardrobeService.Read())?.Id == look?.Id ? image : null;
    }

    // ================= 渲染 =================

    /// <summary>内置默认皮肤文件名：经典用 Steve，细手臂用 Alex。</summary>
    public static string DefaultSkinFile(string model) =>
        string.Equals(model, "slim", StringComparison.OrdinalIgnoreCase) ? "Alex.png" : "Steve.png";

    /// <summary>
    /// 默认皮肤的完整路径（随程序发布的 Assets/Skins 里的 Steve / Alex）。
    /// 找不到就返回空串，调用方回退到首字母。
    /// </summary>
    public static string DefaultSkinPath(string model)
    {
        var name = DefaultSkinFile(model);

        var direct = Path.Combine(AppContext.BaseDirectory, "Assets", "Skins", name);
        if (File.Exists(direct)) return direct;

        // 开发时从 bin 往上找项目目录（dotnet run 的输出没有带上 Assets 也能用）
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 6 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir.FullName, "Assets", "Skins", name);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }

        return "";
    }

    /// <summary>账户没设置皮肤时用默认皮肤，保证头像和预览永远有东西可看。</summary>
    public static string ResolveSkin(string? skinPath, string model)
    {
        if (!string.IsNullOrEmpty(skinPath) && File.Exists(skinPath)) return skinPath!;
        return DefaultSkinPath(model);
    }

    /// <summary>把皮肤渲染成正方形头像（头 + 帽子层），size 是输出边长像素。</summary>
    public static async Task<ImageSource?> RenderAvatarAsync(string? skinPath, int size, string model = "classic")
    {
        var path = ResolveSkin(skinPath, model);
        if (path.Length == 0) return null;

        var key = $"a|{path}|{size}|{Stamp(path)}";
        if (Cache.TryGetValue(key, out var cached)) return cached;

        try
        {
            var skin = await LoadSkinAsync(path, model);
            var dst = SkinRenderer3D.RenderAvatar(skin, size);

            var image = await ToImageAsync(dst, size, size);
            if (Cache.Count >= 96) Cache.Remove(Cache.Keys.First());
            Cache[key] = image;
            return image;
        }
        catch (Exception ex)
        {
            Log.Warn("渲染头像失败：" + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 渲染全身（正面 / 背面），scale 是每个皮肤像素放大多少倍。
    /// 16×32 的皮肤 → scale 6 时输出 96×192。
    /// </summary>
    public static async Task<ImageSource?> RenderBodyAsync(string? skinPath, string model, bool back, int scale)
    {
        var path = ResolveSkin(skinPath, model);
        if (path.Length == 0) return null;

        var key = $"b|{path}|{model}|{back}|{scale}|{Stamp(path)}";
        if (Cache.TryGetValue(key, out var cached)) return cached;

        try
        {
            var skin = await LoadSkinAsync(path, model);
            var dst = SkinRenderer3D.RenderBody(skin, back, scale, out int dw, out int dh);

            var image = await ToImageAsync(dst, dw, dh);
            if (Cache.Count >= 96) Cache.Remove(Cache.Keys.First());
            Cache[key] = image;
            return image;
        }
        catch (Exception ex)
        {
            Log.Warn("渲染全身失败：" + ex.Message);
            return null;
        }
    }

    /// <summary>皮肤换了以后把缓存里跟它相关的项清掉。</summary>
    public static void Invalidate(string? skinPath)
    {
        if (string.IsNullOrEmpty(skinPath)) return;

        var dead = new List<string>();
        foreach (var key in Cache.Keys)
            if (key.Contains(skinPath!, StringComparison.OrdinalIgnoreCase))
                dead.Add(key);

        foreach (var key in dead) Cache.Remove(key);
    }

    // ================= 像素工具 =================

    private static long Stamp(string path)
    {
        try { return File.GetLastWriteTimeUtc(path).Ticks; } catch { return 0; }
    }

    /// <summary>给 3D 渲染用：读取规范化后的皮肤和实际模型。</summary>
    public static async Task<SkinRenderer3D.SkinImage?> LoadSkinImageAsync(string? skinPath, string model)
    {
        var path = ResolveSkin(skinPath, model);
        if (path.Length == 0) return null;

        try
        {
            return await LoadSkinAsync(path, model);
        }
        catch (Exception ex)
        {
            Log.Warn("读取皮肤失败：" + ex.Message);
            return null;
        }
    }

    private static async Task<SkinRenderer3D.SkinImage> LoadSkinAsync(string path, string model)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        using var stream = await file.OpenAsync(FileAccessMode.Read);

        var decoder = await BitmapDecoder.CreateAsync(stream);
        var data = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);

        return SkinRenderer3D.CreateSkinImage(
            data.DetachPixelData(), (int)decoder.PixelWidth, (int)decoder.PixelHeight, model);
    }

    private static async Task<ImageSource> ToImageAsync(byte[] premultipliedBgra, int w, int h)
    {
        using var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Premultiplied);
        using (var writer = new DataWriter())
        {
            writer.WriteBytes(premultipliedBgra);
            bitmap.CopyFromBuffer(writer.DetachBuffer());
        }

        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();
        stream.Seek(0);

        var image = new BitmapImage();
        await image.SetSourceAsync(stream);
        return image;
    }
}
