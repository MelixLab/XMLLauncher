using System.Text.Json.Serialization;

namespace LinxLauncher.Services;

internal sealed record ModRename(string From, string To, string Digest, InstanceTarget Instance);
[JsonSerializable(typeof(ModRename))]
internal partial class ModRenameJson : JsonSerializerContext
{
}

internal static class ResourceMods
{
    private static string LogPath(InstanceTarget t) => Path.Combine(ResourceLibrary.Store, "roots", t.GameRoot.RootId.ToString("N") + ".rename");
    private static ValueTask<RootLease> Lease(InstanceTarget t, CancellationToken ct) => RootAccess.AcquireAsync(Guid.NewGuid(), [t], [new(t.GameRoot, "mods", RootScope.Tree, RootAccessMode.Write)], ct);
    internal static async Task Recover(InstanceTarget t, CancellationToken ct)
    {
        if (!File.Exists(LogPath(t)))
            return;
        using var lease = await Lease(t, ct);
        await Finish(t, ct);
    }

    internal static async Task Toggle(InstanceTarget t, string from, CancellationToken ct)
    {
        using var lease = await Lease(t, ct);
        await Finish(t, ct);
        string to = from.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ? from[..^9] : from + ".disabled";
        var p = RootAccess.Child(t.GameRoot, from);
        if (File.Exists(RootAccess.Child(t.GameRoot, to)))
            throw new IOException("同名启用或停用文件已存在。");
        var record = new ModRename(from, to, await ResourceLibrary.Digest(p, ct), t);
        AtomicJsonStore.Update(LogPath(t), ModRenameJson.Default.ModRename, old => old ?? record);
        await Finish(t, ct);
    }

    private static async Task Finish(InstanceTarget t, CancellationToken ct)
    {
        var path = LogPath(t);
        if (!File.Exists(path))
            return;
        var r = AtomicJsonStore.Read(path, ModRenameJson.Default.ModRename)!;
        if (r.Instance.GameRoot != t.GameRoot)
            throw new IOException("原 Mod 目录已变更。");
        var from = RootAccess.Child(t.GameRoot, r.From);
        var to = RootAccess.Child(t.GameRoot, r.To);
        using var parents = RootAccess.Pin(Path.GetDirectoryName(from)!);
        if (File.Exists(from))
        {
            if (File.Exists(to) || await ResourceLibrary.Digest(from, ct) != r.Digest)
                throw new IOException("Mod 文件已改变，请核对原文件。");
            File.Move(from, to);
        }

        if (await ResourceLibrary.Digest(to, ct) != r.Digest)
            throw new IOException("切换后 Mod 无法读回。");
        AtomicJsonStore.Update(ResourceLibrary.RegistryPath(t.GameRoot), ResourceJson.Default.ResourceRegistry, old =>
        {
            var ledger = old ?? new(new(), new());
            if (ledger.Files.Remove(r.From.ToUpperInvariant(), out var item))
                ledger.Files[r.To.ToUpperInvariant()] = item with
                {
                    Path = r.To
                };
            return ledger;
        });
        File.Delete(path + ".bak");
        File.Delete(path + ".known");
        File.Delete(path);
    }

    internal static async Task Lock(InstanceTarget t, ResourceEntry entry, CancellationToken ct)
    {
        using var lease = await Lease(t, ct);
        var path = RootAccess.Child(t.GameRoot, entry.Path);
        if (entry.Asset.Sha512 != null && !entry.Asset.Sha512.Equals(await ResourceLibrary.Digest(path, ct, true), StringComparison.OrdinalIgnoreCase) || entry.Asset.Sha256 != null && !entry.Asset.Sha256.Equals(await ResourceLibrary.Digest(path, ct), StringComparison.OrdinalIgnoreCase))
            throw new IOException("已安装文件与版本登记不符。");
        AtomicJsonStore.Update(ResourceLibrary.RegistryPath(t.GameRoot), ResourceJson.Default.ResourceRegistry, old =>
        {
            var registry = old ?? new(new(), new());
            registry.Files[entry.Path.ToUpperInvariant()] = entry with
            {
                Locked = !entry.Locked
            };
            return registry;
        });
    }
}
