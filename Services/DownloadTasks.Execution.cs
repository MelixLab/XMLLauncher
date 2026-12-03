using System.Security.Cryptography;
using System.Runtime.ExceptionServices;

namespace LinxLauncher.Services;

public static partial class DownloadTasks
{
    private sealed class ManualFileException(string id, string name) : IOException($"需要手动补齐 {name}") { public string FileId => id; }
    private sealed class TargetException(Exception inner) : IOException(inner.Message, inner);

    public static Task RunAsync(Guid taskId, IProgress<InstallProgress>? progress = null, CancellationToken ct = default) =>
        Task.Run(() => ExecuteAsync(taskId, progress, ct), ct);

    private static async Task ExecuteAsync(Guid id, IProgress<InstallProgress>? progress, CancellationToken external)
    {
        using var activity = UpdateService.HoldDownloadActivity();
        using var launcher = GameSession.KeepLauncherOpen("下载任务");
        bool joined = false;
        FileStream handle;
        while (true)
        {
            external.ThrowIfCancellationRequested();
            try { handle = Owner(id); break; }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { joined = true; await Task.Delay(150, external); }
        }
        using var owner = handle;
        var state = State(id);
        if (joined && state.Phase is DownloadPhase.Failed or DownloadPhase.Paused or DownloadPhase.Manual or DownloadPhase.TargetChanged or DownloadPhase.Interrupted)
            throw new IOException(state.Detail ?? "原任务已停止，请查看下载中心。");
        if (state.Phase == DownloadPhase.Completed) return;
        if (state.Phase == DownloadPhase.Canceled || (state.Request == "cancel" && !HasCommitEvidence(id))) throw new InvalidOperationException("任务已取消。");
        var manifest = ReadManifest(id);
        var plan = manifest.Plan;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(external);
        var ct = cts.Token;
        if (!Workers.TryAdd(id, cts)) throw new IOException("任务正在执行。");
        using var monitorStop = new CancellationTokenSource();
        Task monitor = Task.CompletedTask;
        Exception? commandError = null;
        bool slot = false;
        try
        {
            var starting = Change(id, s =>
            {
                bool resume = s.Phase != DownloadPhase.Queued && s.Updated == state.Updated && s.Request == state.Request;
                return s with { Request = resume ? null : s.Request, Detail = null, SourceHost = null, FileId = null, CanSupply = null };
            });
            if (starting.Request != null) cts.Cancel();
            monitor = ObserveCommandsAsync(id, cts, monitorStop.Token, error => Volatile.Write(ref commandError, error));
            ct.ThrowIfCancellationRequested();
            try { Validate(plan); } catch (IOException ex) { throw new TargetException(ex); }
            IDownloadPlanAdapter? adapter = null;
            if (plan.Kind != "files" && !Adapters.TryGetValue(plan.Kind, out adapter)) throw new IOException("当前版本尚未载入任务的来源适配器：" + plan.Kind);
            using var targetPin = RootAccess.PinChild(plan.Root, "");
            var (stage, pin) = await PinStageAsync(plan, ct);
            using var stagePin = pin;
            var journal = AtomicJsonStore.Read(Journal(id), DownloadJsonContext.Default.CommitJournal);
            if (journal == null && File.Exists(Path.Combine(Folder(id), "registration")))
                throw new InvalidDataException("登记中的提交清单缺失，请核对原记录与备份。");
            if (journal == null)
            {
                Mark(id, DownloadPhase.Transfer);
                if (adapter != null) await adapter.ValidateAsync(plan, ct);
            }
            if (journal == null && adapter is IDownloadPlanBuilder builder && !manifest.Expanded)
            {
                var expanded = await builder.BuildAsync(plan, ct);
                if (expanded.TaskId != id || expanded.Target != plan.Target || expanded.Root != plan.Root || expanded.Kind != plan.Kind)
                    throw new InvalidDataException("展开计划改变了原任务身份或目标。");
                Validate(expanded);
                plan = expanded;
                using (RootAccess.Coordinator())
                    AtomicJsonStore.Update(Manifest(id), DownloadJsonContext.Default.DownloadManifest, _ => new(1, expanded, true));
                Change(id, s => s with { Total = plan.Files.Length });
            }
            await Slots.WaitAsync(ct); slot = true;
            var entries = journal?.Files ?? await PrepareAsync(plan, stage, progress, ct);
            if (journal != null && (journal.RootId != plan.Root.RootId || journal.TaskId != id || entries.Length != plan.Files.Length ||
                entries.Where((e, index) => e.Index != index || e.Sha256 == null || !ValidHash(e.Sha256, 64)).Any())) throw new InvalidDataException("提交记录与冻结的任务不符。");
            var claims = new[] { new RootClaim(plan.Root, "", RootScope.Tree, RootAccessMode.Write) };
            Mark(id, DownloadPhase.Waiting);
            var lease = await WaitForTargetAsync(plan, claims, ct);
            using (lease)
            using (var guard = (adapter as IDownloadCommitGuard)?.HoldForCommit(plan, ct))
            {
                if (state.Phase == DownloadPhase.RollingBack || File.Exists(Path.Combine(Folder(id), "rollback")))
                {
                    await RollbackAsync(plan, stage, entries);
                    Mark(id, DownloadPhase.Failed, "已还原提交前的文件，可重试。");
                    throw new IOException("已还原提交前的文件，可重试。");
                }
                bool registering = File.Exists(Path.Combine(Folder(id), "registration"));
                if (!registering && adapter != null) await adapter.ValidateAsync(plan, ct);
                if (journal == null)
                {
                    ct.ThrowIfCancellationRequested();
                    AtomicJsonStore.Update(Journal(id), DownloadJsonContext.Default.CommitJournal, _ => new(id, plan.Root.RootId, entries));
                }
                RootAccess.ProtectDownloadCommit(id, claims[0], StatePath(id));
                // Once intent is durable, cancellation waits until files and registration agree.
                Mark(id, DownloadPhase.Committing);
                try
                {
                    // Version discovery recognizes a profile as an installation. Publish definitions last.
                    var order = plan.Kind == "game" ? entries.OrderBy(e => IsProfile(plan.Files[e.Index].RelativePath)).AsEnumerable() : entries;
                    foreach (var entry in order) await PublishAsync(plan, stage, entry);
                    foreach (var entry in entries)
                    {
                        var f = plan.Files[entry.Index];
                        string dest = RootAccess.Child(plan.Root, f.RelativePath);
                        if (!await SameAsync(dest, entry.Sha256) || !await VerifiedTransfer.MatchesAsync(dest, f, CancellationToken.None)) throw new IOException($"落盘核验失败：{f.RelativePath}");
                    }
                }
                catch when (!registering)
                {
                    WriteMarker(Path.Combine(Folder(id), "rollback"));
                    Mark(id, DownloadPhase.RollingBack);
                    await RollbackAsync(plan, stage, entries);
                    throw;
                }
                WriteMarker(Path.Combine(Folder(id), "registration"));
                Mark(id, DownloadPhase.Registering);
                // Discovery ignores all live writers, including this installer. Its durable commit claim
                // continues to exclude other writers while the catalog registers the fully verified profile.
                if (adapter is GameDownloadAdapter) lease.Dispose();
                if (adapter != null) await adapter.CompleteAsync(plan, CancellationToken.None);
                string? summary = adapter is GameDownloadAdapter ? GameDownloadAdapter.Outcome(plan) : null;
                Change(id, s => s with { Phase = DownloadPhase.Completed, Verified = entries.Length, Detail = summary, Request = null });
                try { RootAccess.ReleaseDownloadCommit(id); }
                catch (IOException ex) { Log.Warn("已完成任务的占用记录等待下次清理：" + ex.Message); }
            }
        }
        catch (Exception ex)
        {
            var controlError = Volatile.Read(ref commandError);
            var failure = ex as DownloadFileException;
            string? fileId = (ex as ManualFileException)?.FileId ?? failure?.FileId;
            bool beforeCommit = !HasCommitEvidence(id);
            bool canSupply = beforeCommit && fileId != null && plan.Files.Any(f => f.FileId == fileId && VerifiedTransfer.HasDigest(f));
            bool stopped = beforeCommit && ex is OperationCanceledException && ct.IsCancellationRequested;
            var terminal = Change(id, s =>
            {
                var (phase, detail) = ex switch
                {
                    ManualFileException => (DownloadPhase.Manual, ex.Message),
                    TargetException => (DownloadPhase.TargetChanged, ex.Message),
                    _ when stopped && s.Request == "cancel" => (DownloadPhase.Canceled, "已取消任务。"),
                    _ when stopped && s.Request == "pause" => (DownloadPhase.Paused, "已暂停，可继续原任务。"),
                    OperationCanceledException when controlError != null => (DownloadPhase.Failed, $"读取任务控制状态失败，可重试：{controlError.Message}"),
                    _ when stopped && external.IsCancellationRequested => (DownloadPhase.Interrupted, "调用方已中断，可继续原任务。"),
                    OperationCanceledException => (DownloadPhase.Failed, "操作意外中断，可重试。"),
                    _ => (DownloadPhase.Failed, ex.Message)
                };
                return s with { Phase = phase, Detail = detail, FileId = fileId ?? (stopped ? s.FileId : null),
                    SourceHost = failure?.SourceHost ?? (stopped ? s.SourceHost : null),
                    CanSupply = canSupply, Request = null };
            });
            if (ex is OperationCanceledException && terminal.Phase == DownloadPhase.Failed)
                throw new IOException(terminal.Detail, controlError ?? ex);
            throw;
        }
        finally
        {
            monitorStop.Cancel(); await monitor;
            Workers.TryRemove(id, out _);
            if (slot) Slots.Release();
        }
    }
    private static async Task ObserveCommandsAsync(Guid id, CancellationTokenSource worker, CancellationToken stop, Action<Exception> reportError)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(400));
            var busy = new System.Diagnostics.Stopwatch();
            while (await timer.WaitForNextTickAsync(stop))
            {
                try
                {
                    if (State(id, stop).Request is "pause" or "cancel") { worker.Cancel(); break; }
                    busy.Reset();
                }
                catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 && busy.Elapsed < TimeSpan.FromSeconds(5))
                { busy.Start(); }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) { reportError(ex); worker.Cancel(); }
    }
    private static async Task<RootLease> WaitForTargetAsync(DownloadPlan plan, RootClaim[] claims, CancellationToken ct)
    {
        InstanceTarget[] expected = plan.Target == null ? [] : [plan.Target];
        while (true)
        {
            try { return await RootAccess.AcquireAsync(plan.TaskId, expected, claims, ct); }
            catch (IOException)
            {
                try { CheckTarget(plan); } catch (IOException targetError) { throw new TargetException(targetError); }
                if (!RootAccess.HasConflictingLiveWriter(claims[0], expected)) throw;
                await Task.Delay(750, ct);
            }
        }
    }
    private static bool IsProfile(string relative) => relative.StartsWith("versions/", StringComparison.OrdinalIgnoreCase) && relative.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    private static void WriteMarker(string path)
    {
        using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        stream.Flush(true);
    }
    internal static async Task<string> FingerprintAsync(string path, CancellationToken ct)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(input, ct));
    }
    private static async Task<bool> SameAsync(string path, string? sha256) => sha256 != null && File.Exists(path) &&
        (await FingerprintAsync(path, CancellationToken.None)).Equals(sha256, StringComparison.OrdinalIgnoreCase);

    private static async Task<CommitFile[]> PrepareAsync(DownloadPlan plan, string stage, IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        var entries = new CommitFile[plan.Files.Length];
        long total = plan.Files.Sum(f => f.Size ?? 0), bytes = 0, received = 0;
        Change(plan.TaskId, s => s with { Verified = 0, VerifiedBytes = 0, TotalBytes = total, ReceivedBytes = 0 });
        int count = 0;
        var tick = System.Diagnostics.Stopwatch.StartNew();
        var gate = new object();
        var options = new ParallelOptions { MaxDegreeOfParallelism = Http.TransferLimit, CancellationToken = ct };
        ExceptionDispatchInfo? firstFailure = null;
        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, entries.Length), options, async (i, token) =>
            {
                try { await PrepareFileAsync(i, token); }
                catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    var file = plan.Files[i];
                    Exception cause = ex switch
                    {
                        ManualFileException => ex,
                        DownloadFileException failure when failure.FileId == file.FileId => failure,
                        DownloadFileException failure => new DownloadFileException(file.FileId, failure.SourceHost,
                            $"{file.RelativePath}：{failure.Message}", failure),
                        OperationCanceledException => new DownloadFileException(file.FileId, null, $"{file.RelativePath} 的传输意外中断，可重试。", ex),
                        _ => new DownloadFileException(file.FileId, null, $"{file.RelativePath}：{ex.Message}", ex)
                    };
                    // Record the cause before ForEachAsync cancels the other iterations.
                    Interlocked.CompareExchange(ref firstFailure, ExceptionDispatchInfo.Capture(cause), null);
                    throw;
                }
            });
        }
        catch when (firstFailure != null) { firstFailure.Throw(); }
        return entries;

        async ValueTask PrepareFileAsync(int i, CancellationToken token)
        {
            var f = plan.Files[i];
            var dest = RootAccess.Child(plan.Root, f.RelativePath);
            var staged = Part(stage, i);
            string? sourceHost = null;
            void Receive(long n)
            {
                lock (gate)
                {
                    received += n;
                    if (tick.ElapsedMilliseconds < 1000) return;
                    tick.Restart();
                    Change(plan.TaskId, s => s with { Verified = count, VerifiedBytes = bytes, ReceivedBytes = received,
                        SourceHost = sourceHost, FileId = f.FileId, Detail = f.RelativePath });
                    progress?.Report(new() { Stage = "传输", CurrentFile = f.RelativePath, DoneBytes = bytes, TotalBytes = total,
                        DoneFiles = count, TotalFiles = entries.Length, Message = $"本次已接收 {GameInstaller.FormatSize(received)}" });
                }
            }
            bool reuse = VerifiedTransfer.HasDigest(f) && await VerifiedTransfer.MatchesAsync(dest, f, token);
            string source = reuse ? dest : staged;
            string localReceipt = staged + ".sha256";
            string? localHash = !VerifiedTransfer.HasDigest(f) && File.Exists(localReceipt) ? await File.ReadAllTextAsync(localReceipt, token) : null;
            if (!reuse)
            {
                if (File.Exists(dest) && !await SameAsync(dest, f.ExpectedOldSha256)) throw new IOException($"目标已有不同的文件，请重新确认：{f.RelativePath}");
                if (!(VerifiedTransfer.HasDigest(f) ? await VerifiedTransfer.MatchesAsync(staged, f, token) : await SameAsync(staged, localHash)))
                {
                    IReadOnlyList<string> urls = f.Url == null ? [] : [f.Url];
                    if (Adapters.TryGetValue(plan.Kind, out var adapter) && adapter is IDownloadFileSource sourceAdapter)
                        urls = await sourceAdapter.ResolveUrlsAsync(plan, f, token);
                    if (urls.Count == 0) throw new ManualFileException(f.FileId, f.RelativePath);
                    IOException? last = null;
                    foreach (var url in urls)
                    {
                        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
                            (uri.Scheme != "https" && !(uri.IsLoopback && uri.Scheme == "http"))) throw new InvalidDataException("来源返回了不受支持的地址。");
                        try { await Http.DownloadFileAsync(f with { Url = url }, staged, Receive, token, sourceChanged: host => sourceHost = host); last = null; break; }
                        catch (IOException ex) { last = ex; }
                    }
                    if (last != null) ExceptionDispatchInfo.Throw(last);
                }
            }
            var receipt = await FingerprintAsync(source, token);
            if (!VerifiedTransfer.HasDigest(f)) await File.WriteAllTextAsync(localReceipt, receipt, token);
            entries[i] = new(i, receipt, !reuse);
            lock (gate)
            {
                count++; bytes += f.Size ?? 0;
                if (count == entries.Length || tick.ElapsedMilliseconds >= 1000)
                {
                    tick.Restart();
                    progress?.Report(new() { Stage = "文件核对", CurrentFile = f.RelativePath, DoneBytes = bytes, TotalBytes = total, DoneFiles = count, TotalFiles = entries.Length });
                    Change(plan.TaskId, s => s with { Verified = count, VerifiedBytes = bytes, ReceivedBytes = received, TotalBytes = total, SourceHost = sourceHost ?? s.SourceHost, FileId = f.FileId, Detail = f.RelativePath });
                }
            }
        }
    }
    private static async Task PublishAsync(DownloadPlan plan, string stage, CommitFile entry)
    {
        var file = plan.Files[entry.Index];
        var dest = RootAccess.Child(plan.Root, file.RelativePath);
        if (await SameAsync(dest, entry.Sha256)) return;
        string staged = Part(stage, entry.Index), backup = Backup(stage, entry.Index);
        if (!entry.Publish || !await SameAsync(staged, entry.Sha256)) throw new IOException("已核验的文件发生变化：" + file.RelativePath);
        string parent = Path.GetDirectoryName(dest)!;
        using var existing = RootAccess.Pin(parent, true);
        Directory.CreateDirectory(parent);
        using var pin = RootAccess.Pin(parent);
        using (RootAccess.PinWriteTarget(plan.Root, file.RelativePath)) { }
        if (File.Exists(dest))
        {
            if (File.Exists(backup) || !await SameAsync(dest, file.ExpectedOldSha256)) throw new IOException("提交前原文件已改变：" + file.RelativePath);
            File.Replace(staged, dest, backup);
        }
        else
        {
            if (file.ExpectedOldSha256 != null) throw new IOException("原文件已移除：" + file.RelativePath);
            File.Move(staged, dest);
        }
    }
    private static async Task RollbackAsync(DownloadPlan plan, string stage, CommitFile[] entries)
    {
        foreach (var entry in entries.Reverse().Where(e => e.Publish))
        {
            var file = plan.Files[entry.Index];
            var dest = RootAccess.Child(plan.Root, file.RelativePath);
            string backup = Backup(stage, entry.Index), staged = Part(stage, entry.Index);
            if (File.Exists(staged)) continue; // Move/Replace has not run, or was already reversed.
            if (!await SameAsync(dest, entry.Sha256)) throw new IOException("回滚时检测到外部变更，已保留原件：" + dest);
            using var parents = RootAccess.Pin(Path.GetDirectoryName(dest)!);
            if (file.ExpectedOldSha256 != null)
            {
                if (!await SameAsync(backup, file.ExpectedOldSha256)) throw new IOException("原文件的恢复副本需要核对：" + backup);
                File.Replace(backup, dest, staged);
            }
            else File.Move(dest, staged);
        }
        File.Delete(Journal(plan.TaskId) + ".bak"); File.Delete(Journal(plan.TaskId) + ".known"); File.Delete(Journal(plan.TaskId));
        File.Delete(Path.Combine(Folder(plan.TaskId), "rollback"));
        RootAccess.ReleaseDownloadCommit(plan.TaskId);
    }
}
