using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace LinxLauncher.Services;

public sealed record TaskFile(string FileId, string RelativePath, string? Url, long? Size,
    string? Sha1 = null, string? Sha512 = null, string? Sha256 = null, string? ExpectedOldSha256 = null);
public sealed record DownloadPlan(Guid TaskId, string Kind, string Title, RootRef Root,
    InstanceTarget? Target, TaskFile[] Files, string ReturnRoute, string? SourceState = null);
public interface IDownloadPlanAdapter
{
    Task ValidateAsync(DownloadPlan plan, CancellationToken ct);
    Task CompleteAsync(DownloadPlan plan, CancellationToken ct);
}

public enum DownloadPhase { Queued, Transfer, Paused, Manual, Waiting, Committing, Registering, Completed, Canceled, Failed, Interrupted, TargetChanged, RollingBack }
public sealed record DownloadTaskState(Guid TaskId, string Title, string TargetPath, DownloadPhase Phase, DateTimeOffset Updated,
    int Verified = 0, int Total = 0, string? Detail = null, string? FileId = null, string? Request = null, bool Hidden = false, long VerifiedBytes = 0, long TotalBytes = 0, string? SourceHost = null, long ReceivedBytes = 0)
{
    public bool? CanSupply { get; init; }
}
public interface IDownloadCommitGuard
{
    IDisposable HoldForCommit(DownloadPlan plan, CancellationToken ct);
}
public interface IDownloadFileSource
{
    // Resolve ephemeral URLs in memory. Return an empty list for a manual-only file.
    Task<IReadOnlyList<string>> ResolveUrlsAsync(DownloadPlan plan, TaskFile file, CancellationToken ct);
}
public interface IDownloadPlanBuilder : IDownloadPlanAdapter
{
    Task<DownloadPlan> BuildAsync(DownloadPlan intent, CancellationToken ct);
}
internal sealed record DownloadManifest(int Schema, DownloadPlan Plan, bool Expanded = false);
internal sealed record CommitFile(int Index, string Sha256, bool Publish);
internal sealed record CommitJournal(Guid TaskId, Guid RootId, CommitFile[] Files);

[JsonSerializable(typeof(DownloadManifest))]
[JsonSerializable(typeof(DownloadTaskState))]
[JsonSerializable(typeof(CommitJournal))]
[JsonSerializable(typeof(RootRef))]
[JsonSerializable(typeof(DownloadCommitClaim))]
internal partial class DownloadJsonContext : JsonSerializerContext { }

public static partial class DownloadTasks
{
    private static readonly ConcurrentDictionary<string, IDownloadPlanAdapter> Adapters = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<Guid, CancellationTokenSource> Workers = new();
    private static readonly SemaphoreSlim Slots = new(3);
    private static string Store => Path.Combine(Paths.AppData, "download-tasks");
    private static string Folder(Guid id) => Path.Combine(Store, id.ToString("N"));
    private static string StatePath(Guid id) => Path.Combine(Folder(id), "state.json");
    private static string Manifest(Guid id) => Path.Combine(Folder(id), "plan.json");
    private static string Journal(Guid id) => Path.Combine(Folder(id), "commit.json");
    internal static bool HasCommitEvidence(Guid id)
    {
        var journal = Journal(id);
        return File.Exists(journal) || File.Exists(journal + ".known") || File.Exists(journal + ".bak") ||
            File.Exists(Path.Combine(Folder(id), "registration")) || File.Exists(Path.Combine(Folder(id), "rollback"));
    }
    private static string StageRelative(Guid id) => Path.Combine(".xml-recovery", "downloads", id.ToString("N"));
    private static string Part(string stage, int i) => Path.Combine(stage, i.ToString("x8") + ".new");
    private static string Backup(string stage, int i) => Path.Combine(stage, i.ToString("x8") + ".old");
    static DownloadTasks() { RegisterGameAdapter(); RegisterSourceAdapters(); }
    static partial void RegisterSourceAdapters();
    static partial void RegisterGameAdapter();
    public static void Register(string kind, IDownloadPlanAdapter adapter) => Adapters[kind] = adapter;
    public static event Action? Changed;

