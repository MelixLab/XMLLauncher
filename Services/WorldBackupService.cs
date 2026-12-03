using System.Text.Json.Nodes;

namespace LinxLauncher.Services;

/// <summary>由会话记录进程和本地世界页共用，同一物理世界的两个自动时机共用保留数量。</summary>
internal static class WorldBackupService
{
    internal static IReadOnlyList<WorldProtection> List(Guid? worldId = null) =>
        new[] { "automatic", "manual", "protection" }.SelectMany(k => WorldRestoreService.Backups(k, worldId)).OrderByDescending(b => b.Created).ToArray();

    internal static string Tasks => Path.Combine(WorldRestoreService.Store, "tasks");
    internal sealed record Pending(Guid SessionId, Guid InstanceId, bool AfterExit, string RootKey, long Revision, string Reason);

    internal static IReadOnlyList<Pending> PendingTasks()
    {
        WorldArchive.CheckPath(Tasks);
        if (WorldArchive.Attributes(Tasks) == null) return [];
        var list = new List<Pending>();
        foreach (string path in Directory.EnumerateFiles(Tasks, "*.json"))
        {
            var job = WorldRestoreService.Load(path);
            if (job == null || (string?)job["state"] == "complete") continue;
            list.Add(new(Guid.Parse((string)job["session"]!), Guid.Parse((string)job["instance"]!), (bool)job["afterExit"]!,
                (string)job["rootKey"]!, (long)job["revision"]!, (string?)job["error"] ?? "上次任务未完成"));
        }
        return list;
    }

