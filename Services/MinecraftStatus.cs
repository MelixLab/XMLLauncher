using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace LinxLauncher.Services;

internal static class MinecraftStatus
{
    internal static int? ClientProtocol(InstanceTarget instance)
    {
        var baseId = RootAccess.Segment(instance.BaseVersionId ?? instance.VersionId);
        string relative = Path.Combine("versions", baseId, baseId + ".jar");
        try
        {
            using var pin = RootAccess.PinChild(instance.LibraryRoot, relative);
            using var archive = ZipFile.OpenRead(RootAccess.Child(instance.LibraryRoot, relative));
            var metadata = archive.GetEntry("version.json");
            if (metadata == null || metadata.Length > 1024 * 1024) return null;
            using var stream = metadata.Open();
            using var json = JsonDocument.Parse(stream);
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("protocol_version", out var value) &&
                value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int protocol) && protocol >= 0) return protocol;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException) { }
        return null;
    }

    internal sealed record Endpoint(string Host, int Port, int Priority, int Weight);
    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DnsQuery_W(string name, ushort type, uint options, IntPtr extra, out IntPtr records, IntPtr reserved);
    [DllImport("dnsapi.dll")] private static extern void DnsRecordListFree(IntPtr records, int freeType);

    private static List<Endpoint> ResolveSrv(ServerAddress address)
    {
        var result = new List<Endpoint>();
        int status = DnsQuery_W("_minecraft._tcp." + address.Host + ".", 33, 0, 0, out var records, 0);
        try
        {
            if (status is 9003 or 9501) return result;
            if (status != 0) throw new IOException($"DNS SRV 查询失败（{status}）。");
            for (var p = records; p != 0; p = Marshal.ReadIntPtr(p))
            {
                if (Marshal.ReadInt16(p, 2 * IntPtr.Size) != 33) continue;
                var srv = p + 2 * IntPtr.Size + 16;
                var host = Marshal.PtrToStringUni(Marshal.ReadIntPtr(srv))?.TrimEnd('.');
                if (string.IsNullOrEmpty(host)) throw new IOException("域名声明此服务不可用。");
                int offset = IntPtr.Size;
                result.Add(new(host, (ushort)Marshal.ReadInt16(srv, offset + 4), (ushort)Marshal.ReadInt16(srv, offset), (ushort)Marshal.ReadInt16(srv, offset + 2)));
            }
            return result;
        }
        finally { if (records != 0) DnsRecordListFree(records, 1); }
    }

    internal static async Task<ServerResponse> QueryAsync(ServerAddress address, CancellationToken ct, Func<ServerAddress, List<Endpoint>>? srvLookup = null)
    {
        ct.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            var token = timeout.Token;
            List<Endpoint> endpoints = [];
            if (!address.ExplicitPort && !IPAddress.TryParse(address.Host, out _))
                endpoints = await Task.Run(() => (srvLookup ?? ResolveSrv)(address), token).WaitAsync(token).ConfigureAwait(false);
            if (endpoints.Count == 0) endpoints.Add(new(address.Host, address.Port, 0, 0));
            using var client = new TcpClient();
            while (true)
            {
                var group = endpoints.Where(s => s.Priority == endpoints.Min(x => x.Priority)).ToArray();
                int sum = group.Sum(s => s.Weight);
                var selected = group[Random.Shared.Next(group.Length)];
                if (sum > 0)
                {
                    int ticket = Random.Shared.Next(sum);
                    foreach (var candidate in group) if ((ticket -= candidate.Weight) < 0) { selected = candidate; break; }
                }
                endpoints.Remove(selected);
                try { await client.ConnectAsync(selected.Host, selected.Port, token).ConfigureAwait(false); break; }
                catch (SocketException) when (endpoints.Count > 0) { }
            }
            var network = client.GetStream();
            using var handshake = new MemoryStream();
            WriteInt(handshake, 0); WriteInt(handshake, -1);
            byte[] host = Encoding.UTF8.GetBytes(address.Host); WriteInt(handshake, host.Length); handshake.Write(host);
            handshake.WriteByte((byte)(address.Port >> 8)); handshake.WriteByte((byte)address.Port); WriteInt(handshake, 1);
            using var request = new MemoryStream();
            WriteInt(request, (int)handshake.Length); handshake.WriteTo(request); request.WriteByte(1); request.WriteByte(0);
            await network.WriteAsync(request.ToArray(), token).ConfigureAwait(false);
            byte[] frame = await ReadFrame(network, 131080, token).ConfigureAwait(false);
            int cursor = 0;
            if (ReadInt(frame, ref cursor) != 0 || ReadInt(frame, ref cursor) != frame.Length - cursor) throw new InvalidDataException("状态响应长度无效。");
            using var json = JsonDocument.Parse(frame.AsMemory(cursor));
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("状态响应格式无效。");
            json.RootElement.TryGetProperty("version", out var version); json.RootElement.TryGetProperty("players", out var players);
            string? name = version.ValueKind == JsonValueKind.Object && version.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            static int? Number(JsonElement o, string key) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) && i >= 0 ? i : null;
            var measured = DateTimeOffset.UtcNow;
            long? latency = null;
            byte[] ping = new byte[10]; ping[0] = 9; ping[1] = 1;
            BinaryPrimitives.WriteInt64BigEndian(ping.AsSpan(2), Stopwatch.GetTimestamp());
            var watch = Stopwatch.StartNew();
            try
            {
                await network.WriteAsync(ping, token).ConfigureAwait(false);
                byte[] pong = await ReadFrame(network, 9, token).ConfigureAwait(false);
                if (pong.AsSpan().SequenceEqual(ping.AsSpan(1))) latency = watch.ElapsedMilliseconds;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or OperationCanceledException or InvalidDataException or SocketException) { }
            ct.ThrowIfCancellationRequested();
            return new(measured, name, Number(version, "protocol"), Number(players, "online"), Number(players, "max"), latency);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("服务器状态查询超时。"); }
    }
    private static async Task<byte[]> ReadFrame(NetworkStream stream, int maximum, CancellationToken ct)
    {
        var header = new byte[5];
        for (int i = 0; i < header.Length; i++)
        {
            await stream.ReadExactlyAsync(header.AsMemory(i, 1), ct).ConfigureAwait(false);
            if ((header[i] & 128) != 0) continue;
            int offset = 0; int size = ReadInt(header, ref offset);
            if (size < 1 || size > maximum) break;
            byte[] data = new byte[size]; await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false); return data;
        }
        throw new InvalidDataException("服务器响应超过长度限制。");
    }
    private static int ReadInt(byte[] bytes, ref int cursor)
    {
        int value = 0;
        for (int shift = 0; shift <= 28 && cursor < bytes.Length; shift += 7)
        {
            int b = bytes[cursor++]; if (shift == 28 && (b & 0xf0) != 0) break;
            value |= (b & 127) << shift;
            if ((b & 128) == 0) return value;
        }
        throw new InvalidDataException("服务器响应包含无效 VarInt。");
    }
    private static void WriteInt(Stream stream, int number)
    {
        uint value = (uint)number;
        while (value >= 128) { stream.WriteByte((byte)(value | 128)); value >>= 7; }
        stream.WriteByte((byte)value);
    }
}
