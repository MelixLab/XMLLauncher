using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LinxLauncher.Models;

namespace LinxLauncher.Services;

internal sealed record PackMember(string Path, string Hash, long Size, string? Sha1, string[] Urls, string? Entry, bool Optional);
internal sealed record PackRow(
    string Path, string? Old, string? Disk, string? Disk256, PackMember? Incoming, bool Optional,
    string Action, string Reason, bool WasSkipped = false, bool KeptLocal = false,
    string? ManagedHash = null);
internal sealed record PackFileDecision(string? Published, string? Installed, string Choice, string? ManagedHash = null);
internal sealed record PackBaseline(
    Guid Task, Guid Instance, string Name, string Version, string Game, LoaderKind Loader,
    string LoaderVersion, string? Project, Dictionary<string, string> Files,
    HashSet<string>? SkippedOptional = null, HashSet<string>? KeptLocal = null,
    Dictionary<string, PackFileDecision>? Decisions = null);
internal sealed record PackPreview(
    string Archive, string ArchiveHash, ModpackService.Pack Pack, InstanceTarget? Update, RootRef Library,
    PackBaseline? Old, PackRow[] Rows, string? Project);
internal sealed record PackIntent(
    Guid Id, Guid GameTask, Guid Instance, string Name, string ArchiveHash, string Game,
    LoaderKind Loader, string LoaderVersion, string PackName, string Version, string? Project,
    RootRef Library, InstanceTarget? Update, Guid? OldTask, PackRow[] Rows);
public static partial class ModpackService
{
    internal static bool PublicPackUrl(string url) => ResourceLibrary.PublicUrl(url) != null &&
        new Uri(url).IdnHost.ToLowerInvariant() is "cdn.modrinth.com" or "github.com" or "raw.githubusercontent.com" or "gitlab.com";
    private static string Archive(string hash) => Path.Combine(ResourceLibrary.Store, "packs", "archives", HashKey(hash) + ".mrpack");
    private static string HashKey(string hash) => hash.Length == 64 && hash.All(Uri.IsHexDigit) ? hash : throw new InvalidDataException("包摘要无效。");
    internal static string IntentPath(Guid id) => Path.Combine(ResourceLibrary.Store, "packs", "intents", id.ToString("N") + ".json");
    internal static string BaselinePath(Guid id) => Path.Combine(ResourceLibrary.Store, "packs", "baselines", id.ToString("N") + ".json");
    internal static PackBaseline? Baseline(Guid id) => AtomicJsonStore.Read(BaselinePath(id), ResourceJson.Default.PackBaseline);
    internal static string Classify(string? old, string? disk, string? incoming, bool protect)
    {
        if (protect)
            return "protect";
        if (disk == incoming)
            return "same";
        if (old == disk)
            return incoming == null ? "remove" : "replace";
        if (incoming == old)
            return "keep";
        return "conflict";
    }

    internal static PackRow Choose(PackRow row, bool includeOptional, bool takePublished)
    {
        if (row.Action == "protect")
            return row;
        if (row.Optional && !includeOptional)
            return row with
            {
                Action = "skip"
            };
        if (row.Action is "conflict" or "keep" || row.KeptLocal && row.Disk != row.Incoming?.Hash)
        {
            if (!takePublished)
                return row with
                {
                    Action = "keep",
                    KeptLocal = true
                };
            return row with
            {
                Action = row.Incoming == null ? "remove" : "replace",
                KeptLocal = false
            };
        }

        return row;
    }

    internal static PackBaseline NextBaseline(PackIntent intent, Guid instance)
    {
        var managed = new Dictionary<string, string>();
        var skipped = new HashSet<string>();
        var kept = new HashSet<string>();
        var decisions = new Dictionary<string, PackFileDecision>();
        foreach (var row in intent.Rows)
        {
            var key = row.Path.ToUpperInvariant();
            if (row.Action == "protect")
                continue;
            string? installed = row.Action switch
            {
                "replace" => row.Incoming?.Hash,
                "remove" => null,
                _ => row.Disk
            };
            // Files tracks ownership; Decisions separately records the release and the actual bytes.
            var managedHash = row.Action == "skip" ? row.ManagedHash : row.Incoming?.Hash;
            decisions[key] = new(row.Incoming?.Hash, installed, row.Action, managedHash);
            if (row.Action == "skip")
            {
                skipped.Add(key);
                if (row.KeptLocal)
                    kept.Add(key);
                continue;
            }

            if (managedHash != null)
                managed.Add(key, managedHash);
            if (row.Action == "keep")
                kept.Add(key);
        }

        return new(intent.Id, instance, intent.PackName, intent.Version, intent.Game, intent.Loader,
            intent.LoaderVersion, intent.Project, managed, skipped, kept, decisions);
    }

