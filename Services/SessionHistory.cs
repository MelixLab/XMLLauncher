using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LinxLauncher.Services;

public enum AfterLaunchPolicy { Background = 0, ExitLauncher = 1, Embedded = 2 }
public enum LaunchDestinationKind { World, Server, Room }
public sealed record LaunchDestination(LaunchDestinationKind Kind, string Id, string Value);
public sealed record SessionInterval(DateTimeOffset StartUtc, DateTimeOffset EndUtc, string TimeZoneId);
public sealed record SessionEntry(LaunchDestinationKind Kind, string Id, DateTimeOffset AtUtc)
{
    // Older records only have the destination ID and timestamp.
    public string? Value { get; init; }
    public bool HistoryOnly { get; init; }
}
public sealed record SessionRecord
{
    public int SchemaVersion { get; init; } = 1;
    public Guid SessionId { get; init; }
    public string VersionId { get; init; } = "";
    public InstanceTarget? Target { get; init; }
    public GameIdentity? Identity { get; init; }
    public LaunchDestination? Destination { get; init; }
    public AfterLaunchPolicy Policy { get; init; }
    public DateTimeOffset RequestedUtc { get; init; }
    public string Stage { get; init; } = "准备启动";
    public int OwnerPid { get; init; }
    public DateTimeOffset OwnerCreatedUtc { get; init; }
    public int OwnerGeneration { get; init; }
    public int? CandidatePid { get; init; }
    public DateTimeOffset? CandidateCreatedUtc { get; init; }
    public int? JavaPid { get; init; }
    public DateTimeOffset? JavaCreatedUtc { get; init; }
    public DateTimeOffset? WindowUtc { get; init; }
    public bool EmbeddedChildRequired { get; init; }
    public DateTimeOffset? EmbeddedWindowUtc { get; init; }
    public string? EmbeddedFailure { get; init; }
    public List<SessionEntry> Entries { get; init; } = [];
    public List<SessionInterval> Intervals { get; init; } = [];
    public DateTimeOffset? CheckpointUtc { get; init; }
    public DateTimeOffset? ExitUtc { get; init; }
    public int? ExitCode { get; init; }
    public bool ObservationInterrupted { get; init; }
    public bool EntryLogSupported { get; init; }
    public bool QuickTargetSupported { get; init; }
    public string? Error { get; init; }
    public bool Terminal { get; init; }
}

[JsonSerializable(typeof(SessionRecord))]
[JsonSerializable(typeof(JavaLaunchPlan))]
internal sealed partial class SessionJsonContext : JsonSerializerContext { }

public static class SessionHistory
{
    private static string Root => Path.Combine(Paths.AppData, "sessions");
    internal static string Folder(Guid id) => Path.Combine(Root, id.ToString("N"));
    internal static string Output(Guid id) => Path.Combine(Folder(id), "output.log");
    internal static string QuickPath(Guid id) => $"quickPlay/xml-{id:N}.json";
    internal static readonly DateTimeOffset ThisProcessStart = CurrentStart();
    private static DateTimeOffset CurrentStart() { using var self = Process.GetCurrentProcess(); return self.StartTime.ToUniversalTime(); }

    public static SessionRecord? Read(Guid sessionId)
    {
        var record = AtomicJsonStore.Read(Path.Combine(Folder(sessionId), "session.json"), SessionJsonContext.Default.SessionRecord);
        if (record != null && (record.SessionId != sessionId || record.SchemaVersion != 1)) throw new InvalidDataException("无法识别会话记录。");
        return record;
    }

    public static IReadOnlyList<SessionRecord> Recent(string? accountId = null, Guid? instanceId = null)
    {
        var list = new List<SessionRecord>();
        if (!Directory.Exists(Root)) return list;
        foreach (var dir in Directory.EnumerateDirectories(Root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(dir), "N", out var id)) continue;
            try
            {
                var r = Read(id);
                if (r != null && (accountId == null || r.Identity?.AccountId == accountId) &&
                    (instanceId == null || r.Target?.InstanceId == instanceId)) list.Add(r);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { Log.Warn($"无法读取会话 {id:N}"); }
        }
        return list.OrderByDescending(x => x.RequestedUtc).ToArray();
    }

    internal static SessionRecord Create(Guid id, string version, AfterLaunchPolicy policy, LaunchDestination? destination,
        InstanceTarget? target = null, GameIdentity? identity = null)
    {
        return AtomicJsonStore.Update(Path.Combine(Folder(id), "session.json"), SessionJsonContext.Default.SessionRecord,
            old => old != null ? throw new IOException("启动请求已存在。") : new SessionRecord
            {
                SessionId = id, VersionId = version, Destination = destination, Policy = policy, Target = target, Identity = identity,
                RequestedUtc = DateTimeOffset.UtcNow, OwnerPid = Environment.ProcessId, OwnerCreatedUtc = ThisProcessStart
            });
    }

