using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace LinxLauncher.Services;

internal sealed record WorldRoot(RootRef Root, IReadOnlyList<InstanceTarget> Instances, bool External = false)
{
    internal string Parent => RootAccess.Child(Root, External ? "" : "saves");
    internal string Label => External ? "所选文件夹" : string.Join(" / ", Instances.Select(i => i.DisplayName));
    internal void Validate()
    {
        RootAccess.Child(Root, "");
        foreach (var target in Instances)
        {
            var now = new InstanceCatalog().Capture(target.InstanceId);
            if (now.PathRevision != target.PathRevision || now.GameRoot != target.GameRoot) throw new IOException("实例或路径修订已改变，请重新确认。");
        }
    }

    internal ValueTask<RootLease> Lock(CancellationToken ct) => RootAccess.AcquireAsync(Guid.NewGuid(), Instances,
        [new RootClaim(Root, "", RootScope.GameData, RootAccessMode.Write)], ct);
}

internal sealed record LocalWorld(WorldRoot Root, string Name, string Key, Guid WorldId, LevelDatReader.Info? Info)
{
    internal string Path => System.IO.Path.Combine(Root.Parent, Name);
}

internal sealed record RestoreTarget(WorldRoot Root, string Name, string? ParentKey, LocalWorld? Original, WorldArchive.Snapshot? Before)
{
    internal string Path => System.IO.Path.Combine(Root.Parent, Name);
}

internal sealed record WorldProtection(string Archive, string Name, string? RootKey, string OriginalRoot, DateTime Created, string Digest, Guid WorldId, string Kind, long? ArchiveBytes, long Sequence);

internal sealed record WorldRestoreResult(Guid WorldId, string Path, string? Protection, WorldArchive.Snapshot Snapshot);

/// <summary>世界身份、已确认的恢复目标及同卷提交。恢复日志只允许复原旧树，绝不自动提交未确认的新树。</summary>
internal static class WorldRestoreService
{
    internal static string Store => Path.Combine(Paths.AppData, "world-backups");
    private const string WorkName = ".xml-world-restore";
    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static IReadOnlyList<WorldRoot> Roots() => new InstanceCatalog().List().Where(i => i.GameRoot.Status == RootStatus.Available)
        .GroupBy(i => i.GameRoot.PhysicalKey).Select(g => new WorldRoot(g.First().GameRoot, g.ToArray())).ToArray();

