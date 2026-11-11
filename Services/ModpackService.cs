using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LinxLauncher.Models;

namespace LinxLauncher.Services;

/// <summary>Modrinth 客户端整合包：先在临时目录准备，成功后才发布独立实例。</summary>
public static class ModpackService
{
    public sealed record PackFile(string Path, long Size, string Sha512, string Sha1, string[] Urls, bool Optional);
    public sealed record Pack(string Name, string Version, string Minecraft, LoaderKind Loader,
        string LoaderVersion, IReadOnlyList<PackFile> Files);
    private const long MaxFile = 2L * 1024 * 1024 * 1024;
    private const long MaxTotal = 20L * 1024 * 1024 * 1024;
    private static readonly SemaphoreSlim ImportGate = new(1, 1);

    public static Pack Inspect(string archivePath)
    {
        using var zip = ZipFile.OpenRead(archivePath);
        var index = zip.GetEntry("modrinth.index.json");
        if (index is null)
            throw new IOException(zip.GetEntry("manifest.json") is not null
                ? "这是 CurseForge 整合包，当前请先使用其他启动器安装，再通过设置中的目录迁移导入。"
                : "未找到 modrinth.index.json，请选择 Modrinth .mrpack 整合包。");
        if (index.Length > 8 * 1024 * 1024) throw new IOException("整合包清单过大。");
        using var stream = index.Open();
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;
        if (root.GetProperty("formatVersion").GetInt32() != 1 || root.GetProperty("game").GetString() != "minecraft")
            throw new IOException("不支持的整合包格式或游戏。");
        var deps = root.GetProperty("dependencies");
        var minecraft = deps.GetProperty("minecraft").GetString() ?? "";
        ValidateSegment(minecraft);
        var loader = LoaderKind.Vanilla;
        var loaderVersion = "";
        foreach (var dep in deps.EnumerateObject())
        {
            if (dep.Name == "minecraft") continue;
            var kind = dep.Name switch
            {
                "fabric-loader" => LoaderKind.Fabric,
                "quilt-loader" => LoaderKind.Quilt,
                "forge" => LoaderKind.Forge,
                "neoforge" => LoaderKind.NeoForge,
                _ => throw new IOException("不支持的整合包依赖：" + dep.Name)
            };
            if (loader != LoaderKind.Vanilla) throw new IOException("整合包含有多个模组加载器。");
            loader = kind;
            loaderVersion = dep.Value.GetString() ?? "";
            ValidateSegment(loaderVersion);
        }
        var files = new List<PackFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var file in root.GetProperty("files").EnumerateArray())
        {
            if (file.TryGetProperty("env", out var env) && env.TryGetProperty("client", out var client)
                && client.GetString() == "unsupported") continue;
            var path = file.GetProperty("path").GetString() ?? "";
            SafePath(Path.GetTempPath(), path);
            if (!seen.Add(path.Replace('\\', '/'))) throw new IOException("清单有重复文件：" + path);
            var size = file.GetProperty("fileSize").GetInt64();
            if (size < 0 || size > MaxFile || (total += size) > MaxTotal) throw new IOException("整合包文件超出大小限制。");
            var hashes = file.GetProperty("hashes");
            var sha512 = hashes.TryGetProperty("sha512", out var h512) ? h512.GetString() ?? "" : "";
            var sha1 = hashes.TryGetProperty("sha1", out var h1) ? h1.GetString() ?? "" : "";
            if (!ValidHash(sha512, 128) && !ValidHash(sha1, 40)) throw new IOException("文件缺少有效校验值：" + path);
            var urls = file.GetProperty("downloads").EnumerateArray().Select(u => u.GetString() ?? "").ToArray();
            if (urls.Length == 0 || urls.Any(u => !Uri.TryCreate(u, UriKind.Absolute, out var uri) || uri.Scheme != "https"))
                throw new IOException("文件下载地址必须使用 HTTPS：" + path);
            var optional = file.TryGetProperty("env", out env) && env.TryGetProperty("client", out client)
                && client.GetString() == "optional";
            files.Add(new PackFile(path, size, sha512, sha1, urls, optional));
        }
        if (files.Count > 20000) throw new IOException("整合包文件数量过多。");
        // 在开始联网前验证覆盖目录，防止路径穿越、NTFS 数据流和解压炸弹。
        long expanded = total;
        foreach (var entry in zip.Entries)
        {
            var relative = OverridePath(entry.FullName);
            if (relative is null || entry.FullName.EndsWith('/')) continue;
            SafePath(Path.GetTempPath(), relative);
            if (entry.Length > MaxFile || (expanded += entry.Length) > MaxTotal) throw new IOException("整合包解压体积过大。");
        }
        return new Pack(root.GetProperty("name").GetString() ?? "整合包",
            root.GetProperty("versionId").GetString() ?? "", minecraft, loader, loaderVersion, files);
    }

    public static async Task<string> ImportAsync(string archivePath, string instanceName, bool includeOptional,
        IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        ValidateSegment(instanceName);
        await ImportGate.WaitAsync(ct);
        var staging = Path.Combine(Paths.CacheDir, "modpack-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pack = Inspect(archivePath);
            var dest = Paths.VersionDir(instanceName);
            if (Directory.Exists(dest) || File.Exists(dest)) throw new IOException("已存在同名实例，请换一个名称。");
            Directory.CreateDirectory(staging);
            var files = pack.Files.Where(f => includeOptional || !f.Optional).ToList();
            int count = 0;
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new InstallProgress { Stage = "整合包文件", Indeterminate = true,
                    Message = $"{++count}/{files.Count} · {file.Path}" });
                var target = SafePath(staging, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                Exception? last = null;
                foreach (var url in file.Urls)
                {
                    try
                    {
                        long received = 0;
                        await Http.DownloadToFileAsync(url, target, bytes =>
                        {
                            received += bytes;
                            if (received > MaxFile) throw new IOException("下载文件超出大小限制。");
                            progress?.Report(new InstallProgress { Stage = "整合包文件", Indeterminate = true,
                                Message = $"{count}/{files.Count} · {file.Path} · {received / 1048576d:0.0} MB" });
                        }, ct);
                        if (new FileInfo(target).Length != file.Size) throw new IOException("文件大小不符。");
                        using var stream = File.OpenRead(target);
                        var hash = ValidHash(file.Sha512, 128)
                            ? Convert.ToHexString(await SHA512.HashDataAsync(stream, ct))
                            : Convert.ToHexString(await SHA1.HashDataAsync(stream, ct));
                        var expected = ValidHash(file.Sha512, 128) ? file.Sha512 : file.Sha1;
                        if (!hash.Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new IOException("文件校验失败。");
                        last = null;
                        break;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { last = ex; if (File.Exists(target)) File.Delete(target); }
                }
                if (last is not null) throw new IOException("下载失败：" + file.Path, last);
            }
            using (var zip = ZipFile.OpenRead(archivePath))
            {
                // 客户端覆盖文件优先于通用覆盖文件。
                foreach (var prefix in new[] { "overrides/", "client-overrides/" })
                    foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith(prefix, StringComparison.Ordinal)))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (entry.FullName.EndsWith('/')) continue;
                        var target = SafePath(staging, entry.FullName[prefix.Length..]);
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        using var src = entry.Open();
                        using var dst = File.Create(target);
                        await src.CopyToAsync(dst, ct);
                    }
            }
            await AppState.Installer.InstallVanillaAsync(pack.Minecraft, progress, ct);
            var parent = pack.Minecraft;
            if (pack.Loader is LoaderKind.Fabric or LoaderKind.Quilt)
                parent = await AppState.Loaders.InstallFabricLikeAsync(pack.Loader, pack.Minecraft, pack.LoaderVersion, progress, ct);
            else if (pack.Loader is LoaderKind.Forge or LoaderKind.NeoForge)
                parent = await AppState.Loaders.InstallForgeLikeAsync(pack.Loader, pack.Minecraft, pack.LoaderVersion, null, progress, ct);
            // 复制加载器配置，保持对原版的直接继承，兼容已有的完整性检测。
            var profile = pack.Loader == LoaderKind.Vanilla
                ? new JsonObject { ["inheritsFrom"] = parent, ["type"] = "release" }
                : JsonNode.Parse(await File.ReadAllTextAsync(Paths.VersionJson(parent), ct))!.AsObject();
            profile["id"] = instanceName;
            await File.WriteAllTextAsync(Path.Combine(staging, instanceName + ".json"), profile.ToJsonString(), ct);
            ct.ThrowIfCancellationRequested();
            Directory.Move(staging, dest);
            return instanceName;
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
            catch (Exception ex) { Log.Warn("清理整合包临时目录失败：" + ex.Message); }
            ImportGate.Release();
        }
    }

    private static string? OverridePath(string path) => path.StartsWith("overrides/", StringComparison.Ordinal)
        ? path[10..] : path.StartsWith("client-overrides/", StringComparison.Ordinal) ? path[17..] : null;

    private static bool ValidHash(string value, int length) => value.Length == length && value.All(Uri.IsHexDigit);

    public static void ValidateSegment(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name is "." or ".."
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.') || name.EndsWith(' ')
            || IsDeviceName(name)) throw new IOException("名称无效，请使用普通文件名，不能包含路径或特殊字符。");
    }

    private static bool IsDeviceName(string name)
    {
        var stem = name.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" ||
            (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && stem[3] is >= '0' and <= '9');
    }

    internal static string SafePath(string root, string relative)
    {
        var parts = relative.Replace('\\', '/').Split('/');
        foreach (var part in parts) ValidateSegment(part);
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(fullRoot, Path.Combine(parts)));
        if (!path.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) throw new IOException("整合包包含非法路径。");
        return path;
    }
}