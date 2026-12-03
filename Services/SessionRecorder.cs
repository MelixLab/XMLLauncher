using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace LinxLauncher.Services;

internal static class SessionRecorder
{
    internal const string Switch = "--record-session";
    private const string Protocol = "XML-SESSION/2";
    [DllImport("kernel32.dll")] private static extern bool QueryUnbiasedInterruptTime(out ulong awakeTicks);
    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32.dll")] private static extern uint GetFileType(IntPtr handle);

    // ReplaceFile briefly opens the journal for writing. If that overlaps a strict read,
    // wait on the same per-session gate as Change, then read the newly committed version.
    internal static SessionRecord? ReadSnapshot(Guid id)
    {
        try { return SessionHistory.Read(id); }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
        {
            using var gate = AtomicJsonStore.Lock(Path.Combine(SessionHistory.Folder(id), "session.json.lock"));
            return SessionHistory.Read(id);
        }
    }

    internal static async Task<int> RunChildAsync(Guid id)
    {
        if (GetFileType(GetStdHandle(-10)) != 3 || GetFileType(GetStdHandle(-11)) != 3) return 2;
        using var input = Console.OpenStandardInput();
        using var reply = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        try
        {
            await reply.WriteLineAsync($"{Protocol} {id:N}");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var size = new byte[4];
            await input.ReadExactlyAsync(size, timeout.Token);
            var count = BinaryPrimitives.ReadInt32BigEndian(size);
            if (count is <= 0 or > 4194304) return 2;
            var bytes = new byte[count];
            await input.ReadExactlyAsync(bytes, timeout.Token);
            var plan = JsonSerializer.Deserialize(bytes, SessionJsonContext.Default.JavaLaunchPlan);
            Array.Clear(bytes);
            var r = ReadSnapshot(id);
            if (r == null || r.Terminal || r.JavaPid != null || plan?.SessionId != id ||
                r.CandidatePid != Environment.ProcessId || r.CandidateCreatedUtc != SessionHistory.ThisProcessStart) return 2;
            await RunOwnedAsync(r, plan, started =>
            {
                try { reply.WriteLine($"{Protocol} {id:N} {started.JavaPid} {started.JavaCreatedUtc!.Value.UtcTicks}"); }
                catch (IOException) { /* The journal is authoritative if the UI disconnected. */ }
            }, async () =>
            {
                await reply.WriteLineAsync($"{Protocol} {id:N} ARMED");
                var commit = new byte[1];
                await input.ReadExactlyAsync(commit, timeout.Token);
                if (commit[0] != 1) throw new OperationCanceledException("启动请求已撤回。");
                var owned = ReadSnapshot(id);
                if (owned == null || owned.Terminal || owned.JavaPid != null || owned.OwnerPid != Environment.ProcessId ||
                    owned.OwnerCreatedUtc != SessionHistory.ThisProcessStart) throw new IOException("本次记录所有权已变更。");
                return owned;
            });
            return 0;
        }
        catch (Exception ex)
        {
            try { await reply.WriteLineAsync("ERROR " + ex.Message.Split('\n')[0].TrimEnd()); } catch (IOException) { }
            return 2;
        }
    }

