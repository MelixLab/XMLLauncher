using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LinxLauncher.Services;

/// <summary>更新下载进度：字节数、总量、瞬时速度、当前阶段。</summary>
public readonly record struct UpdateProgress(long Done, long Total, double BytesPerSecond, string Phase);

/// <summary>
/// 客户端自更新。
///
/// 发版方式是「只发一个独立 exe」——单文件包里已经把整套运行时打进去了，
/// 所以更新就是「下新的那个 exe → 替换掉旧的 → 重新打开」。
/// 替换不能在自己进程里做（Windows 不允许覆盖正在运行的 exe），
/// 因此下载完写一个批处理：等本进程退出 → 覆盖 → 启动新 exe → 删掉自己。
/// </summary>
public sealed record PendingLauncherUpdate(string Version, string File, long Size, string Sha256);
[System.Text.Json.Serialization.JsonSerializable(typeof(PendingLauncherUpdate))]
internal partial class LauncherUpdateJson : System.Text.Json.Serialization.JsonSerializerContext { }

public static class UpdateService
{
    public static string UpdateDir => Path.Combine(Paths.AppData, "update");

    private static string ActivityDirectory
    {
        get
        {
            string exe = Path.GetFullPath(SelfExePath);
            var parent = RootAccess.Inspect(Path.GetDirectoryName(exe)!);
            if (parent.PhysicalKey == null) throw new IOException("启动器位置无法确认，无法协调更新。");
            string identity = VerifiedTransfer.Key(parent.PhysicalKey + "|" + Path.GetFileName(exe).ToUpperInvariant());
            return Path.Combine(RootAccess.LeaseDirectory, "launcher-updates", identity);
        }
    }

    internal static string ActivityFile => Path.Combine(ActivityDirectory, "activity.lock");

