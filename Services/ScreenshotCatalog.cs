using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace LinxLauncher.Services;

public sealed record ScreenshotEntry(string Name, string FileKey, long Bytes, long ModifiedUtcTicks, long ChangeTime);
internal sealed record ScreenshotIndex(int Schema, Guid RootId, ScreenshotEntry[] Files);
internal sealed record ScreenshotRoot(RootRef GameRoot, InstanceTarget[] Instances)
{
    internal string Label => (Instances.Length > 1 ? "共享 · " : "") + string.Join(" / ", Instances.Select(i => i.DisplayName));
    internal string Directory => Path.Combine(GameRoot.FullPath, "screenshots");
}
internal sealed record ScreenshotBucket(ScreenshotRoot Root, ScreenshotEntry[] Files, string? Status);
internal sealed record ScreenshotViewState(Guid? InstanceId, DateOnly? From, DateOnly? To, Guid? RootId, string? Name, string? FileKey, int Page, double Scroll);
internal sealed record ScreenshotExportRetry(Guid RootId, ScreenshotEntry File, RootRef Destination, bool KeepBoth, string OutputName);
internal sealed record ScreenshotExportQueue(ScreenshotExportRetry[] Items);
internal sealed record ScreenshotReceipt(Guid Id, RootRef Root, RootRef OriginalFolder, ScreenshotEntry Original, string Digest, DateTime RecycledUtc);

[JsonSerializable(typeof(ScreenshotIndex))]
[JsonSerializable(typeof(ScreenshotViewState))]
[JsonSerializable(typeof(ScreenshotReceipt))]
[JsonSerializable(typeof(ScreenshotExportQueue))]
internal partial class ScreenshotJsonContext : JsonSerializerContext { }

internal static class ScreenshotCatalog
{
    internal static string Store => Path.Combine(Paths.AppData, "screenshot-gallery");
    internal static string StateFile => Path.Combine(Store, "view.json");
    internal static ScreenshotRoot[] Roots() => new InstanceCatalog().List().GroupBy(i => i.GameRoot.RootId)
        .Select(g => new ScreenshotRoot(g.Select(i => i.GameRoot).FirstOrDefault(Accessible) ?? g.First().GameRoot, g.ToArray())).ToArray();

