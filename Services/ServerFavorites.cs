using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;

namespace LinxLauncher.Services;

public sealed record ServerAddress(string Raw, string Host, int Port, bool ExplicitPort)
{
    public string FormattedHost => Host.Contains(':') ? $"[{Host}]" : Host;
    public string Canonical => ExplicitPort ? $"{FormattedHost}:{Port}" : FormattedHost;
    public bool IsLoopback => Host == "localhost" || Host.EndsWith(".localhost", StringComparison.Ordinal) ||
        IPAddress.TryParse(Host, out var ip) && IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);
    internal bool CanReachRoomForward => Host == "localhost" || IPAddress.TryParse(Host, out var ip) &&
        (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).Equals(IPAddress.Loopback);

    public static ServerAddress Parse(string raw)
    {
        var text = raw.Trim();
        if (text.Length is 0 or > 320 || text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || "/\\?#@%".Contains(c)))
            throw new FormatException("请输入主机名或 IP 地址，可附端口。");
        string host = text;
        string? portText = null;
        if (text.StartsWith('['))
        {
            int end = text.IndexOf(']');
            if (end < 2 || !IPAddress.TryParse(text[1..end], out var ipv6) || ipv6.AddressFamily != AddressFamily.InterNetworkV6)
                throw new FormatException("IPv6 地址无效。");
            host = ipv6.ToString();
            if (end + 1 < text.Length)
            {
                if (text[end + 1] != ':') throw new FormatException("IPv6 端口应写在方括号后。");
                portText = text[(end + 2)..];
            }
        }
        else if (text.Count(c => c == ':') == 1)
        {
            int colon = text.IndexOf(':');
            host = text[..colon];
            portText = text[(colon + 1)..];
        }
        if (IPAddress.TryParse(host, out var literal)) host = literal.ToString();
        else
        {
            try { host = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(host.TrimEnd('.')).ToLowerInvariant(); }
            catch (ArgumentException) { throw new FormatException("服务器域名无效。"); }
            if (host.Length > 253 || Uri.CheckHostName(host) != UriHostNameType.Dns || host.All(c => char.IsAsciiDigit(c) || c == '.'))
                throw new FormatException("服务器域名或 IP 地址无效。");
        }
        int port = 25565;
        if (portText != null && (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535))
            throw new FormatException("端口应为 1 至 65535。");
        return new(raw, host, port, portText != null);
    }
}

public sealed record ServerResponse(DateTimeOffset MeasuredUtc, string? Version, int? Protocol, int? Online, int? Maximum, long? LatencyMs);
public sealed record SavedServer(Guid Id, string Name, string RawAddress, string Canonical, ServerResponse? Response = null,
    DateTimeOffset? CheckedUtc = null, string? Problem = null);
internal sealed record ServerBook(List<SavedServer> Servers);
[JsonSerializable(typeof(ServerBook))]
internal partial class ServerJson : JsonSerializerContext { }

public static class ServerFavorites
{
    private static string PathName => Path.Combine(Paths.AppData, "servers", "favorites.json");
    public static IReadOnlyList<SavedServer> List() => AtomicJsonStore.Read(PathName, ServerJson.Default.ServerBook)?.Servers ?? [];
    public static SavedServer Save(string name, string address)
    {
        var parsed = ServerAddress.Parse(address);
        if (parsed.CanReachRoomForward && RoomForwardHistory.Find(parsed.Port, DateTimeOffset.UtcNow) != null)
            throw new InvalidOperationException("这是当前房间的临时转发地址，请从联机页进入房间。");
        var label = Label(name, parsed.Canonical);
        return AtomicJsonStore.Update(PathName, ServerJson.Default.ServerBook, current =>
        {
            var list = current?.Servers ?? [];
            int index = list.FindIndex(s => s.Canonical == parsed.Canonical);
            if (index < 0) list.Add(new(Guid.NewGuid(), label, address, parsed.Canonical));
            else list[index] = list[index] with { Name = label, RawAddress = address };
            return new(list);
        }).Servers.Single(s => s.Canonical == parsed.Canonical);
    }
    public static void Rename(Guid id, string name) => AtomicJsonStore.Update(PathName, ServerJson.Default.ServerBook, current =>
    {
        var index = current?.Servers.FindIndex(s => s.Id == id) ?? -1;
        if (current == null || index < 0) throw new InvalidOperationException("这条收藏已被移除。");
        var saved = current.Servers[index];
        current.Servers[index] = saved with { Name = Label(name, saved.Canonical) };
        return current;
    });
    private static string Label(string name, string canonical)
    {
        var label = string.IsNullOrWhiteSpace(name) ? canonical : name.Trim();
        if (label.Length > 160) throw new FormatException("服务器名称过长。");
        return label;
    }
    public static void Remove(Guid id) => AtomicJsonStore.Update(PathName, ServerJson.Default.ServerBook,
        old => new(old?.Servers.Where(s => s.Id != id).ToList() ?? []));

    public static async Task RefreshAsync(SavedServer selected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var started = DateTimeOffset.UtcNow;
        ServerResponse? response = null;
        string? problem = null;
        try { response = await MinecraftStatus.QueryAsync(ServerAddress.Parse(selected.RawAddress), ct).ConfigureAwait(false); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or SocketException or FormatException or TimeoutException or System.Text.Json.JsonException or InvalidDataException)
        { problem = ex.Message; }
        ct.ThrowIfCancellationRequested();
        AtomicJsonStore.Update(PathName, ServerJson.Default.ServerBook, current =>
        {
            var book = current ?? new([]);
            int index = book.Servers.FindIndex(s => s.Id == selected.Id && s.Canonical == selected.Canonical);
            if (index >= 0 && !(book.Servers[index].CheckedUtc > started)) book.Servers[index] = book.Servers[index] with
            { Response = response ?? book.Servers[index].Response, CheckedUtc = started, Problem = problem };
            return book;
        });
    }
}
