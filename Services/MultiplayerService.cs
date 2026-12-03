using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace LinxLauncher.Services;

public static class MultiplayerService
{
    // Keep the process handle open while checking its listening sockets so PID reuse cannot retarget the room.
    internal static IReadOnlyList<int> ListeningPorts(Process process, bool loopbackOnly = false)
    {
        if (process.HasExited) return [];
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netstat.exe"), "-ano")
            { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        using var query = Process.Start(info) ?? throw new IOException("无法核对本地监听端口。");
        string output = query.StandardOutput.ReadToEnd();
        query.WaitForExit();
        var ports = new HashSet<int>();
        foreach (var line in output.Split('\n'))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 5 || parts[0] != "TCP" || !int.TryParse(parts[4], out int pid) || pid != process.Id ||
                !IPEndPoint.TryParse(parts[2], out var remote) || remote.Port != 0 || !IPEndPoint.TryParse(parts[1], out var local)) continue;
            if (!loopbackOnly || local.Address.Equals(IPAddress.Loopback)) ports.Add(local.Port);
        }
        return process.HasExited ? [] : ports.ToArray();
    }
    internal static int AvailableForwardPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(); return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
