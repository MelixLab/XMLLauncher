using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LinxLauncher.Services;

public sealed class JavaPackage
{
    public int Major { get; init; }
    public string Name { get; init; } = "";
    public string Url { get; init; } = "";
    public string? Sha256 { get; init; }
    public long Size { get; init; }
}

public static class JavaInstaller
{
    public static async Task<JavaPackage?> FindAsync(int major, CancellationToken ct)
    {
        if (major <= 0) return null;
        var architecture = JavaService.Architecture switch { "x64" => "x64", "arm64" => "aarch64", "x86" => "x32", _ => null };
        if (architecture == null) return null;
        foreach (var image in new[] { "jre", "jdk" })
        {
            var api = $"https://api.adoptium.net/v3/assets/latest/{major}/hotspot?architecture={architecture}&image_type={image}&os=windows&vendor=eclipse";
            using var response = await Http.Client.GetAsync(api, ct).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) continue;
            response.EnsureSuccessStatusCode();
            using var metadata = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            foreach (var asset in metadata.RootElement.EnumerateArray())
            {
                if (!asset.TryGetProperty("binary", out var binary) || !binary.TryGetProperty("package", out var file)) continue;
                var name = file.GetProperty("name").GetString() ?? "";
                var url = file.GetProperty("link").GetString();
                var sha = file.GetProperty("checksum").GetString();
                var size = file.GetProperty("size").GetInt64();
                if (size <= 0 || !IsDigest(sha) || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                    !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) continue;
                return new() { Major = major, Name = name, Url = uri.AbsoluteUri, Size = size, Sha256 = sha };
            }
        }
        return null;
    }

    private static bool IsDigest(string? sha) => sha is { Length: 64 } && sha.All(Uri.IsHexDigit);

    public static async Task<JavaInfo?> EnsureAsync(int major, Action<string, double>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var existing = await Task.Run(() => JavaService.Pick(major), ct).ConfigureAwait(false);
        if (existing != null) return existing;
        var package = await FindAsync(major, ct).ConfigureAwait(false);
        if (package == null) return null;
        Directory.CreateDirectory(Paths.CacheDir);
        var archive = Path.Combine(Paths.CacheDir, $"java-{Guid.NewGuid():N}.zip");
        try
        {
            long done = 0;
            await Http.DownloadToFileAsync(package.Url, archive, n =>
            {
                var received = Interlocked.Add(ref done, n);
                progress?.Invoke($"下载 Java {major}（{GameInstaller.FormatSize(received)} / {GameInstaller.FormatSize(package.Size)}）", Math.Clamp((double)received / package.Size, 0, 1) * 0.8);
            }, ct).ConfigureAwait(false);
            progress?.Invoke("校验 Java 发行包 SHA-256", 0.81);
            var result = await InstallPackageAsync(package, archive, ct).ConfigureAwait(false);
            progress?.Invoke(result.Label, 1);
            return result;
        }
        finally { TryDelete(archive); TryDelete(archive + ".part"); }
    }

    internal static async Task<JavaInfo> InstallPackageAsync(JavaPackage package, string archive, CancellationToken ct)
    {
        if (!IsDigest(package.Sha256) || package.Major <= 0 || package.Size <= 0) throw new InvalidDataException("发行包缺少有效大小或 SHA-256。");
        await using var stream = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        if (stream.Length != package.Size || !Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)).Equals(package.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Java 包的大小或 SHA-256 与发行方不符。");
        Directory.CreateDirectory(Paths.RuntimeDir);
        var folder = $"java-{package.Major}-{package.Sha256!.ToLowerInvariant()}";
        var destination = Path.Combine(Paths.RuntimeDir, folder);
        JavaInfo? Registered()
        {
            var java = JavaService.Probe(JavaService.ReadRegistered(destination));
            return java?.Major == package.Major && java.Arch == JavaService.Architecture ? java : null;
        }
        if (Registered() is { } prior) return prior;
        var stage = Path.Combine(Paths.RuntimeDir, ".install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            stream.Position = 0;
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var name = entry.FullName.Replace('\\', '/');
                if (name.StartsWith('/') || name.Contains(':') || name.Split('/').Any(s => s is ".." or "."))
                    throw new InvalidDataException("Java 包含越界路径。");
                var path = Path.GetFullPath(Path.Combine(stage, name));
                if (!path.StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Java 包含越界路径。");
                if (name.EndsWith('/')) { Directory.CreateDirectory(path); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var input = entry.Open();
                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            }
            var home = JavaService.Homes(stage, 4).Select(JavaService.Probe).FirstOrDefault(j => j?.Major == package.Major && j.Arch == JavaService.Architecture)?.Home;
            if (home == null || !(home.Equals(stage, StringComparison.OrdinalIgnoreCase) || home.StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("解压后的 Java 主版本、架构或运行目录未通过实测。");
            await File.WriteAllTextAsync(Path.Combine(stage, "java-home.txt"), Path.GetRelativePath(stage, home), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            try { Directory.Move(stage, destination); }
            catch (IOException) when (Directory.Exists(destination) && Registered() != null) { }
            var installed = Registered() ?? throw new InvalidDataException("Java 登记后复核失败；请检查运行时目录。");
            JavaService.Detect(true);
            return installed;
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
