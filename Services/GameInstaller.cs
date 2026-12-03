using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LinxLauncher.Models;

namespace LinxLauncher.Services;

public sealed class InstallProgress
{
    public string Stage { get; set; } = "准备";
    public string CurrentFile { get; set; } = "";
    public long DoneBytes { get; set; }
    public long TotalBytes { get; set; }
    public int DoneFiles { get; set; }
    public int TotalFiles { get; set; }
    public bool Indeterminate { get; set; }
    public string? Message { get; set; }

    public double Fraction => TotalBytes > 0 ? Math.Clamp((double)DoneBytes / TotalBytes, 0, 1) : 0;
}

/// <summary>把版本装进磁盘：版本 JSON、client.jar、依赖库、资源文件、natives。</summary>
public sealed class GameInstaller
{
    private readonly VersionService _versions = new();

    public VersionService Versions => _versions;

    public async Task<VersionDetail> InstallVanillaAsync(string id, IProgress<InstallProgress>? progress, CancellationToken ct, bool verify = false)
    {
        var result = await InstallAsync(RootAccess.Inspect(Paths.GameDir), id, LoaderKind.Vanilla, null, null, progress, ct);
        return result.Detail;
    }

    public async Task<GameInstallResult> InstallAsync(RootRef library, string game, LoaderKind loader, string? loaderVersion,
        string? installerUrl, IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        var request = new GameRequest(game, loader, loaderVersion, installerUrl, null);
        var id = GameDownloadAdapter.Queue(library, new InstanceCatalog().FindInstalled(library.FullPath, game), request);
        await DownloadTasks.RunAsync(id, progress, ct);
        return GameDownloadAdapter.Result(id);
    }

    public async Task<GameInstallResult> InstallAsync(RootRef library, string game, LoaderKind loader, string? loaderVersion,
        string? installerUrl, IProgress<InstallProgress>? progress, CancellationToken ct, Guid taskId, string? displayName, InstanceTarget? reinstallTarget)
    {
        if (taskId == Guid.Empty) throw new ArgumentException("需要固定的安装任务 ID。", nameof(taskId));
        if (reinstallTarget != null && reinstallTarget.LibraryRoot != library) throw new IOException("所选重装实例属于其他游戏库。");
        string? name = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim();
        var request = new GameRequest(game, loader, loaderVersion, installerUrl, null, DisplayName: name,
            ReinstallId: reinstallTarget?.InstanceId, ExplicitInstall: true);
        GameDownloadAdapter.Queue(library, reinstallTarget, request, taskId);
        if (!DownloadTasks.Completed(taskId)) await DownloadTasks.RunAsync(taskId, progress, ct);
        return GetInstallResult(taskId);
    }

    public Guid EnqueueInstall(Guid taskId, RootRef library, string game, LoaderKind loader, string? loaderVersion, string? installerUrl) =>
        GameDownloadAdapter.Queue(library, new InstanceCatalog().FindInstalled(library.FullPath, game), new(game, loader, loaderVersion, installerUrl, null), taskId);

    public GameInstallResult GetInstallResult(Guid taskId) => GameDownloadAdapter.Result(taskId);

    public Task<GameRepairResult> RepairAsync(InstanceTarget target, GameCheckMode mode, IProgress<InstallProgress>? progress, CancellationToken ct) =>
        GameDownloadAdapter.RepairAsync(target, mode, progress, ct);

    public async Task<int> RepairAsync(string versionId, IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        var target = new InstanceCatalog().FindInstalled(Paths.GameDir, versionId) ?? throw new IOException("实例需要重新定位。");
        var result = await RepairAsync(target, GameCheckMode.Deep, progress, ct);
        if (result.Unknown.Count != 0) throw new IOException(result.Summary);
        return result.Repaired;
    }

    public static List<DownloadItem> BuildLibraryItems(VersionDetail detail, string versionId)
    {
        return BuildLibraryItems(detail, versionId, Paths.GameDir);
    }

    internal static List<DownloadItem> BuildLibraryItems(VersionDetail detail, string versionId, string libraryRoot)
    {
        var nativeDirectory = Path.Combine(libraryRoot, "versions", RootAccess.Segment(versionId), "natives");
        return LibraryFiles(detail, JavaService.Architecture, []).Select(file => new DownloadItem
        {
            Url = file.Url ?? "", Dest = Path.Combine(libraryRoot, "libraries", file.Path),
            Size = file.Info?.Size ?? 0, Sha1 = file.Info?.Sha1, Label = Path.GetFileName(file.Path),
            Stage = file.Native ? "本地库" : "依赖库", ExtractTo = file.Native ? nativeDirectory : null,
            ExcludeFromExtract = file.Excludes
        }).ToList();
    }

    internal sealed record LibraryFile(string Path, string CoordinatePath, DownloadInfo? Info, string? Url,
        bool Classpath, bool Native, List<string>? Excludes);

    internal static IEnumerable<LibraryFile> LibraryFiles(VersionDetail detail, string arch, HashSet<string> features)
    {
        foreach (var lib in detail.Libraries ?? [])
        {
            if (!VersionService.IsAllowed(lib.Rules, arch, features)) continue;

            LibraryFile FileFor(string coordinate, DownloadInfo? info, bool classpath, bool native)
            {
                string maven = MavenToPath(coordinate);
                string path = (info?.Path ?? maven).Replace('\\', '/');
                RootAccess.ValidateSegments(path);
                var url = info?.Url ?? (lib.Url ?? "https://libraries.minecraft.net").TrimEnd('/') + "/" + path;
                return new(path, maven, info, url, classpath, native, lib.Extract?.Exclude);
            }

            if (lib.Natives?.TryGetValue("windows", out var classifier) == true)
            {
                string key = classifier.Replace("${arch}", arch == "x86" ? "32" : "64");
                int extension = lib.Name.IndexOf('@');
                string nativeName = lib.Name.Insert(extension < 0 ? lib.Name.Length : extension, ":" + key);
                yield return FileFor(nativeName, lib.Downloads?.Classifiers?.GetValueOrDefault(key), false, true);
            }
            if (lib.Downloads?.Artifact == null && (lib.Natives?.Count > 0 || lib.Downloads?.Classifiers?.Count > 0)) continue;
            string? native = lib.Name.Split('@')[0].Split(':').ElementAtOrDefault(3);
            bool windowsNative = native?.StartsWith("natives-windows", StringComparison.OrdinalIgnoreCase) == true;
            if (windowsNative && (native!.ToLowerInvariant() switch
                { "natives-windows-arm64" => "arm64", "natives-windows-x86" => "x86", _ => "x64" }) != arch) continue;
            yield return FileFor(lib.Name, lib.Downloads?.Artifact, true, windowsNative);
        }
    }

    /// <summary>group:artifact:version[:classifier][@extension] → Maven 仓库相对路径。</summary>
    public static string MavenToPath(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var split = name.Split('@');
        var parts = split[0].Split(':');
        if (split.Length > 2 || parts.Length is < 3 or > 4 || parts.Concat(split.Skip(1)).Any(p =>
            string.IsNullOrWhiteSpace(p) || p.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+')))) return "";
        var classifier = parts.Length == 4 ? "-" + parts[3] : "";
        return $"{parts[0].Replace('.', '/')}/{parts[1]}/{parts[2]}/{parts[1]}-{parts[2]}{classifier}.{split.ElementAtOrDefault(1) ?? "jar"}";
    }

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{v:0} {units[u]}" : $"{v:0.0} {units[u]}";
    }
}
