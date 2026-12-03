using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LinxLauncher.Services;

/// <summary>
/// 基于 EasyTier 的联机通道。
///
/// 和之前自研打洞的区别：EasyTier 有成熟的中继回退，打不通也不会干等着超时。
/// 双方各自起一个 easytier-core 进程，用我们自己的节点撮合：
///
///   房主：固定虚拟 IP 10.114.114.114，把本机游戏端口加进白名单
///   访客：把 127.0.0.1:{本地端口} 转发到 10.114.114.114:{房主游戏端口}
///
/// 访客进游戏直接连 localhost 就行，不用记 IP。
/// </summary>
public sealed class EasyTierLink : IDisposable
{
    /// <summary>我们自己部署的节点（香港那台，和启动器服务端是同一台机器）。</summary>
    public const string Node = "tcp://103.118.245.82:11010";

    public const string HostIp = "10.114.114.114";
    public const string GuestIp = "10.114.114.115";

    /// <summary>
    /// 联机组件的下载源，按顺序试。
    ///
    /// Gitee 最快（实测 2 MB/s，15 秒下完），但要防它哪天改版或限速；
    /// 自家服务器是兜底（跨境只有 39 KB/s，慢，但一定在）。
    /// </summary>
    static readonly string[] Sources =
    {
        "https://gitee.com/EasyTier/EasyTier/releases/download/v2.6.4/easytier-windows-x86_64-v2.6.4.zip",
        "https://xml.xiguastudio.top/dl/easytier-win.zip",
    };

    static readonly string Root = Path.Combine(Paths.AppData, "EasyTier");

    static string CoreExe => Path.Combine(Root, "easytier-core.exe");
    static string CliExe => Path.Combine(Root, "easytier-cli.exe");

    Process? _core;
    int _rpcPort;

    public string Code { get; private init; } = "";
    public bool IsHost { get; private init; }

    /// <summary>访客：本地转发端口；房主：游戏端口。</summary>
    public int LocalPort { get; private init; }

    public int GamePort { get; private init; }

    /// <summary>到中转节点的延迟（毫秒），-1 表示还没测出来。大厅列表用这个画信号条。</summary>
    public int NodePing { get; private set; } = -1;

    // ---------- 组件准备 ----------

    public static bool IsInstalled => File.Exists(CoreExe) && File.Exists(CliExe);

    /// <summary>
    /// 首次联机时下载 EasyTier（约 32 MB，走 Gitee，国内 2 MB/s 左右）。
    /// 从官方 GitHub Release 下载只有几 KB/s，所以固定用 Gitee 镜像。
    /// </summary>
    public static async Task<string> EnsureInstalledAsync(IProgress<string>? progress, CancellationToken ct)
    {
        if (IsInstalled) return Root;

        Directory.CreateDirectory(Root);

        var zip = Path.Combine(Paths.CacheDir, "easytier.zip");

        progress?.Report("正在下载联机组件（约 32 MB）…");

        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
        {
            Exception? last = null;

            foreach (var url in Sources)
            {
                try
                {
                    using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                    resp.EnsureSuccessStatusCode();

                    await using var src = await resp.Content.ReadAsStreamAsync(ct);
                    await using var dst = File.Create(zip);
                    await src.CopyToAsync(dst, ct);

                    last = null;
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    last = ex;
                    progress?.Report($"这个源不通（{new Uri(url).Host}），换下一个…");
                }
            }

            if (last is not null) throw new IOException("联机组件下载失败：" + last.Message);
        }

        progress?.Report("正在解压联机组件…");

        var tmp = Path.Combine(Paths.CacheDir, "easytier_unzip");
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        ZipFile.ExtractToDirectory(zip, tmp);

        // 压缩包里套了一层 easytier-windows-x86_64，把它里面的文件搬上来
        var inner = Directory.GetDirectories(tmp).FirstOrDefault() ?? tmp;
        foreach (var file in Directory.GetFiles(inner))
        {
            File.Copy(file, Path.Combine(Root, Path.GetFileName(file)), true);
        }

        try { File.Delete(zip); } catch { }
        try { Directory.Delete(tmp, true); } catch { }

        if (!IsInstalled)
            throw new IOException("联机组件解压后不完整，可能是下载被中断了，重试一次。");

        progress?.Report("联机组件就绪");
        return Root;
    }

