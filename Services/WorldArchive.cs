using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.InteropServices;

namespace LinxLauncher.Services;

/// <summary>完整保存世界树。归档、云下载和保护副本使用相同的目录清单及读取规则。</summary>
internal static class WorldArchive
{
    internal sealed record Snapshot(string Digest, long Bytes, int Files);
    private sealed record Item(string Name, bool Directory, long Size, string Hash);
    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(i =>
    {
        uint crc = (uint)i;
        for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xedb88320u);
        return crc;
    }).ToArray();

    internal static string Leaf(string name)
    {
        var stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.EndsWith('.') || name.EndsWith(' ') || name.Contains('~') && System.Text.RegularExpressions.Regex.IsMatch(name, @"~[0-9]") ||
            stem is "CON" or "AUX" or "PRN" or "NUL" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "0123456789¹²³".Contains(stem[3]))
            throw new InvalidDataException($"世界路径包含不受支持的名称「{name}」。");
        return name;
    }

    // File.Exists/Directory.Exists 会吞掉访问拒绝和外盘故障。只把确实缺失视为空位。
    internal static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static void CheckPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\?\") || path.StartsWith(@"\\.\"))
            throw new IOException("请选择标准绝对路径。");
        for (string? current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
            if (Attributes(current) is { } attrs && attrs.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"路径经过重解析点：{current}");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out ulong available, out ulong total, out ulong free);

    internal static void Space(string path, long bytes)
    {
        string? directory = path;
        while (directory != null && !Directory.Exists(directory)) directory = Path.GetDirectoryName(directory);
        if (directory == null || !GetDiskFreeSpaceExW(directory, out var available, out _, out _))
            throw new IOException($"无法读取目标卷的剩余空间：{path}");
        if (available < checked((ulong)bytes + 1024 * 1024))
            throw new IOException($"卷 {Path.GetPathRoot(path)} 空间不足，当前步骤至少需要 {bytes:N0} 字节。");
    }

    internal static bool SupportsGameLock(string world, LevelDatReader.Info? info) =>
        info?.DataVersion is >= 2586 && !world.StartsWith(@"\\", StringComparison.Ordinal) &&
        new DriveInfo(Path.GetPathRoot(world)!).DriveType != DriveType.Network;

    internal static FileStream? HoldSnapshot(string world, bool confirmedOffline)
    {
        var info = LevelDatReader.Read(Path.Combine(world, "level.dat")) ?? throw new IOException("世界元数据不可读，已保留原目录。");
        if (SupportsGameLock(world, info)) return OpenGameLock(world);
        if (!confirmedOffline) throw new IOException("请确认旧版或网络世界的所有写入程序已退出，再导出副本。");
        // 已确认的离线源或受控正常退出。旧式锁可能只保存会话时间，仍须复读完整清单。
        string path = Path.Combine(world, "session.lock");
        CheckPath(path);
        return Attributes(path) == null ? null : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    internal static FileStream HoldStopped(string world)
    {
        var level = LevelDatReader.Read(Path.Combine(world, "level.dat"));
        // 旧版只用时间戳，不遵守操作系统锁。此时不可证明活世界已停写。
        if (!SupportsGameLock(world, level))
            throw new IOException("无法确认这个世界已经停写。请使用离线归档，或将云存档另存为新世界。");
        return OpenGameLock(world);
    }

    private static FileStream OpenGameLock(string world)
    {
        string path = Path.Combine(world, "session.lock");
        CheckPath(path);
        bool exists = Attributes(path) != null;
        var file = new FileStream(path, exists ? FileMode.Open : FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, 1, exists ? FileOptions.None : FileOptions.DeleteOnClose);
        try { file.Lock(0, long.MaxValue); return file; }
        catch { file.Dispose(); throw; }
    }

    private static IEnumerable<(string Path, string Name, bool Directory)> Tree(string root, CancellationToken ct)
    {
        CheckPath(root);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var dir))
        {
            using var pinned = RootAccess.Pin(dir);
            foreach (var path in Directory.EnumerateFileSystemEntries(dir))
            {
                ct.ThrowIfCancellationRequested();
                Leaf(Path.GetFileName(path));
                var attrs = File.GetAttributes(path);
                if (attrs.HasFlag(FileAttributes.ReparsePoint)) throw new IOException($"世界包含重解析点：{path}");
                string rel = Path.GetRelativePath(root, path).Replace('\\', '/');
                bool directory = attrs.HasFlag(FileAttributes.Directory);
                if (!directory && rel.Equals("session.lock", StringComparison.OrdinalIgnoreCase)) continue;
                yield return (path, rel, directory);
                if (directory) pending.Push(path);
            }
        }
    }

    private static Snapshot Summarize(IEnumerable<Item> items)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long bytes = 0;
        int files = 0;
        foreach (var item in items.OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            // 名称不能含 NUL。目录与文件分别编码，空目录也参与摘要。
            digest.AppendData(Encoding.UTF8.GetBytes((item.Directory ? "D" : "F") + item.Name + "\0" + item.Hash + "\0"));
            bytes = checked(bytes + item.Size);
            if (!item.Directory) files++;
        }
        return new(Convert.ToHexString(digest.GetHashAndReset()), bytes, files);
    }

    private static string Copy(Stream source, Stream? target, long expected, uint? crc, CancellationToken ct, byte[] buffer)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        uint value = uint.MaxValue;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read = source.Read(buffer);
            if (read == 0) break;
            total = checked(total + read);
            if (total > expected) throw new InvalidDataException("文件超过声明的大小。");
            hash.AppendData(buffer, 0, read);
            if (crc.HasValue)
                for (int i = 0; i < read; i++) value = CrcTable[(value ^ buffer[i]) & 255] ^ (value >> 8);
            target?.Write(buffer, 0, read);
        }
        if (total != expected || crc.HasValue && ~value != crc.Value) throw new InvalidDataException("文件长度或 CRC 校验失败。");
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static Snapshot Inspect(string root, CancellationToken ct, ZipArchive? writer = null, bool cloudUpload = false)
    {
        var items = new List<Item>();
        var buffer = new byte[81920];
        foreach (var file in Tree(root, ct))
        {
            if (file.Directory)
            {
                writer?.CreateEntry(file.Name + "/");
                items.Add(new(file.Name, true, 0, ""));
                continue;
            }
            if (cloudUpload && Path.GetExtension(file.Name).ToLowerInvariant() is ".exe" or ".dll" or ".bat" or ".cmd" or ".ps1" or ".vbs" or ".scr" or ".msi" or ".com" or ".jar" or ".sh")
                throw new IOException($"世界包含云上传不支持的文件：{file.Name}。请使用完整本地备份。");
            using var pinnedFile = RootAccess.Pin(file.Path);
            using var input = File.OpenRead(file.Path);
            long size = input.Length;
            using var output = writer?.CreateEntry(file.Name, CompressionLevel.Fastest).Open();
            items.Add(new(file.Name, false, size, Copy(input, output, size, null, ct, buffer)));
        }
        return Summarize(items);
    }

    /// <summary>调用者持有世界停写锁和根租约。仅当完整快照、压缩包读回和源复读均相符才返回。</summary>
    internal static Snapshot Create(string world, string archivePath, Snapshot expected, bool cloudUpload, CancellationToken ct)
    {
        CheckPath(archivePath);
        Space(archivePath, checked(expected.Bytes + expected.Files * 512L));
        using (var file = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create, true))
                if (Inspect(world, ct, zip, cloudUpload) != expected) throw new IOException("打包期间世界已改变。");
            file.Flush(true);
        }
        if (Read(archivePath, null, ct) != expected || Inspect(world, ct) != expected)
            throw new InvalidDataException("归档读回与原世界不一致。");
        return expected;
    }

    internal sealed record ImportChoice(string Prefix, LevelDatReader.Info Info);

    internal static IReadOnlyList<ImportChoice> Choices(string path, CancellationToken ct, bool rootOnly = false)
    {
        using var zip = ZipFile.OpenRead(path);
        var choices = new List<ImportChoice>();
        if (zip.Entries.Count > 1000000) throw new InvalidDataException("归档条目过多。");
        // 根级世界的子目录可能包含维度或模组自己的 level.dat，整树导出后再导入必须保持一致。
        rootOnly |= zip.Entries.Any(e => e.FullName.Equals("level.dat", StringComparison.OrdinalIgnoreCase));
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = entry.FullName.Replace('\\', '/');
            if (name.EndsWith('/')) continue;
            var parts = name.Split('/');
            if (parts.Length > (rootOnly ? 1 : 2) || !parts[^1].Equals("level.dat", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var part in parts) Leaf(part);
            if (entry.Length > 64 * 1024 * 1024) throw new InvalidDataException("level.dat 超出读取上限。");
            using var source = entry.Open();
            using var meta = new MemoryStream();
            Copy(source, meta, entry.Length, entry.Crc32, ct, new byte[81920]);
            meta.Position = 0;
            var info = LevelDatReader.Read(meta);
            if (info != null) choices.Add(new(parts.Length == 1 ? "" : parts[0] + "/", info));
        }
        if (choices.Count == 0) throw new InvalidDataException("没有找到可读的世界元数据。");
        return choices;
    }

    internal static Snapshot Read(string archivePath, string? stage, CancellationToken ct, string? selectedWorld = null)
    {
        using var pinnedArchive = RootAccess.Pin(archivePath);
        using var knownStage = stage == null ? null : RootAccess.Pin(stage);
        using var zip = ZipFile.OpenRead(archivePath);
        if (zip.Entries.Count is 0 or > 1000000) throw new InvalidDataException("归档条目数无效。");
        var entries = new List<(ZipArchiveEntry Entry, string Name, bool Directory)>();
        var explicitNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long bytes = 0;
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            string name = entry.FullName.Replace('\\', '/');
            bool directory = name.EndsWith('/');
            if (directory) name = name[..^1];
            foreach (var part in name.Split('/')) Leaf(part);
            int unixType = (entry.ExternalAttributes >> 12) & 15;
            if (unixType is not (0 or 4 or 8) || ((FileAttributes)entry.ExternalAttributes).HasFlag(FileAttributes.ReparsePoint) ||
                !explicitNames.Add(name) || directory && entry.Length != 0)
                throw new InvalidDataException($"归档含链接、重复路径或无效条目：{name}");
            bytes = checked(bytes + entry.Length);
            entries.Add((entry, name, directory));
        }
        var levels = entries.Where(e => !e.Directory && (e.Name.Equals("level.dat", StringComparison.OrdinalIgnoreCase) ||
            e.Name.Count(ch => ch == '/') == 1 && e.Name.EndsWith("/level.dat", StringComparison.OrdinalIgnoreCase))).ToArray();
        var prefixes = levels.Select(e => e.Name[..(e.Name.LastIndexOf('/') + 1)]).ToArray();
        // 根级世界完整保留；没有根级世界的多世界归档以第一层目录为选择单位。
        var defaultPrefix = prefixes.Contains("") ? "" : prefixes.Length == 1 ? prefixes[0] : null;
        if (selectedWorld == null && defaultPrefix == null || selectedWorld != null && !prefixes.Contains(selectedWorld, StringComparer.Ordinal))
            throw new InvalidDataException("请选择归档中的一个世界。");
        string prefix = selectedWorld ?? defaultPrefix!;
        if (selectedWorld is { Length: > 0 })
        {
            if (entries.Any(e => (e.Name + "/").StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !(e.Name + "/").StartsWith(prefix, StringComparison.Ordinal))) throw new InvalidDataException("世界目录名大小写不一致。");
            entries.RemoveAll(e => !e.Name.StartsWith(prefix, StringComparison.Ordinal));
            bytes = entries.Sum(e => e.Entry.Length);
        }
        if (stage != null)
        {
            CheckPath(stage);
            Space(stage, bytes);
            if (Directory.EnumerateFileSystemEntries(stage).Any()) throw new IOException("暂存目录已被占用。");
        }
        var items = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);
        var buffer = new byte[81920];
        foreach (var (entry, full, directory) in entries)
        {
            if (directory && full + "/" == prefix) continue;
            if (!full.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidDataException("归档含世界目录以外的文件。");
            string name = full[prefix.Length..];
            if (name.Equals("session.lock", StringComparison.OrdinalIgnoreCase))
            {
                if (directory) throw new InvalidDataException("session.lock 类型无效。");
                using var lockData = entry.Open();
                Copy(lockData, null, entry.Length, entry.Crc32, ct, buffer);
                continue;
            }
            string? path = stage == null ? null : Path.Combine(stage, name);
            using var ancestors = path == null ? null : RootAccess.Pin(Path.GetDirectoryName(path)!, allowMissing: true);
            string[] parts = name.Split('/');
            for (int i = 1; i <= (directory ? parts.Length : parts.Length - 1); i++)
            {
                string parent = string.Join('/', parts, 0, i);
                if (!items.TryAdd(parent, new(parent, true, 0, "")) && (!items[parent].Directory || items[parent].Name != parent))
                    throw new InvalidDataException("归档含大小写或文件与目录冲突。");
            }
            if (path != null) Directory.CreateDirectory(directory ? path : Path.GetDirectoryName(path)!);
            if (directory) continue;
            using var pinnedParent = path == null ? null : RootAccess.Pin(Path.GetDirectoryName(path)!);
            using var input = entry.Open();
            using var output = path == null ? null : new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var hash = Copy(input, output, entry.Length, entry.Crc32, ct, buffer);
            output?.Flush(true);
            if (!items.TryAdd(name, new(name, false, entry.Length, hash))) throw new InvalidDataException("归档路径冲突。");
        }
        var result = Summarize(items.Values);
        if (stage != null && (LevelDatReader.Read(Path.Combine(stage, "level.dat")) == null || Inspect(stage, ct) != result))
            throw new InvalidDataException("暂存世界的 level.dat 或文件清单校验失败。");
        return result;
    }
}
