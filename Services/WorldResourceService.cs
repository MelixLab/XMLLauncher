namespace LinxLauncher.Services;

public sealed record WorldResourceTarget(InstanceTarget Instance, Guid WorldId, RootRef WorldRoot, string FolderName, string DisplayName);

/// <summary>资源页面与下载任务共用的世界选择、文件系统身份复核和数据包停写保护。</summary>
public static class WorldResourceService
{
    public static IReadOnlyList<WorldResourceTarget> ListWorlds(InstanceTarget instance)
    {
        InstanceCatalog.ValidateCurrent(instance);
        var root = new WorldRoot(instance.GameRoot, [instance]);
        return WorldRestoreService.Worlds(root).Select(w =>
        {
            var physical = RootAccess.Inspect(w.Path);
            if (physical.PhysicalKey != w.Key) throw new IOException("世界目录已更换，请刷新。");
            return new WorldResourceTarget(instance, w.WorldId, physical, w.Name,
                string.IsNullOrWhiteSpace(w.Info?.Name) ? w.Name : w.Info.Name);
        }).ToArray();
    }

    public static void Validate(WorldResourceTarget target)
    {
        InstanceCatalog.ValidateCurrent(target.Instance);
        var root = new WorldRoot(target.Instance.GameRoot, [target.Instance]);
        var world = WorldRestoreService.Identify(root, target.FolderName);
        if (world.WorldId != target.WorldId || RootAccess.Inspect(world.Path) != target.WorldRoot)
            throw new IOException("所选世界或物理位置已改变，请重新选择。");
        RootAccess.Child(target.WorldRoot, "datapacks");
    }

    // 任务引擎已持有 world root 的写租约，此处只取得游戏使用的 session.lock。
    public static IDisposable HoldForDataPackWrite(WorldResourceTarget target)
    {
        using var pin = RootAccess.PinChild(target.WorldRoot, "");
        Validate(target);
        return WorldArchive.HoldStopped(target.WorldRoot.FullPath);
    }

    internal static async Task VerifyMapAsync(Stream file, string sha256, CancellationToken ct)
    {
        if (sha256 is not { Length: 64 } || !sha256.All(Uri.IsHexDigit)) throw new InvalidDataException("地图任务缺少有效的 ZIP 摘要。");
        var digest = await System.Security.Cryptography.SHA256.HashDataAsync(file, ct).ConfigureAwait(false);
        if (!Convert.ToHexString(digest).Equals(sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("地图 ZIP 已改变，请重新核对下载任务。");
    }
}
