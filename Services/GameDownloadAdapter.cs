using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using LinxLauncher.Models;

namespace LinxLauncher.Services;

public enum GameCheckMode { Quick, Deep }
public sealed record GameInstallResult(Guid TaskId, string FinalId, Guid InstanceId, VersionDetail Detail);
public sealed record GameRepairResult(int Checked, int Repaired, List<string> Unknown, GameCheckMode Mode)
{
    public string Summary => $"{(Mode == GameCheckMode.Quick ? "快速检查（存在性与大小）" : "深度校验")} {Checked:N0} 项，补全 {Repaired:N0} 项，未核实 {Unknown.Count:N0} 项。";
}
internal sealed record GameRequest(string Game, LoaderKind Loader, string? LoaderVersion, string? InstallerUrl, GameCheckMode? Check, string? JavaHome = null, string? DisplayName = null, Guid? ReinstallId = null, bool ExplicitInstall = false);
internal sealed record GameReceipt(string FinalId, string BaseId, string BaseUrl, string BaseSha1, GameRepairResult Report,
    TaskFile[] Observed, string? ExistingVersionKey, Guid? InstalledId = null, bool PreserveLocalProfile = false);
[JsonSerializable(typeof(GameRequest))]
[JsonSerializable(typeof(GameReceipt))]
internal partial class GamePlanJson : JsonSerializerContext { }

public static partial class DownloadTasks
{
    static partial void RegisterGameAdapter() => Register("game", new GameDownloadAdapter());
    internal static bool HasPlan(Guid id) => File.Exists(Manifest(id));
    internal static bool CommitInProgress(Guid id) => HasCommitEvidence(id);
    internal static string GameRecord(Guid id) => Path.Combine(Folder(id), "game.json");
    internal static string GameStage(DownloadPlan plan)
    {
        var (host, relative) = StageLocation(plan);
        return RootAccess.Child(host, relative);
    }
    internal static string Material(string stage, int i) => Part(stage, i);
}