    internal static SessionRecord Change(SessionRecord expected, Func<SessionRecord, SessionRecord> edit) =>
        AtomicJsonStore.Update(Path.Combine(Folder(expected.SessionId), "session.json"), SessionJsonContext.Default.SessionRecord,
            old =>
            {
                if (old == null || old.Terminal || old.OwnerGeneration != expected.OwnerGeneration ||
                    old.OwnerPid != expected.OwnerPid || old.SessionId != expected.SessionId)
                    throw new InvalidOperationException("会话记录已由其他进程处理。");
                var next = edit(old);
                // The recorder can sample just before the UI reparents the first visible game window.
                return old.WindowUtc != null && next.WindowUtc != old.WindowUtc ? next with { WindowUtc = old.WindowUtc } : next;
            });

    // Pin the process handle before inspecting the creation time. Never attach by PID alone.
    internal static Process? OpenProcess(int? pid, DateTimeOffset? created)
    {
        if (pid is not int id || id <= 0 || created == null) return null;
        Process? process = null;
        try
        {
            process = Process.GetProcessById(id);
            _ = process.SafeHandle;
            if (!process.HasExited && process.StartTime.ToUniversalTime() == created.Value.UtcDateTime) return process;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { }
        catch { process?.Dispose(); throw; }
        process?.Dispose();
        return null;
    }

    internal static void Append(Guid id, string text) => File.AppendAllText(Output(id), text + Environment.NewLine, new UTF8Encoding(false));

    internal static string Tail(Guid id, int bytes = 65536)
    {
        try
        {
            using var file = new FileStream(Output(id), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var trimmed = file.Length > bytes;
            if (trimmed) file.Seek(-bytes, SeekOrigin.End);
            using var reader = new StreamReader(file, Encoding.UTF8);
            if (trimmed) reader.ReadLine();
            return (trimmed ? "（仅预览日志末尾）\n" : "") + reader.ReadToEnd();
        }
        catch (FileNotFoundException) { return ""; }
    }

    internal static void CollectEntry(SessionRecord r, List<SessionEntry> entries)
    {
        if (!r.EntryLogSupported || r.Target == null || r.JavaCreatedUtc is not { } start) return;
        try
        {
            var relative = QuickPath(r.SessionId);
            var file = RootAccess.Child(r.Target.GameRoot, relative);
            if (!File.Exists(file)) return;
            using var pin = RootAccess.PinChild(r.Target.GameRoot, relative);
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is 0 or > 65536) return;
            byte[] payload = new byte[(int)stream.Length];
            stream.ReadExactly(payload);
            using var json = JsonDocument.Parse(payload);
            if (json.RootElement.ValueKind != JsonValueKind.Array) return;
            var end = r.ExitUtc ?? ObservationEnd(r);
            foreach (var item in json.RootElement.EnumerateArray())
            {
                try
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("lastPlayedTime", out var when) ||
                        !when.TryGetDateTimeOffset(out var at) || at < start || at > end) continue;
                    var world = item.TryGetProperty("world", out var nested) ? nested : item;
                    if (!world.TryGetProperty("type", out var kind) ||
                        !(world.TryGetProperty("id", out var id) || world.TryGetProperty("identifier", out id)) ||
                        id.GetString() is not { Length: > 0 } value) continue;
                    var entry = ReadEntry(r, entries, kind.GetString(), value, world, at.ToUniversalTime());
                    if (entry != null && !entries.Any(e => e.Kind == entry.Kind && e.Id == entry.Id && e.AtUtc == entry.AtUtc))
                        entries.Add(entry);
                }
                catch (Exception ex) when (ex is FormatException or InvalidOperationException or ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or System.ComponentModel.Win32Exception) { }
    }

    [DllImport("kernel32.dll", EntryPoint = "OpenProcess")]
    private static extern SafeProcessHandle OpenForTimes(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(SafeProcessHandle handle, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    private static DateTimeOffset ObservationEnd(SessionRecord r)
    {
        if (r.JavaPid is int pid)
        {
            // The recorder holds the JVM handle through its final sample. This also works after the process
            // leaves the enumeration of running processes, and rejects reuse of the same numerical PID.
            using var handle = OpenForTimes(0x101000, false, pid);
            var observed = DateTimeOffset.UtcNow;
            var state = handle.IsInvalid ? uint.MaxValue : WaitForSingleObject(handle, 0);
            if (state is 0 or 258 && GetProcessTimes(handle, out long created, out long exited, out _, out _) &&
                DateTime.FromFileTimeUtc(created) == r.JavaCreatedUtc?.UtcDateTime)
                return state == 258 ? observed : DateTime.FromFileTimeUtc(exited);
        }
        return r.Intervals.LastOrDefault()?.EndUtc ?? r.CheckpointUtc ?? r.JavaCreatedUtc!.Value;
    }

    private static SessionEntry? ReadEntry(SessionRecord r, List<SessionEntry> seen, string? kind, string value,
        JsonElement world, DateTimeOffset at)
    {
        if (kind == "singleplayer")
        {
            var folder = RootAccess.Segment(value);
            if (seen.Any(e => e.Kind == LaunchDestinationKind.World && e.AtUtc == at &&
                (e.Value == folder || e.Value == null && r.Destination?.Value == folder))) return null;
            string relative = Path.Combine("saves", folder, "level.dat");
            try
            {
                using var pin = RootAccess.PinChild(r.Target!.GameRoot, relative);
                if (File.Exists(RootAccess.Child(r.Target.GameRoot, relative)))
                {
                    var local = WorldRestoreService.Identify(new WorldRoot(r.Target.GameRoot, [r.Target]), folder);
                    return new(LaunchDestinationKind.World, local.WorldId.ToString("N"), at) { Value = folder };
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or System.ComponentModel.Win32Exception) { }
            return new(LaunchDestinationKind.World, folder, at) { Value = folder, HistoryOnly = true };
        }
        if (kind != "multiplayer") return null;
        var address = ServerAddress.Parse(value);
        if (world.TryGetProperty("port", out var port))
        {
            if (!port.TryGetInt32(out int number) || number is < 1 or > 65535 || address.ExplicitPort && address.Port != number) return null;
            address = ServerAddress.Parse($"{address.FormattedHost}:{number}");
        }
        var requested = r.Destination;
        bool matches = false;
        if (requested is { Kind: LaunchDestinationKind.Server or LaunchDestinationKind.Room })
        {
            var original = ServerAddress.Parse(requested.Value);
            matches = original.Host == address.Host && original.Port == address.Port;
            if (matches) address = original;
        }
        if (seen.Any(e => e.AtUtc == at && (e.Value == address.Canonical || matches && e.Id == requested!.Id))) return null;
        if (address.IsLoopback)
        {
            var room = address.CanReachRoomForward ? RoomForwardHistory.Find(address.Port, at) : null;
            if (room.HasValue) return new(LaunchDestinationKind.Room, room.Value.ToString("N"), at);
            if (matches && requested!.Kind == LaunchDestinationKind.Room)
                return new(LaunchDestinationKind.Server, address.Canonical, at) { Value = address.Canonical, HistoryOnly = true };
        }
        string? favorite = matches ? requested!.Id : null;
        if (favorite == null)
        {
            try { favorite = ServerFavorites.List().FirstOrDefault(s => s.Canonical == address.Canonical)?.Id.ToString("N"); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
        }
        return new(LaunchDestinationKind.Server, favorite ?? address.Canonical, at)
        { Value = address.Canonical, HistoryOnly = address.IsLoopback && favorite == null };
    }
}

internal sealed partial class SessionRedactor
{
    private readonly string[] _values;
    internal SessionRedactor(SessionRecord r, string? secret = null)
    {
        var server = r.Destination is { Kind: not LaunchDestinationKind.World } d ? d.Value : null;
        Uri.TryCreate("tcp://" + server, UriKind.Absolute, out var uri);
        _values = new[] { secret is { Length: > 1 } ? secret : null, r.Target?.GameRoot.FullPath, r.Target?.LibraryRoot.FullPath,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), r.Identity?.Uuid, server, uri?.Host }
            .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).Distinct().OrderByDescending(s => s.Length).ToArray();
    }
    [GeneratedRegex("(?i)((?:--|\\b)(?:access[_-]?token|refresh[_-]?token|client[_-]?token|password|session|authorization|api[_-]?key)[\\s\"':=]+)(?:Bearer\\s+)?(?:\"[^\"]*\"|[^\\s,;\\]}]+)")]
    private static partial Regex Fields();
    [GeneratedRegex(@"(?i)\bBearer\s+[^\s,;]+|\beyJ[\w-]+\.[\w-]+\.[\w-]+")]
    private static partial Regex Tokens();
    [GeneratedRegex(@"(?i)\b(?:[A-Z]:[\\/]Users[\\/]|/home/)[^\\/\s]+")]
    private static partial Regex ProfilePaths();
    [GeneratedRegex(@"(?i)(\b(?:connecting to|connected to|server address|remote address)[:= ]+)(?:\[[a-f\d:]+\]|[\p{L}\d_.:-]+)(?:[, :]+\d{1,5})?")]
    private static partial Regex ServerAddresses();
    internal string Clean(string value)
    {
        value = ServerAddresses().Replace(Tokens().Replace(Fields().Replace(value, "$1[已隐藏]"), "[已隐藏]"), "$1[已隐藏]");
        foreach (var token in _values) value = value.Replace(token, "[已隐藏]", StringComparison.OrdinalIgnoreCase);
        return ProfilePaths().Replace(value, "[用户目录]");
    }
}

internal static partial class SessionBackupHooks
{
    static partial void Prepare(InstanceTarget target, Guid sessionId, bool afterNormalExit, CancellationToken ct, ref Task? work);
    internal static Task Run(InstanceTarget target, Guid sessionId, bool afterNormalExit, CancellationToken ct)
    {
        Task? work = null;
        Prepare(target, sessionId, afterNormalExit, ct, ref work);
        return work ?? Task.CompletedTask;
    }
}
