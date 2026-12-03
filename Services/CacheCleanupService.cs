using System.ComponentModel;
using System.Runtime.InteropServices;

namespace LinxLauncher.Services;

internal sealed record CacheFileStamp(string Identity, long Length, long Allocation, long Changed, uint Links);
internal sealed record CacheItem(string Path, string Category, RootRef? Scope, Guid? TaskId, CacheFileStamp? Stamp, string? Skip)
{
    internal string VolumeKey => (Stamp?.Identity ?? Scope?.PhysicalKey)?[..16] ?? System.IO.Path.GetPathRoot(Path) ?? "?";
    internal string Volume => (System.IO.Path.GetPathRoot(Path) ?? "?") + (Stamp is { } s ? " · " + s.Identity[..16] : Scope?.PhysicalKey is { } k ? " · " + k[..16] : "");
    internal long Reclaimable => Skip == null ? Stamp!.Allocation : 0;
}
internal sealed record CacheCleanupResult(IReadOnlyList<CacheItem> Removed, IReadOnlyList<CacheItem> Skipped)
{
    internal long Released => Removed.Sum(i => i.Reclaimable);
}

public static partial class RootAccess
{
    // Keep the parent pinned and operate on exactly the file opened for the comparison.
    internal static unsafe CacheFileStamp CheckCleanupFile(string path, CacheFileStamp? remove = null)
    {
        using var parent = Pin(Path.GetDirectoryName(path)!);
        using var file = Open(path, FileShare.None, DeleteAccess | 0x80); // DELETE | FILE_READ_ATTRIBUTES
        var attributes = Attributes(file);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.ReadOnly)) != 0)
            throw new IOException("目录、链接或只读文件");
        long* standard = stackalloc long[3]; // FILE_STANDARD_INFO: AllocationSize, EndOfFile, NumberOfLinks.
        long* basic = stackalloc long[5]; // FILE_BASIC_INFO: timestamps, attributes.
        if (!GetFileInformationByHandleEx(file, 1, standard, 24) || !GetFileInformationByHandleEx(file, 0, basic, 40))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        long allocation = standard[0];
        if ((attributes & (FileAttributes.SparseFile | FileAttributes.Compressed)) != 0)
        {
            long* compression = stackalloc long[2];
            if (!GetFileInformationByHandleEx(file, 8, compression, 16)) throw new Win32Exception(Marshal.GetLastWin32Error());
            allocation = compression[0];
        }
        var stamp = new CacheFileStamp(Identity(file), standard[1], allocation, basic[3], *(uint*)(standard + 2));
        if (remove != null)
        {
            if (stamp != remove || stamp.Links != 1) throw new IOException("文件身份、占用空间、修订或硬链接数已变化");
            byte delete = 1; // FILE_DISPOSITION_INFO
            if (!SetFileInformationByHandle(file, 4, &delete, 1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        return stamp;
    }
}

public static partial class DownloadTasks
{
    internal static IEnumerable<(DownloadPlan Plan, DownloadTaskState State, RootRef? Stage)> CleanupRecords()
    {
        if (!Directory.Exists(Store)) yield break;
        foreach (var dir in Directory.EnumerateDirectories(Store))
        {
            if (!Guid.TryParseExact(Path.GetFileName(dir), "N", out var id)) continue;
            var plan = ReadPlan(id);
            yield return (plan, State(id), AtomicJsonStore.Read(StageRecord(plan), DownloadJsonContext.Default.RootRef));
        }
    }
    internal static IDisposable HoldCleanup(Guid id)
    {
        var owner = Owner(id);
        try
        {
            if (State(id).Phase is not (DownloadPhase.Completed or DownloadPhase.Canceled)) throw new IOException("任务仍需要暂存");
            return owner;
        }
        catch { owner.Dispose(); throw; }
    }
}

internal static class CacheCleanupService
{
    private static readonly HashSet<string> PlayerDirectories = new(StringComparer.OrdinalIgnoreCase)
        { "saves", "screenshots", "backups", "world-backups" };
    private static bool FileError(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception;

    internal static IReadOnlyList<CacheItem> Preview(Guid? taskId = null)
    {
        var items = new List<CacheItem>();
        var records = DownloadTasks.CleanupRecords().ToArray();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var protectedRoots = new InstanceCatalog().List().SelectMany(t => new[] { t.LibraryRoot, t.VersionRoot, t.GameRoot })
            .Append(RootAccess.Inspect(Paths.GameDir)).DistinctBy(r => r.FullPath, StringComparer.OrdinalIgnoreCase).ToArray();
        var references = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var libraryPaths = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var registered = protectedRoots.Where(r => r.PhysicalKey != null).Select(r => r.PhysicalKey!).ToHashSet();
        foreach (var record in records.Where(r => r.State.Phase != DownloadPhase.Canceled))
            foreach (var f in record.Plan.Files)
                references.TryAdd(record.Plan.Root.PhysicalKey + "|" + f.RelativePath.Replace('/', '\\'), record.Plan.TaskId);

        void Inspect(string path, string category, RootRef? scope, Guid? task = null, string? reason = null)
        {
            if (!paths.Add(path)) return;
            CacheFileStamp? stamp = null;
            try
            {
                if (reason == null)
                {
                    using var pinned = RootAccess.PinChild(scope!, "");
                    bool insideScope = true;
                    for (string? ancestor = Path.GetDirectoryName(path); ancestor != null; ancestor = Path.GetDirectoryName(ancestor))
                    {
                        var physical = RootAccess.Inspect(ancestor).PhysicalKey ?? throw new IOException("物理目录不可用");
                        if (references.TryGetValue(physical + "|" + Path.GetRelativePath(ancestor, path), out var id))
                        { reason = $"任务 {id} 引用"; break; }
                        if (!libraryPaths.TryGetValue(ancestor, out bool library))
                            libraryPaths[ancestor] = library = InstanceCatalog.WasRegistered(ancestor);
                        if ((library || registered.Contains(physical)) && (task == null || insideScope))
                        { reason = "已登记游戏或共享资源"; break; }
                        if (physical == scope!.PhysicalKey) insideScope = false;
                    }
                    if (reason == null)
                        stamp = RootAccess.CheckCleanupFile(path);
                    if (stamp is { Links: not 1 }) reason = $"{stamp.Links} 个硬链接，共享物理文件";
                }
            }
            catch (Exception ex) when (FileError(ex)) { reason = ex.Message; }
            items.Add(new(path, category, scope, task, stamp, reason));
        }
        void Scan(RootRef scope, string directory, string category, Guid? task, Func<string, string?> classify)
        {
            try
            {
                using var pin = RootAccess.PinChild(scope, directory == scope.FullPath ? "" : Path.GetRelativePath(scope.FullPath, directory));
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    var attr = File.GetAttributes(path);
                    var name = Path.GetFileName(path);
                    string? reason = classify(name);
                    if (reason == "") continue;
                    if ((attr & FileAttributes.ReparsePoint) != 0) reason = "重解析点";
                    if ((attr & FileAttributes.Directory) != 0)
                    {
                        if (PlayerDirectories.Contains(name) || File.Exists(Path.Combine(path, "level.dat"))) reason = "世界、截图或备份";
                        if (reason == null && task != null) Scan(scope, path, category, task, classify);
                        else Inspect(path, category, scope, task, reason ?? "非任务所有的目录");
                    }
                    else Inspect(path, category, scope, task, reason);
                }
            }
            catch (Exception ex) when (FileError(ex)) { Inspect(directory, category, scope, task, ex.Message); }
        }
        if (taskId == null)
        {
            void ScanIfPresent(string dir, string category, Func<string, string?> classify)
            {
                var scope = RootAccess.Inspect(dir);
                if (scope.Status == RootStatus.Available) Scan(scope, scope.FullPath, category, null, classify);
                else if (scope.Status != RootStatus.Missing) Inspect(dir, category, scope, reason: "目录不可用");
            }
            ScanIfPresent(Paths.AppData, "日志与临时文件", name => name.EndsWith(".oldlog", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("launcher.log.", StringComparison.OrdinalIgnoreCase) && int.TryParse(name[13..], out _) ? null :
                name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ? "配置、身份或事务写入的暂存" : "");
            ScanIfPresent(Paths.CacheDir, "可重取缓存", name => name.Equals("version_manifest.json", StringComparison.OrdinalIgnoreCase) ? null : "来源组件可能仍需此文件或暂存");
            ScanIfPresent(Path.Combine(Path.GetTempPath(), "LinxLauncher"), "启动器临时文件", name => Path.GetExtension(name).Equals(".tmp", StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParse(Path.GetFileNameWithoutExtension(name), out _) ? null : "缺少可独占清理的归属记录");
            foreach (var r in protectedRoots)
                foreach (var name in new[] { "libraries", "assets", "versions", "saves", "screenshots", "backups" })
                {
                    var path = Path.Combine(r.FullPath, name);
                    if (Directory.Exists(path)) Inspect(path, name, r, reason: "游戏资源、玩家数据或共享引用");
                }
            var backups = Path.Combine(Paths.AppData, "world-backups");
            if (Directory.Exists(backups)) Inspect(backups, "世界备份", null, reason: "由世界管理保留");
        }
        foreach (var (plan, state, stage) in records.Where(r => taskId == null || r.Plan.TaskId == taskId))
        {
            if (stage == null) continue;
            string category = "任务暂存 · " + plan.Title;
            if (state.Phase is not (DownloadPhase.Completed or DownloadPhase.Canceled))
                Inspect(stage.FullPath, category, stage, plan.TaskId, $"任务 {plan.TaskId} 可恢复（{state.Phase}）");
            else
            {
                try
                {
                    if (!DownloadTasks.IsCleanupStage(plan, stage))
                    {
                        Inspect(stage.FullPath, category, stage, plan.TaskId, "暂存物理身份待复核");
                        continue;
                    }
                    using var pin = RootAccess.PinChild(stage, "");
                    if (state.Phase == DownloadPhase.Canceled && DownloadTasks.HasCommitEvidence(plan.TaskId))
                        Inspect(stage.FullPath, category, stage, plan.TaskId, "取消记录仍有待核对的提交");
                    else if (plan.Kind == "game" && LoaderService.HasUnsettledInstaller(stage))
                        Inspect(stage.FullPath, category, stage, plan.TaskId, "安装器尚无退出收据，保留整个任务暂存");
                    else Scan(stage, stage.FullPath, category, plan.TaskId, _ => null);
                }
                catch (Exception ex) when (FileError(ex)) { Inspect(stage.FullPath, category, stage, plan.TaskId, ex.Message); }
            }
        }
        var physicalFiles = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < items.Count; i++)
            if (items[i] is { Skip: null, Stamp: {} stamp } item && !physicalFiles.Add(stamp.Identity))
                items[i] = item with { Skip = "同一物理文件已计入其他路径" };
        return items;
    }

    internal static CacheCleanupResult Execute(IReadOnlyList<CacheItem> preview, Guid? taskId = null)
    {
        using var gate = RootAccess.Coordinator();
        var current = Preview(taskId).ToDictionary(i => i.Path, StringComparer.OrdinalIgnoreCase);
        var removed = new List<CacheItem>();
        var skipped = new List<CacheItem>();
        foreach (var group in preview.Where(i => i.Skip == null).GroupBy(i => i.TaskId))
        {
            IDisposable? task = null;
            try
            {
                if (group.Key is Guid id) task = DownloadTasks.HoldCleanup(id);
                foreach (var item in group)
                {
                    try
                    {
                        if (!current.TryGetValue(item.Path, out var now) || now != item) throw new IOException(now?.Skip ?? "预览后文件或归属已变化");
                        using var pin = RootAccess.PinChild(item.Scope!, "");
                        RootAccess.CheckCleanupFile(item.Path, item.Stamp!);
                        try { _ = File.GetAttributes(item.Path); throw new IOException("删除后路径仍存在"); }
                        catch (FileNotFoundException) { removed.Add(item); }
                    }
                    catch (Exception ex) when (FileError(ex)) { skipped.Add(item with { Skip = ex.Message }); }
                }
            }
            catch (Exception ex) when (FileError(ex)) { skipped.AddRange(group.Select(i => i with { Skip = ex.Message })); }
            finally { task?.Dispose(); }
        }
        return new(removed, skipped);
    }
}
