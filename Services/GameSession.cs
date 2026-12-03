using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using LinxLauncher.Controls;
using LinxLauncher.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LinxLauncher.Services;

public static class GameSession
{
    private sealed class Active(LaunchJob job, bool keepHostVisible)
    {
        public LaunchJob Job { get; } = job;
        public bool NeedsLauncher { get; set; } = true;
        public bool KeepHostVisible { get; set; } = keepHostVisible;
    }

    // Polled by the UI-thread lifecycle, with a pinned JVM handle for the entire host reservation.
    private sealed class EmbeddedLaunch(Guid id) : IDisposable
    {
        private Stopwatch? _wait;
        private Process? _game;
        private FirstGameWindow? _firstWindow;
        private bool _released;
        public bool Waiting { get; private set; } = true;
        public bool Attached => !Waiting && !_released;

        public void Prepare(JavaLaunchPlan plan, ResolvedVersion version, CancellationToken ct) =>
            _firstWindow = FirstGameWindow.Prepare(plan, version.ClientJarPath, version.Detail.Downloads?.GetValueOrDefault("client")?.Sha1, ct);

        public string? TryAttach(SessionRecord record)
        {
            _wait ??= Stopwatch.StartNew();
            string reason = "启动器窗口不可用。";
            try
            {
                if (_wait.Elapsed >= TimeSpan.FromSeconds(75))
                    reason = "等待游戏首显交接超时。";
                else if (MainWindow.Instance is { } window)
                {
                    _game ??= SessionHistory.OpenProcess(record.JavaPid, record.JavaCreatedUtc);
                    if (_game == null || _game.HasExited)
                        reason = "无法确认本局的游戏进程。";
                    else if (_firstWindow!.TryAttach(window, _game, id, record.WindowUtc != null, out reason))
                    {
                        Waiting = false;
                        return null;
                    }
                    else if (reason == MainWindow.GameWindowPendingReason) return null;
                }
            }
            catch (Exception ex)
            {
                Log.Error("接入游戏窗口", ex);
                reason = "连接游戏窗口时发生错误。";
            }

            Dispose();
            return string.IsNullOrWhiteSpace(reason) ? "宿主未能接入游戏窗口。" : reason;
        }

        public void Dispose()
        {
            if (_released) return;
            _released = true;
            Waiting = false;
            try { MainWindow.Instance?.ReleaseEmbeddedGame(id); }
            catch (Exception ex) { Log.Error("释放游戏窗口", ex); }
            finally
            {
                _firstWindow?.Dispose();
                _game?.Dispose();
            }
        }
    }

    private static readonly Dictionary<Guid, Active> ActiveGames = new(); // UI thread only
    private static readonly ConcurrentDictionary<Guid, string> Busy = new();
    private static bool _closingAfterHandoff;
    private static long _recallGeneration;
    private static int _recoveredGames;
    // The host has no HWND reservation yet during preparation, or any more during exit/backup.
    private static bool NeedsVisibleHost => ActiveGames.Values.Any(a => a.KeepHostVisible);
    public static bool IsLaunching => Current != null;
    public static LaunchJob? Current => ActiveGames.Values.Select(a => a.Job).LastOrDefault(j => j.IsRunning);

