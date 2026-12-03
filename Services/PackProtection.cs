using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace LinxLauncher.Services;

internal sealed record PackProtectionReceipt(Guid Task, Guid Instance, string Version, string TreeKey, Guid Generation);

[JsonSerializable(typeof(PackProtectionReceipt))]
internal partial class PackProtectionJson : JsonSerializerContext { }

internal static class PackProtection
{
    private static Guid Key(Guid task, string role) => new(SHA256.HashData(Encoding.UTF8.GetBytes(task.ToString("N") + role)).AsSpan(0, 16));
    private static string Receipt(Guid id) => Path.Combine(ResourceLibrary.Store, "packs", "protection", id.ToString("N") + ".json");
    private static PackProtectionReceipt? Current(Guid task) =>
        AtomicJsonStore.Read(Receipt(task), PackProtectionJson.Default.PackProtectionReceipt);

    internal static Guid InstanceId(Guid task) => Current(task)?.Instance ?? throw new IOException("旧版保护实例尚未准备完成。");

    // Transfer may have waited for a manual file or a game session. Never overwrite a previously playable copy.
    internal static async Task EnsureAsync(PackIntent intent, CancellationToken ct)
    {
        var source = intent.Update!;
        var checkpoint = Current(intent.Id);
        var generation = checkpoint?.Generation ?? intent.Id;
        if (checkpoint != null && AppState.Instances.List().Any(t => t.InstanceId == checkpoint.Instance))
        {
            if (await MatchesAsync(source, checkpoint, ct)) return;
            generation = Guid.NewGuid();
            checkpoint = null;
        }
        var instanceId = Key(generation, "instance");
        var operation = Key(generation, "copy");
        var suffix = generation.ToString("N")[..12];
        var version = source.VersionId[..Math.Min(70, source.VersionId.Length)] + "-before-" + suffix;
        var relative = Path.Combine("versions", version);
        var staging = Path.Combine(".xml-pack-protection", generation.ToString("N"));
        var library = source.LibraryRoot;
        using var lease = await RootAccess.AcquireAsync(operation, [source], [
            new RootClaim(source.GameRoot, "", RootScope.Tree, RootAccessMode.Write),
            new RootClaim(library, relative, RootScope.Tree, RootAccessMode.Write),
            new RootClaim(library, staging, RootScope.Tree, RootAccessMode.Write)], ct);
        AppState.Instances.ReserveMigration(operation, source, library, version);
        var dest = RootAccess.Child(library, relative);
        if (!Directory.Exists(dest))
        {
            var work = RootAccess.Child(library, Path.Combine(staging, Guid.NewGuid().ToString("N")));
            using var anchor = RootAccess.Pin(work, allowMissing: true);
            Directory.CreateDirectory(work);
            using (HoldWorlds(source))
                await CopyAndCheck(source, work, version, ct);
            var key = RootAccess.Inspect(work).PhysicalKey ?? throw new IOException("无法核对旧版保护目录。");
            checkpoint = AtomicJsonStore.Update(Receipt(intent.Id), PackProtectionJson.Default.PackProtectionReceipt,
                _ => new(intent.Id, instanceId, version, key, generation));
            ct.ThrowIfCancellationRequested();
            RootAccess.MoveDirectory(work, dest, key);
        }
        var protectedRoot = RootAccess.Inspect(dest);
        if (checkpoint?.TreeKey != protectedRoot.PhysicalKey || checkpoint?.Instance != instanceId || checkpoint.Version != version)
            throw new IOException("保护实例目标已被另一目录占用，请核对原件。");
        var copy = AppState.Instances.CommitMigration(operation, source, instanceId, source.DisplayName + "（更新前 " + suffix + "）",
            library, version, InstanceLayout.Isolated, protectedRoot, AppState.Instances.GetOverrides(source));
        if (copy.GameRoot != protectedRoot || AppState.Instances.Capture(instanceId).VersionId != version)
            throw new IOException("旧版保护实例还不能读回。");
    }

    private sealed class WorldLocks : IDisposable
    {
        internal Stack<IDisposable> Handles { get; } = new();
        public void Dispose()
        {
            while (Handles.TryPop(out var handle)) handle.Dispose();
        }
    }

    internal static IDisposable HoldWorlds(InstanceTarget source)
    {
        var locks = new WorldLocks();
        try
        {
            foreach (var world in WorldResourceService.ListWorlds(source))
                locks.Handles.Push(WorldResourceService.HoldForDataPackWrite(world));
            return locks;
        }
        catch
        {
            locks.Dispose();
            throw;
        }
    }

    internal static async Task VerifyBeforeCommit(PackIntent intent, CancellationToken ct)
    {
        var checkpoint = Current(intent.Id) ?? throw new IOException("旧版保护实例缺失。");
        if (!await MatchesAsync(intent.Update!, checkpoint, ct))
            throw new IOException("准备更新期间旧版内容已改变。重试原任务将按当前文件重新创建保护副本。");
    }

