using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace LinxLauncher.Services;

/// <summary>Serializes read/modify/write across launcher processes and retains the last committed document.</summary>
public static class AtomicJsonStore
{
    internal static FileStream Lock(string path, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var start = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 && start.Elapsed < TimeSpan.FromSeconds(5))
            {
                Thread.Sleep(25);
            }
        }
    }

    // Identity, grants, removals and live writers always use this strict read. Missing evidence stops writes.
    public static T? Read<T>(string path, JsonTypeInfo<T> type) where T : class
    {
        try { return ReadFile(path, type); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (File.Exists(path + ".bak") || File.Exists(path + ".known")) throw new InvalidDataException($"先前登记的清单正文缺失，请核对原件与备份：{path}", ex);
            return null;
        }
        catch (JsonException ex) { throw new InvalidDataException($"清单正文损坏，已保留原件：{path}", ex); }
    }

    private static T ReadFile<T>(string path, JsonTypeInfo<T> type) where T : class
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return JsonSerializer.Deserialize(input, type) ?? throw new InvalidDataException($"空清单：{path}");
    }

    /// <summary>Opt-in for rebuildable/non-authoritative data only. This read never promotes the backup.</summary>
    public static JsonReadResult<T> ReadRecoverable<T>(string path, JsonTypeInfo<T> type) where T : class
    {
        try
        {
            var value = Read(path, type);
            return new(value, value == null ? JsonReadSource.Missing : JsonReadSource.Primary, null);
        }
        catch (InvalidDataException ex)
        {
            try { return new(ReadFile(path + ".bak", type), JsonReadSource.Previous, ex.Message); }
            catch (Exception previous) when (previous is IOException or InvalidDataException or JsonException)
            { throw new InvalidDataException($"正文和上次副本均无法核对：{path}", new AggregateException(ex, previous)); }
        }
    }

    public static T Update<T>(string path, JsonTypeInfo<T> type, Func<T?, T> update) where T : class
    {
        using var gate = Lock(path + ".lock");
        var next = update(Read(path, type));
        WriteLocked(path, next, type);
        return next;
    }

    internal static void WriteLocked<T>(string path, T value, JsonTypeInfo<T> type)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, type);
                stream.Flush(flushToDisk: true);
            }
            if (!File.Exists(path + ".known"))
            {
                using var witness = new FileStream(path + ".known", FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                witness.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temp, path, path + ".bak");
            else File.Move(temp, path);
        }
        finally { File.Delete(temp); }
    }
}

public enum JsonReadSource { Missing, Primary, Previous }
public sealed record JsonReadResult<T>(T? Value, JsonReadSource Source, string? Problem) where T : class;