    private sealed class BusyToken(Guid id, bool recovered = false) : IDisposable
    {
        public void Dispose()
        {
            if (!Busy.TryRemove(id, out _) || !recovered) return;
            Interlocked.Decrement(ref _recoveredGames);
            App.UI?.TryEnqueue(() =>
            {
                RestoreAfterLastGame();
            });
        }
    }
    private static IDisposable HoldRecoveredGame()
    {
        var id = Guid.NewGuid();
        Interlocked.Increment(ref _recoveredGames);
        Busy[id] = "正在接续游戏记录";
        return new BusyToken(id, recovered: true);
    }
    public static IDisposable KeepLauncherOpen(string reason)
    {
        var id = Guid.NewGuid();
        Busy[id] = reason;
        return new BusyToken(id);
    }
    internal static void Recalled() => _recallGeneration++;
    private static void RestoreAfterLastGame()
    {
        if (!_closingAfterHandoff && TrayService.WindowHidden && ActiveGames.Count == 0 && Volatile.Read(ref _recoveredGames) == 0)
            TrayService.ShowMainWindow();
    }
    private static string? Blocker(Guid except)
    {
        if (AppState.Downloads.IsBusy) return "下载任务仍在运行";
        if (Busy.Values.FirstOrDefault() is string reason) return reason;
        if (ActiveGames.Any(p => p.Key != except && p.Value.NeedsLauncher)) return "其他游戏或启动任务仍需记录";
        return null;
    }
    internal static bool CanClose()
    {
        if (MainWindow.Instance is { HasEmbeddedGame: true } window)
        {
            window.Toast("请先在 Minecraft 内保存并退出游戏，再关闭启动器。");
            return false;
        }
        if (NeedsVisibleHost)
        {
            MainWindow.Instance?.Toast("内嵌游戏会话尚未结束，请稍后再关闭启动器。");
            return false;
        }
        if (_closingAfterHandoff) return true;
        var reason = Blocker(Guid.Empty);
        if (reason == null) return true;
        MainWindow.Instance?.Toast(reason + "，启动器将留在后台。");
        TrayService.Show();
        TrayService.HideMainWindow();
        return false;
    }

    public static Task StartAsync(string versionId, XamlRoot? root, string? quickJoin = null) =>
        StartCoreAsync(versionId, null, null, root, string.IsNullOrWhiteSpace(quickJoin) ? null :
            new LaunchDestination(LaunchDestinationKind.Server, quickJoin, quickJoin), default);

    public static Task StartAsync(InstanceTarget target, GameIdentity identity, XamlRoot? root,
        LaunchDestination? destination = null, CancellationToken ct = default) =>
        StartCoreAsync(target.VersionId, target, identity, root, destination, ct);

