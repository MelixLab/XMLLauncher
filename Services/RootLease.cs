using System.Collections.Concurrent;
using System.Diagnostics;

namespace LinxLauncher.Services;

public enum RootScope { GameData, Tree }
public enum RootAccessMode { Read, Write }
public sealed record RootClaim(RootRef Root, string RelativePath, RootScope Scope, RootAccessMode Mode);
internal sealed record LeaseClaim(string[] Aliases, RootScope Scope, RootAccessMode Mode, bool SharedLayout);
internal sealed record LeaseState(Guid OperationId, LeaseClaim[] Claims, int? ProcessId, long? ProcessStart);

public sealed class RootLease : IDisposable
{
    private static readonly ConcurrentDictionary<Guid, RootLease> Held = new();
    private readonly Guid _operationId;
    private readonly InstanceTarget[] _expected;
    private readonly LeaseClaim[] _claims;
    private readonly string _file;
    private FileStream? _handle;
    internal RootLease(Guid operationId, string file, FileStream handle, InstanceTarget[] expected, LeaseClaim[] claims)
    {
        _operationId = operationId;
        _file = file;
        _handle = handle;
        _expected = expected;
        _claims = claims;
        if (!Held.TryAdd(operationId, this)) throw new IOException("操作标识已有本进程租约。");
    }

    internal static T WithHeldClaims<T>(Guid operationId, InstanceTarget? expected, Func<LeaseClaim[], T> action)
    {
        if (!Held.TryGetValue(operationId, out var lease)) throw new IOException("提交迁移需要持有本操作的源和目标租约。");
        lock (lease)
        {
            if (lease._handle == null || expected != null && !lease._expected.Any(t => InstanceCatalog.SameMapping(t, expected)))
                throw new IOException("租约期间未确认此实例的源修订。");
            return action(lease._claims);
        }
    }

    /// <summary>Record Java before acknowledging startup. A recorder crash leaves its running game protected.</summary>
    public void TrackProcess(Process process)
    {
        lock (this)
        {
            ObjectDisposedException.ThrowIf(_handle == null, this);
            using var gate = RootAccess.Coordinator();
            var started = process.StartTime.ToUniversalTime().Ticks;
            AtomicJsonStore.Update(_file, AppJsonContext.Default.LeaseState, state =>
            {
                if (state == null) throw new IOException("目录租约记录已丢失。");
                if (state.ProcessId.HasValue && (state.ProcessId != process.Id || state.ProcessStart != started))
                    throw new IOException("租约已交给其他游戏进程。");
                return state with { ProcessId = process.Id, ProcessStart = started };
            });
        }
    }

    public void Dispose()
    {
        lock (this)
        {
            if (_handle == null) return;
            Held.TryRemove(_operationId, out _);
            _handle.Dispose();
            _handle = null;
        }
        // The coordinator reaps the record only after checking any recorded Java process.
    }
}

public static partial class RootAccess
{
    // Portable launchers with different app-data roots still coordinate writes to a common physical library.
    // This per-user store contains only operation/physical path claims and process identities.
    internal static string LeaseDirectory { get; } = Environment.GetEnvironmentVariable("XML_LAUNCHER_COORDINATION_ROOT") is { Length: > 0 } path
        ? RootAccess.Normalize(path) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XMLLauncher.Coordination", "v1");
    internal static FileStream Coordinator() => AtomicJsonStore.Lock(Path.Combine(LeaseDirectory, "coordinator.lock"));

    static partial void CheckDownloadCommit(Guid operationId, LeaseClaim[] desired);

    public static ValueTask<RootLease> AcquireAsync(Guid operationId, IReadOnlyList<InstanceTarget> expected,
        IReadOnlyList<RootClaim> claims, CancellationToken ct) => new(Task.Run(() =>
    {
        if (operationId == Guid.Empty || claims.Count == 0) throw new ArgumentException("操作和目录声明不能为空。");
        using var gate = Coordinator();
        InstanceCatalog.CheckReadable();
        ct.ThrowIfCancellationRequested();
        var frozen = expected.ToArray();
        foreach (var target in frozen) InstanceCatalog.ValidateForLease(operationId, target);
        var desired = claims.Select(claim => Describe(claim, frozen)).OrderBy(x => x.Aliases[0], StringComparer.Ordinal).ToArray();
        CheckDownloadCommit(operationId, desired);
        foreach (var (path, old) in LeaseRecords())
        {
            if (!InUse(path, old))
            {
                File.Delete(path + ".live");
                File.Delete(path + ".bak");
                File.Delete(path + ".known");
                File.Delete(path);
                File.Delete(path + ".lock");
                continue;
            }
            if (old.OperationId == operationId || old.Claims.Any(a => desired.Any(b => Conflicts(a, b))))
                throw new IOException($"目录正在被操作 {old.OperationId} 使用，请在操作结束后重试。");
        }
        var file = Path.Combine(LeaseDirectory, operationId.ToString("N") + ".json");
        var owner = new FileStream(file + ".live", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            AtomicJsonStore.WriteLocked(file, new LeaseState(operationId, desired, null, null), AppJsonContext.Default.LeaseState);
            return new RootLease(operationId, file, owner, frozen, desired);
        }
        catch { owner.Dispose(); File.Delete(file + ".live"); throw; }
    }, ct));