    // Shared read handles belong to transfers, rooms and recorders; the replacement holds the exclusive handle.
    public static IDisposable HoldActivity()
    {
        using var admission = AtomicJsonStore.Lock(Path.Combine(ActivityDirectory, "admission.lock"));
        string path = ActivityFile;
        if (!File.Exists(path)) using (File.Create(path)) { }
        try
        {
            using var probe = new FileStream(Path.Combine(ActivityDirectory, "pending.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
        { throw new IOException("启动器正在等待更新，请稍后重试。", ex); }
    }
    internal static IDisposable HoldDownloadActivity() => HoldActivity();

    private static string PendingPath => Path.Combine(UpdateDir, "pending.json");
    public static PendingLauncherUpdate? ReadPending() => AtomicJsonStore.Read(PendingPath, LauncherUpdateJson.Default.PendingLauncherUpdate);
    private static bool HasActiveLaunch() => GameSession.IsLaunching || GameSession.HasActiveRecorders();

    public static async Task<(bool Applied, string Message)> ApplyWhenSafeAsync(string file, CancellationToken ct = default)
    {
        FileStream pending;
        using (AtomicJsonStore.Lock(Path.Combine(ActivityDirectory, "admission.lock"), ct))
            pending = new FileStream(Path.Combine(ActivityDirectory, "pending.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using (pending)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (!AppState.Downloads.IsBusy && !HasActiveLaunch())
                {
                    try
                    {
                        using var exclusive = new FileStream(ActivityFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                        var ok = ReplaceExecutable(file, out var message);
                        return (ok, message);
                    }
                    catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { }
                }
                await Task.Delay(500, ct);
            }
        }
    }

    /// <summary>
    /// 要替换的那个 exe。
    /// 单文件版里当前进程是 %LOCALAPPDATA%\LinxLauncher\runtime\...\LinxLauncher.WinUI.exe，
    /// 用户手里真正该被替换的是外面的壳，外壳启动我们的时候会通过环境变量告诉我们。
    /// </summary>
    public static string SelfExePath
    {
        get
        {
            var shell = Environment.GetEnvironmentVariable("XML_LAUNCHER_SELF");
            if (!string.IsNullOrWhiteSpace(shell) && File.Exists(shell)) return shell;

            return Environment.ProcessPath ?? "";
        }
    }

    /// <summary>把一个 /download/xxx 这样的站内地址补成完整 URL。</summary>
    public static string ResolveUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new IOException("服务器没有给下载地址，请联系管理员。");

        return url.StartsWith('/') ? RemoteService.BaseUrl + url : url;
    }

    /// <summary>下载新版本到 %APPDATA%\LinxLauncher\update，返回本地路径。</summary>
    public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<UpdateProgress>? progress, CancellationToken ct)
    {
        var url = ResolveUrl(info.DownloadUrl);

        var ext = ".exe";
        try
        {
            var candidate = Path.GetExtension(new Uri(url).AbsolutePath);
            if (!string.IsNullOrEmpty(candidate)) ext = candidate;
        }
        catch { /* 用默认扩展名 */ }

        Directory.CreateDirectory(UpdateDir);
        var dest = Path.Combine(UpdateDir, $"XMLLauncher-{info.Latest}{ext}");
        RootAccess.Segment(Path.GetFileName(dest));
        RootAccess.Segment(info.Latest);
        using var downloadOwner = AtomicJsonStore.Lock(dest + ".lock", ct);
        if (File.Exists(dest) && !string.IsNullOrEmpty(info.Sha256) && Verify(dest, info) == null)
        {
            await RecordPendingAsync(info, dest, ct);
            return dest;
        }
        var tmp = dest + ".part";
        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }

        using var resp = await Http.Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        var total = resp.Content.Headers.ContentLength ?? 0;
        long done = 0;
        var sw = Stopwatch.StartNew();
        long lastReport = -1000;

        await using (var src = await resp.Content.ReadAsStreamAsync(ct))
        await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
        {
            var buffer = new byte[65536];
            int read;
            while ((read = await src.ReadAsync(buffer, ct)) > 0)
            {
                await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;

                var ms = sw.ElapsedMilliseconds;
                if (ms - lastReport >= 120)
                {
                    lastReport = ms;
                    var speed = ms > 0 ? done * 1000.0 / ms : 0;
                    progress?.Report(new UpdateProgress(done, total, speed, "正在下载新版本"));
                }
            }
        }

        // 有的服务器不给 Content-Length，下载完再按实际大小补一次
        progress?.Report(new UpdateProgress(done, total > 0 ? total : done, 0, "下载完成"));

        var problem = Verify(tmp, info);
        if (problem != null) throw new IOException(problem);
        File.Move(tmp, dest, true);
        await RecordPendingAsync(info, dest, ct);
        return dest;
    }

    private static async Task RecordPendingAsync(UpdateInfo info, string dest, CancellationToken ct)
    {
        var digest = await DownloadTasks.FingerprintAsync(dest, ct);
        if (!string.IsNullOrWhiteSpace(info.Sha256) && !digest.Equals(info.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new IOException("更新文件在验证后发生变化。");
        AtomicJsonStore.Update(PendingPath, LauncherUpdateJson.Default.PendingLauncherUpdate,
            _ => new(info.Latest, dest, new FileInfo(dest).Length, digest));
    }

    /// <summary>校验大小与 sha256；没问题返回 null，有问题返回给用户看的说明。</summary>
    public static string? Verify(string file, UpdateInfo info)
    {
        if (!File.Exists(file)) return "下载的文件不见了，请重试。";

        var length = new FileInfo(file).Length;
        if (length < 1024 * 1024) return "下载到的文件不完整（只有 " + length + " 字节），请重试。";

        if (!string.IsNullOrWhiteSpace(info.Sha256))
        {
            using var fs = File.OpenRead(file);
            using var sha = SHA256.Create();
            var actual = Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
            if (!string.Equals(actual, info.Sha256.Trim().ToLowerInvariant(), StringComparison.Ordinal))
                return "新版本校验失败（文件可能被改动或没下完整），请重试。";
        }

        return null;
    }

    /// <summary>
    /// 直接把新版本换上去，然后让调用方退出。
    ///
    /// 不用批处理/cmd 中转：之前那版在无控制台的进程里调 timeout / tasklist，
    /// 实测会挂住，更新就永远卡在「重启中」。Windows 允许重命名正在运行的 exe，
    /// 所以「旧文件改名 → 新文件就位 → 启动新版本」三步在进程内就能做完，稳得多。
    /// </summary>
    public static bool ApplyUpdateNow(string newFile, out string message)
    {
        try
        {
            using var admission = AtomicJsonStore.Lock(Path.Combine(ActivityDirectory, "admission.lock"));
            using var pending = new FileStream(Path.Combine(ActivityDirectory, "pending.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using var exclusive = new FileStream(ActivityFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (AppState.Downloads.IsBusy || HasActiveLaunch()) { message = "请等待活动任务完成后应用更新。"; return false; }
            return ReplaceExecutable(newFile, out message);
        }
        catch (IOException ex) { message = "更新正在等待活动任务释放。" + ex.Message; return false; }
    }

    private static bool ReplaceExecutable(string newFile, out string message)
    {
        message = "";

        try
        {
            var target = SelfExePath;
            if (string.IsNullOrEmpty(target) || !File.Exists(target))
            {
                message = "找不到启动器本体，无法自动替换。";
                return false;
            }
            if (!File.Exists(newFile))
            {
                message = "下载的新版本不见了，请重试。";
                return false;
            }

            var dir = Path.GetDirectoryName(target);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                message = "启动器所在目录不可用。";
                return false;
            }

            var pending = ReadPending();
            if (pending == null || !string.Equals(Path.GetFullPath(newFile), pending.File, StringComparison.OrdinalIgnoreCase))
                throw new IOException("待应用的版本已经改变，请重新检查更新。");
            var staged = Path.Combine(dir, ".xml-update-" + Guid.NewGuid().ToString("N") + ".tmp");
            var backup = target + ".old";
            try
            {
                using (var input = File.OpenRead(newFile))
                using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    input.CopyTo(output); output.Flush(true); output.Position = 0;
                    if (output.Length != pending.Size || !Convert.ToHexString(SHA256.HashData(output)).Equals(pending.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("待应用文件与已验证版本不符。");
                }
                File.Replace(staged, target, backup);
            }
            finally { File.Delete(staged); }

            // 3) 拉起新版本
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = target,
                    WorkingDirectory = dir,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                try { File.Replace(backup, target, null); message = "新版本启动失败，已还原原启动器：" + ex.Message; }
                catch (Exception recovery) { message = $"新版本启动失败。原启动器在 {backup}，还原失败：{recovery.Message}"; }
                return false;
            }

            Log.Info($"更新完成：{target}（旧文件保留为 .old，下次启动自动清理）");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Update", ex);
            message = ex.Message;
            return false;
        }
    }

    /// <summary>启动时清理上次更新留下的 .old 文件。</summary>
    public static void CleanupOldFiles()
    {
        try
        {
            var target = SelfExePath;
            if (string.IsNullOrEmpty(target)) return;
            using var admission = AtomicJsonStore.Lock(Path.Combine(ActivityDirectory, "admission.lock"));
            using var pendingOwner = new FileStream(Path.Combine(ActivityDirectory, "pending.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var backup = target + ".old";
            var pending = ReadPending();
            if (pending == null || !File.Exists(backup)) return;
            using var current = File.OpenRead(target);
            if (current.Length != pending.Size || !Convert.ToHexString(SHA256.HashData(current)).Equals(pending.Sha256, StringComparison.OrdinalIgnoreCase)) return;
            File.Delete(backup);
            File.Delete(PendingPath + ".bak");
            File.Delete(PendingPath + ".known");
            File.Delete(PendingPath);
        }
        catch { /* 还占着就下次再说 */ }
    }
}