    internal static bool Protected(string path)
    {
        var parts = path.ToLowerInvariant().Split('/');
        if (parts.Any(part => part.StartsWith('.') || part is
            "waypoints" or "xaerowaypoints" or "xaeroworldmap" or "xaerominimap" or "xaero" or "ftbchunks" or
            "journeymap" or "voxelmap" or "screenshots" or "saves" or "schematics" or "replay_recordings"))
            return true;
        if (parts.Length == 1)
            return true;
        return parts[0] is not ("mods" or "config" or "defaultconfigs" or "resourcepacks" or "shaderpacks" or "scripts" or "kubejs" or "patchouli_books" or "global_packs" or "openloader" or "resources");
    }

    internal static async Task<PackPreview> PreviewAsync(string path, InstanceTarget? update, string? project, CancellationToken ct)
    {
        // Keep one read handle through hashing and inspection; the selected archive cannot be replaced between them.
        using var pinned = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = await ResourceLibrary.Digest(path, ct);
        var pack = Inspect(path);
        var old = update == null ? null : await BaselineForPreview(update.InstanceId, ct);
        var library = update?.LibraryRoot ?? RootAccess.Inspect(Paths.GameDir);
        bool sameRuntime = old != null && old.Game == pack.Minecraft && old.Loader == pack.Loader && old.LoaderVersion == pack.LoaderVersion;
        bool samePack = old != null && (project != null && old.Project != null ? old.Project == project : old.Name == pack.Name);
        if (!sameRuntime || !samePack || update?.Layout != InstanceLayout.Isolated)
        {
            update = null;
            old = null;
        }

        if (update != null)
            InstanceCatalog.ValidateCurrent(update);
        var members = await ReadMembers(path, pack, ct);
        var rows = new List<PackRow>();
        var paths = members.Keys.Union(old?.Files.Keys.AsEnumerable() ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var rel in paths.Order(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            members.TryGetValue(rel, out var incoming);
            var key = rel.ToUpperInvariant();
            var decision = old?.Decisions?.GetValueOrDefault(key);
            var wasSkipped = old?.SkippedOptional?.Contains(key) == true;
            var managed = old?.Files.GetValueOrDefault(key) ?? decision?.ManagedHash;
            var previous = decision == null ? managed : decision.Published;
            var dest = update == null ? null : RootAccess.Child(update.GameRoot, rel);
            string? disk = null, disk256 = null;
            if (dest != null && File.Exists(dest))
            {
                using var locked = File.OpenRead(dest);
                disk = await ResourceLibrary.Digest(dest, ct, true);
                disk256 = await ResourceLibrary.Digest(dest, ct);
            }

            bool protect = Protected(rel) || (managed == null && disk != null && rel.StartsWith("mods/", StringComparison.OrdinalIgnoreCase));
            string action = Classify(wasSkipped ? managed : previous, disk, incoming?.Hash, protect);
            var reason = action switch
            {
                "protect" => "保留玩家数据或未知目录",
                "remove" => "新版移除，旧文件保存在恢复目录",
                "conflict" => "本地与包均有改动，默认保留本地",
                "keep" => "保留本地改动或本地删除",
                "same" => "磁盘已匹配",
                _ => disk == null ? "新增" : "更新"
            };
            rows.Add(new(rel, previous, disk, disk256, incoming, incoming?.Optional == true, action,
                reason, wasSkipped, old?.KeptLocal?.Contains(key) == true, managed));
        }

        return new(path, hash, pack, update, library, old, rows.ToArray(), project ?? old?.Project);
    }

    private static async Task<Dictionary<string, PackMember>> ReadMembers(string path, Pack pack, CancellationToken ct)
    {
        var members = new Dictionary<string, PackMember>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in pack.Files)
        {
            string relative = f.Path.Replace('\\', '/');
            members.Add(relative, new(relative, f.Sha512.ToUpperInvariant(), f.Size, f.Sha1, f.Urls, null, f.Optional));
        }

        using var zip = ZipFile.OpenRead(path);
        if (zip.Entries.Count > 40000)
            throw new IOException("归档条目过多。");
        foreach (var prefix in new[] { "overrides/", "client-overrides/" })
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entries = zip.Entries.Where(entry => entry.FullName.StartsWith(prefix, StringComparison.Ordinal)
                && !entry.FullName.EndsWith('/'));
            foreach (var e in entries)
            {
                ct.ThrowIfCancellationRequested();
                string relative = e.FullName[prefix.Length..].Replace('\\', '/');
                RootAccess.ValidateSegments(relative);
                if (!seen.Add(relative) || ((e.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                    throw new IOException("覆盖层有重名文件或链接：" + relative);
                using var stream = e.Open();
                var digest = Convert.ToHexString(await SHA512.HashDataAsync(stream, ct));
                members[relative] = new(relative, digest, e.Length, null, [], e.FullName, false);
            }
        }
        return members;
    }

    private static async Task<PackBaseline?> BaselineForPreview(Guid instance, CancellationToken ct)
    {
        var baseline = Baseline(instance);
        if (baseline == null || baseline.Decisions != null) return baseline;

        // The first schema omitted unchecked options. Recover them from the archived release and confirmed intent.
        var prior = AtomicJsonStore.Read(IntentPath(baseline.Task), ResourceJson.Default.PackIntent);
        if (prior == null || prior.Instance != instance || prior.Id != baseline.Task) return null;
        var archive = Cached(prior);
        if (!File.Exists(archive) || await ResourceLibrary.Digest(archive, ct) != prior.ArchiveHash) return null;
        var rows = prior.Rows.Select(row => row.Optional && row.Action == "keep"
            ? row with { Action = "skip", ManagedHash = row.Old }
            : row).ToArray();
        var recovered = NextBaseline(prior with { Rows = rows }, instance);
        var known = rows.Select(row => row.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Inspect(archive).Files.Where(file => file.Optional && !known.Contains(file.Path)))
        {
            var key = file.Path.Replace('\\', '/').ToUpperInvariant();
            recovered.SkippedOptional!.Add(key);
            recovered.Decisions![key] = new(file.Sha512.ToUpperInvariant(), null, "skip");
        }
        return recovered;
    }

    internal static PackIntent Prepare(PackPreview preview, string instanceName, PackRow[] rows, Guid? id)
    {
        ValidateSegment(instanceName);
        var task = id ?? Guid.NewGuid();
        var pack = preview.Pack;
        return new(task, Guid.NewGuid(), preview.Update?.InstanceId ?? Guid.NewGuid(),
            preview.Update?.VersionId ?? instanceName, preview.ArchiveHash, pack.Minecraft, pack.Loader,
            pack.LoaderVersion, pack.Name, pack.Version, preview.Project, preview.Library, preview.Update,
            preview.Old?.Task, rows);
    }

    internal static async Task CacheArchive(string source, string hash, CancellationToken ct)
    {
        var path = Archive(hash);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
        {
            string temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                using (var input = File.OpenRead(source))
                using (var outp = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await input.CopyToAsync(outp, ct);
                    outp.Flush(true);
                }

                if (await ResourceLibrary.Digest(temp, ct) != hash)
                    throw new IOException("包预览后文件已改变。");
                try
                {
                    File.Move(temp, path);
                }
                catch (IOException) when (File.Exists(path))
                {
                }
            }
            finally
            {
                File.Delete(temp);
            }
        }

        if (await ResourceLibrary.Digest(path, ct) != hash)
            throw new IOException("缓存包的摘要与预览不符。");
    }

    internal static async Task ExecuteAsync(PackIntent intent, IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        AtomicJsonStore.Update(IntentPath(intent.Id), ResourceJson.Default.PackIntent, previous =>
        {
            if (previous == null) return intent;
            var type = ResourceJson.Default.PackIntent;
            if (JsonSerializer.Serialize(previous, type) != JsonSerializer.Serialize(intent, type))
                throw new IOException("已有不同的整合包意图。");
            return previous;
        });
        if (!DownloadTasks.HasPlan(intent.Id))
        {
            var source = intent.Update;
            if (source == null)
            {
                if (Directory.Exists(RootAccess.Child(intent.Library, "versions/" + intent.Name)))
                    throw new IOException("目标实例已存在，请另选名称。");
                AppState.Installer.EnqueueInstall(intent.GameTask, intent.Library, intent.Game, intent.Loader, intent.LoaderVersion.Length == 0 ? null : intent.LoaderVersion, null);
                await DownloadTasks.RunAsync(intent.GameTask, progress, ct);
                source = AppState.Instances.Capture(AppState.Installer.GetInstallResult(intent.GameTask).InstanceId);
            }

            DownloadTasks.Enqueue(new(intent.Id, "mrpack", intent.PackName + " " + intent.Version, intent.Update?.GameRoot ?? intent.Library, source, [], "modpacks", intent.Id.ToString("D")));
        }

        await DownloadTasks.RunAsync(intent.Id, progress, ct);
    }

    internal static string Cached(PackIntent intent) => Archive(intent.ArchiveHash);
    internal static PackIntent Read(Guid id) => AtomicJsonStore.Read(IntentPath(id), ResourceJson.Default.PackIntent) ?? throw new IOException("整合包任务意图缺失。");
}
