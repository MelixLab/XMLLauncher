using System.Text.Json;

namespace LinxLauncher.Services;

public sealed record PlayingRoute(string? SourceTag = null, string? AccountId = null, Guid? InstanceId = null,
    Guid? SessionId = null, Guid? ServerId = null, string? RoomId = null, string? ServerAddress = null);
public sealed record PlayHistoryScope(string? AccountId = null, Guid? InstanceId = null, DateOnly? From = null, DateOnly? Through = null)
{
    internal bool Includes(DateOnly date) => !(date < From || date > Through);
}
public sealed record PlayDay(DateOnly? Day, DateTimeOffset Start, DateTimeOffset End, string TimeZoneId);
public sealed record PlayHistoryRow(SessionRecord Record, IReadOnlyList<PlayDay> Slices, TimeSpan Duration, bool CrossesRange);
public sealed record PlayHistoryPreview(PlayHistoryScope Scope, IReadOnlyList<PlayHistoryRow> Rows, TimeSpan Duration, int ActiveDays)
{
    internal IReadOnlyDictionary<DateOnly, TimeSpan> Daily { get; init; } = new Dictionary<DateOnly, TimeSpan>();
}
public sealed record PlayHistoryExportResult(int Exported);
public sealed record PlayHistoryClearResult(int Cleared, int Skipped);

public static class PlayHistoryService
{
    public static PlayHistoryPreview Preview(PlayHistoryScope scope) => Summarize(SessionHistory.Recent(scope.AccountId, scope.InstanceId), scope);

    internal static PlayHistoryPreview Summarize(IEnumerable<SessionRecord> records, PlayHistoryScope scope)
    {
        if (scope.From > scope.Through) throw new ArgumentException("结束日期早于开始日期。");
        var rows = new List<PlayHistoryRow>();
        var observed = new List<PlayDay>();
        foreach (var group in records.Where(r => (scope.AccountId == null || r.Identity?.AccountId == scope.AccountId) &&
            (scope.InstanceId == null || r.Target?.InstanceId == scope.InstanceId)).GroupBy(r => r.SessionId))
        {
            var r = group.OrderByDescending(s => s.Terminal).ThenByDescending(s => s.OwnerGeneration).ThenByDescending(s => s.CheckpointUtc).First();
            // A launch attempt can have timestamps and a frozen target before Java exists.
            var all = r.JavaCreatedUtc.HasValue ? (r.Intervals ?? []).SelectMany(Split).ToList() : [];
            observed.AddRange(all);
            var selected = all.Where(piece => piece.Day is DateOnly d ? scope.Includes(d) : scope.From == null && scope.Through == null).ToArray();
            var dates = (r.Entries ?? []).Select(e => LocalDay(r, e.AtUtc)).Append(LocalDay(r, r.RequestedUtc)).ToList();
            if (r.JavaCreatedUtc is { } created) dates.Add(LocalDay(r, created));
            if (r.ExitUtc is { } exit) dates.Add(LocalDay(r, exit));
            if (selected.Length == 0 && !dates.Any(scope.Includes)) continue;
            rows.Add(new(r, selected, Union(selected), selected.Length != all.Count || dates.Any(d => !scope.Includes(d))));
        }
        var daily = DailyUnion(observed, scope);
        // With no date restriction, even a measured interval whose local date is unknown has a known duration.
        var duration = scope.From == null && scope.Through == null ? Union(observed) : TimeSpan.FromTicks(daily.Values.Sum(d => d.Ticks));
        return new(scope, rows.OrderByDescending(r => r.Record.RequestedUtc).ToArray(), duration, daily.Count) { Daily = daily };
    }

    private static Dictionary<DateOnly, TimeSpan> DailyUnion(List<PlayDay> slices, PlayHistoryScope scope)
    {
        // Sweep half-open intervals in UTC. Concurrent games on the same recorded date count once.
        // If two recorded time zones disagree about a date, retain the elapsed time only in the overall total.
        var edges = new List<(DateTimeOffset At, DateOnly Day, int Change)>();
        foreach (var slice in slices)
        {
            if (slice.Day is not DateOnly day) continue;
            edges.Add((slice.Start, day, 1));
            edges.Add((slice.End, day, -1));
        }
        edges.Sort((a, b) => a.At.CompareTo(b.At));
        var active = new Dictionary<DateOnly, int>();
        var totals = new Dictionary<DateOnly, TimeSpan>();
        DateTimeOffset? previous = null;
        foreach (var edge in edges)
        {
            if (previous is { } start && edge.At > start && active.Count == 1)
            {
                var day = active.First().Key;
                if (scope.Includes(day)) totals[day] = totals.GetValueOrDefault(day) + (edge.At - start);
            }
            int count = active.GetValueOrDefault(edge.Day) + edge.Change;
            if (count == 0) active.Remove(edge.Day);
            else active[edge.Day] = count;
            previous = edge.At;
        }
        return totals;
    }