    // Only transfer ownership after the child has identified this attempt and protocol. EOF before the plan is complete cannot create Java.
    internal static async Task<(SessionRecord Record, bool Acknowledged)> HandOffAsync(SessionRecord record, JavaLaunchPlan plan,
        Action validate, CancellationToken ct)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath ?? throw new IOException("找不到启动器程序。"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        info.ArgumentList.Add(Switch);
        info.ArgumentList.Add(record.SessionId.ToString("N"));
        using var child = Process.Start(info) ?? throw new IOException("无法打开会话记录进程。");
        using var commands = child.StandardInput;
        using var acknowledgements = child.StandardOutput;
        using var diagnostics = child.StandardError;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var prefix = $"{Protocol} {record.SessionId:N}";
        if (await acknowledgements.ReadLineAsync(timeout.Token) != prefix) throw new IOException("记录进程握手失败。");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(plan, SessionJsonContext.Default.JavaLaunchPlan);
        if (bytes.Length > 4194304) throw new IOException("启动计划过大。");
        var size = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(size, bytes.Length);
        validate();
        ct.ThrowIfCancellationRequested();
        var candidate = SessionHistory.Change(record, r => r.JavaPid != null || r.OwnerPid != Environment.ProcessId
            ? throw new InvalidOperationException("该会话已创建游戏或已移交。") : r with
            { CandidatePid = child.Id, CandidateCreatedUtc = child.StartTime.ToUniversalTime(), Stage = "等待记录进程接手" });
        SessionRecord? owned = null;
        try
        {
            var pipe = commands.BaseStream;
            await pipe.WriteAsync(size, timeout.Token);
            await pipe.WriteAsync(bytes, timeout.Token);
            await pipe.FlushAsync(timeout.Token);
            var armed = await acknowledgements.ReadLineAsync(timeout.Token);
            if (armed != prefix + " ARMED") throw new IOException(armed?.StartsWith("ERROR ", StringComparison.Ordinal) == true
                ? armed[6..] : "记录进程未确认目录租约。");
            validate();
            ct.ThrowIfCancellationRequested();
            owned = SessionHistory.Change(candidate, r => r.CandidatePid != child.Id || r.JavaPid != null
                ? throw new IOException("本次记录候选进程已变更。") : r with
                { OwnerPid = child.Id, OwnerCreatedUtc = r.CandidateCreatedUtc!.Value, CandidatePid = null, CandidateCreatedUtc = null,
                    OwnerGeneration = r.OwnerGeneration + 1, Stage = "记录进程已接手" });
            await pipe.WriteAsync(new byte[] { 1 }, timeout.Token);
            await pipe.FlushAsync(timeout.Token);
            commands.Close();
            var ack = await acknowledgements.ReadLineAsync(timeout.Token);
            var snapshot = ReadSnapshot(record.SessionId)!;
            return (snapshot, snapshot.OwnerPid == owned.OwnerPid && snapshot.OwnerCreatedUtc == owned.OwnerCreatedUtc &&
                snapshot.OwnerGeneration == owned.OwnerGeneration && snapshot.JavaPid != null &&
                ack == $"{prefix} {snapshot.JavaPid} {snapshot.JavaCreatedUtc!.Value.UtcTicks}");
        }
        catch (Exception ex) when (owned != null && ex is (IOException or OperationCanceledException or InvalidOperationException))
        { return (owned, false); }
        finally { Array.Clear(bytes); }
    }

