using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace LinxLauncher.Services;

// One listener and ticket per local recorder. The UI thread only configures the hidden window.
internal sealed class FirstGameWindow : IDisposable
{
    private sealed record Offer(nint Window, Stopwatch Age);
    private readonly FileStream _backend;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _ack = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task<string?> _shown;
    private volatile Offer? _offer;

    private FirstGameWindow(TcpListener listener, byte[] ticket, FileStream backend)
    {
        _backend = backend;
        _shown = ExchangeAsync(listener, ticket, _stop.Token);
    }

    private static IOException Unavailable(string reason) => new(
        $"无法在启动器窗口内游玩：{reason} 可在设置 → 常规选择独立窗口启动。");

    private static bool MatchesRelease(string? path, string sha256)
    {
        if (path == null || !Path.IsPathFullyQualified(path) || !File.Exists(path)) return false;
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file)) == sha256;
    }

    private static FileStream OpenChildBackend(JavaLaunchPlan plan, string directory, string clientPath,
        out string variant)
    {
        if (plan.SessionId == Guid.Empty) throw Unavailable("本局缺少有效的会话标识，请重新启动。");
        if (plan.Requirement.Major < 17 || plan.Requirement.Architecture != "x64")
            throw Unavailable("需要 Windows x64 的 Java 17 或更高版本。");
        if (plan.MainClass is not ("net.minecraft.client.main.Main" or "net.minecraftforge.bootstrap.ForgeBootstrap" or
            "cpw.mods.bootstraplauncher.BootstrapLauncher" or "net.fabricmc.loader.impl.launch.knot.KnotClient" or
            "net.fabricmc.loader.launch.knot.KnotClient")) throw Unavailable("这个游戏入口尚不支持子窗口。");
        var args = plan.JvmArguments;
        int flag = args.FindLastIndex(s => s is "-cp" or "-classpath" or "--class-path" ||
            s.StartsWith("--class-path=", StringComparison.Ordinal));
        string? classpath = flag < 0 ? null : args[flag].StartsWith("--class-path=", StringComparison.Ordinal)
            ? args[flag]["--class-path=".Length..] : args.ElementAtOrDefault(flag + 1);
        if (string.IsNullOrEmpty(classpath)) throw Unavailable("JVM 缺少有效 classpath，请检查额外 JVM 参数。");
        if (args.Any(arg => arg == "-Dorg.lwjgl.glfw.libname" || arg.StartsWith("-Dorg.lwjgl.glfw.libname=", StringComparison.Ordinal)))
            throw Unavailable("请移除额外 JVM 参数中覆盖 GLFW 动态库的设置。");
        string[] entries = classpath.Split(Path.PathSeparator);
        if (!Path.IsPathFullyQualified(entries[^1]) || !string.Equals(Path.GetFullPath(entries[^1]),
            Path.GetFullPath(clientPath), StringComparison.OrdinalIgnoreCase)) throw Unavailable("实际 classpath 的客户端与所选实例不一致。");
        var jars = entries.Where(p => Path.GetFileName(p).StartsWith("lwjgl-glfw-", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (jars.Length != 2) throw Unavailable("实际 classpath 中缺少唯一的一对 Windows GLFW 绑定与原生库。");
        bool fabric341 = jars.Any(p => Path.GetFileName(p) == "lwjgl-glfw-3.4.1.jar");
        if (fabric341)
        {
            // LaunchService places the resolved client last, including for renamed, flattened instances.
            var loaders = entries.Where(p => Path.GetFileName(p).StartsWith("fabric-loader-", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (plan.MainClass != "net.fabricmc.loader.impl.launch.knot.KnotClient" || loaders.Length != 1 ||
                !MatchesRelease(loaders[0], "93044E4DD46DE5D8136701292F05E868DA096D2C9FDDB4793E4FDBCC63EFC695") ||
                !MatchesRelease(entries[^1], "B1B3158572666445EFF01E82FAD8C7DE2E4953DB6D354F311730D77A8359D0B0")) throw Unavailable("此 GLFW 3.4.1 组合需要匹配的 Fabric Loader 和客户端发行文件。");
        }
        string version = fabric341 ? "3.4.1" : "3.3.3";
        string? binding = jars.FirstOrDefault(p => Path.GetFileName(p) == $"lwjgl-glfw-{version}.jar");
        string? windows = jars.FirstOrDefault(p => Path.GetFileName(p) == $"lwjgl-glfw-{version}-natives-windows.jar");
        if (!MatchesRelease(binding, fabric341 ? "C2D93964F0A8B2A846708C7FB1B0A095E7D79DCE8EA4C543969FFEF508027190" :
                "BEDC757FD2B1B255146DB26B74B9CBD1FCF5644B89B47B104FA721C741604259") ||
            !MatchesRelease(windows, fabric341 ? "20ADAB06C8F5BF1E3515A7E64DB261CD83CA8131D674DC5F0AF93B514DEEDAC8" :
                "98155B451DFC6F585089DEC77A12F9C05789C4DCEB8DA472F9D308160101A70D")) throw Unavailable("GLFW 绑定或 Windows 原生 JAR 与受支持的发行版本不匹配。");
        variant = fabric341 ? ",3.4.1" : "";
        var path = Path.Combine(directory, "glfw", fabric341 ? version : "", "win-x64", "glfw.dll");
        if (!File.Exists(path)) throw Unavailable("启动器缺少子窗口后端，请重新解压完整发行包。");
        var native = File.OpenRead(path);
        try
        {
            string expected = fabric341 ? "AEF7EABF23E14A34977CEC246E6EEEB58AF2EAC88917E5DBC77D4E9970AFF28D" :
                "78CC05851ABEE19AEC54B8B5DEADF86C2F75CABB022C38993C2238A870FDE548";
            if (Convert.ToHexString(SHA256.HashData(native)) != expected)
                throw Unavailable("启动器子窗口后端校验失败，请重新解压完整发行包。");
            return native;
        }
        catch { native.Dispose(); throw; }
    }

    // Match the actual client's window lifecycle, independent of the local version/instance name.
    // Only the unique Minecraft window constructor may claim a handle; helper windows cannot claim it.
    private static string FindWindowClass(string clientPath, string? releaseSha1, CancellationToken ct)
    {
        using var file = File.OpenRead(clientPath);
        if (releaseSha1?.Length != 40 || !Convert.ToHexString(SHA1.HashData(file)).Equals(releaseSha1, StringComparison.OrdinalIgnoreCase))
            throw Unavailable("客户端与版本清单不符，请先修复实例文件。");
        file.Position = 0;
        using var jar = new ZipArchive(file, ZipArchiveMode.Read);
        string? match = null;
        long expanded = 0;
        byte[] buffer = [];
        foreach (var entry in jar.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = entry.FullName;
            if (!name.EndsWith(".class", StringComparison.Ordinal) || name.StartsWith("META-INF/", StringComparison.Ordinal)) continue;
            if (entry.Length is < 4 or > 4_194_304 || (expanded += entry.Length) > 134_217_728)
                throw Unavailable("客户端类文件超出受支持的大小。");
            int size = (int)entry.Length;
            if (buffer.Length < size) buffer = new byte[size];
            using var input = entry.Open();
            input.ReadExactly(buffer.AsSpan(0, size));
            ReadOnlySpan<byte> bytes = buffer.AsSpan(0, size);
            if (BinaryPrimitives.ReadUInt32BigEndian(bytes) != 0xcafebabe || bytes.IndexOf("glfwCreateWindow"u8) < 0 ||
                bytes.IndexOf("glfwDestroyWindow"u8) < 0 || bytes.IndexOf("glfwSetFramebufferSizeCallback"u8) < 0 ||
                bytes.IndexOf("glfwSetWindowFocusCallback"u8) < 0 || bytes.IndexOf("org/lwjgl/glfw/GLFW"u8) < 0) continue;
            if (match != null || name.Contains(',')) throw Unavailable("无法唯一识别客户端的 GLFW 游戏窗口。");
            match = name[..^6].Replace('/', '.');
        }
        return match ?? throw Unavailable("客户端未提供可识别的 GLFW 游戏窗口。");
    }

    internal static FirstGameWindow Prepare(JavaLaunchPlan plan, string clientPath, string? releaseSha1, CancellationToken ct)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "Assets", "Launch");
        string path = Path.Combine(directory, "first-window.jar");
        if (!MatchesRelease(File.Exists(path) ? path : null, "175C56696AB1F2F92A4D114096BD159102706E5DFDF343BFC28979C99C745F4A"))
            throw Unavailable("首显组件缺失或损坏，请重新解压完整发行包。");
        var backend = OpenChildBackend(plan, directory, clientPath, out string variant);
        TcpListener? listener = null;
        try
        {
            string mapped = FindWindowClass(clientPath, releaseSha1, ct);
            if (plan.MainClass is "net.fabricmc.loader.impl.launch.knot.KnotClient" or "net.fabricmc.loader.launch.knot.KnotClient")
                mapped = "fabric:" + mapped;
            var ticket = RandomNumberGenerator.GetBytes(16);
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(4);
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            plan.JvmArguments.Add($"-javaagent:{path}={port},{Convert.ToHexString(ticket)},{mapped},{plan.SessionId:N}{variant}");
            return new FirstGameWindow(listener, ticket, backend);
        }
        catch { listener?.Stop(); backend.Dispose(); throw; }
    }

    private async Task<string?> ExchangeAsync(TcpListener listener, byte[] ticket, CancellationToken stop)
    {
        try
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(stop).ConfigureAwait(false);
                client.NoDelay = true;
                using var stream = client.GetStream();
                byte[] header = new byte[25];
                using (var read = CancellationTokenSource.CreateLinkedTokenSource(stop))
                {
                    read.CancelAfter(TimeSpan.FromSeconds(1));
                    try { await stream.ReadExactlyAsync(header, read.Token).ConfigureAwait(false); }
                    catch (Exception ex) when (!stop.IsCancellationRequested && ex is IOException or OperationCanceledException) { continue; }
                }
                if (!CryptographicOperations.FixedTimeEquals(header.AsSpan(0, 16), ticket)) continue;
                var hwnd = (nint)BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(16));
                if (hwnd == 0 || header[24] != 'C') return "游戏没有交付已验证子窗口后端的隐藏窗口。";
                _offer = new Offer(hwnd, Stopwatch.StartNew());
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                // Notice a disconnected or withdrawn offer even before the UI thread accepts it.
                var receipt = stream.ReadExactlyAsync(header.AsMemory(0, 1), deadline.Token).AsTask();
                try
                {
                    await Task.WhenAny(_ack.Task, receipt).ConfigureAwait(false);
                    if (receipt.IsCompleted) { await receipt.ConfigureAwait(false); return "游戏撤销了首显交接。"; }
                    deadline.Token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) { return "等待首显交接已超时或取消。"; }
                await stream.WriteAsync(new byte[] { (byte)'A' }, deadline.Token).ConfigureAwait(false);
                await receipt.ConfigureAwait(false);
                return header[0] == 'S' ? null : "游戏未发送有效的首显回执。";
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        { return "首显连接已关闭，未收到显示确认。"; }
        finally { listener.Stop(); }
    }

    internal bool TryAttach(MainWindow host, Process game, Guid id, bool alreadyVisible, out string reason)
    {
        reason = MainWindow.GameWindowPendingReason;
        if (_shown.IsCompleted)
        {
            if (_shown.GetAwaiter().GetResult() is string failure) reason = failure;
            else if (_offer is { } receipt && host.IsEmbeddedGameWindow(id, receipt.Window)) return true;
            else reason = "显示回执与宿主中的实际可见子窗口不符。";
            return false;
        }
        if (_ack.Task.IsCompleted) return false;
        if (_offer is not { } offer)
        {
            // A helper may already be visible while the real window is still starting.
            if (alreadyVisible)
            {
                string tail = SessionHistory.Tail(id);
                if (tail.Contains(".png-atlas", StringComparison.OrdinalIgnoreCase) ||
                    tail.Contains("Sound engine started", StringComparison.OrdinalIgnoreCase))
                {
                    reason = "游戏渲染器已独立显示。";
                    return false;
                }
            }
            return host.TryEmbedChildGameWindow(game, id, MainWindow.GameHostReservationOnly, out reason);
        }
        if (offer.Age.Elapsed < TimeSpan.FromSeconds(3))
        {
            if (!host.TryEmbedChildGameWindow(game, id, offer.Window, out reason)) return false;
        }
        if (offer.Age.Elapsed >= TimeSpan.FromSeconds(3))
        {
            reason = "首显交接已超时。";
            return false;
        }
        _ack.TrySetResult();
        reason = MainWindow.GameWindowPendingReason;
        return false;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _backend.Dispose();
        // ExchangeAsync may still be unwinding a socket operation with this token.
        _ = _shown.ContinueWith(_ => _stop.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