    private static async Task<bool> MatchesAsync(InstanceTarget source, PackProtectionReceipt receipt, CancellationToken ct)
    {
        var copy = AppState.Instances.Capture(receipt.Instance);
        if (copy.GameRoot.PhysicalKey != receipt.TreeKey || copy.Layout != InstanceLayout.Isolated)
            throw new IOException("旧版保护实例的物理目录已改变。");
        using var lease = await RootAccess.AcquireAsync(Guid.NewGuid(), [copy], [
            new RootClaim(copy.GameRoot, "", RootScope.Tree, RootAccessMode.Read)], ct);
        var entries = Entries(copy.GameRoot, ct).ToDictionary(e => e.Relative, e => e.Directory, StringComparer.OrdinalIgnoreCase);
        foreach (var (relative, directory) in Entries(source.GameRoot, ct))
        {
            var destination = CopyName(relative, source.VersionId, copy.VersionId);
            if (!entries.Remove(destination, out var copyDirectory) || copyDirectory != directory) return false;
            if (directory) continue;
            using var pin = RootAccess.PinChild(source.GameRoot, relative);
            using var copyPin = RootAccess.PinChild(copy.GameRoot, destination);
            var original = RootAccess.Child(source.GameRoot, relative);
            var cloned = RootAccess.Child(copy.GameRoot, destination);
            if (relative.Equals(source.VersionId + ".json", StringComparison.OrdinalIgnoreCase))
            {
                var definition = JsonNode.Parse(await File.ReadAllTextAsync(original, ct))!.AsObject();
                definition["id"] = copy.VersionId;
                if (!JsonNode.DeepEquals(definition, JsonNode.Parse(await File.ReadAllTextAsync(cloned, ct)))) return false;
            }
            else if (await ResourceLibrary.Digest(original, ct) != await ResourceLibrary.Digest(cloned, ct)) return false;
        }
        return entries.Count == 0;
    }

    private static string CopyName(string relative, string source, string version)
    {
        if (relative.Equals(source + ".json", StringComparison.OrdinalIgnoreCase)) return version + ".json";
        if (relative.Equals(source + ".jar", StringComparison.OrdinalIgnoreCase)) return version + ".jar";
        return relative;
    }

    private static async Task CopyAndCheck(InstanceTarget source, string staging, string version, CancellationToken ct)
    {
        var seen = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var oldProfile = source.VersionId + ".json";
        foreach (var (relative, isDirectory) in Entries(source.GameRoot, ct))
        {
            var dest = Path.Combine(staging, CopyName(relative, source.VersionId, version));
            if (isDirectory)
            {
                Directory.CreateDirectory(dest);
                seen.Add(relative, null);
                continue;
            }
            var path = RootAccess.Child(source.GameRoot, relative);
            using var sourcePin = RootAccess.PinChild(source.GameRoot, relative);
            using var input = File.OpenRead(path);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(input, ct));
            seen.Add(relative, hash);
            input.Position = 0;
            using (var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (relative.Equals(oldProfile, StringComparison.OrdinalIgnoreCase))
                {
                    var profile = (await JsonNode.ParseAsync(input, cancellationToken: ct))!.AsObject();
                    profile["id"] = version;
                    var bytes = Encoding.UTF8.GetBytes(profile.ToJsonString());
                    await output.WriteAsync(bytes, ct);
                    hash = Convert.ToHexString(SHA256.HashData(bytes));
                }
                else await input.CopyToAsync(output, ct);
                output.Flush(true);
            }
            if (await ResourceLibrary.Digest(dest, ct) != hash) throw new IOException("保护副本校验失败：" + relative);
        }
        foreach (var (relative, directory) in Entries(source.GameRoot, ct))
        {
            if (!seen.Remove(relative, out var digest) || directory != (digest == null) ||
                !directory && await ResourceLibrary.Digest(RootAccess.Child(source.GameRoot, relative), ct) != digest)
                throw new IOException("复制保护实例时源内容已改变：" + relative);
        }
        if (seen.Count > 0) throw new IOException("复制保护实例时源文件被移除。");
    }

    private static IEnumerable<(string Relative, bool Directory)> Entries(RootRef root, CancellationToken ct)
    {
        var pending = new Stack<string>();
        pending.Push("");
        while (pending.TryPop(out var folder))
        {
            using var pin = RootAccess.PinChild(root, folder);
            foreach (var entry in Directory.EnumerateFileSystemEntries(RootAccess.Child(root, folder)))
            {
                ct.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(root.FullPath, entry);
                var parts = relative.Split(Path.DirectorySeparatorChar);
                if (parts[0].Equals(".xml-recovery", StringComparison.OrdinalIgnoreCase) ||
                    parts.Length == 3 && parts[0].Equals("saves", StringComparison.OrdinalIgnoreCase) && parts[2].Equals("session.lock", StringComparison.OrdinalIgnoreCase)) continue;
                var attrs = File.GetAttributes(entry);
                if (attrs.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("保护实例内有重解析点，请先核对位置：" + relative);
                bool directory = attrs.HasFlag(FileAttributes.Directory);
                yield return (relative, directory);
                if (directory) pending.Push(relative);
            }
        }
    }
}