internal sealed class GameDownloadAdapter : IDownloadPlanBuilder
{
    internal static Guid Queue(RootRef root, InstanceTarget? target, GameRequest request, Guid? taskId = null)
    {
        RootAccess.Segment(request.Game);
        if (request.LoaderVersion != null) RootAccess.Segment(request.LoaderVersion);
        if (request.InstallerUrl != null && (!Uri.TryCreate(request.InstallerUrl, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length + uri.Query.Length + uri.Fragment.Length != 0))
            throw new InvalidDataException("安装器地址需要是可长期保存的公开 HTTPS 地址。");
        var title = request.Check != null ? $"{request.Game} · 文件检查" : request.Loader == LoaderKind.Vanilla ? request.Game : $"{request.Game} + {request.Loader} {request.LoaderVersion}";
        var id = taskId ?? Guid.NewGuid();
        bool Matches(DownloadPlan existing) => existing.Kind == "game" && existing.Root == root &&
            (Request(existing) with { JavaHome = null }) == (request with { JavaHome = null }) &&
            (request.ReinstallId == null || target != null && existing.Target is {} frozen && InstanceCatalog.SameMapping(frozen, target));
        if (request.Loader is (LoaderKind.Forge or LoaderKind.NeoForge) && !DownloadTasks.HasPlan(id))
        {
            string? home = target == null ? null : new InstanceCatalog().GetOverrides(target)?.JavaHome;
            request = request with { JavaHome = home ?? SettingsService.Current.JavaHome };
        }
        string state = JsonSerializer.Serialize(request, GamePlanJson.Default.GameRequest);
        return DownloadTasks.Enqueue(new(id, "game", title, root, target, [], "versions", state), taskId.HasValue ? Matches : null);
    }
    private static GameReceipt Receipt(Guid id) => AtomicJsonStore.Read(DownloadTasks.GameRecord(id), GamePlanJson.Default.GameReceipt) ?? throw new IOException("游戏任务收据缺失。");
    internal static string Outcome(DownloadPlan plan)
    {
        var receipt = Receipt(plan.TaskId);
        var report = receipt.Report;
        string summary = Request(plan).Check == null ? $"已登记 {receipt.FinalId}。" : report.Summary;
        if (report.Unknown.Count != 0) summary += " 未核实：" + string.Join("、", report.Unknown.Take(3)) + (report.Unknown.Count > 3 ? "等。" : "。");
        return summary;
    }
    internal static GameInstallResult Result(Guid id)
    {
        if (!DownloadTasks.Completed(id)) throw new IOException("任务还未完成登记核对。");
        var receipt = Receipt(id);
        var plan = DownloadTasks.ReadPlan(id);
        var detail = Json.Parse<VersionDetail>(File.ReadAllText(RootAccess.Child(plan.Root, Profile(receipt.FinalId)))) ?? throw new IOException("版本配置无法读回。");
        return new(id, receipt.FinalId, receipt.InstalledId ?? throw new IOException("实例尚未登记。"), detail);
    }
    internal static async Task<GameRepairResult> RepairAsync(InstanceTarget target, GameCheckMode mode, IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        var id = Queue(target.LibraryRoot, target, new(target.VersionId, LoaderKind.Vanilla, null, null, mode));
        await DownloadTasks.RunAsync(id, progress, ct);
        return Receipt(id).Report;
    }
    private static string Profile(string id) => $"versions/{RootAccess.Segment(id)}/{id}.json";
    private static string Baseline(RootRef root, string id) => Path.Combine(Paths.AppData, "game-baselines", root.RootId.ToString("N"), VerifiedTransfer.Key(id.ToUpperInvariant()) + ".json");
    private static GameRequest Request(DownloadPlan plan) => JsonSerializer.Deserialize(plan.SourceState!, GamePlanJson.Default.GameRequest) ?? throw new InvalidDataException("游戏计划缺少选择。");
    public Task ValidateAsync(DownloadPlan plan, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!InstanceCatalog.CanUseLibrary(plan.Root.FullPath)) throw new IOException("游戏库物理身份需要确认。");
        var snapshot = AtomicJsonStore.Read(DownloadTasks.GameRecord(plan.TaskId), GamePlanJson.Default.GameReceipt);
        if (snapshot != null && !DownloadTasks.CommitInProgress(plan.TaskId))
        {
            var version = RootAccess.Inspect(Path.Combine(plan.Root.FullPath, "versions", snapshot.FinalId));
            if (version.PhysicalKey != snapshot.ExistingVersionKey) throw new IOException("版本目录在确认后发生变化，请重新核对。");
        }
        return Task.CompletedTask;
    }
    public async Task<DownloadPlan> BuildAsync(DownloadPlan plan, CancellationToken ct)
    {
        var request = Request(plan);
        var root = plan.Root;
        string stage = DownloadTasks.GameStage(plan);
        var files = new List<TaskFile>();
        var observed = new List<TaskFile>();
        var seen = new Dictionary<string, TaskFile>(StringComparer.OrdinalIgnoreCase);
        var unknown = new List<string>();
        int repaired = 0;
        async Task Add(TaskFile file, string? prepared = null, bool authoritative = true, bool verifyForEnumeration = false)
        {
            string rel = file.RelativePath.Replace('\\', '/');
            file = file with { RelativePath = rel, FileId = rel };
            if (!seen.TryAdd(rel, file))
            {
                var old = seen[rel];
                if (old.Sha1 != file.Sha1 || old.Sha256 != file.Sha256 || old.Size != file.Size) throw new InvalidDataException("清单中有相互冲突的文件：" + rel);
                return;
            }
            string dest = RootAccess.Child(root, rel);
            if (!authoritative || !VerifiedTransfer.HasDigest(file)) unknown.Add(rel);
            var info = new FileInfo(dest);
            bool sizeMatches = info.Exists && (file.Size == null || info.Length == file.Size);
            bool match = sizeMatches && (request.Check == GameCheckMode.Quick && !verifyForEnumeration || await VerifiedTransfer.MatchesAsync(dest, file, ct));
            if (request.Check != null && match)
            {
                observed.Add(request.Check == GameCheckMode.Quick && !verifyForEnumeration || !authoritative ? file with { Sha1 = null, Sha256 = null, Sha512 = null } : file);
                return;
            }
            if (request.Check != null && !authoritative) return;
            if (request.Check != null) repaired++;
            string? oldHash = info.Exists ? await DownloadTasks.FingerprintAsync(dest, ct) : null;
            if (!VerifiedTransfer.HasDigest(file) && match && info.Exists) { observed.Add(file); return; }
            if (prepared != null)
            {
                string output = DownloadTasks.Material(stage, files.Count);
                CopyMaterial(prepared, output);
            }
            files.Add(file with { ExpectedOldSha256 = oldHash });
        }
        async Task<string> Obtain(TaskFile f)
        {
            string current = RootAccess.Child(root, f.RelativePath);
            string cache = Path.Combine(stage, "input-" + VerifiedTransfer.Key(f.RelativePath));
            if (VerifiedTransfer.HasDigest(f) && await VerifiedTransfer.MatchesAsync(current, f, ct)) { CopyMaterial(current, cache); return cache; }
            if (!VerifiedTransfer.HasDigest(f) || !await VerifiedTransfer.MatchesAsync(cache, f, ct))
                await Http.DownloadFileAsync(f, cache, null, ct);
            return cache;
        }
        var service = new VersionService();
        string finalId = request.Game, baseId = request.Game;
        var inherited = new List<VersionDetail>();
        var previous = AtomicJsonStore.Read(Baseline(root, finalId), GamePlanJson.Default.GameReceipt);
        if (previous?.InstalledId != plan.Target?.InstanceId) previous = null;
        if (request.Check != null)
        {
            var chain = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string current = finalId;
            while (true)
            {
                if (!chain.Add(current) || chain.Count > 128) throw new IOException("版本继承链无效。");
                string path = RootAccess.Child(root, Profile(current));
                VersionDetail? d;
                try { d = Json.Parse<VersionDetail>(await File.ReadAllTextAsync(path, ct)); }
                catch (Exception ex) when (ex is JsonException or FileNotFoundException)
                { if (previous?.BaseId != current && current != finalId) throw; d = null; }
                if (string.IsNullOrEmpty(d?.InheritsFrom)) { baseId = current; break; }
                inherited.Add(d);
                unknown.Add(Profile(current) + "（本地继承配置）");
                current = RootAccess.Segment(d.InheritsFrom);
            }
        }
        var pinPath = Path.Combine(stage, "base-reference.json");
        var pin = AtomicJsonStore.Read(pinPath, AppJsonContext.Default.VersionSummary);
        if (pin == null)
        {
            if (previous?.BaseId == baseId && previous.BaseSha1.Length == 40)
                pin = new VersionSummary { Id = baseId, Url = previous.BaseUrl, Sha1 = previous.BaseSha1 };
            else
            {
                var manifest = await service.GetManifestAsync(false, ct);
                pin = manifest.Versions.SingleOrDefault(v => v.Id == baseId) ?? throw new IOException("缺少可核对的原版清单：" + baseId);
                if (string.IsNullOrWhiteSpace(pin.Sha1))
                {
                    // Older version-list formats omit digests. Obtain the v2 list for the raw metadata hash.
                    manifest = Json.Parse<VersionManifest>(await Http.GetTextAsync("https://piston-meta.mojang.com/mc/game/version_manifest_v2.json", "version_manifest_v2.json", ct)) ?? throw new IOException("原版清单无法解析。");
                    pin = manifest.Versions.Single(v => v.Id == baseId);
                }
            }
            if (pin.Sha1?.Length != 40 || !pin.Sha1.All(Uri.IsHexDigit)) throw new IOException("原版配置缺少可信 SHA-1。");
            AtomicJsonStore.Update(pinPath, AppJsonContext.Default.VersionSummary, _ => pin);
        }
        var profile = new TaskFile(Profile(baseId), Profile(baseId), pin.Url, null, pin.Sha1);
        var profilePath = await Obtain(profile);
        var vanilla = Json.Parse<VersionDetail>(await File.ReadAllTextAsync(profilePath, ct)) ?? throw new IOException("原版配置无法解析。");
        if (vanilla.Id != baseId || vanilla.Downloads?.GetValueOrDefault("client") is not { Url: not null } client) throw new IOException("原版配置与目标不符或缺少客户端。");
        string clientRel = $"versions/{baseId}/{baseId}.jar";
        var clientFile = new TaskFile(clientRel, clientRel, client.Url, client.Size, client.Sha1);
        if (request.Check != null && (previous == null || previous.PreserveLocalProfile) && File.Exists(RootAccess.Child(root, Profile(baseId))) && !await VerifiedTransfer.MatchesAsync(RootAccess.Child(root, Profile(baseId)), profile, ct))
        {
            // Local profiles can be legacy reserializations or a distinct upstream revision.
            VersionDetail? legacy = null;
            try { legacy = Json.Parse<VersionDetail>(await File.ReadAllTextAsync(RootAccess.Child(root, Profile(baseId)), ct)); } catch (JsonException) { }
            if (legacy?.AssetIndex?.Sha1 != vanilla.AssetIndex?.Sha1 || legacy?.Downloads?.GetValueOrDefault("client")?.Sha1 != client.Sha1)
                throw new IOException("已装版本的原始修订未知。请恢复原版清单后再修复，以保留本机修订。");
            unknown.Add(Profile(baseId) + "（原文修订未知，保留本地配置）");
        }
        await Add(clientFile);
        var libs = GameInstaller.BuildLibraryItems(vanilla, baseId, root.FullPath);
        var installerLibraries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (request.Loader is LoaderKind.Fabric or LoaderKind.Quilt)
        {
            var url = request.Loader == LoaderKind.Fabric ? Endpoints.FabricProfile(baseId, request.LoaderVersion!) : Endpoints.QuiltProfile(baseId, request.LoaderVersion!);
            var local = Path.Combine(stage, "loader-profile.json");
            if (!File.Exists(local)) await Http.DownloadToFileAsync(url, local, null, ct);
            var custom = Json.Parse<VersionDetail>(await File.ReadAllTextAsync(local, ct)) ?? throw new IOException("加载器配置无法解析。");
            finalId = RootAccess.Segment(custom.Id);
            inherited.Add(custom);
            if (custom.InheritsFrom != baseId) throw new IOException("加载器声明了其他基础游戏版本。");
            await Add(new("loader", Profile(finalId), url, new FileInfo(local).Length, Sha256: await DownloadTasks.FingerprintAsync(local, ct)), local, false);
        }
        else if (request.Loader is LoaderKind.Forge or LoaderKind.NeoForge)
        {
            var forge = await LoaderService.PrepareForgeAsync(stage, request.Loader, baseId, request.LoaderVersion!, request.InstallerUrl, profilePath, await Obtain(clientFile), ct, request.JavaHome);
            finalId = forge.Id;
            var pinnedLibraries = libs.Where(lib => !string.IsNullOrWhiteSpace(lib.Sha1))
                .Select(lib => Path.GetRelativePath(root.FullPath, lib.Dest)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string path in forge.Files)
            {
                var rel = Path.GetRelativePath(forge.Root, path);
                if (pinnedLibraries.Contains(rel))
                {
                    installerLibraries.Add(rel, path);
                    continue;
                }
                await Add(new(rel, rel, null, new FileInfo(path).Length, Sha256: await DownloadTasks.FingerprintAsync(path, ct)), path, false);
            }
        }
        else if (request.Loader != LoaderKind.Vanilla) throw new IOException("当前加载器没有安装计划。");
        foreach (var layer in inherited.AsEnumerable().Reverse())
            libs.InsertRange(0, GameInstaller.BuildLibraryItems(layer, finalId, root.FullPath));
        foreach (var lib in libs)
        {
            string rel = Path.GetRelativePath(root.FullPath, lib.Dest);
            var f = new TaskFile(rel, rel, lib.Url, lib.Size > 0 ? lib.Size : null, lib.Sha1);
            bool trusted = !string.IsNullOrWhiteSpace(lib.Sha1) && (inherited.Count == 0 || vanilla.Libraries?.Any(l => l.Downloads?.Artifact?.Sha1 == lib.Sha1 || l.Downloads?.Classifiers?.Values.Any(c => c.Sha1 == lib.Sha1) == true) == true);
            installerLibraries.TryGetValue(rel, out var generated);
            // Keep the installer copy read-only through validation, staging and native extraction.
            using var held = generated == null ? null : File.OpenRead(generated);
            if (generated != null && !await VerifiedTransfer.MatchesAsync(generated, f, ct))
            {
                string fileId = rel.Replace('\\', '/');
                var error = new InvalidDataException("安装器产物的大小或 SHA-1 与原版清单不符：" + fileId);
                throw new DownloadFileException(fileId, null, error.Message, error);
            }
            await Add(f, generated, authoritative: trusted);
            if (lib.ExtractTo == null || (request.Check != null && !trusted)) continue;
            string bundle = generated ?? await Obtain(f);
            using var zip = ZipFile.OpenRead(bundle);
            foreach (var e in zip.Entries.Where(e => NativeExtractor.Include(e, lib.ExcludeFromExtract)))
            {
                var name = RootAccess.Segment(e.Name);
                var native = $"versions/{finalId}/natives/{name}";
                var tmp = Path.Combine(stage, "native-" + VerifiedTransfer.Key(rel + "/" + e.FullName));
                using (var input = e.Open()) using (var output = File.Create(tmp)) await input.CopyToAsync(output, ct);
                await Add(new(native, native, null, e.Length, Sha256: await DownloadTasks.FingerprintAsync(tmp, ct)), tmp, trusted);
            }
        }
        if (vanilla.AssetIndex is { Url: not null } index)
        {
            string indexId = RootAccess.Segment(index.Id ?? vanilla.Assets ?? "legacy");
            string indexRel = $"assets/indexes/{indexId}.json";
            var indexFile = new TaskFile(indexRel, indexRel, index.Url, index.Size > 0 ? index.Size : null, index.Sha1);
            if (index.Sha1 == null) throw new IOException("资源索引缺少可信摘要。");
            var local = await Obtain(indexFile);
            await Add(indexFile, local, verifyForEnumeration: true);
            using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(local, ct));
            var objects = doc.RootElement.GetProperty("objects");
            bool virtualLayout = doc.RootElement.TryGetProperty("virtual", out var v) && v.GetBoolean();
            bool mapped = doc.RootElement.TryGetProperty("map_to_resources", out var m) && m.GetBoolean();
            foreach (var item in objects.EnumerateObject())
            {
                string hash = item.Value.GetProperty("hash").GetString()!;
                if (hash?.Length != 40 || !hash.All(Uri.IsHexDigit)) throw new IOException("资源索引包含无效摘要。");
                long size = item.Value.GetProperty("size").GetInt64();
                string url = $"https://resources.download.minecraft.net/{hash[..2]}/{hash}";
                var resource = new TaskFile(hash, $"assets/objects/{hash[..2]}/{hash}", url, size, hash);
                await Add(resource);
                if (virtualLayout) await Add(resource with { RelativePath = $"assets/virtual/{indexId}/{item.Name}" });
                if (mapped) await Add(resource with { RelativePath = $"resources/{item.Name}" });
            }
        }
        else unknown.Add("此版本未声明资源索引");
        if (vanilla.Logging?.Client?.File is { Id: not null, Url: not null } log)
            await Add(new(log.Id, "assets/log_configs/" + RootAccess.Segment(log.Id), log.Url, log.Size, log.Sha1));
        bool preserveLocal = unknown.Any(u => u.StartsWith(Profile(baseId) + "（", StringComparison.Ordinal));
        if (!preserveLocal)
            await Add(profile with { Size = new FileInfo(profilePath).Length }, profilePath, verifyForEnumeration: true);
        var report = new GameRepairResult(seen.Count, repaired, unknown, request.Check ?? GameCheckMode.Deep);
        var key = RootAccess.Inspect(Path.Combine(root.FullPath, "versions", finalId)).PhysicalKey;
        if (request.ReinstallId is {} reinstall && (plan.Target?.InstanceId != reinstall || plan.Target.VersionId != finalId || plan.Target.VersionRoot.PhysicalKey != key))
            throw new IOException("安装器的实际版本目录与确认重装的实例不符。");
        if (request.ExplicitInstall && request.ReinstallId == null && key != null)
            throw new IOException("实际版本目录已存在，请选择该实例并确认重装。");
        AtomicJsonStore.Update(DownloadTasks.GameRecord(plan.TaskId), GamePlanJson.Default.GameReceipt,
            _ => new(finalId, baseId, pin.Url, pin.Sha1!, report, observed.ToArray(), key, PreserveLocalProfile: preserveLocal));
        return plan with { Files = files.ToArray() };
    }
    private static void CopyMaterial(string source, string dest)
    {
        string temp = dest + ".copy";
        using (var input = File.OpenRead(source)) using (var output = File.Create(temp)) { input.CopyTo(output); output.Flush(true); }
        File.Move(temp, dest, true);
    }
    public async Task CompleteAsync(DownloadPlan plan, CancellationToken ct)
    {
        var r = Receipt(plan.TaskId);
        foreach (var f in r.Observed)
            if (!await VerifiedTransfer.MatchesAsync(RootAccess.Child(plan.Root, f.RelativePath), f, ct)) throw new IOException("检查后文件发生变化：" + f.RelativePath);
        var dir = Path.Combine(plan.Root.FullPath, "versions", r.FinalId);
        if (r.ExistingVersionKey != null && RootAccess.Inspect(dir).PhysicalKey != r.ExistingVersionKey) throw new IOException("版本目录已被替换。");
        var detail = Json.Parse<VersionDetail>(await File.ReadAllTextAsync(RootAccess.Child(plan.Root, Profile(r.FinalId)), ct)) ?? throw new IOException("生成的版本配置无法读回。");
        if (detail.Id != r.FinalId) throw new IOException("生成的版本 ID 与安装结果不符。");
        InstanceCatalog.Discover(plan.Root.FullPath, [new LocalVersion { Id = r.FinalId, Directory = dir, Detail = detail, BaseVersion = detail.InheritsFrom,
            DisplayKind = Request(plan).Loader.ToString() }], SettingsService.Current);
        var instance = new InstanceCatalog().FindInstalled(plan.Root.FullPath, r.FinalId) ?? throw new IOException("文件已发布，正在等待实例登记。");
        var request = Request(plan);
        if (request.ReinstallId is Guid expected && instance.InstanceId != expected) throw new IOException("重装后的实例登记与原身份不符。");
        if (request.DisplayName is { } name && instance.DisplayName != name)
        {
            var catalog = new InstanceCatalog();
            catalog.RenameDisplay(instance.InstanceId, name);
            instance = catalog.Capture(instance.InstanceId);
            if (instance.DisplayName != name) throw new IOException("实例显示名称尚未读回。");
        }
        var complete = r with { InstalledId = instance.InstanceId };
        AtomicJsonStore.Update(DownloadTasks.GameRecord(plan.TaskId), GamePlanJson.Default.GameReceipt, _ => complete);
        AtomicJsonStore.Update(Baseline(plan.Root, r.FinalId), GamePlanJson.Default.GameReceipt, _ => complete);
    }
}