    // ---------- 启动 ----------

    public static async Task<EasyTierLink> StartHostAsync(string code, string secret, int gamePort, CancellationToken ct)
    {
        var link = new EasyTierLink
        {
            Code = code,
            IsHost = true,
            LocalPort = gamePort,
            GamePort = gamePort,
        };

        await link.LaunchAsync(
            $"-i {HostIp} --tcp-whitelist={gamePort} --udp-whitelist={gamePort}",
            code, secret, ct);

        return link;
    }

    public static async Task<EasyTierLink> StartGuestAsync(string code, string secret, int hostGamePort,
        int localPort, CancellationToken ct)
    {
        var link = new EasyTierLink
        {
            Code = code,
            IsHost = false,
            LocalPort = localPort,
            GamePort = hostGamePort,
        };

        var forward =
            $" --port-forward tcp://127.0.0.1:{localPort}/{HostIp}:{hostGamePort}" +
            $" --port-forward udp://127.0.0.1:{localPort}/{HostIp}:{hostGamePort}";

        await link.LaunchAsync($"-i {GuestIp}{forward}", code, secret, ct);

        return link;
    }

    private SafeFileHandle? _job;
    internal bool Running => _core is { HasExited: false };
    internal bool OwnsForward() => _core is { HasExited: false } p && MultiplayerService.ListeningPorts(p, true).Contains(LocalPort);

    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, IntPtr name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, IntPtr data, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    async Task LaunchAsync(string roleArgs, string code, string secret, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsInstalled || !IsElevated) throw new IOException("请先准备联机组件，并以管理员身份运行启动器。");
        _rpcPort = PickFreePort();
        int listen = PickFreePort();
        var info = new ProcessStartInfo(CoreExe) { WorkingDirectory = Root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in new[] { "--network-name=" + code, "--network-secret=" + secret, "--listeners", listen.ToString(),
            "--rpc-portal", _rpcPort.ToString(), "--private-mode", "true", "--hostname=XML-" + Guid.NewGuid().ToString("N") })
            info.ArgumentList.Add(arg);
        foreach (var arg in roleArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries)) info.ArgumentList.Add(arg);
        info.ArgumentList.Add("-p"); info.ArgumentList.Add(Node);
        try
        {
            // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE confines crash cleanup to this room's core.
            _job = CreateJobObjectW(0, 0);
            int size = IntPtr.Size == 8 ? 144 : 112;
            var limits = new byte[size]; BitConverter.GetBytes(0x2000).CopyTo(limits, 16);
            unsafe
            {
                fixed (byte* data = limits)
                    if (_job.IsInvalid || !SetInformationJobObject(_job, 9, (IntPtr)data, (uint)size))
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }
            var tail = new Queue<string>(6);
            var redactor = new SessionRedactor(new(), secret);
            bool starting = true;
            void Capture(object sender, DataReceivedEventArgs e)
            {
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                lock (tail)
                {
                    if (!starting) return;
                    string line = redactor.Clean(e.Data);
                    if (tail.Count == 6) tail.Dequeue();
                    tail.Enqueue(line.Length <= 384 ? line : line[..384]);
                }
            }
            _core = new Process { StartInfo = info };
            _core.OutputDataReceived += Capture; _core.ErrorDataReceived += Capture;
            if (!_core.Start()) throw new IOException("无法启动联机组件。");
            if (!AssignProcessToJobObject(_job, _core.SafeHandle)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            _core.BeginOutputReadLine(); _core.BeginErrorReadLine();
            await Task.Delay(1200, ct);
            if (!Running)
            {
                await _core.WaitForExitAsync(ct);
                lock (tail) throw new IOException($"本房间的联机组件已退出（{_core.ExitCode}）。\n" + string.Join("\n", tail));
            }
            lock (tail) { starting = false; tail.Clear(); }
            _core.OutputDataReceived -= Capture; _core.ErrorDataReceived -= Capture;
        }
        catch { Stop(); throw; }
    }

    // ---------- 状态 ----------

    /// <summary>等对端连上。返回 (是否连上, 对端延迟毫秒)。</summary>
    public async Task<(bool Connected, int Ping)> WaitPeerAsync(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(1000, ct);

            if (_core is { HasExited: true })
                throw new IOException("联机组件意外退出了。");

            var (peers, ping) = await ReadPeersAsync(ct);
            if (peers > 0) return (true, ping);
        }

        return (false, -1);
    }

    /// <summary>读当前对端数量和延迟（不含节点自己）。</summary>
    public async Task<(int Peers, int Ping)> ReadPeersAsync(CancellationToken ct = default)
    {
        if (!File.Exists(CliExe)) return (0, -1);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = CliExe,
                Arguments = $"-p 127.0.0.1:{_rpcPort} -o json peer",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var p = Process.Start(psi);
            if (p is null) return (0, -1);

            using var stop = ct.Register(() => { try { p.Kill(); } catch (InvalidOperationException) { } });
            var error = p.StandardError.ReadToEndAsync(ct);
            var json = await p.StandardOutput.ReadToEndAsync(ct);
            var errText = await error;
            await p.WaitForExitAsync(ct);

            if (string.IsNullOrWhiteSpace(json))
            {
                // 以前这里静默返回 0，界面就一直显示「延迟未知」，无从查起
                Log.Warn($"EasyTier CLI 没有输出（rpc {_rpcPort}）：{errText.Trim()}");
                return (0, -1);
            }

            // 输出可能是数组，也可能被包成 {"peers":[...]}
            using var doc = JsonDocument.Parse(json);
            var arr = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement
                : doc.RootElement.TryGetProperty("peers", out var inner) ? inner : default;

            if (arr.ValueKind != JsonValueKind.Array) return (0, -1);

            int peers = 0;
            double best = double.MaxValue;

            foreach (var item in arr.EnumerateArray())
            {
                var host = item.TryGetProperty("hostname", out var h) ? h.GetString() ?? "" : "";

                if (host.StartsWith("PublicServer", StringComparison.OrdinalIgnoreCase))
                {
                    // 节点自己的延迟单独记下来：房主报给大厅，别人看得到这个房间快不快
                    var nv = ReadPing(item);
                    if (nv > 0) NodePing = (int)Math.Round(nv);
                    continue;
                }

                peers++;

                var v = ReadPing(item);
                if (v > 0 && v < best) best = v;
            }

            return (peers, best == double.MaxValue ? -1 : (int)Math.Round(best));
        }
        catch
        {
            return (0, -1);
        }
    }

    // ---------- 停止 ----------

    public void Stop()
    {
        var core = Interlocked.Exchange(ref _core, null);
        try { if (core is { HasExited: false }) core.Kill(); }
        catch (InvalidOperationException) { }
        finally { Interlocked.Exchange(ref _job, null)?.Dispose(); core?.Dispose(); }
    }

    public void Dispose() => Stop();

    // ---------- 杂项 ----------

    public static bool IsElevated
    {
        get
        {
            try
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                var principal = new System.Security.Principal.WindowsPrincipal(identity);
                return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>以管理员身份重启自己，用于「联机需要管理员权限」时一键提权。</summary>
    public static bool RelaunchAsAdmin()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = true,
                Verb = "runas",
            };

            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 从 peer 的 JSON 里取延迟。EasyTier 不同版本用过 lat_ms / lat / latency 几个键名，
    /// 全试一遍，取到就行。
    /// </summary>
    static double ReadPing(JsonElement item)
    {
        foreach (var key in new[] { "lat_ms", "lat", "latency", "rtt_ms", "latency_ms" })
        {
            if (!item.TryGetProperty(key, out var v)) continue;

            // EasyTier 输出的是字符串（"267.89"），本机那一行还是 "-"
            if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
            if (v.ValueKind == JsonValueKind.String &&
                double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var d))
                return d;
        }

        return -1;
    }

    static int PickFreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

}