    // The caller holds Coordinator throughout enumeration and any dependent registration.
    private static IEnumerable<(string Path, LeaseState State)> LeaseRecords()
    {
        var candidates = Directory.EnumerateFiles(LeaseDirectory)
            .Where(p => p.EndsWith(".json", StringComparison.Ordinal) || p.EndsWith(".json.bak", StringComparison.Ordinal) || p.EndsWith(".json.live", StringComparison.Ordinal) || p.EndsWith(".json.known", StringComparison.Ordinal))
            .Select(p => p.EndsWith(".json", StringComparison.Ordinal) ? p : Path.ChangeExtension(p, null)!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var path in candidates)
        {
            var state = AtomicJsonStore.Read(path, AppJsonContext.Default.LeaseState) ?? throw new IOException("目录租约记录不可读。");
            if (state.OperationId == Guid.Empty || state.OperationId.ToString("N") != Path.GetFileNameWithoutExtension(path) ||
                state.Claims is not { Length: > 0 } || state.Claims.Any(c => c?.Aliases is not { Length: > 0 } ||
                c.Aliases.Any(string.IsNullOrWhiteSpace) || !Enum.IsDefined(c.Scope) || !Enum.IsDefined(c.Mode)) ||
                (state.ProcessId == null) != (state.ProcessStart == null)) throw new InvalidDataException("目录租约身份或声明缺失，已保留现场。");
            yield return (path, state);
        }
    }

    internal static LeaseClaim[] LiveWriteClaims() => LeaseRecords().Where(p => InUse(p.Path, p.State))
        .SelectMany(p => p.State.Claims).Where(c => c.Mode == RootAccessMode.Write).ToArray();

    internal static bool DiscoveryReserved(RootRef definition, LeaseClaim[] writers)
    {
        if (writers.Length == 0) return false;
        var read = Describe(new RootClaim(definition, "", RootScope.Tree, RootAccessMode.Read), []);
        return writers.Any(writer => Conflicts(writer, read));
    }

    internal static void RequireTreeClaim(LeaseClaim[] held, RootRef library, string relative, RootAccessMode mode, bool movedSource = false)
    {
        var required = Describe(new RootClaim(library, relative, RootScope.Tree, mode), []);
        if (!held.Any(c => c.Scope == RootScope.Tree && (mode == RootAccessMode.Read || c.Mode == RootAccessMode.Write) &&
            (movedSource ? c.Aliases : c.Aliases[^1..]).Any(parent => required.Aliases.Any(child => parent == child || Covers(c, parent, child)))))
            throw new IOException($"迁移租约未覆盖所需的目录访问：{Path.Combine(library.FullPath, relative)}");
    }

    private static bool InUse(string path, LeaseState state)
    {
        try { using var probe = new FileStream(path + ".live", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { return true; }
        if (state.ProcessId is not int pid) return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == state.ProcessStart;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
    }

    private static LeaseClaim Describe(RootClaim claim, IReadOnlyList<InstanceTarget> expected)
    {
        var path = Child(claim.Root, claim.RelativePath);
        if (claim.Mode == RootAccessMode.Write && File.Exists(path))
        {
            using var checkedFile = PinWriteTarget(claim.Root, claim.RelativePath);
        }
        // Include each existing physical ancestor. This also covers alternate drive letters and a future leaf.
        var aliases = new List<string>();
        foreach (var parent in Ancestors(path))
        {
            using var pins = Pin(parent, allowMissing: true);
            if (pins.Handles.Count != Ancestors(parent).Count()) break;
            var relative = Path.GetRelativePath(parent, path);
            aliases.Add(Identity(pins.Handles[^1]) + (relative == "." ? "" : "\\" + relative.ToUpperInvariant()));
        }
        if (aliases.Count == 0) throw new IOException($"无法识别目录：{path}");
        var shared = expected.Any(t => t.LibraryRoot.PhysicalKey == claim.Root.PhysicalKey) && claim.RelativePath.Length == 0;
        return new LeaseClaim(aliases.ToArray(), claim.Scope, claim.Mode, shared);
    }

    private static bool Conflicts(LeaseClaim a, LeaseClaim b)
    {
        if (a.Mode == RootAccessMode.Read && b.Mode == RootAccessMode.Read) return false;
        foreach (var left in a.Aliases)
            foreach (var right in b.Aliases)
                if (left == right || Covers(a, left, right) || Covers(b, right, left)) return true;
        return false;
    }

    private static bool Covers(LeaseClaim ancestor, string parent, string child)
    {
        if (!child.StartsWith(parent + "\\", StringComparison.Ordinal)) return false;
        if (ancestor.Scope == RootScope.Tree || !ancestor.SharedLayout) return true;
        var first = child[(parent.Length + 1)..].Split('\\', 2)[0];
        return first is not ("VERSIONS" or "ASSETS" or "LIBRARIES" or ".XML-RECOVERY");
    }
}
