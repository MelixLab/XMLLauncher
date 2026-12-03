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
public static partial class ModpackService
{
    public sealed record PackFile(string Path, long Size, string Sha512, string Sha1, string[] Urls, bool Optional);
    public sealed record Pack(string Name, string Version, string Minecraft, LoaderKind Loader,
        string LoaderVersion, IReadOnlyList<PackFile> Files);
    private const long MaxFile = 2L * 1024 * 1024 * 1024;
    private const long MaxTotal = 20L * 1024 * 1024 * 1024;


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
            if (!ValidHash(sha512, 128) || !ValidHash(sha1, 40)) throw new IOException("文件缺少有效校验值：" + path);
            var urls = file.GetProperty("downloads").EnumerateArray().Select(u => u.GetString() ?? "").ToArray();
            urls = urls.Where(PublicPackUrl).Distinct().ToArray();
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
        var preview = await PreviewAsync(archivePath, null, null, ct);
        await CacheArchive(archivePath, preview.ArchiveHash, ct);
        var selected = preview.Rows.Select(r => Choose(r, includeOptional, false)).ToArray();
        var intent = Prepare(preview, instanceName, selected, null);
        await ExecuteAsync(intent, progress, ct);
        return intent.Name;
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
        RootAccess.ValidateSegments(relative);
        var parts = relative.Replace('\\', '/').Split('/');
        foreach (var part in parts) ValidateSegment(part);
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(fullRoot, Path.Combine(parts)));
        if (!path.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) throw new IOException("整合包包含非法路径。");
        return path;
    }
}