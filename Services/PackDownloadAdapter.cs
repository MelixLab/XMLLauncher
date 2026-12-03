using System.IO.Compression;
using System.Text.Json.Nodes;
using LinxLauncher.Models;

namespace LinxLauncher.Services;

internal sealed class PackDownloadAdapter : IDownloadPlanBuilder, IDownloadFileSource, IDownloadCommitGuard
{
    private static string Prefix(PackIntent intent) => intent.Update == null ? "versions/" + RootAccess.Segment(intent.Name) + "/" : "";
    private static PackRow[] Writes(PackIntent intent) => intent.Rows.Where(row => row.Action == "replace" && row.Incoming != null).ToArray();
    private static PackIntent Read(DownloadPlan plan)
    {
        var intent = ModpackService.Read(plan.TaskId);
        if (plan.SourceState != intent.Id.ToString("D") || plan.Root != (intent.Update?.GameRoot ?? intent.Library) ||
            (intent.Update != null && intent.Update != plan.Target) || plan.Target?.LibraryRoot != intent.Library)
            throw new IOException("包目标与冻结计划不一致。");
        return intent;
    }

    private sealed class Guard : IDisposable
    {
        public void Dispose()
        {
        }
    }

    public IDisposable HoldForCommit(DownloadPlan plan, CancellationToken ct)
    {
        var intent = Read(plan);
        if (File.Exists(DownloadTasks.PackRollbackMarker(plan.TaskId)))
        {
            RestoreOld(plan, intent).GetAwaiter().GetResult();
            throw new IOException("已经恢复旧包和基线，可启动旧版或重试本任务。");
        }

        if (intent.Update != null) return PackProtection.HoldWorlds(intent.Update);
        AppState.Instances.ReserveMigration(intent.Id, plan.Target!, intent.Library, intent.Name);
        return new Guard();
    }

    private static string Retired(PackIntent intent, PackRow row) => ".xml-recovery/pack-retired/" + intent.Id.ToString("N") + "/" + row.Path;
    private static async Task RestoreOld(DownloadPlan plan, PackIntent intent)
    {
        foreach (var row in intent.Rows.Where(row => row.Action == "remove"))
        {
            var backup = RootAccess.Child(plan.Root, Retired(intent, row));
            var dest = RootAccess.Child(plan.Root, row.Path);
            if (File.Exists(dest) && await ResourceLibrary.Digest(dest, CancellationToken.None, true) == row.Disk)
                continue;
            if (File.Exists(dest) || !File.Exists(backup) || await ResourceLibrary.Digest(backup, CancellationToken.None, true) != row.Disk)
                throw new IOException("原文件或恢复位置发生变化，恢复副本保存在 " + backup);
            using var parent = RootAccess.Pin(Path.GetDirectoryName(dest)!);
            using var source = RootAccess.Pin(Path.GetDirectoryName(backup)!);
            File.Move(backup, dest);
        }

        await DownloadTasks.RollbackPackFiles(plan);
    }

    public async Task ValidateAsync(DownloadPlan plan, CancellationToken ct)
    {
        var intent = Read(plan);
        if (intent.Update == null)
        {
            if (!DownloadTasks.CommitInProgress(plan.TaskId) && Directory.Exists(RootAccess.Child(intent.Library, "versions/" + intent.Name)))
                throw new IOException("新包实例目录已被使用，请另建。");
            return;
        }

        if (!DownloadTasks.CommitInProgress(plan.TaskId) && File.Exists(DownloadTasks.PackRollbackMarker(plan.TaskId)))
            await DownloadTasks.RollbackPackFiles(plan);
        if (ModpackService.Baseline(intent.Instance)?.Task != intent.OldTask)
            throw new IOException("整合包基线已改变，请重新预览。");
        foreach (var row in intent.Rows.Where(row => row.Action != "protect"))
        {
            ct.ThrowIfCancellationRequested();
            var path = RootAccess.Child(plan.Root, row.Path);
            var digest = File.Exists(path) ? await ResourceLibrary.Digest(path, ct, true) : null;
            bool alreadyWritten = DownloadTasks.CommitInProgress(plan.TaskId) && row.Action == "replace" && row.Incoming?.Hash == digest;
            if (digest != row.Disk && !alreadyWritten)
                throw new IOException("预览后文件发生变化：" + row.Path);
        }

        if (DownloadTasks.CommitInProgress(plan.TaskId))
            return;
        if (DownloadTasks.InspectResourceBytes(plan.TaskId))
        {
            await PackProtection.VerifyBeforeCommit(intent, ct);
            return;
        }

        // A restricted file is supplied into its original plan slot. The player may keep playing until then.
        var writes = Writes(intent);
        for (int index = 0; index < writes.Length; index++)
        {
            var member = writes[index].Incoming!;
            if (member.Entry == null && member.Urls.Length == 0 && !File.Exists(DownloadTasks.PreparedResource(plan, index)))
                return;
        }

        await PackProtection.EnsureAsync(intent, ct);
    }