    internal static IReadOnlyList<LocalWorld> Worlds(WorldRoot root)
    {
        string parent = root.Parent;
        if (WorldArchive.Attributes(parent) == null) return [];
        var list = new List<LocalWorld>();
        foreach (var path in Directory.EnumerateDirectories(parent))
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) continue;
            string name = Path.GetFileName(path);
            if (string.Equals(name, WorkName, StringComparison.OrdinalIgnoreCase)) continue;
            var level = Path.Combine(path, "level.dat");
            if (WorldArchive.Attributes(level) == null) continue;
            WorldArchive.CheckPath(level);
            list.Add(Identify(root, name));
        }
        return list.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string Key(string path) => RootAccess.Inspect(path).PhysicalKey ?? throw new IOException($"目录已失联或不可访问：{path}");
    private static string IdentityFile(WorldRoot root, string name) => Path.Combine(Store, "identities", root.Root.RootId.ToString("N"), Hash(name.ToUpperInvariant()) + ".json");

    internal static LocalWorld Identify(WorldRoot root, string name)
    {
        string path = Path.Combine(root.Parent, WorldArchive.Leaf(name));
        var key = Key(path);
        var id = new Guid(Convert.FromHexString(Hash(root.Root.RootId + "\0" + key)).AsSpan(0, 16));
        var index = Load(IdentityFile(root, name));
        if ((string?)index?["key"] == key) id = Guid.Parse((string)index!["world"]!);
        return new(root, name, key, id, LevelDatReader.Read(Path.Combine(path, "level.dat")));
    }

    internal static RestoreTarget Freeze(WorldRoot root, string name, LocalWorld? original, CancellationToken ct)
    {
        name = WorldArchive.Leaf(name);
        if (name.Equals(WorkName, StringComparison.OrdinalIgnoreCase)) throw new IOException("此名称供恢复事务使用。");
        var parent = root.Parent;
        var parentKey = WorldArchive.Attributes(parent) == null ? null : Key(parent);
        WorldArchive.Snapshot? before = null;
        if (original != null)
        {
            if (original.Root != root || original.Name != name || Key(original.Path) != original.Key) throw new IOException("目标世界已改变。");
            using var stopped = WorldArchive.HoldStopped(original.Path);
            before = WorldArchive.Inspect(original.Path, ct);
        }
        else if (WorldArchive.Attributes(Path.Combine(parent, name)) != null) throw new IOException("另存目录已存在，请选择新名称。");
        return new(root, name, parentKey, original, before);
    }

    internal static IReadOnlyList<WorldProtection> Protections() => Backups("protection");

    internal static IReadOnlyList<WorldProtection> Backups(string kind, Guid? worldId = null)
    {
        if (kind is not ("protection" or "automatic" or "manual")) throw new ArgumentException(nameof(kind));
        var folder = Path.Combine(Store, kind);
        WorldArchive.CheckPath(folder);
        if (WorldArchive.Attributes(folder) == null) return [];
        var backups = new List<WorldProtection>();
        foreach (var dir in Directory.EnumerateDirectories(folder, worldId?.ToString("N") ?? "*"))
        {
            if (!Guid.TryParseExact(Path.GetFileName(dir), "N", out var id)) continue;
            using var pinned = RootAccess.Pin(dir);
            var registrations = kind == "protection"
                ? Directory.EnumerateFiles(dir, "*.json").Where(p => Guid.TryParseExact(Path.GetFileNameWithoutExtension(p), "N", out _))
                : Directory.EnumerateDirectories(dir).Where(p => Guid.TryParseExact(Path.GetFileName(p), "N", out _)).Select(p => Path.Combine(p, "world.json"));
            foreach (string metadata in registrations)
            {
                var data = Load(metadata);
                // 轮换会整包移出目录。刚刚枚举到的恢复点可在读取前被另一进程移走。
                if (data == null && kind != "protection" && !Directory.Exists(Path.GetDirectoryName(metadata))) continue;
                if (data == null || (string?)data["kind"] != (kind == "protection" ? "before-replace" : kind) || !Guid.TryParse((string?)data["world"], out var registered) || registered != id)
                    throw new InvalidDataException($"无法核对备份登记：{metadata}");
                var archive = new FileInfo(Path.ChangeExtension(metadata, ".zip"));
                backups.Add(new(archive.FullName, WorldArchive.Leaf((string)data["name"]!),
                    (string?)data["rootKey"], (string)data["root"]!, (DateTime)data["createdUtc"]!, (string)data["digest"]!, id, kind,
                    archive.Exists ? archive.Length : null, (long?)data["sequence"] ?? 0));
            }
        }
        return backups.OrderByDescending(b => worldId.HasValue ? b.Sequence : 0).ThenByDescending(b => b.Created).ToArray();
    }

    internal static string CopyName(WorldRoot root, string suggested)
    {
        string name = WorldArchive.Leaf(suggested);
        if (WorldArchive.Attributes(Path.Combine(root.Parent, name)) == null) return name;
        for (int i = 1; i <= 10000; i++)
        {
            string next = $"{name} - 副本 {i}";
            if (WorldArchive.Attributes(Path.Combine(root.Parent, next)) == null) return next;
        }
        throw new IOException("另存名称已被占用，请输入其他名称。");
    }

    internal static JsonObject? Load(string path)
    {
        WorldArchive.CheckPath(path);
        if (WorldArchive.Attributes(path) == null) return null;
        using var file = File.OpenRead(path);
        return JsonNode.Parse(file)?.AsObject() ?? throw new IOException($"记录无法读取：{path}");
    }

    internal static void Save(string path, JsonObject data)
    {
        WorldArchive.CheckPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(Encoding.UTF8.GetBytes(data.ToJsonString()));
            file.Flush(true);
        }
        try { File.Move(temp, path, true); }
        finally { File.Delete(temp); }
    }

    internal static void OutsideWorld(string store, WorldRoot root)
    {
        WorldArchive.CheckPath(store);
        // 用物理目录身份同时识别 SUBST、不同盘符或别名下的同一祖先。
        var protectedRoots = new InstanceCatalog().List().Select(i => i.VersionRoot.PhysicalKey).Where(k => k != null).ToHashSet();
        protectedRoots.Add(root.Root.PhysicalKey);
        for (string? dir = store; dir != null; dir = Path.GetDirectoryName(dir))
            if (RootAccess.Inspect(dir).PhysicalKey is string key && protectedRoots.Contains(key)) throw new IOException("备份库与可移除实例或游戏目录重叠。");
        string relative = Path.GetRelativePath(root.Root.FullPath, store);
        if (relative == "." || !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar))
            throw new IOException("备份库位于游戏目录内，请先调整目录位置。");
    }

    // 最终确认可能跨网络。在移走原件或清理残留旧树前，重新打开已发布的保护点并持有到清理结束。
    private static IDisposable HoldProtection(string archive, Guid worldId, string? rootKey, string name, string? digest, CancellationToken ct)
    {
        string registration = Path.ChangeExtension(archive, ".json");
        var pins = RootAccess.Pin(archive);
        try
        {
            using var checkedRegistration = RootAccess.Pin(registration);
            pins.Handles.Add(File.OpenHandle(archive, FileMode.Open, FileAccess.Read, FileShare.Read));
            pins.Handles.Add(File.OpenHandle(registration, FileMode.Open, FileAccess.Read, FileShare.Read));
            var data = Load(registration);
            if (data == null || (string?)data["kind"] != "before-replace" || (string?)data["world"] != worldId.ToString() ||
                (string?)data["rootKey"] != rootKey || (string?)data["name"] != name || (string?)data["digest"] != digest ||
                WorldArchive.Read(archive, null, ct).Digest != digest)
                throw new IOException("覆盖前的保护副本或登记已改变，请核对原件。");
            return pins;
        }
        catch { pins.Dispose(); throw; }
    }

    // 调用者在整个准备和提交期间持有 root.Lock。最后一次云修订回读在保护与暂存完成后运行。
    internal static async Task<WorldRestoreResult> RestoreAsync(RestoreTarget target, string archive, Func<Task> verifyRevision,
        Action checkIntent, CancellationToken ct, string? expectedDigest = null, Action<Action>? commitIfCurrent = null, string? archiveWorld = null)
    {
        void Commit(Action action)
        {
            checkIntent();
            ct.ThrowIfCancellationRequested();
            if (commitIfCurrent == null) action();
            else commitIfCurrent(action);
        }
        var root = target.Root;
        string parent = root.Parent;
        OutsideWorld(Store, root);
        string? parentKey = WorldArchive.Attributes(parent) == null ? null : Key(parent);
        if (parentKey != target.ParentKey) throw new IOException("目标存档根已更换，请重新选择。");
        root.Validate();
        string pending = Path.Combine(Store, "pending");
        WorldArchive.CheckPath(pending);
        if (WorldArchive.Attributes(pending) != null)
        {
            foreach (string path in Directory.EnumerateFiles(pending, "*.json"))
            {
                var previous = Load(path);
                if ((string?)previous?["rootKey"] == root.Root.PhysicalKey && string.Equals((string?)previous?["name"], target.Name, StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"此世界有未完成的恢复事务 {Path.GetFileNameWithoutExtension(path)}。请重新进入云存档核对原件。");
            }
        }
        string destination = target.Path;
        var original = target.Original;
        if (original == null ? WorldArchive.Attributes(destination) != null : Key(destination) != original.Key)
            throw new IOException("目标世界已更换或被占用。");
        checkIntent(); ct.ThrowIfCancellationRequested();
        using var stopped = original == null ? null : WorldArchive.HoldStopped(destination);
        Directory.CreateDirectory(parent);
        parentKey = Key(parent);
        Guid task = Guid.NewGuid();
        string work = Path.Combine(RootAccess.Child(root.Root, WorkName), task.ToString("N"));
        string stage = Path.Combine(work, "new");
        string old = Path.Combine(work, "original");
        string journal = Path.Combine(Store, "pending", task.ToString("N") + ".json");
        string? protection = original == null ? null : Path.Combine(Store, "protection", original.WorldId.ToString("N"), task.ToString("N") + ".zip");
        bool moved = false, installed = false, committed = false;
        string? newKey = null;
        var record = new JsonObject { ["schema"] = 1, ["root"] = root.Root.FullPath, ["rootKey"] = root.Root.PhysicalKey,
            ["external"] = root.External, ["parentKey"] = parentKey, ["name"] = target.Name, ["oldKey"] = original?.Key,
            ["before"] = target.Before?.Digest, ["world"] = (original?.WorldId ?? Guid.NewGuid()).ToString(), ["phase"] = "staging" };
        Save(journal, record);
        try
        {
            if (WorldArchive.Attributes(work) != null) throw new IOException("暂存位置已被占用。");
            Directory.CreateDirectory(stage);
            record["workKey"] = Key(work);
            Save(journal, record);
            var snapshot = WorldArchive.Read(archive, stage, ct, archiveWorld);
            if (expectedDigest != null && snapshot.Digest != expectedDigest) throw new InvalidDataException("保护副本与登记摘要不符。");
            newKey = Key(stage);
            if (protection != null)
            {
                WorldArchive.CheckPath(protection);
                Directory.CreateDirectory(Path.GetDirectoryName(protection)!);
                string partial = protection + ".partial";
                WorldArchive.Create(destination, partial, target.Before!, false, ct);
                File.Move(partial, protection);
                Save(Path.ChangeExtension(protection, ".json"), new JsonObject { ["schema"] = 1, ["kind"] = "before-replace",
                    ["world"] = original!.WorldId.ToString(), ["root"] = root.Root.FullPath, ["rootKey"] = root.Root.PhysicalKey, ["name"] = target.Name,
                    ["version"] = original.Info?.Version, ["createdUtc"] = DateTime.UtcNow, ["digest"] = target.Before!.Digest });
            }
            record["phase"] = "prepared";
            record["newKey"] = newKey;
            record["after"] = snapshot.Digest;
            Save(journal, record);
            await verifyRevision().ConfigureAwait(false);
            checkIntent(); ct.ThrowIfCancellationRequested();
            using var protectionGuard = protection == null ? null :
                HoldProtection(protection, original!.WorldId, root.Root.PhysicalKey, target.Name, target.Before!.Digest, ct);
            root.Validate();
            if (Key(root.Parent) != parentKey || Key(stage) != newKey) throw new IOException("暂存或目标根身份已变。");
            if (original != null)
            {
                if (Key(destination) != original.Key || WorldArchive.Inspect(destination, ct) != target.Before) throw new IOException("本地修订已改变，请重新比较。");
                checkIntent(); ct.ThrowIfCancellationRequested();
                // Windows 拒绝重命名内部仍有打开文件的目录。根租约持续持有；若游戏在交接时抢锁，重命名失败。
                stopped!.Dispose();
                RootAccess.MoveDirectory(destination, old, original.Key);
                moved = true;
                if (WorldArchive.Inspect(old, ct) != target.Before) throw new IOException("停写交接期间原世界已变更。");
            }
            Commit(() =>
            {
                RootAccess.MoveDirectory(stage, destination, newKey);
                installed = true;
            });
            if (Key(destination) != newKey || WorldArchive.Inspect(destination, ct) != snapshot) throw new IOException("落盘世界读回失败。");
            var id = Guid.Parse((string)record["world"]!);
            Commit(() =>
            {
                Save(IdentityFile(root, target.Name), new JsonObject { ["key"] = newKey, ["world"] = id.ToString() });
                record["phase"] = "committed";
                Save(journal, record);
                committed = true;
            });
            stopped?.Dispose();
            if (WorldArchive.Attributes(old) != null && (Key(old) != original?.Key || WorldArchive.Inspect(old, CancellationToken.None) != target.Before))
                throw new IOException($"新世界已就位，旧目录出现额外更改并保留在 {old}。");
            RemoveWork(work);
            File.Delete(journal);
            return new(id, destination, protection, snapshot);
        }
        catch
        {
            if (!committed)
            {
                if (installed)
                {
                    if (Key(destination) != newKey || WorldArchive.Inspect(destination, CancellationToken.None).Digest != (string?)record["after"])
                        throw new IOException($"新目录已被其他程序更改，原件保留在 {old}，保护副本位于 {protection}。");
                    RootAccess.MoveDirectory(destination, stage, newKey!);
                }
                if (moved && WorldArchive.Attributes(destination) == null) RootAccess.MoveDirectory(old, destination, original!.Key);
                stopped?.Dispose();
                if ((!moved || Key(destination) == original!.Key) && WorldArchive.Attributes(old) == null)
                {
                    if (moved) Save(IdentityFile(root, target.Name), new JsonObject { ["key"] = original!.Key, ["world"] = original.WorldId.ToString() });
                    if (WorldArchive.Attributes(work) != null && Key(work) == (string?)record["workKey"]) RemoveWork(work);
                    File.Delete(journal);
                    if (protection != null && File.Exists(protection + ".partial")) File.Delete(protection + ".partial");
                }
            }
            throw;
        }
    }

    // 直接枚举自行创建的目录；重解析点或拒绝访问保留现场供重试。
    private static void RemoveWork(string directory)
    {
        if (WorldArchive.Attributes(directory) == null) return;
        using (RootAccess.Pin(directory))
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attrs = File.GetAttributes(entry);
                if (attrs.HasFlag(FileAttributes.ReparsePoint)) throw new IOException($"暂存目录包含意外链接：{entry}");
                if (attrs.HasFlag(FileAttributes.Directory)) RemoveWork(entry);
                else File.Delete(entry);
            }
        }
        Directory.Delete(directory);
    }

    internal static async Task<IReadOnlyList<string>> RecoverAsync(CancellationToken ct)
    {
        var notices = new List<string>();
        string folder = Path.Combine(Store, "pending");
        WorldArchive.CheckPath(folder);
        if (WorldArchive.Attributes(folder) == null) return notices;
        foreach (string path in Directory.EnumerateFiles(folder, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var task = Guid.ParseExact(Path.GetFileNameWithoutExtension(path), "N");
                var record = Load(path);
                if (record == null) continue;
                var physical = RootAccess.Inspect((string)record["root"]!);
                if (physical.PhysicalKey == null || physical.PhysicalKey != (string?)record["rootKey"]) throw new IOException("等待原磁盘重新连接。");
                var root = new WorldRoot(physical, [], (bool)record["external"]!);
                using var lease = await root.Lock(ct).ConfigureAwait(false);
                record = Load(path);
                if (record == null) continue;
                if ((int)record["schema"]! != 1 || Key(root.Parent) != (string?)record["parentKey"]) throw new IOException("目标根已更换。");
                string name = WorldArchive.Leaf((string)record["name"]!);
                string work = Path.Combine(RootAccess.Child(root.Root, WorkName), task.ToString("N"));
                if (WorldArchive.Attributes(work) != null && Key(work) != (string?)record["workKey"])
                    throw new IOException($"暂存目录身份待核对：{work}");
                string old = Path.Combine(work, "original"), stage = Path.Combine(work, "new");
                string dest = Path.Combine(root.Parent, name);
                string? oldKey = (string?)record["oldKey"], newKey = (string?)record["newKey"];
                string? current = WorldArchive.Attributes(dest) == null ? null : Key(dest);
                var worldId = Guid.Parse((string)record["world"]!);
                string protection = Path.Combine(Store, "protection", worldId.ToString("N"), task.ToString("N") + ".zip");
                bool committed = (string?)record["phase"] == "committed";
                using var protectionGuard = committed && oldKey != null ?
                    HoldProtection(protection, worldId, root.Root.PhysicalKey, name, (string?)record["before"], ct) : null;
                if (committed)
                {
                    if (current != newKey)
                        throw new IOException("请核对已提交世界及保护副本。");
                    if (WorldArchive.Attributes(old) != null && (Key(old) != oldKey || WorldArchive.Inspect(old, ct).Digest != (string?)record["before"]))
                        throw new IOException($"旧目录包含额外更改，已保留：{old}");
                }
                else
                {
                    if (current != null && current == newKey)
                    {
                        if (WorldArchive.Inspect(dest, ct).Digest != (string?)record["after"]) throw new IOException("提交后世界已变化，保留两份供选择。");
                        using (WorldArchive.HoldStopped(dest)) { }
                        RootAccess.MoveDirectory(dest, stage, current);
                        current = null;
                    }
                    if (oldKey != null && current == null && Key(old) == oldKey)
                    {
                        RootAccess.MoveDirectory(old, dest, oldKey);
                        current = oldKey;
                    }
                    if (WorldArchive.Attributes(old) != null || oldKey != current) throw new IOException("目标已改变，原件与保护副本保留。");
                    if (oldKey != null) Save(IdentityFile(root, name), new JsonObject { ["key"] = oldKey, ["world"] = worldId.ToString() });
                }
                RemoveWork(work);
                File.Delete(path);
                if (File.Exists(protection + ".partial")) File.Delete(protection + ".partial");
                notices.Add($"已核对上次恢复：{dest}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { notices.Add($"恢复待处理 {Path.GetFileNameWithoutExtension(path)}：{ex.Message}"); }
        }
        return notices;
    }
}