    private static bool Accessible(RootRef root)
    {
        if (root.Status != RootStatus.Available)
            return false;
        try
        {
            using var pin = RootAccess.PinChild(root, "");
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static string IndexPath(Guid id) => Path.Combine(Store, "index", id.ToString("N") + ".json");
    internal static ScreenshotBucket Cached(ScreenshotRoot root)
    {
        try
        {
            if (!Accessible(root.GameRoot)) return new(root, [], "位置不可用 · " + root.Directory);
            var path = IndexPath(root.GameRoot.RootId);
            WorldArchive.CheckPath(path);
            var index = AtomicJsonStore.ReadRecoverable(path, ScreenshotJsonContext.Default.ScreenshotIndex).Value;
            if (index is { Schema: 2, Files: not null } && index.RootId == root.GameRoot.RootId)
                return new(root, index.Files.Where(e => e != null && ScreenshotFiles.IsName(e.Name) && e.FileKey is { Length: 48 } && e.FileKey.All(Uri.IsHexDigit) && e.Bytes >= 0 && e.ModifiedUtcTicks is >= 0 and <= 3155378975999999999).DistinctBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToArray(), null);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
        return new(root, [], null);
    }

    internal sealed record Slice((ScreenshotRoot Root, ScreenshotEntry File)[] Rows, int Count, int Page, int Pages, int Selected);

    internal static Slice Page(ScreenshotBucket[] buckets, ScreenshotViewState state, int pageSize, bool restore)
    {
        // 每根已有时间序索引。日期以本地日历计算，多根通过归并只投影当前一页。
        bool InRange(ScreenshotEntry entry)
        {
            var date = DateOnly.FromDateTime(new DateTime(entry.ModifiedUtcTicks, DateTimeKind.Utc).ToLocalTime());
            return !(state.From > date || state.To < date);
        }
        var groups = buckets.Select(b => (b.Root, Files: state.From == null && state.To == null ? b.Files : b.Files.Where(InRange).ToArray())).ToArray();
        int count = groups.Sum(g => g.Files.Length);
        int selected = -1;
        if (restore && state.Name != null)
        {
            var matches = groups.Where(g => state.RootId == null || g.Root.GameRoot.RootId == state.RootId)
                .SelectMany(g => g.Files.Where(f => state.FileKey == null ? string.Equals(f.Name, state.Name, StringComparison.OrdinalIgnoreCase) : f.FileKey == state.FileKey)
                    .Select(f => (g.Root, File: f))).ToArray();
            var item = matches.FirstOrDefault(m => string.Equals(m.File.Name, state.Name, StringComparison.OrdinalIgnoreCase));
            if (item.File == null && matches.Length == 1) item = matches[0];
            if (item.File != null)
            {
                selected = 0;
                foreach (var group in groups)
                {
                    if (group.Root == item.Root) selected += Array.IndexOf(group.Files, item.File);
                    else
                    {
                        bool first = group.Root.GameRoot.RootId.CompareTo(item.Root.GameRoot.RootId) < 0;
                        selected += group.Files.TakeWhile(f => f.ModifiedUtcTicks > item.File.ModifiedUtcTicks || first && f.ModifiedUtcTicks == item.File.ModifiedUtcTicks).Count();
                    }
                }
            }
        }
        int pages = Math.Max(1, (count + pageSize - 1) / pageSize);
        int page = selected >= 0 ? selected / pageSize : Math.Clamp(state.Page, 0, pages - 1);
        int skip = page * pageSize;
        var rows = new List<(ScreenshotRoot, ScreenshotEntry)>(pageSize);
        if (groups.Length == 1)
            rows.AddRange(groups[0].Files.Skip(skip).Take(pageSize).Select(f => (groups[0].Root, f)));
        else
        {
            var queue = new PriorityQueue<(int Group, int Index), (long Time, Guid Root)>();
            void Enqueue(int group, int index)
            {
                if (index < groups[group].Files.Length)
                    queue.Enqueue((group, index), (-groups[group].Files[index].ModifiedUtcTicks, groups[group].Root.GameRoot.RootId));
            }
            for (int i = 0; i < groups.Length; i++) Enqueue(i, 0);
            while (rows.Count < pageSize && queue.TryDequeue(out var next, out _))
            {
                var group = groups[next.Group];
                if (skip-- <= 0) rows.Add((group.Root, group.Files[next.Index]));
                Enqueue(next.Group, next.Index + 1);
            }
        }
        return new(rows.ToArray(), count, page, pages, selected < 0 ? -1 : selected % pageSize);
    }

    // FileSystemWatcher 提供变更的目录项；启动、缓冲溢出和手动刷新执行全根核对。
    internal static ScreenshotBucket Refresh(ScreenshotBucket previous, IReadOnlyCollection<string>? changed, CancellationToken ct)
    {
        var root = previous.Root;
        if (RootAccess.Refresh(root.GameRoot).Status != RootStatus.Available)
            return new(root, [], "位置不可用 · " + root.Directory);
        try
        {
            var directory = RootAccess.Child(root.GameRoot, "screenshots");
            var oldEntries = previous.Files.ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);
            var files = changed == null ? new Dictionary<string, ScreenshotEntry>(StringComparer.OrdinalIgnoreCase) : new Dictionary<string, ScreenshotEntry>(oldEntries, StringComparer.OrdinalIgnoreCase);
            if (WorldArchive.Attributes(directory) == null)
                files.Clear();
            else
            {
                using var parent = RootAccess.PinChild(root.GameRoot, "screenshots");
                var names = changed ?? Directory.EnumerateFiles(directory, "*.png").Select(p => Path.GetFileName(p)!);
                foreach (var name in names)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!ScreenshotFiles.IsName(name))
                        continue;
                    var path = Path.Combine(directory, name);
                    try
                    {
                        if (WorldArchive.Attributes(path) is not { } a || (a & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                        {
                            files.Remove(name);
                            continue;
                        }

                        using var pin = RootAccess.Pin(path);
                        files[name] = ScreenshotFiles.Describe(pin.Handles[^1], name);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
                    {
                        if (ex is IOException io && (io.HResult & 0xffff) is 2 or 3)
                            files.Remove(name);
                        else if (oldEntries.TryGetValue(name, out var old))
                            files[name] = old;
                    }
                }
            }

            var entries = files.Values.OrderByDescending(e => e.ModifiedUtcTicks).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            if (!previous.Files.SequenceEqual(entries))
            {
                var path = IndexPath(root.GameRoot.RootId);
                try
                {
                    WorldArchive.CheckPath(path);
                    using var gate = AtomicJsonStore.Lock(path + ".lock", ct);
                    AtomicJsonStore.WriteLocked(path, new ScreenshotIndex(2, root.GameRoot.RootId, entries), ScreenshotJsonContext.Default.ScreenshotIndex);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return new(root, entries, "未能保存截图索引 · " + ex.Message);
                }
            }

            return new(root, entries, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return new(root, [], "位置不可用 · " + ex.Message);
        }
    }
}

internal static partial class ScreenshotFiles
{
    internal static bool IsName(string? name)
    {
        if (name is null || name.Length > 255 || !name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            RootAccess.Segment(name);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern unsafe bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, void* info, uint size);

    internal static unsafe ScreenshotEntry Describe(SafeFileHandle handle, string name)
    {
        byte* id = stackalloc byte[24]; // FILE_ID_INFO, 含卷序列号及 128 位文件 ID。
        long* basic = stackalloc long[5];
        long* standard = stackalloc long[3];
        if (!GetFileInformationByHandleEx(handle, 18, id, 24) || !GetFileInformationByHandleEx(handle, 0, basic, 40) ||
            !GetFileInformationByHandleEx(handle, 1, standard, 24)) throw new Win32Exception(Marshal.GetLastWin32Error());
        if ((((FileAttributes)basic[4]) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) throw new IOException("截图位置类型已改变。");
        return new(name, Convert.ToHexString(new ReadOnlySpan<byte>(id, 24)), standard[1], DateTime.FromFileTimeUtc(basic[2]).Ticks, basic[3]);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security, uint disposition, uint flags, nint template);

    internal static FileStream Open(RootRef root, ScreenshotEntry entry, bool recycle = false)
    {
        if (!IsName(entry.Name))
            throw new InvalidDataException("截图文件名无效。");
        var path = RootAccess.Child(root, Path.Combine("screenshots", entry.Name));
        using var parent = RootAccess.PinChild(root, "screenshots");
        // 对同一 no-follow 句柄读身份、复制和按目录项回收；共享读阻止原件在期间被替换或写入。
        var handle = CreateFileW(path, 0x80000000u | (recycle ? 0x10000u : 0), FileShare.Read, 0, 3, 0x00200000, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"截图不可读或正在写入：{path}", new Win32Exception(error));
        }

        try
        {
            if (Describe(handle, entry.Name) != entry)
                throw new IOException("原图已移动或改变，请刷新后重新选择。");
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }
}