    internal static async Task AutoAsync(InstanceTarget target, Guid sessionId, bool afterExit, int keep, CancellationToken ct, bool retryOffline = false)
    {
        await Task.Run(async () =>
        {
            var root = new WorldRoot(target.GameRoot, [target]);
            WorldRestoreService.OutsideWorld(WorldRestoreService.Store, root);
            var task = Path.Combine(Tasks, sessionId.ToString("N") + (afterExit ? "-exit" : "-start") + ".json");
            WorldArchive.CheckPath(task);
            using var owner = AtomicJsonStore.Lock(task + ".lock", ct);
            var job = WorldRestoreService.Load(task);
            if (job != null && ((string?)job["rootKey"] != target.GameRoot.PhysicalKey || (long?)job["revision"] != target.PathRevision ||
                (string?)job["instance"] != target.InstanceId.ToString())) throw new IOException("上次任务属于另一实例或路径修订。");
            if ((string?)job?["state"] == "complete") return;
            job ??= new JsonObject { ["schema"] = 1, ["session"] = sessionId.ToString(), ["instance"] = target.InstanceId.ToString(),
                ["rootKey"] = target.GameRoot.PhysicalKey, ["revision"] = target.PathRevision, ["afterExit"] = afterExit };
            job["state"] = "running";
            WorldRestoreService.Save(task, job);
            try
            {
                using var lease = await root.Lock(ct).ConfigureAwait(false);
                root.Validate();
                var errors = new List<string>();
                var worlds = WorldRestoreService.Worlds(root).ToDictionary(w => w.WorldId.ToString());
                if (job["remaining"] == null)
                {
                    var plan = new JsonObject();
                    foreach (var (id, item) in worlds) plan[id] = new JsonObject { ["key"] = item.Key, ["name"] = item.Name };
                    job["remaining"] = plan;
                    WorldRestoreService.Save(task, job);
                }
                var remaining = job["remaining"]!.AsObject();
                foreach (var (id, item) in remaining.ToArray())
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (!worlds.TryGetValue(id, out var world) || world.Key != (string?)item?["key"])
                            throw new IOException("原世界目录已改变，请核对留存的备份。");
                        string hex = WorldRestoreService.Hash(sessionId + "\0" + afterExit + "\0" + world.WorldId);
                        var archiveId = new Guid(Convert.FromHexString(hex).AsSpan(0, 16));
                        Store(world, true, archiveId, afterExit || retryOffline, Math.Max(1, keep), ct, afterExit ? "正常退出后" : "启动前");
                        remaining.Remove(id);
                        WorldRestoreService.Save(task, job);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { errors.Add((string?)item?["name"] + " · " + ex.Message); }
                }
                if (errors.Count > 0) throw new IOException(string.Join("\n", errors));
                job["state"] = "complete";
                job.Remove("error");
            }
            catch (Exception ex)
            {
                job["state"] = "pending";
                job["error"] = ex is OperationCanceledException ? "备份已中断" : ex.Message;
                WorldRestoreService.Save(task, job);
                throw;
            }
            WorldRestoreService.Save(task, job);
        }, ct).ConfigureAwait(false);
    }

    internal static async Task<string> ManualAsync(LocalWorld world, bool confirmedOffline, CancellationToken ct)
    {
        using var lease = await WaitForLease(() => world.Root.Lock(ct), ct).ConfigureAwait(false);
        return await Task.Run(() => Store(world, false, Guid.NewGuid(), confirmedOffline, 0, ct, "手动"), ct).ConfigureAwait(false);
    }

    // 当前 foundation 的租约冲突是普通 IOException；只有明确的租约占用才延迟，其余错误立即返回。
    internal static async ValueTask<RootLease> WaitForLease(Func<ValueTask<RootLease>> acquire, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return await acquire().ConfigureAwait(false); }
            catch (IOException ex) when (ex.Message.StartsWith("目录正在被操作 ", StringComparison.Ordinal))
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
    }

    // 持根租约时调用。归档完整读回后才公开元数据，再轮换已验证的自动备份。
    private static string Store(LocalWorld world, bool automatic, Guid archiveId, bool confirmedOffline, int keep, CancellationToken ct, string reason)
    {
        string kind = automatic ? "automatic" : "manual";
        WorldRestoreService.OutsideWorld(WorldRestoreService.Store, world.Root);
        var folder = Path.Combine(WorldRestoreService.Store, kind, world.WorldId.ToString("N"));
        string package = Path.Combine(folder, archiveId.ToString("N"));
        string path = Path.Combine(package, "world.zip");
        var metadata = Path.ChangeExtension(path, ".json");
        WorldArchive.CheckPath(path);
        Directory.CreateDirectory(folder);
        using var pinnedFolder = RootAccess.Pin(folder);
        foreach (var dir in Directory.EnumerateDirectories(folder, "*.partial").Concat(Directory.EnumerateDirectories(folder, "*.retired")))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(dir), "N", out _)) ClearPackage(dir);
        var existing = WorldRestoreService.Load(metadata);
        if (existing != null)
        {
            if (WorldArchive.Read(path, null, ct).Digest != (string?)existing["digest"]) throw new IOException($"已有备份无法读回：{path}");
            if (automatic) Rotate(world.WorldId, keep, ct);
            return path;
        }
        using var source = RootAccess.Pin(world.Path);
        using var stopped = Hold(world, confirmedOffline, !automatic, ct);
        var before = WorldArchive.Inspect(world.Path, ct);
        var last = automatic ? WorldRestoreService.Backups(kind, world.WorldId).FirstOrDefault() : null;
        if (last != null && last.Digest == before.Digest &&
            File.Exists(last.Archive) && WorldArchive.Read(last.Archive, null, ct) == before)
        {
            if (WorldArchive.Inspect(world.Path, ct) != before) throw new IOException("核对期间世界已改变，请重试。");
            Rotate(world.WorldId, keep, ct);
            return last.Archive;
        }
        string temp = package + ".partial";
        Directory.CreateDirectory(temp);
        try
        {
            WorldArchive.Create(world.Path, Path.Combine(temp, "world.zip"), before, false, ct);
            world.Root.Validate();
            if (RootAccess.Inspect(world.Path).PhysicalKey != world.Key) throw new IOException("打包后世界目录已更换。");
            WorldRestoreService.Save(Path.Combine(temp, "world.json"), new JsonObject { ["schema"] = 1, ["kind"] = kind, ["world"] = world.WorldId.ToString(),
                ["name"] = world.Name, ["root"] = world.Root.Root.FullPath, ["rootKey"] = world.Root.Root.PhysicalKey,
                ["version"] = world.Info?.Version, ["createdUtc"] = DateTime.UtcNow, ["digest"] = before.Digest, ["reason"] = reason,
                ["sequence"] = checked((last?.Sequence ?? 0) + 1) });
            ct.ThrowIfCancellationRequested();
            Directory.Move(temp, package);
            if (automatic) Rotate(world.WorldId, keep, ct);
            return path;
        }
        finally { if (Directory.Exists(temp)) ClearPackage(temp); }
    }

    private static void ClearPackage(string dir)
    {
        using (RootAccess.Pin(dir))
        {
            var files = Directory.GetFileSystemEntries(dir);
            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                if (name is not ("world.zip" or "world.json") &&
                    !(name.StartsWith("world.json.", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal) &&
                      Guid.TryParseExact(name["world.json.".Length..^4], "N", out _)))
                    throw new IOException($"备份目录出现额外文件，已保留：{file}");
                WorldArchive.CheckPath(file);
                if (File.GetAttributes(file).HasFlag(FileAttributes.Directory)) throw new IOException($"备份目录出现额外目录：{file}");
            }
            foreach (var file in files)
                File.Delete(file);
        }
        Directory.Delete(dir);
    }

    private static FileStream? Hold(LocalWorld world, bool confirmedOffline, bool waitForGame, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            world.Root.Validate();
            if (RootAccess.Inspect(world.Path).PhysicalKey != world.Key) throw new IOException("世界目录已更换。");
            try { return WorldArchive.HoldSnapshot(world.Path, confirmedOffline); }
            catch (IOException ex) when (waitForGame && (ex.HResult & 0xffff) is 32 or 33)
            {
                ct.WaitHandle.WaitOne(500);
            }
        }
    }

    private static void Rotate(Guid world, int keep, CancellationToken ct)
    {
        var snapshots = WorldRestoreService.Backups("automatic", world);
        if (snapshots.Count <= keep) return;
        // 保留组中任意归档丢失或损坏时保留老副本，供玩家处理。
        foreach (var retained in snapshots.Take(keep))
            if (WorldArchive.Read(retained.Archive, null, ct).Digest != retained.Digest) throw new IOException("最近自动备份无法读回，旧副本继续保留。");
        foreach (var obsolete in snapshots.Skip(keep))
        {
            ct.ThrowIfCancellationRequested();
            WorldArchive.CheckPath(obsolete.Archive);
            var package = Path.GetDirectoryName(obsolete.Archive)!;
            Directory.Move(package, package + ".retired");
            ClearPackage(package + ".retired");
        }
    }

    internal static async Task ExportAsync(LocalWorld world, RootRef folder, string name, bool confirmedOffline, CancellationToken ct)
    {
        string target = RootAccess.Child(folder, WorldArchive.Leaf(name));
        using var lease = await WaitForLease(() => RootAccess.AcquireAsync(Guid.NewGuid(), world.Root.Instances,
            [new(world.Root.Root, "", RootScope.GameData, RootAccessMode.Write), new(folder, name, RootScope.Tree, RootAccessMode.Write)], ct), ct).ConfigureAwait(false);
        await Task.Run(() =>
        {
            using var output = RootAccess.PinChild(folder, "");
            for (string? parent = folder.FullPath; parent != null; parent = Path.GetDirectoryName(parent))
                if (RootAccess.Inspect(parent).PhysicalKey == world.Key) throw new IOException("请选择世界目录以外的位置。");
            if (WorldArchive.Attributes(target) != null) throw new IOException("导出文件已存在，请使用新名称。");
            using var source = RootAccess.Pin(world.Path);
            using var stopped = Hold(world, confirmedOffline, true, ct);
            string temp = Path.Combine(folder.FullPath, Guid.NewGuid().ToString("N") + ".partial");
            try
            {
                var before = WorldArchive.Inspect(world.Path, ct);
                WorldArchive.Create(world.Path, temp, before, false, ct);
                ct.ThrowIfCancellationRequested();
                world.Root.Validate();
                if (RootAccess.Inspect(world.Path).PhysicalKey != world.Key) throw new IOException("导出期间世界目录已更换。");
                File.Move(temp, target);
            }
            finally { File.Delete(temp); }
        }, ct).ConfigureAwait(false);
    }
}