    private static Task StartCoreAsync(string version, InstanceTarget? target, GameIdentity? identity, XamlRoot? root,
        LaunchDestination? destination, CancellationToken ct)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifecycle = RunLifecycleAsync(version, target, identity, root, destination, ct, ready);
        return Task.WhenAny(ready.Task, lifecycle).Unwrap();
    }

    private static async Task RunLifecycleAsync(string version, InstanceTarget? target, GameIdentity? identity, XamlRoot? root,
        LaunchDestination? destination, CancellationToken ct, TaskCompletionSource launchReady)
    {
        var id = Guid.NewGuid();
        var policy = AppState.Settings.AfterLaunchPolicy;
        var embedded = policy == AfterLaunchPolicy.Embedded ? new EmbeddedLaunch(id) : null;
        var job = new LaunchJob(version) { SessionId = id, LogFile = SessionHistory.Output(id) };
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        job.CancelPreparation = cancel.Cancel;
        var active = new Active(job, embedded != null);
        ActiveGames.Add(id, active);
        var recall = _recallGeneration;
        SessionRecord? r = null;
        LaunchProgressDialog? dialog = null;
        Task? dialogClosed = null;
        bool handedOff = false;
        Task? ownedRecorder = null;
        string? secret = null;
        void OpenProgress()
        {
            if (root == null) return;
            try { dialog = new LaunchProgressDialog(job) { XamlRoot = root }; dialogClosed = dialog.ShowAsync().AsTask(); }
            catch (Exception ex) { Log.Warn("无法打开启动进度：" + ex.GetType().Name); }
        }
        async Task CloseProgress()
        {
            dialog?.Hide();
            if (dialogClosed != null) { try { await dialogClosed; } catch (Exception) { } }
            dialog = null; dialogClosed = null;
        }
        try
        {
            r = SessionHistory.Create(id, version, policy, destination, target, identity);
            using var updateActivity = UpdateService.HoldActivity();
            target ??= AppState.Instances.FindInstalled(Paths.GameDir, version);
            identity ??= AccountService.CaptureCurrent();
            r = SessionHistory.Change(r, old => old with { Target = target, Identity = identity });
            if (target == null) throw new IOException("找不到所选实例，请重新确认其位置。");
            if (identity == null) throw new IOException("请先在账户页选择游戏角色。");
            var opt = FreezeOptions(target);
            if (embedded != null) opt.Fullscreen = false;
            OpenProgress();
            r = Stage(r, job, LaunchStep.Account, 0.08);
            GameCredentials credentials;
            try { credentials = await AccountService.ResolveForLaunchAsync(identity, cancel.Token); }
            catch (GameReauthenticationRequiredException) when (root != null)
            {
                await CloseProgress();
                credentials = await GameAccountDialog.ResolveForLaunchAsync(root, identity, cancel.Token)
                    ?? throw new OperationCanceledException("已取消游戏角色验证。");
                OpenProgress();
            }
            identity = credentials.Identity;
            secret = credentials.AccessToken;
            opt.PlayerName = identity.Name; opt.Uuid = identity.Uuid; opt.AccessToken = credentials.AccessToken;
            opt.UserType = credentials.UserType; opt.Xuid = credentials.Xuid; opt.ClientId = credentials.ClientId;
            r = SessionHistory.Change(r, old => old with { Identity = identity });
            r = Stage(r, job, LaunchStep.Version, 0.18);
            var versionInfo = await AppState.Versions.ResolveAsync(target, cancel.Token);
            r = Stage(r, job, LaunchStep.Java, 0.20);
            var requirement = JavaService.Requirement(versionInfo.Detail, target.Loader);
            var selected = await Task.Run(() => JavaService.Select(requirement, opt.JavaHome), cancel.Token);
            if (requirement.Major <= 0) throw new IOException(selected.Message);
            var runtime = selected.Runtime;
            if (runtime == null && !string.IsNullOrWhiteSpace(opt.JavaHome))
            {
                if (root == null) throw new IOException(selected.Message);
                await CloseProgress();
                var recommended = await Task.Run(() => JavaService.Select(requirement), cancel.Token);
                var choose = new ContentDialog { XamlRoot = root, Title = "所选 Java 无法启动这个实例", Content = selected.Message,
                    PrimaryButtonText = recommended.Runtime == null ? $"下载 Java {requirement.Major}" : "本次使用推荐 Java",
                    CloseButtonText = "返回" };
                FontService.ApplyToDialog(choose);
                if (await choose.ShowAsync() != ContentDialogResult.Primary)
                    throw new OperationCanceledException("已保留当前 Java 选择。");
                runtime = recommended.Runtime;
                OpenProgress();
            }
            if (runtime == null)
            {
                runtime = await JavaInstaller.EnsureAsync(requirement.Major, (text, fraction) => App.UI?.TryEnqueue(() =>
                {
                    if (job.IsRunning && job.Step == (int)LaunchStep.Java)
                        job.SetProgress(text, 0.2 + Math.Clamp(fraction, 0, 1) * 0.5);
                }), cancel.Token);
                if (runtime == null) throw new IOException($"无法准备 Java {requirement.Major}（{requirement.Architecture}）。");
            }
            r = Stage(r, job, LaunchStep.Dependencies, 0.70);
            var progress = new Progress<LaunchProgress>(job.Apply);
            var plan = await Task.Run(() => AppState.Launcher.Prepare(target, id, destination, versionInfo, requirement, runtime, opt, cancel.Token, progress), cancel.Token);
            if (destination != null && !plan.QuickTargetSupported && root != null)
            {
                await CloseProgress();
                bool server = destination.Kind != LaunchDestinationKind.World;
                var fallback = new ContentDialog { XamlRoot = root, Title = server ? "从游戏内的多人菜单进入" : "从游戏内的单人菜单进入",
                    Content = destination.Value, PrimaryButtonText = server ? "复制地址并启动" : "启动游戏", CloseButtonText = "返回" };
                FontService.ApplyToDialog(fallback);
                if (await fallback.ShowAsync() != ContentDialogResult.Primary)
                    throw new OperationCanceledException("已取消进入目标。");
                if (server)
                {
                    var clipboard = new Windows.ApplicationModel.DataTransfer.DataPackage();
                    clipboard.SetText(destination.Value);
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(clipboard);
                }
                OpenProgress();
            }
            if (embedded != null)
            {
                job.Detail = "校验启动器子窗口后端与游戏首显入口…";
                await Task.Run(() => embedded.Prepare(plan, versionInfo, cancel.Token), cancel.Token);
                r = SessionHistory.Change(r, old => old with { EmbeddedChildRequired = true });
            }
            r = Stage(r, job, LaunchStep.Backup, 0.75);
            await SessionBackupHooks.Run(target, id, false, cancel.Token);
            void Validate()
            {
                cancel.Token.ThrowIfCancellationRequested();
                if (!AccountService.IsValid(identity) || !credentials.IsUsable) throw new OperationCanceledException("所选角色已变更或授权已过期。");
            }
            Validate();
            job.StatusText = "正在启动";
            r = Stage(r, job, LaunchStep.CreateProcess, 0.85);
            bool useHelper = policy == AfterLaunchPolicy.ExitLauncher;
            bool ack = true;
            if (useHelper)
            {
                while (true)
                {
                    try
                    {
                        (r, ack) = await SessionRecorder.HandOffAsync(r, plan, Validate, cancel.Token);
                        handedOff = true;
                        break;
                    }
                    catch (Exception ex) when (!cancel.IsCancellationRequested && root != null &&
                        SessionRecorder.ReadSnapshot(id) is { JavaPid: null, OwnerGeneration: 0 } && (ex is not OperationCanceledException || !cancel.Token.IsCancellationRequested && AccountService.IsValid(identity) && credentials.IsUsable))
                    {
                        await CloseProgress();
                        var choice = new ContentDialog { XamlRoot = root, Title = "记录进程未接手", Content = new SessionRedactor(r).Clean(ex.Message),
                            PrimaryButtonText = "重试接手", SecondaryButtonText = "本次后台等待", CloseButtonText = "取消" };
                        FontService.ApplyToDialog(choice);
                        var result = await choice.ShowAsync();
                        if (result == ContentDialogResult.None) throw new OperationCanceledException("已取消启动。");
                        OpenProgress();
                        if (result == ContentDialogResult.Secondary) { useHelper = false; break; }
                    }
                }
            }
            if (!useHelper)
            {
                Validate();
                var owner = r;
                ownedRecorder = Task.Run(() => SessionRecorder.RunOwnedAsync(owner, plan, _ => { },
                    () => { Validate(); return Task.FromResult(owner); }, childBackendSelected: embedded != null));
                handedOff = true;
            }
            job.DisableCancellation();
            if (!ack) job.UpdateWaitDetail("接手回执未确认，正在核对原会话。");
            var acknowledgedRecorder = useHelper && ack ? r : null;
            bool ready = false;
            bool timeoutShown = false;
            string? embedFailure = null;
            while (true)
            {
                r = SessionRecorder.ReadSnapshot(id) ?? throw new IOException("本次启动记录已丢失。");
                if (job.Step == (int)LaunchStep.CreateProcess && r.JavaPid != null && r.JavaCreatedUtc != null)
                    job.WaitingForWindow();
                if (r.Terminal || r.ExitUtc != null)
                {
                    if (embedded is { Waiting: true }) embedFailure = "游戏在确认子窗口首显之前退出。";
                    embedded?.Dispose();
                }
                if (r.Terminal) break;
                if (r.OwnerPid != Environment.ProcessId || r.OwnerCreatedUtc != SessionHistory.ThisProcessStart)
                    await RecoverIfOrphanedAsync(r);
                if (embedded is { Waiting: true } && r.JavaPid != null && r.JavaCreatedUtc != null)
                {
                    if (embedded.TryAttach(r) is string reason)
                    {
                        await CloseProgress();
                        embedFailure = reason;
                        var message = $"内嵌启动未完成：{reason} 启动器将继续记录本局退出。";
                        try { r = SessionHistory.Change(r, old => old with { EmbeddedFailure = reason }); }
                        catch (InvalidOperationException) when (SessionRecorder.ReadSnapshot(id) is { Terminal: true }) { continue; }
                        job.Fail(message);
                        Log.Warn($"[{id:N}] {message}");
                        if (TrayService.WindowHidden) TrayService.Notify("无法在启动器内游玩", message);
                        else MainWindow.Instance?.Toast(message);
                        launchReady.TrySetResult();
                    }
                    else if (embedded.Attached)
                    {
                        // Only SHOWN and the host's live child-window check confirm embedded presentation.
                        try
                        {
                            r = SessionHistory.Change(r, old => old.ExitUtc != null ? old :
                                old with { WindowUtc = old.WindowUtc ?? DateTimeOffset.UtcNow, EmbeddedWindowUtc = DateTimeOffset.UtcNow, Stage = "游戏窗口已出现" });
                        }
                        catch (InvalidOperationException) when (SessionRecorder.ReadSnapshot(id) is { Terminal: true }) { continue; }
                    }
                }
                if (!ready && (embedded == null || embedded.Attached && r.EmbeddedWindowUtc != null) && r.WindowUtc != null && r.ExitUtc == null)
                {
                    using var live = SessionHistory.OpenProcess(r.JavaPid, r.JavaCreatedUtc);
                    if (live != null)
                    {
                        ready = true;
                        Telemetry.Report("game_start", "游戏窗口已出现");
                        launchReady.TrySetResult();
                        job.Complete(SessionHistory.Output(id));
                        await CloseProgress();
                        if (embedded?.Attached == true)
                        {
                            if (TrayService.WindowHidden) TrayService.ShowMainWindow();
                            MainWindow.Instance?.FocusEmbeddedGame(id);
                        }
                        var confirmed = acknowledgedRecorder != null && RecorderStillOwns(acknowledgedRecorder);
                        var blocker = useHelper ? Blocker(id) : null;
                        active.NeedsLauncher = !confirmed;
                        bool hostInUse = NeedsVisibleHost || MainWindow.Instance?.HasEmbeddedGame == true;
                        if (confirmed && blocker == null && !hostInUse && !live.HasExited && _recallGeneration == recall)
                        {
                            _closingAfterHandoff = true;
                            TrayService.ExitApp();
                            return;
                        }
                        if (useHelper && !confirmed)
                            blocker ??= ack ? "记录进程已中断，启动器将接续本局。" : "接手回执未确认，本次保留启动器。";
                        if (blocker != null)
                        {
                            job.UpdateWaitDetail(blocker);
                            MainWindow.Instance?.Toast(job.Detail);
                            active.NeedsLauncher = true;
                        }
                        if (embedded != null && destination != null && !r.QuickTargetSupported)
                            MainWindow.Instance?.Toast("请在游戏内选择目标：" + destination.Value);
                        if (embedded == null && !hostInUse && _recallGeneration == recall && (!useHelper || confirmed) && !live.HasExited)
                        {
                            TrayService.Show();
                            if (destination != null && !r.QuickTargetSupported)
                                TrayService.Notify("请在游戏内选择目标", destination.Value);
                            else if (blocker != null) TrayService.Notify("启动器留在后台", blocker);
                            TrayService.HideMainWindow();
                        }
                    }
                }
                if (!ready && embedFailure == null && !timeoutShown && r.JavaCreatedUtc is { } start && DateTimeOffset.UtcNow - start > TimeSpan.FromMinutes(8))
                {
                    timeoutShown = true;
                    job.UpdateWaitDetail("游戏仍在运行，等待窗口中。可查看本次输出或在后台继续等待。");
                }
                await Task.Delay(650);
            }
            await CloseProgress();
            if (r.ExitCode is int code) Telemetry.Report(code == 0 ? "game_exit" : "error", $"游戏退出码 {code}");
            if (embedFailure != null || r.WindowUtc == null || r.ExitCode != 0 || r.Error != null)
            {
                job.Fail(embedFailure ?? r.Stage);
                ShowDetails(id);
            }
            else if (!ready) job.Complete(SessionHistory.Output(id));
        }
        catch (Exception ex)
        {
            await CloseProgress();
            var message = r == null ? ex.Message : new SessionRedactor(r, secret).Clean(ex.ToString());
            job.Fail(ex is OperationCanceledException ? "已取消启动。" : message.Split('\n')[0]);
            if (r != null && !handedOff && SessionRecorder.ReadSnapshot(id) is { Terminal: false, OwnerGeneration: 0 } local)
            {
                r = SessionHistory.Change(local, old => old with { Terminal = true,
                    Stage = ex is OperationCanceledException ? "已取消" : old.Stage, Error = message });
                SessionHistory.Append(id, message);
            }
            if (ex is not OperationCanceledException)
            {
                if (r != null) LaunchErrorWindow.ShowError(LaunchErrorInfo.From(r with { Error = message }));
                else LaunchErrorWindow.ShowError(new LaunchErrorInfo { Title = "无法登记启动尝试", Summary = message, VersionId = version });
            }
        }
        finally
        {
            embedded?.Dispose();
            // A journal or host fault can end monitoring while our recorder is still protecting the world.
            if (embedded != null && ownedRecorder != null)
            {
                launchReady.TrySetResult();
                try { await ownedRecorder; }
                catch (Exception ex) { Log.Error("游戏会话记录", ex); }
            }
            ActiveGames.Remove(id);
            RestoreAfterLastGame();
        }
    }

    private static bool RecorderStillOwns(SessionRecord acknowledged)
    {
        try
        {
            var current = SessionRecorder.ReadSnapshot(acknowledged.SessionId);
            if (current == null || current.Terminal || current.OwnerGeneration != acknowledged.OwnerGeneration ||
                current.OwnerPid != acknowledged.OwnerPid || current.OwnerCreatedUtc != acknowledged.OwnerCreatedUtc) return false;
            using var owner = SessionHistory.OpenProcess(current.OwnerPid, current.OwnerCreatedUtc);
            return owner != null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return false; }
    }

    private static SessionRecord Stage(SessionRecord r, LaunchJob job, LaunchStep step, double fraction)
    {
        var stage = LaunchJob.Captions[(int)step];
        job.Step = (int)step;
        job.SetProgress(stage, fraction);
        SessionHistory.Append(r.SessionId, stage);
        return SessionHistory.Change(r, old => old with { Stage = stage });
    }

    private static LaunchOptions FreezeOptions(InstanceTarget t)
    {
        var s = AppState.Settings;
        var inst = AppState.Instances.GetOverrides(t);
        return new LaunchOptions { JavaHome = inst?.JavaHome ?? s.JavaHome, MemoryMb = inst?.MemoryMb ?? s.MemoryMb, Fullscreen = inst?.Fullscreen ?? s.Fullscreen,
            WindowWidth = inst?.Width ?? s.GameWidth, WindowHeight = inst?.Height ?? s.GameHeight,
            ExtraGameArgs = inst?.ExtraGameArgs ?? s.ExtraGameArgs, ExtraJvmArgs = inst?.ExtraJvmArgs ?? s.ExtraJvmArgs };
    }

    internal static async Task RecoverAsync()
    {
        try
        {
            var pending = (await Task.Run(() => SessionHistory.Recent())).Where(r => !r.Terminal).ToList();
            while (pending.Count > 0)
            {
                foreach (var r in pending) await RecoverIfOrphanedAsync(r);
                await Task.Delay(5000);
                pending = pending.Select(r => SessionRecorder.ReadSnapshot(r.SessionId)).OfType<SessionRecord>().Where(r => !r.Terminal).ToList();
            }
        }
        catch (Exception ex) { Log.Warn("无法读取待恢复的游戏会话：" + ex.GetType().Name); }
    }

    private static Task RecoverIfOrphanedAsync(SessionRecord r) =>
        SessionRecorder.RecoverIfOrphanedAsync(r, HoldRecoveredGame);

    public static bool HasActiveRecorders() => SessionHistory.Recent().Any(r => !r.Terminal && IsLive(r));
    private static bool IsLive(SessionRecord r)
    {
        using var owner = SessionHistory.OpenProcess(r.OwnerPid, r.OwnerCreatedUtc);
        using var game = SessionHistory.OpenProcess(r.JavaPid, r.JavaCreatedUtc);
        return owner != null || game != null;
    }

    public static void ShowDetails(Guid sessionId)
    {
        if (SessionRecorder.ReadSnapshot(sessionId) is not { } r) return;
        LaunchErrorWindow.ShowError(LaunchErrorInfo.From(r));
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int command);
    public static bool ReturnToGame(Guid sessionId)
    {
        if (SessionRecorder.ReadSnapshot(sessionId) is not { Terminal: false } r) return false;
        try
        {
            if (MainWindow.Instance?.FocusEmbeddedGame(sessionId) == true) return true;
            using var game = SessionHistory.OpenProcess(r.JavaPid, r.JavaCreatedUtc);
            var hwnd = game?.MainWindowHandle ?? IntPtr.Zero;
            if (hwnd == IntPtr.Zero) return false;
            if (IsIconic(hwnd)) ShowWindow(hwnd, 9);
            return SetForegroundWindow(hwnd);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }
}
