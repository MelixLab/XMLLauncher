using System.Diagnostics;
using System.Net.Sockets;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace LinxLauncher.Services;

internal sealed record ForwardLifetime(Guid Id, int Port, DateTimeOffset Start, DateTimeOffset? End, int Owner, DateTimeOffset OwnerStart);
internal sealed record PortLifetimes(List<ForwardLifetime> Rooms);
[JsonSerializable(typeof(PortLifetimes))]
internal partial class ForwardJson : JsonSerializerContext { }
internal static class RoomForwardHistory
{
    private static string FileName(int port) => Path.Combine(Paths.AppData, "rooms", $"forward-{port}.json");
    internal static void Open(Guid id, int port) => AtomicJsonStore.Update(FileName(port), ForwardJson.Default.PortLifetimes, old =>
    {
        var records = old?.Rooms ?? [];
        var now = DateTimeOffset.UtcNow;
        // An unclosed lease from a crashed owner has no verified end. Only its live owner can attest to it.
        records.Add(new(id, port, now, null, Environment.ProcessId, SessionHistory.ThisProcessStart));
        return new(records);
    });
    internal static void Close(Guid id, int port) => AtomicJsonStore.Update(FileName(port), ForwardJson.Default.PortLifetimes, old =>
    {
        var records = old?.Rooms ?? [];
        int index = records.FindIndex(r => r.Id == id);
        if (index >= 0 && records[index].End == null) records[index] = records[index] with { End = DateTimeOffset.UtcNow };
        return new(records);
    });
    internal static Guid? Find(int port, DateTimeOffset at)
    {
        var index = AtomicJsonStore.Read(FileName(port), ForwardJson.Default.PortLifetimes);
        var r = index?.Rooms.LastOrDefault(r => r.Start <= at);
        if (r == null || r.Port != port) return null;
        if (r.End != null) return at < r.End ? r.Id : null;
        using var owner = SessionHistory.OpenProcess(r.Owner, r.OwnerStart);
        return owner != null && at <= DateTimeOffset.UtcNow ? r.Id : null;
    }
}

public sealed class P2PSession : IDisposable
{
    public Guid Id { get; } = Guid.NewGuid();
    public string Code { get; internal set; } = "";
    public bool IsHost { get; }
    public int LocalPort => Link?.LocalPort ?? 0;
    public string Address => $"127.0.0.1:{LocalPort}";
    public int GuestCount, Ping = -1, Latency = -1;
    public string RequiredVersion { get; internal set; } = "";
    internal EasyTierLink? Link;
    internal XmlPrincipal Principal { get; }
    internal bool ForwardRegistered;
    private readonly CancellationTokenSource _stop = new();
    public CancellationToken Token => _stop.Token;
    private readonly IDisposable _update, _launcher;
    private readonly object _gate = new();
    private Task? _closing;
    internal Task? Beat;
    internal P2PSession(bool host, XmlPrincipal principal)
    {
        Principal = principal; IsHost = host;
        _update = UpdateService.HoldActivity();
        _launcher = GameSession.KeepLauncherOpen(host ? "正在主持联机房间" : "联机房间需要维持转发");
    }
    public Task CloseAsync() { lock (_gate) return _closing ??= CloseCoreAsync(); }
    internal LaunchDestination ConfirmJoinTarget()
    {
        Token.ThrowIfCancellationRequested();
        if (IsHost || !ForwardRegistered || Link?.OwnsForward() != true)
            throw new IOException("本房间的转发已失联，请重新加入。");
        return new(LaunchDestinationKind.Room, Id.ToString("N"), Address);
    }
    private async Task CloseCoreAsync()
    {
        try
        {
            try
            {
                _stop.Cancel();
                if (Beat != null) await Beat.ConfigureAwait(false);
            }
            finally
            {
                try { Link?.Stop(); }
                finally { if (ForwardRegistered) RoomForwardHistory.Close(Id, LocalPort); }
            }
            if (Code.Length != 0 && LinxAccountService.IsCurrent(Principal))
            {
                var reply = await LinxAccountService.CallAsync(Principal, IsHost ? "/api/lobby/unpublish" : "/api/lobby/leave",
                    new JsonObject { ["code"] = Code }, CancellationToken.None).ConfigureAwait(false);
                reply.doc?.Dispose();
            }
        }
        finally { _launcher.Dispose(); _update.Dispose(); }
    }
    public void Dispose() => _ = CloseAsync();
}

