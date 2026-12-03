namespace LinxLauncher.Services;

internal sealed record DownloadCommitClaim(Guid TaskId, string StateFile, LeaseClaim Claim);

public static partial class RootAccess
{
    private static string DownloadClaims => Path.Combine(LeaseDirectory, "download-commits");
    private static string ClaimPath(Guid id) => Path.Combine(DownloadClaims, id.ToString("N") + ".json");

    // Called under the same coordinator as root lease admission. The base assembly can omit this partial implementation.
    static partial void CheckDownloadCommit(Guid operationId, LeaseClaim[] desired) => DownloadTasks.AssertNoPendingCommit(operationId, desired);

    internal static bool HasConflictingLiveWriter(RootClaim claim, InstanceTarget[] expected)
    {
        using var gate = Coordinator();
        var desired = Describe(claim, expected);
        return LeaseRecords().Any(p => InUse(p.Path, p.State) && p.State.Claims.Any(held => Conflicts(held, desired)));
    }
    internal static bool DownloadConflicts(LeaseClaim held, LeaseClaim[] desired) => desired.Any(x => Conflicts(held, x));
    internal static IEnumerable<string> DownloadClaimsOnDisk() => Directory.Exists(DownloadClaims)
        ? Directory.EnumerateFiles(DownloadClaims).Where(p => p.EndsWith(".json", StringComparison.Ordinal) || p.EndsWith(".json.known", StringComparison.Ordinal) || p.EndsWith(".json.bak", StringComparison.Ordinal))
            .Select(p => p.EndsWith(".json", StringComparison.Ordinal) ? p : Path.ChangeExtension(p, null)!).Distinct(StringComparer.OrdinalIgnoreCase) : [];

    internal static void ProtectDownloadCommit(Guid id, RootClaim claim, string stateFile)
    {
        using var gate = Coordinator();
        AtomicJsonStore.Update(ClaimPath(id), DownloadJsonContext.Default.DownloadCommitClaim, existing =>
        {
            if (existing != null && !InstanceCatalog.SamePath(existing.StateFile, stateFile)) throw new IOException("任务标识已在其他启动器数据目录登记。");
            return existing ?? new(id, stateFile, Describe(claim, []));
        });
    }
    internal static void ReleaseDownloadCommit(Guid id)
    {
        using var gate = Coordinator();
        DeleteDownloadClaim(ClaimPath(id));
    }
    internal static void DeleteDownloadClaim(string path)
    {
        File.Delete(path + ".bak"); File.Delete(path + ".known"); File.Delete(path); File.Delete(path + ".lock");
    }
}

public static partial class DownloadTasks
{
    internal static void AssertNoPendingCommit(Guid operationId, LeaseClaim[] desired)
    {
        foreach (var path in RootAccess.DownloadClaimsOnDisk().ToArray())
        {
            var ticket = AtomicJsonStore.Read(path, DownloadJsonContext.Default.DownloadCommitClaim) ?? throw new InvalidDataException("下载提交占用记录缺失。");
            if (ticket.TaskId.ToString("N") != Path.GetFileNameWithoutExtension(path) || ticket.Claim.Aliases.Length == 0) throw new InvalidDataException("下载提交占用身份无效。");
            if (ticket.TaskId == operationId && InstanceCatalog.SamePath(ticket.StateFile, StatePath(operationId))) continue;
            if (!RootAccess.DownloadConflicts(ticket.Claim, desired)) continue;
            var state = AtomicJsonStore.Read(ticket.StateFile, DownloadJsonContext.Default.DownloadTaskState);
            if (state?.TaskId == ticket.TaskId && state.Phase == DownloadPhase.Completed) { RootAccess.DeleteDownloadClaim(path); continue; }
            throw new IOException($"下载任务 {ticket.TaskId} 正在提交或需要恢复，请在下载页继续原任务。");
        }
    }
}
