using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace LinxLauncher.Services;

public static partial class ImportService
{
    public sealed class ImportResult
    {
        public int Versions { get; internal set; }
        public int Saves { get; internal set; }
        public int Mods { get; internal set; }
        public int Files { get; internal set; }
        public int PersonalFiles { get; internal set; }
        public long Bytes { get; internal set; }
        public string Target { get; internal set; } = "";
        public List<string> Skipped { get; } = new();
        public string CleanupMessage { get; internal set; } = "";
        public string Summary => $"已复制 {Files} 个文件（个人文件 {PersonalFiles}），共 {Bytes:N0} 字节；因冲突保留原件 {Skipped.Count} 个文件。" + CleanupMessage;
    }

    // Preserve the original service entry point; every caller uses the same classified manifest.
    public static async Task<ImportResult> ImportAsync(string sourceDir, IProgress<string>? progress, CancellationToken ct,
        bool importVersions = true, bool importSaves = true, bool importMods = true)
    {
        var location = ImportLocation.Capture(sourceDir, Paths.GameDir);
        var plan = await Task.Run(() => Preview(location, ct), ct);
        var selected = plan.Files.Select(f => f.Group).Where(g => g.Category switch
        {
            ImportCategory.Version or ImportCategory.Dependencies => importVersions,
            ImportCategory.World => importSaves, ImportCategory.Mod => importMods, _ => false
        }).ToHashSet();
        var result = await ExecuteAsync(plan, selected, progress, ct);
        void Refresh()
        {
            if (Names.Equals(Paths.GameDir, location.Destination.FullPath)) AppState.RefreshInstalled();
        }
        if (App.UI is { HasThreadAccess: false } dispatcher) dispatcher.TryEnqueue(Refresh);
        else Refresh();
        return result;
    }

    internal static async Task<ImportResult> ExecuteAsync(ImportPlan plan, IReadOnlySet<ImportGroup> groups, IProgress<string>? progress, CancellationToken ct)
    {
        var location = plan.Location;
        var operation = Guid.NewGuid();
        var claims = new RootClaim[] { new(location.Source, "", RootScope.Tree, RootAccessMode.Read),
            new(location.Destination, "", RootScope.Tree, RootAccessMode.Write) };
        using var lease = await RootAccess.AcquireAsync(operation, location.Instances, claims, ct).ConfigureAwait(false);
        return await Task.Run(() => Execute(plan, groups, operation, progress, ct), ct).ConfigureAwait(false);
    }