    internal static async Task RunOwnedAsync(SessionRecord record, JavaLaunchPlan plan, Action<SessionRecord> started,
        Func<Task<SessionRecord>>? authorize = null, bool childBackendSelected = false)
    {
        var clean = new SessionRedactor(record, plan.Secret);
        var target = record.Target!;
        try
        {
            using var updateActivity = UpdateService.HoldActivity();
            using var lease = await RootAccess.AcquireAsync(record.SessionId, [target], [
                new RootClaim(target.GameRoot, "", RootScope.GameData, RootAccessMode.Write),
                new RootClaim(target.VersionRoot, "", RootScope.Tree, RootAccessMode.Read),
                new RootClaim(target.LibraryRoot, Path.Combine("versions", RootAccess.Segment(plan.BaseVersionId)), RootScope.Tree, RootAccessMode.Read),
                new RootClaim(target.LibraryRoot, "libraries", RootScope.Tree, RootAccessMode.Read),
                new RootClaim(target.LibraryRoot, "assets", RootScope.Tree, RootAccessMode.Read)], default).ConfigureAwait(false);
            if (plan.EntryLogSupported)
            {
                var relative = SessionHistory.QuickPath(record.SessionId);
                if (File.Exists(RootAccess.Child(target.GameRoot, relative))) throw new IOException("本次进入记录路径已存在。");
                Directory.CreateDirectory(RootAccess.Child(target.GameRoot, "quickPlay"));
            }
            if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "Assets", "Launch", "xml", "launcher", "SessionMain.class")))
                throw new IOException("安装文件缺少游戏启动入口。");
            var selected = JavaService.Select(plan.Requirement, plan.JavaHome);
            if (selected.Runtime is not { } runtime) throw new IOException(selected.Message);
            var consoleJava = Path.Combine(runtime.Home, "bin", "java.exe");
            var psi = new ProcessStartInfo(File.Exists(consoleJava) ? consoleJava : runtime.Exe)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = target.GameRoot.FullPath,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var arg in plan.JvmArguments) psi.ArgumentList.Add(arg);
            psi.ArgumentList.Add("xml.launcher.SessionMain");
            using var log = new StreamWriter(new FileStream(SessionHistory.Output(record.SessionId), FileMode.Append,
                FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false)) { AutoFlush = true };
            if (authorize != null) record = await authorize().ConfigureAwait(false);
            const string hostSession = "XML_LAUNCHER_HOST_SESSION";
            if (childBackendSelected && record.Policy == AfterLaunchPolicy.Embedded && record.SessionId == plan.SessionId)
                psi.Environment[hostSession] = record.SessionId.ToString("N");
            else
                psi.Environment.Remove(hostSession);
            using var process = Process.Start(psi) ?? throw new IOException("Java 进程创建失败。");
            var crashReports = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? outputError = null;
            async Task Drain(StreamReader input, string channel)
            {
                try
                {
                    while (await input.ReadLineAsync().ConfigureAwait(false) is { } line)
                    {
                        const string marker = "Crash report saved to:";
                        int pos = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                        lock (log)
                        {
                            if (pos >= 0 && crashReports.Count < 4)
                                crashReports.Add(line[(pos + marker.Length)..].Replace("#@!@#", "").Trim());
                            try { log.WriteLine($"[{channel}] {clean.Clean(line)}"); }
                            catch (IOException ex) { outputError = clean.Clean(ex.Message); }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException) { lock (log) outputError = clean.Clean(ex.Message); }
            }
            var streams = Task.WhenAll(Drain(process.StandardOutput, "stdout"), Drain(process.StandardError, "stderr"));
            try
            {
                lease.TrackProcess(process);
                record = SessionHistory.Change(record, r => r with { JavaPid = process.Id, JavaCreatedUtc = process.StartTime.ToUniversalTime(),
                    Stage = "等待游戏窗口", CheckpointUtc = process.StartTime.ToUniversalTime(), EntryLogSupported = plan.EntryLogSupported,
                    QuickTargetSupported = plan.QuickTargetSupported });
                // The JVM waits for these bytes. A dead recorder before TrackProcess cannot leave a running game.
                await WriteArgumentsAsync(process.StandardInput.BaseStream, plan).ConfigureAwait(false);
                process.StandardInput.Close();
                started(record);
            }
            catch
            {
                process.StandardInput.Close();
                // EOF aborts an incomplete SessionMain packet. If a complete packet got through,
                // Minecraft may already be saving a world; observe it until its real exit.
                if (record.EmbeddedChildRequired && record.JavaCreatedUtc is { } created)
                    record = await ObserveAsync(record, process, created).ConfigureAwait(false);
                else if (!record.EmbeddedChildRequired && !process.HasExited) process.Kill();
                await process.WaitForExitAsync().ConfigureAwait(false);
                await streams.ConfigureAwait(false);
                throw;
            }
            record = await ObserveAsync(record, process, record.JavaCreatedUtc!.Value).ConfigureAwait(false);
            // Descendants occasionally inherit the pipe. Capture EOF normally, cap the wait after this Java exits.
            if (await Task.WhenAny(streams, Task.Delay(5000)).ConfigureAwait(false) != streams)
            {
                process.StandardOutput.Dispose(); process.StandardError.Dispose();
                outputError = "Java 已退出，子进程仍占用输出管道。";
            }
            await streams.ConfigureAwait(false);
            foreach (var file in crashReports) CopyCrashReport(record, file, clean, log);
            if (outputError != null) log.WriteLine("[记录] " + outputError);
            lease.Dispose();
            await FinishAsync(record).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var safe = clean.Clean(ex.ToString());
            var current = ReadSnapshot(record.SessionId)!;
            if (current.OwnerPid != Environment.ProcessId || current.OwnerCreatedUtc != SessionHistory.ThisProcessStart)
                throw new IOException(clean.Clean(ex.Message));
            if (!current.Terminal)
            {
                // Keep the Java identity recoverable if storage or observation failed during the run.
                using var live = SessionHistory.OpenProcess(current.JavaPid, current.JavaCreatedUtc);
                SessionHistory.Change(current, r => r with { Error = safe, Stage = ex is OperationCanceledException && current.JavaPid == null ? "已取消" :
                    live == null ? "启动或记录失败" : "观察中断",
                    Terminal = live == null, ObservationInterrupted = live != null || r.JavaPid != null && r.ExitUtc == null,
                    OwnerPid = live != null ? 0 : r.OwnerPid });
            }
        }
    }

    private static async Task WriteArgumentsAsync(Stream stream, JavaLaunchPlan plan)
    {
        using var packet = new MemoryStream();
        void Number(int value) { Span<byte> buffer = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(buffer, value); packet.Write(buffer); }
        void Text(string value) { var bytes = Encoding.UTF8.GetBytes(value); Number(bytes.Length); packet.Write(bytes); }
        Number(0x584D4C31); Text(plan.MainClass); Number(plan.GameArguments.Count);
        foreach (var arg in plan.GameArguments) Text(arg);
        packet.Position = 0;
        await packet.CopyToAsync(stream).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    private static void CopyCrashReport(SessionRecord r, string path, SessionRedactor clean, TextWriter output)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) return;
            var relative = Path.Combine("crash-reports", RootAccess.Segment(Path.GetFileName(path)));
            var file = RootAccess.Child(r.Target!.GameRoot, relative);
            if (!string.Equals(Path.GetFullPath(path), file, StringComparison.OrdinalIgnoreCase) ||
                File.GetLastWriteTimeUtc(file) < r.JavaCreatedUtc!.Value.UtcDateTime) return;
            using var pin = RootAccess.PinChild(r.Target.GameRoot, relative);
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (input.Length > 4 * 1024 * 1024) { output.WriteLine("[记录] 游戏报告超过 4 MiB，详见实例的 crash-reports。"); return; }
            using var reader = new StreamReader(input);
            output.WriteLine("[游戏崩溃报告] " + clean.Clean(Path.GetFileName(file)));
            while (reader.ReadLine() is { } line) output.WriteLine(clean.Clean(line));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { output.WriteLine("[记录] 无法读取本次游戏报告。"); }
    }

    // Power callbacks provide UTC boundaries. Unbiased time verifies the amount of awake time between samples.
    private sealed class PowerBoundaries : IDisposable
    {
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate uint PowerCallback(IntPtr context, uint kind, IntPtr settings);
        [StructLayout(LayoutKind.Sequential)]
        private struct Subscription { public IntPtr Callback; public IntPtr Context; }
        [DllImport("powrprof.dll")]
        private static extern uint PowerRegisterSuspendResumeNotification(uint flags, ref Subscription callback, out IntPtr registration);
        [DllImport("powrprof.dll")] private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registration);
        private readonly PowerCallback _callback;
        private readonly IntPtr _registration;
        private readonly Queue<(DateTimeOffset At, bool Suspended)> _events = new();
        private bool _suspended;
        internal PowerBoundaries()
        {
            _callback = (_, kind, _) =>
            {
                if (kind is 4 or 18) lock (_events) _events.Enqueue((DateTimeOffset.UtcNow, kind == 4));
                return 0;
            };
            var sub = new Subscription { Callback = Marshal.GetFunctionPointerForDelegate(_callback) };
            PowerRegisterSuspendResumeNotification(2, ref sub, out _registration);
        }
        internal bool Add(List<SessionInterval> intervals, DateTimeOffset from, DateTimeOffset to, TimeSpan awake)
        {
            if (to <= from) return false;
            var segments = new List<(DateTimeOffset Start, DateTimeOffset End)>();
            var cursor = from;
            lock (_events)
            {
                while (_events.TryPeek(out var edge) && edge.At <= to)
                {
                    _events.Dequeue();
                    if (edge.At > cursor && !_suspended) segments.Add((cursor, edge.At));
                    if (edge.At > cursor) cursor = edge.At;
                    _suspended = edge.Suspended;
                }
                if (!_suspended && to > cursor) segments.Add((cursor, to));
            }
            var measured = TimeSpan.FromTicks(segments.Sum(s => (s.End - s.Start).Ticks));
            if ((measured - awake).Duration() > TimeSpan.FromMilliseconds(500)) return false;
            var zone = TimeZoneInfo.Local.Id;
            foreach (var segment in segments)
            {
                if (intervals.Count > 0 && intervals[^1].EndUtc == segment.Start && intervals[^1].TimeZoneId == zone)
                    intervals[^1] = intervals[^1] with { EndUtc = segment.End };
                else intervals.Add(new(segment.Start, segment.End, zone));
            }
            return true;
        }
        public void Dispose()
        {
            if (_registration != IntPtr.Zero) PowerUnregisterSuspendResumeNotification(_registration);
            GC.KeepAlive(_callback);
        }
    }

    internal static async Task<SessionRecord> ObserveAsync(SessionRecord r, Process p, DateTimeOffset from)
    {
        var intervals = new List<SessionInterval>(r.Intervals);
        var entries = new List<SessionEntry>(r.Entries);
        var exit = p.WaitForExitAsync();
        var last = from;
        var sample = DateTimeOffset.UtcNow;
        bool clock = QueryUnbiasedInterruptTime(out var awake);
        var saved = sample;
        bool interrupted = r.ObservationInterrupted;
        using var power = new PowerBoundaries();
        while (true)
        {
            await Task.WhenAny(exit, Task.Delay(750)).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            bool ended = exit.IsCompleted;
            var end = ended ? new DateTimeOffset(p.ExitTime.ToUniversalTime()) : now;
            bool nextClock = QueryUnbiasedInterruptTime(out var next);
            var observed = clock && nextClock && next >= awake ? TimeSpan.FromTicks((long)(next - awake)) : TimeSpan.Zero;
            var observedSegment = observed + (sample - last) - (now - end);
            if (end > last && (!clock || !nextClock || !power.Add(intervals, last, end, observedSegment))) interrupted = true;
            var window = r.WindowUtc;
            if (window == null && !ended)
            {
                try { p.Refresh(); if (p.MainWindowHandle != IntPtr.Zero) window = now; }
                catch (InvalidOperationException) { }
            }
            int entryCount = entries.Count;
            SessionHistory.CollectEntry(r, entries);
            if (ended || window != r.WindowUtc || entryCount != entries.Count || (now - saved).Duration().TotalSeconds >= 5)
            {
                r = SessionHistory.Change(r, old => old with { Intervals = intervals, Entries = entries, CheckpointUtc = end, ObservationInterrupted = interrupted,
                    WindowUtc = window, Stage = ended ? "收集退出结果" : window != null ? "游戏窗口已出现" : "等待游戏窗口",
                    ExitUtc = ended ? end : null, ExitCode = ended ? p.ExitCode : null });
                saved = now;
            }
            if (ended) return r;
            last = end; sample = now; awake = next; clock = nextClock;
        }
    }

    internal static Task RecoverIfOrphanedAsync(SessionRecord r, Func<IDisposable> keepOpen) => Task.Run(() =>
    {
        try
        {
            if (r.Terminal) return;
            using var owner = SessionHistory.OpenProcess(r.OwnerPid, r.OwnerCreatedUtc);
            if (owner != null) return;
            // The owner could have published Java or its exit between enumeration and owner death.
            var latest = ReadSnapshot(r.SessionId);
            if (latest == null || latest.Terminal || latest.OwnerGeneration != r.OwnerGeneration ||
                latest.OwnerPid != r.OwnerPid || latest.OwnerCreatedUtc != r.OwnerCreatedUtc) return;
            r = latest;
            // Verify before claiming. An access error must leave the old generation available for a later retry.
            Process? game = r.ExitUtc == null ? SessionHistory.OpenProcess(r.JavaPid, r.JavaCreatedUtc) : null;
            IDisposable? activity = null;
            try
            {
                activity = UpdateService.HoldActivity();
                var claimed = SessionHistory.Change(r, old => old with { OwnerPid = Environment.ProcessId, OwnerCreatedUtc = SessionHistory.ThisProcessStart,
                    OwnerGeneration = old.OwnerGeneration + 1, ObservationInterrupted = old.ObservationInterrupted || old.ExitUtc == null });
                if (claimed.ExitUtc == null && game == null)
                {
                    SessionHistory.Change(claimed, old => old with { Stage = old.JavaPid == null ? "启动记录中断" : "结束时间未知", Terminal = true });
                    return;
                }
                _ = ResumeObservedAsync(claimed, game, keepOpen, activity);
                activity = null;
                game = null; // Ownership transferred to the asynchronous observer.
            }
            finally { game?.Dispose(); activity?.Dispose(); }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { Log.Warn("暂时无法接续会话 " + r.SessionId.ToString("N")); }
    });

    private static async Task ResumeObservedAsync(SessionRecord r, Process? game, Func<IDisposable> keepOpen, IDisposable updateActivity)
    {
        using var guard = keepOpen();
        using var activity = updateActivity;
        using (game)
        {
            try
            {
                if (game != null) r = await SessionRecorder.ObserveAsync(r, game, DateTimeOffset.UtcNow);
                await SessionRecorder.FinishAsync(r);
            }
            catch (Exception ex)
            {
                Log.Warn("接续会话失败：" + ex.GetType().Name);
                try { SessionHistory.Change(r, old => old with { OwnerPid = 0, ObservationInterrupted = true }); }
                catch (Exception writeError) { Log.Warn("无法释放会话记录：" + writeError.GetType().Name); }
            }
        }
    }

    internal static async Task FinishAsync(SessionRecord r)
    {
        string? error = r.Error;
        if (r.ExitCode == 0 && r.ExitUtc != null)
        {
            try { await SessionBackupHooks.Run(r.Target!, r.SessionId, true, default).ConfigureAwait(false); }
            catch (Exception ex) { error = "退出后备份失败。" + new SessionRedactor(r).Clean(ex.Message); }
        }
        SessionHistory.Change(r, old =>
        {
            string? failure = old.EmbeddedChildRequired && old.EmbeddedWindowUtc == null
                ? old.EmbeddedFailure ?? "游戏在确认子窗口首显之前退出。" : null;
            return old with { Terminal = true, EmbeddedFailure = failure, Error = error ?? failure,
                Stage = failure != null ? "内嵌启动未完成" : old.WindowUtc == null ? "游戏窗口出现前退出" :
                    old.ExitCode == 0 ? "游戏已结束" : "游戏异常退出" };
        });
    }
}