public static class P2P
{
    internal static async Task<List<JsonElement>> ListLobbyAsync(HttpClient http, string baseUrl, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var text = await http.GetStringAsync(baseUrl + "/api/lobby/rooms", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.GetProperty("items").EnumerateArray().Select(room => room.Clone()).ToList();
    }

    public static async Task<NatInfo> ProbeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        return await StunClient.DetectAsync(socket, ct);
    }
    internal static async Task<P2PSession> HostAsync(XmlPrincipal principal, string world, SessionRecord game, int port,
        string password, CancellationToken ct, NatKind observedNat = NatKind.Unknown)
    {
        ct.ThrowIfCancellationRequested();
        var room = new P2PSession(true, principal);
        try
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct, LinxAccountService.GetSessionCancellation(principal));
            using var process = SessionHistory.OpenProcess(game.JavaPid, game.JavaCreatedUtc);
            if (game.Target == null || process == null || !MultiplayerService.ListeningPorts(process).Contains(port))
                throw new IOException("该端口未由所选游戏进程监听。请在该游戏中对局域网开放，再确认端口。");
            string version = game.Target.BaseVersionId ?? game.VersionId;
            var reply = await Call(room, "/api/lobby/publish", new JsonObject { ["world_name"] = world, ["game_version"] = version,
                ["game_port"] = port, ["max_players"] = 8, ["password"] = password,
                ["nat_type"] = observedNat switch { NatKind.Cone => "cone", NatKind.Symmetric => "symmetric", _ => "unknown" } }, cancel.Token);
            room.Code = reply.GetProperty("room").GetProperty("code").GetString() ?? throw new IOException("大厅缺少房间号。");
            room.Link = await EasyTierLink.StartHostAsync(room.Code, Secret(password), port, cancel.Token);
            cancel.Token.ThrowIfCancellationRequested(); StartHeartbeat(room, password); return room;
        }
        catch { await room.CloseAsync(); throw; }
    }
    internal static async Task<P2PSession> JoinAsync(XmlPrincipal principal, string code, string password, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var room = new P2PSession(false, principal);
        try
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct, LinxAccountService.GetSessionCancellation(principal));
            var response = await Call(room, "/api/lobby/join", JoinBody(code, password), cancel.Token);
            room.Code = code;
            var data = response.GetProperty("room");
            int port = data.GetProperty("game_port").GetInt32();
            if (port is < 1 or > 65535) throw new IOException("房主尚未开放有效端口。");
            room.RequiredVersion = data.TryGetProperty("game_version", out var v) ? v.GetString() ?? "" : "";
            room.Link = await EasyTierLink.StartGuestAsync(code, Secret(password), port, MultiplayerService.AvailableForwardPort(), cancel.Token);
            var (connected, ping) = await room.Link.WaitPeerAsync(TimeSpan.FromSeconds(30), cancel.Token);
            if (!connected || !room.Link.OwnsForward()) throw new IOException("无法确认房主连接或本房间的本地转发端口。");
            room.Ping = ping; room.GuestCount = 1;
            RoomForwardHistory.Open(room.Id, room.LocalPort); room.ForwardRegistered = true;
            cancel.Token.ThrowIfCancellationRequested(); StartHeartbeat(room, password); return room;
        }
        catch { await room.CloseAsync(); throw; }
    }
    private static JsonObject JoinBody(string code, string password) => new() { ["code"] = code, ["password"] = password };
    private static string Secret(string password) => string.IsNullOrWhiteSpace(password) ? "linx-lobby" : password.PadRight(8, 'x');
    private static async Task<JsonElement> Call(P2PSession room, string path, JsonObject body, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var reply = await LinxAccountService.CallAsync(room.Principal, path, body, ct).ConfigureAwait(false);
        using var doc = reply.doc;
        if (!reply.ok || doc == null) throw new IOException(reply.error);
        return doc.RootElement.Clone();
    }
    private static void StartHeartbeat(P2PSession room, string password)
    {
        room.Beat = Task.Run(async () =>
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(room.Token, LinxAccountService.GetSessionCancellation(room.Principal));
            var ct = cancel.Token;
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(room.IsHost ? 4 : 12), ct);
                    if (!room.Link!.Running) break;
                    var (peers, ping) = await room.Link.ReadPeersAsync(ct);
                    room.GuestCount = peers; room.Ping = ping; room.Latency = room.Link.NodePing;
                    if (!room.IsHost && peers == 0) break;
                    await Call(room, room.IsHost ? "/api/lobby/heartbeat" : "/api/lobby/join", room.IsHost ?
                        new JsonObject { ["code"] = room.Code, ["latency"] = room.Latency } : JoinBody(room.Code, password), ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log.Warn("房间续期中断：" + ex.GetType().Name); }
        });
        _ = room.Beat.ContinueWith(_ => room.CloseAsync(), TaskScheduler.Default).Unwrap();
    }
}