    private static ImportResult Execute(ImportPlan plan, IReadOnlySet<ImportGroup> groups, Guid operation, IProgress<string>? progress, CancellationToken ct)
    {
        var location = plan.Location;
        var source = location.Source;
        var target = location.Destination;
        using var pinnedSource = ImportDirectoryGuard.Pin(source.FullPath);
        using var pinnedTarget = ImportDirectoryGuard.Pin(target.FullPath);
        var selected = plan.Files.Where(f => groups.Contains(f.Group)).ToArray();
        var pending = selected.Where(f => f.Conflict == null).ToArray();
        var result = new ImportResult { Target = target.FullPath };
        result.Skipped.AddRange(selected.Where(f => f.Conflict != null).Select(f => f.RelativePath));
        void ValidateSelection()
        {
            var current = Preview(location, ct).Files.Where(f => groups.Contains(f.Group)).ToHashSet();
            if (!current.SetEquals(selected)) throw new IOException("来源文件或目标冲突已变化，请重新预览。");
        }
        ValidateSelection();
        if (pending.Length == 0) return result;
        long bytes = pending.Sum(f => f.Size);
        if (ImportDirectoryGuard.AvailableSpace(target.FullPath) < bytes) throw new IOException($"目标空间不足，需要 {bytes:N0} 字节：{target.FullPath}");
        string stage = RootAccess.Child(target, ".xml-import-" + operation.ToString("N"));
        var hashes = new Dictionary<string, byte[]>(Names);
        var stagedFiles = new HashSet<string>(Names);
        var published = new List<(string Relative, bool Directory)>();
        var directories = new HashSet<string>(Names);
        var mergeDirectories = new HashSet<string>(Names);
        foreach (var file in pending)
        {
            for (string? relative = file.IsDirectory ? file.RelativePath : Path.GetDirectoryName(file.RelativePath); !string.IsNullOrEmpty(relative); relative = Path.GetDirectoryName(relative))
            {
                if (!directories.Add(relative)) break;
                if (Directory.Exists(RootAccess.Child(target, relative))) mergeDirectories.Add(relative);
            }
        }
        // World and directory pack roots must never be merged, including a late-arriving empty directory.
        foreach (var file in pending.Where(f => f.Group.Category == ImportCategory.World || f.Unit != f.RelativePath && f.Group.Category != ImportCategory.Version))
            mergeDirectories.Remove(file.Unit);

        var worldLocks = new Stack<FileStream>();
        bool createdStage = false, retainStage = false;
        Exception? interrupted = null;
        try
        {
            foreach (var world in pending.Where(f => f.Group.Category == ImportCategory.World).Select(f => f.Unit).Distinct(Names))
            {
                string marker = RootAccess.Child(source, Path.Combine(world, "session.lock"));
                if (!File.Exists(marker)) continue;
                using var worldDir = ImportDirectoryGuard.Pin(Path.GetDirectoryName(marker)!);
                var handle = ImportDirectoryGuard.Read(marker);
                worldLocks.Push(handle);
                handle.ReadByte(); // A running Java world can hold an exclusive byte-range lock.
            }
            ImportDirectoryGuard.CreateStage(stage);
            createdStage = true;
            using (ImportDirectoryGuard.Pin(stage))
            {
                var buffer = new byte[128 * 1024];
                for (int i = 0; i < pending.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var file = pending[i];
                    string path = RootAccess.Child(source, file.RelativePath);
                    if (i == 0 || i % 100 == 0) progress?.Report($"暂存并校验 {i + 1:N0} / {pending.Length:N0} · {file.RelativePath}");
                    using var parent = ImportDirectoryGuard.Pin(Path.GetDirectoryName(path)!);
                    if (file.IsDirectory)
                    {
                        using var empty = ImportDirectoryGuard.Pin(path);
                        EnsureStagingParent(stage, Path.Combine(stage, file.RelativePath));
                        continue;
                    }
                    using var input = ImportDirectoryGuard.Read(path);
                    if (input.Length != file.Size || File.GetLastWriteTimeUtc(input.SafeFileHandle).Ticks != file.Modified)
                        throw new IOException("来源文件已变化：" + path);
                    string staged = Path.Combine(stage, file.RelativePath);
                    EnsureStagingParent(stage, Path.GetDirectoryName(staged)!);
                    using var stageParent = ImportDirectoryGuard.Pin(Path.GetDirectoryName(staged)!);
                    using var output = new FileStream(staged, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                    stagedFiles.Add(file.RelativePath);
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    int count;
                    while ((count = input.Read(buffer)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        output.Write(buffer, 0, count);
                        hash.AppendData(buffer, 0, count);
                    }
                    var digest = hash.GetHashAndReset();
                    output.Flush();
                    output.Position = 0;
                    if (output.Length != file.Size || !Hash(output, buffer, ct).AsSpan().SequenceEqual(digest)) throw new IOException("暂存校验失败：" + staged);
                    hashes.Add(file.RelativePath, digest);
                }
                progress?.Report("复核来源和冲突…");
                ValidateSelection();
                ct.ThrowIfCancellationRequested();
                progress?.Report("正在提交已核验文件…");
                var verified = new HashSet<string>(Names);
                CheckContents(stage, "", verified, checkHashes: false);
                if (verified.Count != hashes.Count || directories.Any(d => !Directory.Exists(Path.Combine(stage, d)))) throw new IOException("暂存清单已变化，请重新预览。");
                Publish("");
                foreach (var file in pending)
                {
                    ct.ThrowIfCancellationRequested();
                    string final = RootAccess.Child(target, file.RelativePath);
                    CheckPath(final);
                    if (file.IsDirectory ? !Directory.Exists(final) : new FileInfo(final).Length != file.Size) throw new IOException("提交后的文件大小不匹配：" + final);
                }
            }
        }
        catch (Exception ex)
        {
            interrupted = ex;
            var problems = new List<string>();
            foreach (var move in published.AsEnumerable().Reverse())
            {
                try { RollBack(move.Relative, move.Directory); }
                catch (Exception undo) { problems.Add(undo.Message); }
            }
            if (problems.Count != 0)
            {
                retainStage = true;
                throw new IOException($"{ex.Message}\n部分已提交文件无法撤回：{string.Join("\n", problems)}\n暂存位置：{stage}", ex);
            }
            throw;
        }
        finally
        {
            while (worldLocks.TryPop(out var worldLock)) worldLock.Dispose();
            if (createdStage && !retainStage)
            {
                try { RemoveStage(stage, ""); }
                catch (Exception cleanup)
                {
                    result.CleanupMessage = $"\n暂存目录待清理：{stage}（{cleanup.Message}）";
                    if (interrupted != null) throw new IOException(interrupted.Message + result.CleanupMessage, interrupted);
                }
            }
        }
        result.Files = pending.Count(f => !f.IsDirectory);
        result.Bytes = bytes;
        result.PersonalFiles = pending.Count(f => f.Group.IsPersonal && !f.IsDirectory);
        result.Versions = pending.Where(f => f.Group.Category == ImportCategory.Version).Select(f => f.Unit).Distinct(Names).Count();
        result.Saves = pending.Where(f => f.Group.Category == ImportCategory.World).Select(f => f.Unit).Distinct(Names).Count();
        result.Mods = pending.Count(f => f.Group.Category == ImportCategory.Mod);
        return result;

        void Publish(string relativeDir)
        {
            string stagedDir = Path.Combine(stage, relativeDir);
            string targetDir = relativeDir.Length == 0 ? target.FullPath : RootAccess.Child(target, relativeDir);
            using var from = ImportDirectoryGuard.Pin(stagedDir);
            using var to = ImportDirectoryGuard.Pin(targetDir);
            foreach (var staged in Directory.GetFileSystemEntries(stagedDir).OrderBy(p => p.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                ct.ThrowIfCancellationRequested();
                string relative = Path.Combine(relativeDir, Path.GetFileName(staged));
                string destination = RootAccess.Child(target, relative);
                bool directory = Attributes(staged).HasFlag(FileAttributes.Directory);
                if (directory && mergeDirectories.Contains(relative)) { Publish(relative); continue; }
                if (directory) Directory.Move(staged, destination);
                else File.Move(staged, destination, false);
                published.Add((relative, directory));
                if (published.Count == 1 || published.Count % 100 == 0) progress?.Report("已写入目标：" + destination);
            }
        }

        void RollBack(string relative, bool directory)
        {
            string destination = RootAccess.Child(target, relative);
            using var parent = ImportDirectoryGuard.Pin(Path.GetDirectoryName(destination)!);
            string staged = Path.Combine(stage, relative);
            using var stageParent = ImportDirectoryGuard.Pin(Path.GetDirectoryName(staged)!);
            // Move our addition out atomically first. Verify ownership in staging before allowing cleanup.
            if (directory) Directory.Move(destination, staged);
            else File.Move(destination, staged, false);
            try
            {
                var verified = new HashSet<string>(Names);
                CheckContents(staged, relative, verified, checkHashes: true);
                if (directory && hashes.Keys.Count(p => p.StartsWith(relative + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) != verified.Count)
                    throw new IOException("目录中的文件已变化。");
            }
            catch (Exception changed)
            {
                try
                {
                    if (directory) Directory.Move(staged, destination);
                    else File.Move(staged, destination, false);
                }
                catch (Exception restore) { throw new IOException($"{destination} 的副本保存在 {staged}。{restore.Message}", changed); }
                throw new IOException($"已保留目标 {destination}。{changed.Message}", changed);
            }
        }

        void CheckContents(string path, string relative, HashSet<string> verified, bool checkHashes)
        {
            if (!checkHashes) ct.ThrowIfCancellationRequested();
            if (Attributes(path).HasFlag(FileAttributes.Directory))
            {
                if (relative.Length != 0 && !directories.Contains(relative)) throw new IOException("出现清单外目录：" + path);
                using var pin = ImportDirectoryGuard.Pin(path);
                foreach (string child in Directory.EnumerateFileSystemEntries(path))
                    CheckContents(child, Path.Combine(relative, Path.GetFileName(child)), verified, checkHashes);
                return;
            }
            if (!hashes.TryGetValue(relative, out var digest) || !verified.Add(relative)) throw new IOException("出现清单外文件：" + path);
            if (checkHashes)
            {
                using var input = ImportDirectoryGuard.Read(path);
                if (!SHA256.HashData(input).AsSpan().SequenceEqual(digest)) throw new IOException("文件内容已变化：" + path);
            }
        }

        void RemoveStage(string path, string relativeDir)
        {
            using (ImportDirectoryGuard.Pin(path))
            {
                foreach (string child in Directory.GetFileSystemEntries(path))
                {
                    string relative = Path.Combine(relativeDir, Path.GetFileName(child));
                    if (Attributes(child).HasFlag(FileAttributes.Directory) && directories.Contains(relative)) RemoveStage(child, relative);
                    else if (stagedFiles.Contains(relative)) File.Delete(child);
                    else throw new IOException("暂存目录出现清单外内容：" + child);
                }
            }
            Directory.Delete(path, false);
        }
    }

    private static byte[] Hash(Stream stream, byte[] buffer, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int count;
        while ((count = stream.Read(buffer)) > 0) { ct.ThrowIfCancellationRequested(); hash.AppendData(buffer, 0, count); }
        return hash.GetHashAndReset();
    }

    private static void EnsureStagingParent(string stage, string directory)
    {
        if (Names.Equals(directory, stage)) return;
        string parent = Path.GetDirectoryName(directory)!;
        if (!Directory.Exists(parent)) EnsureStagingParent(stage, parent);
        using var pin = ImportDirectoryGuard.Pin(parent);
        Directory.CreateDirectory(directory);
        Attributes(directory);
    }

}
