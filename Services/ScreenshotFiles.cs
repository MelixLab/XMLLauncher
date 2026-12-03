using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace LinxLauncher.Services;

internal static partial class ScreenshotFiles
{
    private static string Bin => Path.Combine(ScreenshotCatalog.Store, "recycled");
    private static string Package(Guid id) => Path.Combine(Bin, id.ToString("N"));
    internal static ScreenshotReceipt[] Recycled()
    {
        WorldArchive.CheckPath(Bin);
        if (!Directory.Exists(Bin)) return [];
        using var owner = AtomicJsonStore.Lock(Path.Combine(Bin, "packages.lock"));
        var receipts = new List<ScreenshotReceipt>();
        foreach (var dir in Directory.EnumerateDirectories(Bin))
        {
            var name = Path.GetFileName(dir);
            if (Path.GetExtension(name) is ".partial" or ".restored" && Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out _))
            {
                TryClear(dir);
                continue;
            }
            if (!Guid.TryParseExact(name, "N", out var id)) continue;
            try
            {
                using var pin = RootAccess.Pin(dir);
                var manifest = Path.Combine(dir, "receipt.json");
                WorldArchive.CheckPath(manifest);
                var receipt = AtomicJsonStore.Read(manifest, ScreenshotJsonContext.Default.ScreenshotReceipt);
                if (receipt?.Id == id && receipt.Root != null && receipt.OriginalFolder != null && IsName(receipt.Original?.Name) &&
                    receipt.Digest is { Length: 64 } && receipt.Digest.All(Uri.IsHexDigit)) receipts.Add(receipt);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        return receipts.OrderByDescending(r => r.RecycledUtc).ToArray();
    }

    private static string ReadDigest(Stream source, CancellationToken ct)
    {
        byte[] buffer = new byte[81920];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int count;
        while ((count = source.Read(buffer)) != 0)
        {
            ct.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, count);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string WriteCopy(Stream source, string destination, CancellationToken ct)
    {
        WorldArchive.Space(destination, source.Length);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            byte[] buffer = new byte[81920];
            int count;
            while ((count = source.Read(buffer)) != 0)
            {
                ct.ThrowIfCancellationRequested();
                output.Write(buffer, 0, count);
                hash.AppendData(buffer, 0, count);
            }
            output.Flush(true);
        }
        using var check = File.OpenRead(destination);
        string expected = Convert.ToHexString(hash.GetHashAndReset());
        if (source.Length != check.Length || ReadDigest(check, ct) != expected)
            throw new IOException("截图副本与原件不一致。");
        return expected;
    }

    internal static string CopyName(RootRef folder, string suggested, HashSet<string>? reserved = null)
    {
        string name = suggested;
        if (!IsName(name)) throw new IOException("请选择 PNG 文件名。");
        for (int i = 0; i < 10000; i++)
        {
            string candidate = i == 0 ? name : $"{Path.GetFileNameWithoutExtension(name)} - 副本 {i}.png";
            if (reserved?.Contains(candidate) != true && WorldArchive.Attributes(RootAccess.Child(folder, candidate)) == null) return candidate;
        }
        throw new IOException("目标已有过多同名副本，请选择其他位置。");
    }

    private static string Publish(Stream source, RootRef folder, string name, string? digest, CancellationToken ct)
    {
        if (!IsName(name)) throw new IOException("请选择 PNG 文件名。");
        using var parent = RootAccess.PinChild(folder, "");
        var store = RootAccess.Inspect(ScreenshotCatalog.Store);
        for (string? dir = folder.FullPath; store.PhysicalKey != null && dir != null; dir = Path.GetDirectoryName(dir))
            if (RootAccess.Inspect(dir).PhysicalKey == store.PhysicalKey) throw new IOException("请选择图库内部存储以外的文件夹。");
        string target = RootAccess.Child(folder, name);
        if (WorldArchive.Attributes(target) != null) throw new IOException("目标文件已存在，请另存或跳过。");
        string temp = Path.Combine(folder.FullPath, Guid.NewGuid().ToString("N") + ".partial");
        try
        {
            var actual = WriteCopy(source, temp, ct);
            if (digest != null && digest != actual) throw new IOException("回收副本摘要不符，已保留现场。");
            ct.ThrowIfCancellationRequested();
            File.Move(temp, target);
            return target;
        }
        finally { File.Delete(temp); }
    }

    internal static async Task<string> ExportAsync(ScreenshotRoot root, ScreenshotEntry entry, RootRef folder, string name, CancellationToken ct, bool resume = false)
    {
        using var lease = await RootAccess.AcquireAsync(Guid.NewGuid(), root.Instances, [new(root.GameRoot, Path.Combine("screenshots", entry.Name), RootScope.Tree, RootAccessMode.Read), new(folder, name, RootScope.Tree, RootAccessMode.Write)], ct).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            using var source = Open(root.GameRoot, entry);
            var destination = RootAccess.Child(folder, name);
            if (resume && File.Exists(destination))
            {
                using var pin = RootAccess.PinChild(folder, name);
                using var existing = File.OpenRead(destination);
                if (source.Length != existing.Length || ReadDigest(source, ct) != ReadDigest(existing, ct))
                    throw new IOException("预留的导出文件名已被其他内容占用，请选择其他导出位置。");
                return destination;
            }
            return Publish(source, folder, name, null, ct);
        }, ct).ConfigureAwait(false);
    }

    private static string QueuePath => Path.Combine(ScreenshotCatalog.Store, "export-retry.json");

    internal static ScreenshotExportRetry[] PendingExports()
    {
        WorldArchive.CheckPath(QueuePath);
        return AtomicJsonStore.Read(QueuePath, ScreenshotJsonContext.Default.ScreenshotExportQueue)?.Items ?? [];
    }

    internal static ScreenshotExportRetry[] QueueExports(IEnumerable<(Guid Root, ScreenshotEntry File)> selected, RootRef folder, bool keepBoth)
    {
        WorldArchive.CheckPath(QueuePath);
        var jobs = new List<ScreenshotExportRetry>();
        AtomicJsonStore.Update(QueuePath, ScreenshotJsonContext.Default.ScreenshotExportQueue, previous =>
        {
            var items = previous?.Items.ToList() ?? [];
            var reserved = items.Where(j => j.Destination.RootId == folder.RootId).Select(j => j.OutputName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (root, file) in selected)
            {
                var job = items.Find(j => j.RootId == root && j.File == file && j.Destination == folder && j.KeepBoth == keepBoth);
                if (job == null)
                {
                    string name = keepBoth ? CopyName(folder, file.Name, reserved) : file.Name;
                    job = new(root, file, folder, keepBoth, name);
                    items.Add(job);
                    reserved.Add(name);
                }
                jobs.Add(job);
            }
            return new(items.ToArray());
        });
        return jobs.Distinct().ToArray();
    }

    internal static void FinishExports(IEnumerable<ScreenshotExportRetry> requests)
    {
        WorldArchive.CheckPath(QueuePath);
        AtomicJsonStore.Update(QueuePath, ScreenshotJsonContext.Default.ScreenshotExportQueue,
            previous => new((previous?.Items ?? []).Except(requests).ToArray()));
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, ref byte disposition, uint length);

    internal static async Task<ScreenshotReceipt> RecycleAsync(ScreenshotRoot root, ScreenshotEntry entry, CancellationToken ct)
    {
        // 只删除本目录项。硬链接的其他名称仍各自指向原来的文件。
        using var lease = await RootAccess.AcquireAsync(Guid.NewGuid(), root.Instances,
            [new(root.GameRoot, "screenshots", RootScope.Tree, RootAccessMode.Write)], ct).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            WorldRestoreService.OutsideWorld(Bin, new WorldRoot(root.GameRoot, root.Instances));
            var id = Guid.NewGuid();
            string package = Package(id), temp = package + ".partial";
            using var owner = AtomicJsonStore.Lock(Path.Combine(Bin, "packages.lock"), ct);
            using var parent = RootAccess.Pin(Bin);
            using var originalParent = RootAccess.PinChild(root.GameRoot, "screenshots");
            var originalFolder = RootAccess.Inspect(root.Directory);
            Directory.CreateDirectory(temp);
            try
            {
                using var source = Open(root.GameRoot, entry, recycle: true);
                string digest = WriteCopy(source, Path.Combine(temp, "image.png"), ct);
                var receipt = new ScreenshotReceipt(id, root.GameRoot, originalFolder, entry, digest, DateTime.UtcNow);
                AtomicJsonStore.WriteLocked(Path.Combine(temp, "receipt.json"), receipt, ScreenshotJsonContext.Default.ScreenshotReceipt);
                ct.ThrowIfCancellationRequested();
                if (AtomicJsonStore.Read(Path.Combine(temp, "receipt.json"), ScreenshotJsonContext.Default.ScreenshotReceipt) != receipt)
                    throw new IOException("回收记录读回失败，原图已保留。");
                Directory.Move(temp, package);
                ct.ThrowIfCancellationRequested();
                using var published = File.OpenRead(Path.Combine(package, "image.png"));
                if (ReadDigest(published, ct) != digest) throw new IOException("回收副本发布后读回失败，原图已保留。");
                ct.ThrowIfCancellationRequested();
                byte unlink = 1;
                if (!SetFileInformationByHandle(source.SafeFileHandle, 4, ref unlink, 1))
                    throw new IOException($"已保存可恢复副本，原图仍在 {root.Directory}。", new Win32Exception(Marshal.GetLastWin32Error()));
                return receipt;
            }
            finally { if (Directory.Exists(temp)) TryClear(temp); }
        }, ct).ConfigureAwait(false);
    }

    private static void TryClear(string package)
    {
        try
        {
            using (RootAccess.Pin(package))
            {
                foreach (var file in Directory.EnumerateFiles(package))
                {
                    var name = Path.GetFileName(file);
                    if (name is "image.png" or "receipt.json" or "receipt.json.known" ||
                        name.Length == 49 && name.StartsWith("receipt.json.", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal) &&
                        Guid.TryParseExact(name[13..^4], "N", out _)) File.Delete(file);
                }
            }
            Directory.Delete(package);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static RootRef OriginalFolder(ScreenshotReceipt receipt)
    {
        string path = RootAccess.Child(receipt.Root, "screenshots");
        if (!InstanceCatalog.SamePath(receipt.OriginalFolder.FullPath, path) || RootAccess.Refresh(receipt.OriginalFolder).Status != RootStatus.Available)
            throw new IOException("原截图文件夹已移走或被替换，请选择其他文件夹还原。");
        return receipt.OriginalFolder;
    }

    internal static async Task<string> RestoreAsync(ScreenshotReceipt receipt, RootRef folder, string name, CancellationToken ct, bool originalPosition = false)
    {
        using var lease = await RootAccess.AcquireAsync(Guid.NewGuid(), [], [new(folder, name, RootScope.Tree, RootAccessMode.Write)], ct).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            using var pinnedFolder = RootAccess.PinChild(folder, "");
            if (originalPosition && OriginalFolder(receipt) != folder) throw new IOException("原位置已变更。");
            string package = Package(receipt.Id);
            WorldArchive.CheckPath(package);
            using var owner = AtomicJsonStore.Lock(Path.Combine(Bin, "packages.lock"), ct);
            string result;
            using (RootAccess.Pin(package))
            {
                if (AtomicJsonStore.Read(Path.Combine(package, "receipt.json"), ScreenshotJsonContext.Default.ScreenshotReceipt) != receipt)
                    throw new IOException("回收记录已改变，请刷新。");
                var imagePath = Path.Combine(package, "image.png");
                using var pinnedImage = RootAccess.Pin(imagePath);
                using var image = File.OpenRead(imagePath);
                result = Publish(image, folder, name, receipt.Digest, ct);
            }
            // 读回并发布目标后才移出回收列表。进程中断最多留下一个额外副本。
            using var destination = File.OpenRead(result);
            if (ReadDigest(destination, ct) != receipt.Digest) throw new IOException("还原文件发布后读回失败，回收副本已保留。");
            Directory.Move(package, package + ".restored");
            TryClear(package + ".restored");
            return result;
        }, ct).ConfigureAwait(false);
    }
}
