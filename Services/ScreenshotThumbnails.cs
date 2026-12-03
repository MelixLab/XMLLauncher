using System.Buffers.Binary;
using Windows.Graphics.Imaging;

namespace LinxLauncher.Services;

internal static class ScreenshotThumbnails
{
    private static readonly SemaphoreSlim Workers = new(3);
    private static string Cache => Path.Combine(Paths.CacheDir, "screenshot-thumbs-v1");
    private static int _writes;
    internal static (int Width, int Height) Size(Stream file)
    {
        if (file.Length > 256L * 1024 * 1024)
            throw new InvalidDataException("原图超出预览大小限制，可导出原件。");
        if (file.Length < 45)
            throw new InvalidDataException("原图仍在写入或 PNG 不完整。");
        Span<byte> header = stackalloc byte[24];
        file.Position = 0;
        file.ReadExactly(header);
        if (!header[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) || BinaryPrimitives.ReadInt32BigEndian(header[8..12]) != 13 || !header[12..16].SequenceEqual("IHDR"u8))
            throw new InvalidDataException("PNG 文件头无效。");
        int w = BinaryPrimitives.ReadInt32BigEndian(header[16..20]), h = BinaryPrimitives.ReadInt32BigEndian(header[20..]);
        if (w is < 1 or > 32768 || h is < 1 or > 32768 || (long)w * h > 100_000_000)
            throw new InvalidDataException("图片尺寸超出预览范围，可导出原件。");
        file.Position = file.Length - 12;
        file.ReadExactly(header[..12]);
        if (!header[..12].SequenceEqual(new byte[] { 0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130 }))
            throw new InvalidDataException("原图仍在写入或 PNG 不完整。");
        file.Position = 0;
        return (w, h);
    }

    internal static async Task<string> GetAsync(ScreenshotRoot root, ScreenshotEntry entry, CancellationToken ct, bool rebuild = false)
    {
        await Workers.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var file = ScreenshotFiles.Open(root.GameRoot, entry);
            var (width, height) = Size(file);
            string key = WorldRestoreService.Hash($"{entry.FileKey}/{entry.ModifiedUtcTicks}/{entry.Bytes}/{entry.ChangeTime}");
            string target = Path.Combine(Cache, key + ".png");
            WorldArchive.CheckPath(target);
            if (!rebuild && File.Exists(target))
            {
                try
                {
                    using var cached = File.OpenRead(target);
                    var size = Size(cached);
                    if (Math.Max(size.Width, size.Height) <= 240) return target;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException) { }
            }
            Directory.CreateDirectory(Cache);
            string temp = Path.Combine(Cache, Guid.NewGuid().ToString("N") + ".partial");
            try
            {
                using var source = file.AsRandomAccessStream();
                var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.PngDecoderId, source).AsTask(ct).ConfigureAwait(false);
                if (decoder.PixelWidth != width || decoder.PixelHeight != height) throw new InvalidDataException("PNG 尺寸已改变。");
                double scale = Math.Min(1, 240.0 / Math.Max(width, height));
                uint w = (uint)Math.Max(1, Math.Round(width * scale)), h = (uint)Math.Max(1, Math.Round(height * scale));
                var transform = new BitmapTransform { ScaledWidth = w, ScaledHeight = h, InterpolationMode = BitmapInterpolationMode.Fant };
                var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, transform,
                    ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(ct).ConfigureAwait(false);
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                using (var image = output.AsRandomAccessStream())
                {
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, image).AsTask(ct).ConfigureAwait(false);
                    encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, w, h, 96, 96, pixels.DetachPixelData());
                    await encoder.FlushAsync().AsTask(ct).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                try { File.Move(temp, target, overwrite: true); }
                catch (IOException) when (File.Exists(target)) { /* Another reader can already hold the cached copy. */ }
                if (Interlocked.Increment(ref _writes) % 32 == 1) Trim();
                return target;
            }
            finally { File.Delete(temp); }
        }
        finally { Workers.Release(); }
    }

    private static void Trim()
    {
        long bytes = 0;
        foreach (var item in new DirectoryInfo(Cache).EnumerateFiles("*.png").OrderByDescending(f => f.LastWriteTimeUtc))
        {
            if (item.Name.Length != 68 || !item.Name[..64].All(Uri.IsHexDigit))
                continue;
            try
            {
                bytes += item.Length;
                if (bytes > 64L * 1024 * 1024)
                    item.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