    internal static DateOnly LocalDay(SessionRecord r, DateTimeOffset t)
    {
        var interval = r.Intervals?.LastOrDefault(i => i.StartUtc <= t) ?? r.Intervals?.FirstOrDefault();
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(t, Zone(interval?.TimeZoneId) ?? TimeZoneInfo.Local).DateTime);
    }
    private static TimeZoneInfo? Zone(string? id) => id != null && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : null;
    private static IEnumerable<PlayDay> Split(SessionInterval interval)
    {
        var start = interval.StartUtc.ToUniversalTime();
        var end = interval.EndUtc.ToUniversalTime();
        var zone = Zone(interval.TimeZoneId);
        while (start < end)
        {
            if (zone == null) { yield return new(null, start, end, interval.TimeZoneId); yield break; }
            var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, zone).DateTime);
            var next = date.AddDays(1).ToDateTime(TimeOnly.MinValue);
            while (zone.IsInvalidTime(next)) next = next.AddMinutes(1);
            var boundary = zone.IsAmbiguousTime(next)
                ? zone.GetAmbiguousTimeOffsets(next).Select(offset => new DateTimeOffset(next, offset).ToUniversalTime()).Where(t => t > start).Min()
                : new DateTimeOffset(next, zone.GetUtcOffset(next)).ToUniversalTime();
            var stop = boundary < end ? boundary : end;
            yield return new(date, start, stop, interval.TimeZoneId);
            start = stop;
        }
    }
    private static TimeSpan Union(IEnumerable<PlayDay> slices)
    {
        var covered = DateTimeOffset.MinValue;
        var duration = TimeSpan.Zero;
        foreach (var s in slices.OrderBy(s => s.Start))
        {
            var begin = s.Start > covered ? s.Start : covered;
            if (s.End <= begin) continue;
            duration += s.End - begin;
            covered = s.End;
        }
        return duration;
    }
    internal static bool IsRunning(SessionRecord record)
    {
        if (record.Terminal) return false;
        try { using var p = SessionHistory.OpenProcess(record.JavaPid, record.JavaCreatedUtc); return p != null; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
    internal static LaunchDestination? Destination(SessionRecord r, SessionEntry entry)
    {
        if (entry.HistoryOnly || entry.Kind == LaunchDestinationKind.Room) return null;
        var value = entry.Value ?? (r.Destination?.Kind == entry.Kind && r.Destination.Id == entry.Id ? r.Destination.Value : null);
        return value == null ? null : new(entry.Kind, entry.Id, value);
    }

    // Only the explicit Continue action may search the selected instance's saves directory.
    internal static LaunchDestination ResolveWorld(InstanceTarget target, LaunchDestination destination)
    {
        if (destination.Kind != LaunchDestinationKind.World || !Guid.TryParse(destination.Id, out var id) || id == Guid.Empty)
            throw new IOException("此记录缺少可验证的世界身份，请重新选择世界。");
        var root = new WorldRoot(target.GameRoot, [target]);
        root.Validate();
        var folder = RootAccess.Segment(destination.Value);
        var previous = Path.Combine("saves", folder, "level.dat");
        if (File.Exists(RootAccess.Child(target.GameRoot, previous)) && WorldRestoreService.Identify(root, folder).WorldId == id)
            return destination;
        var matches = WorldRestoreService.Worlds(root).Where(w => w.WorldId == id).Take(2).ToArray();
        if (matches.Length != 1) throw new IOException("无法在原实例中唯一定位上次进入的世界，请重新选择世界。");
        return destination with { Value = matches[0].Name };
    }

    internal static (SessionRecord? Record, LaunchDestination? Destination) Resume(IEnumerable<SessionRecord> runs)
    {
        SessionRecord? latest = null, confirmed = null;
        LaunchDestination? destination = null;
        var lastSuccess = DateTimeOffset.MinValue;
        foreach (var r in runs)
        {
            if (r.JavaCreatedUtc is not { } created || r.Target == null) continue;
            if (latest == null || created > latest.JavaCreatedUtc) latest = r;
            if (r.Destination == null && (r.ExitCode == 0 || !r.Terminal && r.WindowUtc != null) && created > lastSuccess)
            { confirmed = r; destination = null; lastSuccess = created; }
            foreach (var entry in r.Entries ?? [])
            {
                if (entry.AtUtc < lastSuccess || Destination(r, entry) is not { } target) continue;
                confirmed = r; destination = target; lastSuccess = entry.AtUtc;
            }
        }
        return (confirmed ?? latest, destination);
    }
    internal static string Elapsed(TimeSpan duration) => duration.TotalHours >= 1
        ? $"{(long)duration.TotalHours} 小时 {duration.Minutes} 分钟" : duration.TotalMinutes >= 1 ? $"{(int)duration.TotalMinutes} 分钟" : $"{(int)duration.TotalSeconds} 秒";

    public static async Task<PlayHistoryExportResult> ExportAsync(PlayHistoryPreview preview, Stream destination, CancellationToken ct)
    {
        using var json = new Utf8JsonWriter(destination, new() { Indented = true });
        json.WriteStartObject(); json.WriteNumber("schema", 1); json.WriteNumber("observedSeconds", preview.Duration.TotalSeconds);
        json.WriteNumber("activeDays", preview.ActiveDays); json.WriteStartArray("sessions");
        foreach (var row in preview.Rows)
        {
            ct.ThrowIfCancellationRequested();
            var r = row.Record;
            json.WriteStartObject(); json.WriteString("sessionId", r.SessionId); json.WriteString("accountId", r.Identity?.AccountId);
            if (r.Target != null) json.WriteString("instanceId", r.Target.InstanceId);
            json.WriteString("version", r.VersionId); json.WriteString("stage", r.Stage);
            if (preview.Scope.Includes(LocalDay(r, r.RequestedUtc))) json.WriteString("requestedUtc", r.RequestedUtc);
            json.WriteBoolean("unknownInterval", r.ObservationInterrupted); json.WriteBoolean("terminal", r.Terminal);
            if (r.ExitUtc is { } end && preview.Scope.Includes(LocalDay(r, end)))
            {
                json.WriteString("exitUtc", end);
                if (r.ExitCode is int code) json.WriteNumber("exitCode", code);
            }
            json.WriteStartArray("intervals");
            foreach (var s in row.Slices)
            {
                json.WriteStartObject(); json.WriteString("startUtc", s.Start); json.WriteString("endUtc", s.End);
                json.WriteString("timeZoneId", s.TimeZoneId); json.WriteString("localDate", s.Day?.ToString("yyyy-MM-dd")); json.WriteEndObject();
            }
            json.WriteEndArray(); json.WriteStartArray("entries");
            foreach (var e in (r.Entries ?? []).Where(e => preview.Scope.Includes(LocalDay(r, e.AtUtc))))
            {
                json.WriteStartObject(); json.WriteString("kind", e.Kind.ToString()); json.WriteString("id", e.Id);
                json.WriteBoolean("historyOnly", e.HistoryOnly); json.WriteString("atUtc", e.AtUtc); json.WriteString("value", e.Value); json.WriteEndObject();
            }
            json.WriteEndArray(); json.WriteEndObject();
            await json.FlushAsync(ct).ConfigureAwait(false);
        }
        json.WriteEndArray(); json.WriteEndObject(); await json.FlushAsync(ct).ConfigureAwait(false);
        return new(preview.Rows.Count);
    }

    public static Task<PlayHistoryClearResult> ClearAsync(PlayHistoryPreview confirmedPreview, CancellationToken ct) => Task.Run(() =>
    {
        int cleared = 0;
        foreach (var row in confirmedPreview.Rows.Where(r => r.Record.Terminal))
        {
            ct.ThrowIfCancellationRequested();
            var r = row.Record;
            var path = Path.Combine(SessionHistory.Folder(r.SessionId), "session.json");
            using var gate = AtomicJsonStore.Lock(path + ".lock", ct);
            var current = SessionHistory.Read(r.SessionId);
            // Terminal snapshots are immutable for the recorder. Compare the complete frozen revision before unlinking it.
            if (current?.Terminal != true || JsonSerializer.Serialize(current, SessionJsonContext.Default.SessionRecord) !=
                JsonSerializer.Serialize(r, SessionJsonContext.Default.SessionRecord)) continue;
            File.Delete(path + ".bak"); File.Delete(path + ".known"); File.Delete(path);
            cleared++;
        }
        return new PlayHistoryClearResult(cleared, confirmedPreview.Rows.Count - cleared);
    }, ct);
}