    private static DownloadTaskState Change(Guid id, Func<DownloadTaskState, DownloadTaskState> update)
    {
        var state = AtomicJsonStore.Update(StatePath(id), DownloadJsonContext.Default.DownloadTaskState,
            s => update(s ?? throw new InvalidDataException("任务状态丢失。")) with { Updated = DateTimeOffset.UtcNow });
        Changed?.Invoke();
        return state;
    }
    private static DownloadTaskState Mark(Guid id, DownloadPhase phase, string? detail = null, string? file = null) =>
        Change(id, s => s with { Phase = phase, Detail = detail, FileId = file });
    private static FileStream Owner(Guid id) => new(Path.Combine(Folder(id), "worker.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    private static bool IsOwned(Guid id)
    {
        try { using var owner = Owner(id); return false; }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { return true; }
    }
    public static DownloadPlan ReadPlan(Guid id) => ReadManifest(id).Plan;
    private static DownloadManifest ReadManifest(Guid id)
    {
        var manifest = AtomicJsonStore.Read(Manifest(id), DownloadJsonContext.Default.DownloadManifest);
        if (manifest?.Schema != 1 || manifest.Plan.TaskId != id) throw new InvalidDataException("任务计划缺失或格式未知。");
        return manifest;
    }
    private static DownloadTaskState? ReadStoredState(Guid id, CancellationToken ct = default)
    {
        string path = StatePath(id);
        // File.Replace can momentarily deny opening the old name, or leave just its witness visible.
        // Inspect state and witnesses only after the publishing process has released this same lock.
        using var gate = AtomicJsonStore.Lock(path + ".lock", ct);
        return AtomicJsonStore.Read(path, DownloadJsonContext.Default.DownloadTaskState);
    }
    private static DownloadTaskState State(Guid id, CancellationToken ct = default) => ReadStoredState(id, ct)
        ?? throw new InvalidDataException("任务状态缺失。");
    internal static bool IsWorking(DownloadPhase phase) => phase is DownloadPhase.Transfer or DownloadPhase.Waiting or DownloadPhase.Committing or DownloadPhase.Registering or DownloadPhase.RollingBack;
    public static IReadOnlyList<DownloadTaskState> List()
    {
        var result = new List<DownloadTaskState>();
        if (!Directory.Exists(Store)) return result;
        foreach (var dir in Directory.EnumerateDirectories(Store))
        {
            if (!Guid.TryParseExact(Path.GetFileName(dir), "N", out var id)) continue;
            try
            {
                var state = State(id);
                if (state.Hidden) continue;
                if ((IsWorking(state.Phase) || state.Request != null) && !IsOwned(id) && state.Phase is not (DownloadPhase.Completed or DownloadPhase.Canceled))
                    state = state with { Phase = HasCommitEvidence(id) ? DownloadPhase.Interrupted : state.Request switch
                        { "cancel" => DownloadPhase.Canceled, "pause" => DownloadPhase.Paused, _ => DownloadPhase.Interrupted } };
                result.Add(state);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            { result.Add(new(id, "任务记录需要核对", dir, DownloadPhase.Failed, DateTimeOffset.MinValue, Detail: ex.Message)); }
        }
        return result.OrderByDescending(s => s.Updated).ToList();
    }
    public static void ClearFinished()
    {
        foreach (var s in List().Where(s => s.Phase is DownloadPhase.Completed or DownloadPhase.Canceled))
            Change(s.TaskId, old => old with { Hidden = true });
    }
    private static void CheckTarget(DownloadPlan plan)
    {
        if (plan.Target != null) InstanceCatalog.ValidateCurrent(plan.Target);
        RootAccess.Child(plan.Root, "");
    }
    private static void Validate(DownloadPlan plan)
    {
        if (plan.TaskId == Guid.Empty || string.IsNullOrWhiteSpace(plan.Kind) || plan.Files == null || (plan.Files.Length == 0 && plan.Kind == "files"))
            throw new InvalidDataException("任务缺少身份或文件清单。");
        CheckTarget(plan);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in plan.Files)
        {
            var name = f.RelativePath.Replace('/', '\\');
            RootAccess.ValidateSegments(name);
            if (string.IsNullOrWhiteSpace(f.FileId) || !ids.Add(f.FileId) || !paths.Add(name) ||
                name.Split('\\')[0].Equals(".xml-recovery", StringComparison.OrdinalIgnoreCase) || f.Size < 0 ||
                !ValidHash(f.Sha1, 40) || !ValidHash(f.Sha512, 128) || !ValidHash(f.Sha256, 64) || !ValidHash(f.ExpectedOldSha256, 64))
                throw new InvalidDataException($"任务文件重复或校验参数无效：{name}");
            if (f.Url == null && !VerifiedTransfer.HasDigest(f)) throw new InvalidDataException("手动补件需要可信摘要。");
            if (f.Url != null && (!Uri.TryCreate(f.Url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != "https" && !(uri.IsLoopback && uri.Scheme == "http")) || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0))
                throw new InvalidDataException("下载计划需要可长期保存的公开文件地址。");
        }
        foreach (var path in paths)
            for (var parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                if (paths.Contains(parent)) throw new InvalidDataException($"文件与目录同名：{parent}");
    }
    private static bool ValidHash(string? value, int length) => value == null || value.Length == length && value.All(Uri.IsHexDigit);
    public static Guid Enqueue(DownloadPlan plan) => Enqueue(plan, null);

    internal static Guid Enqueue(DownloadPlan plan, Func<DownloadPlan, bool>? sameIntent)
    {
        var id = plan.TaskId;
        using var admission = RootAccess.Coordinator();
        var stored = AtomicJsonStore.Read(Manifest(id), DownloadJsonContext.Default.DownloadManifest);
        if (stored != null)
        {
            if (stored.Schema != 1 || stored.Plan.TaskId != id || sameIntent?.Invoke(stored.Plan) != true)
                throw new IOException("任务 ID 已属于另一计划。");
            if (ReadStoredState(id) != null) return id;
            // The first process may have died after freezing the intent but before creating its first state.
            if (stored.Expanded || HasCommitEvidence(id)) throw new IOException("已有执行记录，初始状态需要核对。");
            plan = stored.Plan;
        }
        Validate(plan);
        Directory.CreateDirectory(Folder(id));
        using var owner = Owner(id);
        if (stored == null) AtomicJsonStore.Update(Manifest(id), DownloadJsonContext.Default.DownloadManifest, _ => new(1, plan));
        AtomicJsonStore.Update(StatePath(id), DownloadJsonContext.Default.DownloadTaskState, _ => new(id, plan.Title, plan.Root.FullPath, DownloadPhase.Queued, DateTimeOffset.UtcNow, Total: plan.Files.Length));
        Changed?.Invoke();
        return id;
    }
    internal static bool Completed(Guid id) => State(id).Phase == DownloadPhase.Completed;
    public static void Pause(Guid taskId) => RequestStop(taskId, false);
    public static void Cancel(Guid taskId) => RequestStop(taskId, true);
    private static void RequestStop(Guid id, bool cancel)
    {
        var state = Change(id, s => s.Phase is DownloadPhase.Completed or DownloadPhase.Canceled ? s : s with { Request = cancel ? "cancel" : "pause" });
        if (Workers.TryGetValue(id, out var worker)) { try { worker.Cancel(); } catch (ObjectDisposedException) { } }
        if (state.Request == null || IsOwned(id)) return;
        using var owner = Owner(id);
        if (!HasCommitEvidence(id)) Mark(id, cancel ? DownloadPhase.Canceled : DownloadPhase.Paused);
    }
    public static void Rebind(Guid taskId, RootRef root, InstanceTarget? target) =>
        Task.Run(() => RebindAsync(taskId, root, target)).GetAwaiter().GetResult();

    public static async Task RebindAsync(Guid taskId, RootRef root, InstanceTarget? target)
    {
        using var owner = Owner(taskId);
        var plan = ReadPlan(taskId);
        if (HasCommitEvidence(taskId) || State(taskId).Phase is DownloadPhase.Completed or DownloadPhase.Canceled || target?.InstanceId != plan.Target?.InstanceId)
            throw new IOException("该任务不能更换目标；提交中的任务须先核对原位置。");
        // For world/subdirectory targets the adapter must establish identity before the new binding is accepted.
        if (plan.Target is { } old && target != null)
        {
            var bindings = new[] { (old.GameRoot, target.GameRoot), (old.VersionRoot, target.VersionRoot), (old.LibraryRoot, target.LibraryRoot) };
            bool related = bindings.Where(b => InstanceCatalog.ContainsPath(b.Item1.FullPath, plan.Root.FullPath)).Any(b =>
                InstanceCatalog.SamePath(Path.GetFullPath(Path.Combine(b.Item2.FullPath, Path.GetRelativePath(b.Item1.FullPath, plan.Root.FullPath))), root.FullPath));
            if (!related) throw new IOException("所选位置与原实例登记的相对路径不符，请先在实例管理中重新关联。");
        }
        var next = plan with { Root = root, Target = target };
        Validate(next);
        if (plan.Kind != "files")
        {
            if (!Adapters.TryGetValue(plan.Kind, out var adapter)) throw new IOException("来源适配器尚未就绪。");
            await adapter.ValidateAsync(next, CancellationToken.None).ConfigureAwait(false);
        }
        using var admission = RootAccess.Coordinator();
        CheckTarget(next);
        AtomicJsonStore.Update(Manifest(taskId), DownloadJsonContext.Default.DownloadManifest,
            stored => (stored ?? throw new IOException("任务清单缺失。")) with { Plan = next });
        Change(taskId, s => s with { TargetPath = root.FullPath, Phase = DownloadPhase.Paused, Verified = 0, Detail = null, Request = null });
    }
    private static (RootRef Host, string Relative) StageLocation(DownloadPlan plan)
    {
        if (plan.Kind != "resources" || plan.Target is not { } target || plan.Root.RootId == target.GameRoot.RootId)
            return (plan.Root, StageRelative(plan.TaskId));

        // A resource world is archived as a complete player-owned tree. Prefer the task's own
        // metadata directory; on another volume use the instance's private recovery directory.
        var task = RootAccess.Inspect(Folder(plan.TaskId));
        if (task.PhysicalKey == null || plan.Root.PhysicalKey == null)
            throw new IOException("无法核对数据包暂存与世界所在卷。");
        bool OutsideWorld(RootRef host)
        {
            if (InstanceCatalog.ContainsPath(Path.Combine(target.GameRoot.FullPath, "saves"), host.FullPath) ||
                InstanceCatalog.ContainsPath(plan.Root.FullPath, host.FullPath)) return false;
            for (var dir = new DirectoryInfo(host.FullPath); dir != null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "level.dat"))) return false;
            return true;
        }
        bool SameVolume(RootRef host) => host.PhysicalKey is { Length: >= 16 } key &&
            plan.Root.PhysicalKey.StartsWith(key[..16], StringComparison.Ordinal);
        var fallback = Path.Combine(".xml-recovery", "world-downloads", task.RootId.ToString("N"), plan.Root.RootId.ToString("N"));
        bool canUseInstance = SameVolume(target.GameRoot) && OutsideWorld(target.GameRoot);
        if (canUseInstance)
        {
            // The task folder may become eligible again after a restart. Keep an already owned stage.
            var candidate = Path.Combine(target.GameRoot.FullPath, fallback);
            if (Directory.Exists(candidate) && AtomicJsonStore.Read(StageRecord(plan), DownloadJsonContext.Default.RootRef)?.PhysicalKey is { } savedKey &&
                RootAccess.Inspect(candidate).PhysicalKey == savedKey)
                return (target.GameRoot, fallback);
        }
        if (SameVolume(task) && OutsideWorld(task))
            return (task, "staging-" + plan.Root.RootId.ToString("N"));
        if (canUseInstance)
            return (target.GameRoot, fallback);
        throw new IOException("此世界所在卷没有可核对的世界外任务暂存位置。");
    }
    internal static bool IsCleanupStage(DownloadPlan plan, RootRef stage)
    {
        if (RootAccess.Inspect(stage.FullPath) != stage) return false;
        if (InstanceCatalog.SamePath(stage.FullPath, Path.Combine(plan.Root.FullPath, StageRelative(plan.TaskId))))
            return RootAccess.Refresh(plan.Root).Status == RootStatus.Available;
        var (host, relative) = StageLocation(plan);
        return InstanceCatalog.SamePath(stage.FullPath, RootAccess.Child(host, relative));
    }
    private static async Task<(string Path, IDisposable Pin)> PinStageAsync(DownloadPlan plan, CancellationToken ct)
    {
        var (host, relative) = StageLocation(plan);
        string stage = RootAccess.Child(host, relative);
        using var parent = RootAccess.PinChild(host, relative, true);
        string record = StageRecord(plan);
        var actual = RootAccess.Inspect(stage);
        var saved = AtomicJsonStore.Read(record, DownloadJsonContext.Default.RootRef);
        if (host != plan.Root && actual.Status == RootStatus.Missing && saved?.PhysicalKey is { } key)
        {
            string legacy = RootAccess.Child(plan.Root, StageRelative(plan.TaskId));
            if (RootAccess.Inspect(legacy).PhysicalKey != key)
                throw new IOException("原任务暂存目录已失联，请核对原位置。");
            if (!Adapters.TryGetValue(plan.Kind, out var adapter) || adapter is not IDownloadCommitGuard guard)
                throw new IOException("需要世界写入保护才能迁移原数据包暂存。");
            using var lease = await RootAccess.AcquireAsync(plan.TaskId, [plan.Target!],
                [new RootClaim(plan.Root, "", RootScope.Tree, RootAccessMode.Write)], ct);
            using var stopped = guard.HoldForCommit(plan, ct);
            Directory.CreateDirectory(Path.GetDirectoryName(stage)!);
            RootAccess.MoveDirectory(legacy, stage, key);
            // After a crash the receipt can still name the old location. The directory ID survives the rename.
        }
        if (saved == null)
        {
            if (Directory.Exists(stage) && Directory.EnumerateFileSystemEntries(stage).Any()) throw new IOException("无法核对已有暂存目录的归属。");
            Directory.CreateDirectory(stage);
        }
        var pin = RootAccess.PinChild(host, relative);
        try
        {
            actual = RootAccess.Inspect(stage);
            if (actual.Status != RootStatus.Available) throw new IOException("暂存目录未就绪。");
            if (saved != null && (actual.PhysicalKey != saved.PhysicalKey || actual.RootId != saved.RootId))
                throw new IOException("暂存目录已更换，请核对原位置。");
            if (actual != saved) AtomicJsonStore.Update(record, DownloadJsonContext.Default.RootRef, _ => actual);
            return (stage, pin);
        }
        catch { pin.Dispose(); throw; }
    }
    private static string StageRecord(DownloadPlan plan) => Path.Combine(Folder(plan.TaskId), "stage-" + plan.Root.RootId.ToString("N") + ".json");

    public static long ReleaseStaging(Guid taskId)
    {
        var preview = CacheCleanupService.Preview(taskId);
        if (State(taskId).Phase is not (DownloadPhase.Completed or DownloadPhase.Canceled)) throw new IOException("任务仍可恢复，需要保留暂存。");
        return CacheCleanupService.Execute(preview, taskId).Released;
    }

    public static async Task SupplyAsync(Guid taskId, string fileId, string localFile, CancellationToken ct = default)
    {
        using var owner = Owner(taskId);
        var plan = ReadPlan(taskId);
        CheckTarget(plan);
        if (HasCommitEvidence(taskId) || State(taskId).Phase is DownloadPhase.Completed or DownloadPhase.Canceled) throw new IOException("任务已进入提交或已结束。");
        int i = Array.FindIndex(plan.Files, f => f.FileId == fileId);
        if (i < 0 || !VerifiedTransfer.HasDigest(plan.Files[i])) throw new IOException("没有可核对的文件摘要。");
        using var targetPin = RootAccess.PinChild(plan.Root, "");
        var (stage, handle) = await PinStageAsync(plan, ct);
        using var pin = handle;
        var temp = Path.Combine(stage, Guid.NewGuid().ToString("N") + ".supply");
        try
        {
            using (var input = File.OpenRead(localFile))
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { await input.CopyToAsync(output, ct).ConfigureAwait(false); output.Flush(true); }
            if (!await VerifiedTransfer.MatchesAsync(temp, plan.Files[i], ct).ConfigureAwait(false)) throw new InvalidDataException("所选文件与原清单大小或摘要不符。");
            File.Move(temp, Part(stage, i), true);
            Mark(taskId, DownloadPhase.Paused, "补件已核验，可继续任务。");
        }
        finally { File.Delete(temp); }
    }
}
