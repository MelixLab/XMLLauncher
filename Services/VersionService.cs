using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LinxLauncher.Models;

namespace LinxLauncher.Services;

public sealed class ResolvedVersion
{
    public VersionDetail Detail { get; set; } = new();
    /// <summary>最底层的原版版本号（决定 client.jar 用哪个）</summary>
    public string BaseId { get; set; } = "";
    internal IReadOnlyList<VersionDetail>? LibraryLayers { get; init; }
    internal string ClientJarPath { get; set; } = "";
    public string? ClientJar => File.Exists(ClientJarPath) ? ClientJarPath : null;
    public bool IsLoader => !string.Equals(Detail.Id, BaseId, StringComparison.OrdinalIgnoreCase);
}

public sealed class VersionService
{
    private VersionManifest? _manifest;
    private DateTime _manifestAt = DateTime.MinValue;

    // ============ 版本清单 ============
    public async Task<VersionManifest> GetManifestAsync(bool force, CancellationToken ct)
    {
        if (!force && _manifest is not null && (DateTime.Now - _manifestAt).TotalMinutes < 20)
            return _manifest;

        var cache = Path.Combine(Paths.CacheDir, "version_manifest.json");
        Directory.CreateDirectory(Paths.CacheDir);

        if (!force && File.Exists(cache) && (DateTime.Now - File.GetLastWriteTime(cache)).TotalHours < 12)
        {
            try
            {
                var cached = Json.Parse<VersionManifest>(await File.ReadAllTextAsync(cache, ct));
                if (cached?.Versions.Count > 0)
                {
                    _manifest = cached;
                    _manifestAt = DateTime.Now;
                    return cached;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException) { /* 缓存坏了就重新拉 */ }
        }

        var text = await Http.GetStringAsync(Endpoints.ManifestUrl, ct);
        var manifest = Json.Parse<VersionManifest>(text)
                       ?? throw new IOException("版本清单解析失败");

        if (manifest.Versions.Count == 0) throw new IOException("版本清单为空");

        await File.WriteAllTextAsync(cache, text, ct);
        _manifest = manifest;
        _manifestAt = DateTime.Now;
        return manifest;
    }

    // ============ 单版本 JSON ============
    public Task<VersionDetail> GetVersionJsonAsync(string id, CancellationToken ct) =>
        GetVersionJsonAsync(RootAccess.Inspect(Paths.GameDir), id, ct);

    private async Task<VersionDetail> GetVersionJsonAsync(RootRef library, string id, CancellationToken ct)
    {
        RootAccess.Segment(id);
        var local = RootAccess.Child(library, Path.Combine("versions", id, id + ".json"));
        if (File.Exists(local))
        {
            try
            {
                var cached = Json.Parse<VersionDetail>(await File.ReadAllTextAsync(local, ct));
                if (cached is not null && !string.IsNullOrEmpty(cached.Id)) return cached;
            }
            catch { }
        }

        string url;
        if (Endpoints.UseMirror)
        {
            url = $"{Endpoints.Bmcl}/version/{id}/json";
        }
        else
        {
            var manifest = await GetManifestAsync(false, ct);
            var entry = manifest.Versions.FirstOrDefault(v => v.Id == id)
                        ?? throw new IOException($"未找到版本 {id}");
            url = entry.Url;
        }

        var detail = await Http.GetJsonAsync<VersionDetail>(url, ct)
                     ?? throw new IOException($"版本 {id} 详情解析失败");
        if (string.IsNullOrEmpty(detail.Id)) detail.Id = id;
        return detail;
    }

    // ============ 继承链合并 ============
    public Task<ResolvedVersion> ResolveAsync(string id, CancellationToken ct) => ResolveAsync(RootAccess.Inspect(Paths.GameDir), id, ct);

    public Task<ResolvedVersion> ResolveAsync(InstanceTarget target, CancellationToken ct)
    {
        InstanceCatalog.ValidateCurrent(target);
        return ResolveAsync(target.LibraryRoot, target.VersionId, ct, target);
    }

    private async Task<ResolvedVersion> ResolveAsync(RootRef library, string id, CancellationToken ct, InstanceTarget? target = null)
    {
        var chain = new List<VersionDetail>();
        async Task<VersionDetail> ReadLayer(string layerId)
        {
            RootAccess.Segment(layerId);
            string relative = $"versions/{layerId}/{layerId}.json";
            string path = RootAccess.Child(library, relative);
            try
            {
                string text;
                if (File.Exists(path)) text = await File.ReadAllTextAsync(path, ct);
                else
                {
                    text = await RuntimeSources.VanillaProfileAsync(layerId, ct);
                    if (target != null)
                    {
                        using var lease = await RootAccess.AcquireAsync(Guid.NewGuid(), [target], [new(library, relative, RootScope.Tree, RootAccessMode.Write)], ct);
                        if (File.Exists(path)) text = await File.ReadAllTextAsync(path, ct);
                        else
                        {
                            using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
                            await RuntimeSources.PublishAsync(library, relative, input, ct);
                        }
                    }
                }
                var layer = Json.Parse<VersionDetail>(text);
                return !string.IsNullOrEmpty(layer?.Id) ? layer : throw new InvalidDataException("版本配置缺少 ID。");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or JsonException or HttpRequestException or OperationCanceledException)
            { throw new IOException($"无法读取 {layerId} 的版本配置。请联网重试，或恢复 {path}。{ex.Message}", ex); }
        }
        var cur = await ReadLayer(id);
        chain.Add(cur);

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { id };
        var baseId = id;
        while (!string.IsNullOrEmpty(cur.InheritsFrom))
        {
            baseId = cur.InheritsFrom;
            if (visited.Count >= 128 || !visited.Add(baseId)) throw new InvalidDataException("版本继承链循环或过长。");
            cur = await ReadLayer(baseId);
            chain.Add(cur);
        }


        string? mainClass = null, assets = null, mcArgs = null;
        AssetIndexInfo? assetIndex = null;
        JavaVersionInfo? javaVersion = null;
        Dictionary<string, DownloadInfo>? downloads = null;
        var libs = new List<Library>();
        var gameArgs = new List<JsonElement>();
        var jvmArgs = new List<JsonElement>();
        var seenLib = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 从「子」到「父」：单值字段子优先，列表字段子在前
        foreach (var d in chain)
        {
            mainClass ??= d.MainClass;
            assets ??= d.Assets;
            mcArgs ??= d.MinecraftArguments;
            assetIndex ??= d.AssetIndex;
            javaVersion ??= d.JavaVersion;
            if (d.Downloads != null)
            {
                downloads ??= new();
                foreach (var (kind, download) in d.Downloads) downloads.TryAdd(kind, download);
            }

            if (d.Libraries != null)
            {
                // Keep conditional variants in one layer. Higher-priority layers still own their coordinates.
                libs.AddRange(d.Libraries.Where(l => !seenLib.Contains(l.Name)));
                seenLib.UnionWith(d.Libraries.Select(l => l.Name));
            }

            if (d.Arguments?.Game is not null) gameArgs.AddRange(d.Arguments.Game);
            if (d.Arguments?.Jvm is not null) jvmArgs.AddRange(d.Arguments.Jvm);
        }

        var merged = new VersionDetail
        {
            Id = id,
            Type = chain[0].Type,
            MainClass = mainClass,
            Assets = assets,
            AssetIndex = assetIndex,
            JavaVersion = javaVersion,
            Downloads = downloads,
            MinecraftArguments = mcArgs,
            Libraries = libs,
            Arguments = new VersionArguments { Game = gameArgs, Jvm = jvmArgs },
            InheritsFrom = chain.Count > 1 ? chain[1].Id : null
        };

        return new ResolvedVersion { Detail = merged, BaseId = baseId, LibraryLayers = chain,
            ClientJarPath = RootAccess.Child(library, Path.Combine("versions", baseId, baseId + ".jar")) };
    }

    // ============ rules 过滤（Windows 平台） ============
    public static bool IsAllowed(List<Rule>? rules) => IsAllowed(rules, JavaService.Architecture, []);

    internal static bool IsAllowed(List<Rule>? rules, string arch, HashSet<string> features)
    {
        if (rules is not { Count: > 0 }) return true;
        bool allowed = false;
        foreach (var rule in rules)
            if (LaunchService.PlatformMatches(rule.Os?.Name, rule.Os?.Arch, rule.Os?.Version, arch) &&
                (rule.Features == null || rule.Features.All(f => features.Contains(f.Key) == f.Value)))
                allowed = string.Equals(rule.Action, "allow", StringComparison.OrdinalIgnoreCase);
        return allowed;
    }

    // ============ 扫描已安装 ============
    public List<LocalVersion> ScanInstalled()
    {
        var list = new List<LocalVersion>();
        var library = Paths.GameDir;
        var versionsDirectory = Path.Combine(library, "versions");
        try
        {
            if (!InstanceCatalog.CanUseLibrary(library) || !Directory.Exists(versionsDirectory)) return list;
            using var versionsPin = RootAccess.Pin(versionsDirectory);

            foreach (var dir in Directory.GetDirectories(versionsDirectory))
            {
                if (RootAccess.Inspect(dir).Status != RootStatus.Available) continue;
                var id = Path.GetFileName(dir);
                var json = Path.Combine(dir, id + ".json");
                if (!File.Exists(json)) continue;

                VersionDetail? d = null;
                try { using var pin = RootAccess.Pin(json); d = Json.Parse<VersionDetail>(File.ReadAllText(json)); } catch { }

                var jar = Path.Combine(dir, id + ".jar");
                var hasJar = File.Exists(jar);

                var lv = new LocalVersion
                {
                    Id = id,
                    Directory = dir,
                    Detail = d,
                    HasJar = hasJar,
                    LastWrite = File.GetLastWriteTime(json),
                    Type = d?.Type ?? "release",
                    BaseVersion = d?.InheritsFrom,
                    SizeBytes = hasJar ? new FileInfo(jar).Length : 0
                };

                lv.DisplayKind = DetectKind(id, d);

                // 完整判定：有 jar，或继承版本本身完整
                lv.IsComplete = hasJar
                                || (!string.IsNullOrEmpty(lv.BaseVersion) && IsLocalParent(library, lv.BaseVersion!));

                list.Add(lv);
            }
        }
        catch (Exception ex)
        {
            Log.Error("ScanInstalled", ex);
            return new();
        }
        try { return InstanceCatalog.Discover(library, list, SettingsService.Current).OrderByDescending(v => v.LastWrite).ToList(); }
        catch (Exception ex) when (InstanceCatalog.IsStorageError(ex)) { Log.Error("DiscoverInstalled", ex); return new(); }
    }

    private static bool IsLocalParent(string library, string parent)
    {
        try { RootAccess.Segment(parent); return File.Exists(RootAccess.Child(RootAccess.Inspect(library), Path.Combine("versions", parent, parent + ".jar"))); }
        catch (IOException) { return false; }
    }

    private static string DetectKind(string id, VersionDetail? d)
    {
        var lower = id.ToLowerInvariant();
        if (lower.StartsWith("fabric-loader")) return "Fabric";
        if (lower.StartsWith("quilt-loader")) return "Quilt";
        if (lower.StartsWith("neoforge")) return "NeoForge";
        if (lower.StartsWith("forge")) return "Forge";
        if (lower.StartsWith("optifine")) return "OptiFine";
        if (d?.MainClass?.Contains("fabric", StringComparison.OrdinalIgnoreCase) == true) return "Fabric";
        if (d?.MainClass?.Contains("forge", StringComparison.OrdinalIgnoreCase) == true) return "Forge";
        return "原版";
    }

    public LocalVersion? FindLocal(string id) => ScanInstalled().FirstOrDefault(v => v.Id == id);
}