    public async Task<DownloadPlan> BuildAsync(DownloadPlan plan, CancellationToken ct)
    {
        var intent = Read(plan);
        var path = ModpackService.Cached(intent);
        using var hold = File.OpenRead(path);
        if (await ResourceLibrary.Digest(path, ct) != intent.ArchiveHash)
            throw new IOException("原整合包需要重新核对。");
        using var zip = ZipFile.OpenRead(path);
        var files = new List<TaskFile>();
        foreach (var row in Writes(intent))
        {
            var item = row.Incoming!;
            if (ModpackService.Protected(row.Path))
                throw new IOException("不能覆盖受保护目录：" + row.Path);
            if (item.Entry != null)
            {
                using var stream = (zip.GetEntry(item.Entry) ?? throw new IOException("包覆盖层缺失：" + item.Entry)).Open();
                await WriteMaterial(plan, files.Count, stream, ct);
            }

            files.Add(new(row.Path, Prefix(intent) + row.Path, item.Urls.FirstOrDefault(), item.Size, item.Sha1, item.Hash, null, row.Disk256));
        }

        if (intent.Update == null)
        {
            string parent = plan.Target!.VersionId;
            JsonObject profile;
            if (intent.Loader == LoaderKind.Vanilla)
                profile = new JsonObject { ["inheritsFrom"] = parent, ["type"] = "release" };
            else
            {
                var definition = RootAccess.Child(plan.Target.VersionRoot, parent + ".json");
                profile = JsonNode.Parse(await File.ReadAllTextAsync(definition, ct))!.AsObject();
            }
            profile["id"] = intent.Name;
            var bytes = System.Text.Encoding.UTF8.GetBytes(profile.ToJsonString());
            using var stream = new MemoryStream(bytes);
            await WriteMaterial(plan, files.Count, stream, ct);
            files.Add(new("instance-profile", Prefix(intent) + intent.Name + ".json", null, bytes.Length, Sha256: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))));
        }

        return plan with
        {
            Files = files.ToArray()
        };
    }

    private static async Task WriteMaterial(DownloadPlan plan, int i, Stream input, CancellationToken ct)
    {
        string dest = DownloadTasks.PreparedResource(plan, i), tmp = dest + ".extract";
        try
        {
            using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await input.CopyToAsync(output, ct);
                output.Flush(true);
            }

            File.Move(tmp, dest, true);
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    public Task<IReadOnlyList<string>> ResolveUrlsAsync(DownloadPlan plan, TaskFile file, CancellationToken ct)
    {
        var item = Read(plan).Rows.FirstOrDefault(row => row.Path == file.FileId)?.Incoming;
        return Task.FromResult<IReadOnlyList<string>>(item?.Urls.Where(ModpackService.PublicPackUrl).ToArray() ?? []);
    }

    public async Task CompleteAsync(DownloadPlan plan, CancellationToken ct)
    {
        var intent = Read(plan);
        if (ModpackService.Baseline(intent.Instance)?.Task == intent.Id)
        {
            AppState.Instances.Capture(intent.Instance);
            return;
        }

        try
        {
            await Register(plan, intent, ct);
        }
        catch (Exception ex) when (intent.Update != null)
        {
            // A committed baseline is authoritative even if the final read-back failed transiently.
            if (ModpackService.Baseline(intent.Instance)?.Task == intent.Id)
                throw;
            DownloadTasks.BeginPackRollback(intent.Id);
            await RestoreOld(plan, intent);
            throw new IOException("包更新未完成，旧版文件及原基线已恢复。" + ex.Message, ex);
        }
    }

    private static async Task Register(DownloadPlan plan, PackIntent intent, CancellationToken ct)
    {
        InstanceTarget target;
        if (intent.Update == null)
        {
            var gameRoot = RootAccess.Inspect(RootAccess.Child(intent.Library, "versions/" + intent.Name));
            target = AppState.Instances.CommitMigration(intent.Id, plan.Target!, intent.Instance, intent.Name,
                intent.Library, intent.Name, InstanceLayout.Isolated, gameRoot, new InstanceSettings { Isolated = true });
        }
        else
            target = intent.Update;
        await RetireRemovedFiles(target, intent, ct);

        var baseline = ModpackService.NextBaseline(intent, target.InstanceId);
        AtomicJsonStore.Update(ModpackService.BaselinePath(target.InstanceId), ResourceJson.Default.PackBaseline, previous =>
        {
            if (previous?.Task == intent.Id) return previous!;
            if (previous?.Task != intent.OldTask) throw new IOException("包基线发生并发更改。");
            return baseline;
        });
        if (AppState.Instances.Capture(target.InstanceId).GameRoot != target.GameRoot || ModpackService.Baseline(target.InstanceId)?.Task != intent.Id)
            throw new IOException("实例或包基线尚未读回。");
    }

    private static async Task RetireRemovedFiles(InstanceTarget target, PackIntent intent, CancellationToken ct)
    {
        foreach (var row in intent.Rows.Where(row => row.Action == "remove"))
        {
            if (ModpackService.Protected(row.Path) || row.Disk == null)
                throw new IOException("旧文件归属待核对：" + row.Path);
            var installed = RootAccess.Child(target.GameRoot, row.Path);
            var backup = RootAccess.Child(target.GameRoot, Retired(intent, row));
            if (File.Exists(backup) && !File.Exists(installed) && await ResourceLibrary.Digest(backup, ct, true) == row.Disk)
                continue;
            if (File.Exists(backup) || !File.Exists(installed) || await ResourceLibrary.Digest(installed, ct, true) != row.Disk)
                throw new IOException("旧文件已改变，保留原件：" + row.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            using var parent = RootAccess.Pin(Path.GetDirectoryName(installed)!);
            using var backupParent = RootAccess.Pin(Path.GetDirectoryName(backup)!);
            File.Move(installed, backup);
        }
    }
}
