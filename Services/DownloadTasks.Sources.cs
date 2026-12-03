using System.Text.Json;

namespace LinxLauncher.Services;

public static partial class DownloadTasks
{
    static partial void RegisterSourceAdapters()
    {
        Register("resources", new ResourceDownloadAdapter());
        Register("mrpack", new PackDownloadAdapter());
    }

    internal static bool InspectResourceBytes(Guid id) => State(id).Phase == DownloadPhase.Waiting && !CommitInProgress(id);
    internal static string PreparedResource(DownloadPlan plan, int index) => Material(GameStage(plan), index);
    // The pack owns retirement of obsolete files. Reuse the verified transfer rollback for its other files.
    internal static string PackRollbackMarker(Guid id) => Path.Combine(Folder(id), "pack-rollback");
    internal static void BeginPackRollback(Guid id) => WriteMarker(PackRollbackMarker(id));
    internal static async Task RollbackPackFiles(DownloadPlan plan)
    {
        if (plan.Kind != "mrpack" || !File.Exists(PackRollbackMarker(plan.TaskId)))
            throw new InvalidOperationException();
        var journal = AtomicJsonStore.Read(Journal(plan.TaskId), DownloadJsonContext.Default.CommitJournal);
        if (journal != null)
        {
            if (journal.TaskId != plan.TaskId || journal.RootId != plan.Root.RootId || journal.Files.Length != plan.Files.Length)
                throw new InvalidDataException("包回滚记录与当前计划不符。");
            // Keep the journal until registration has been withdrawn. A crash can then re-enter the guard.
            File.Delete(Path.Combine(Folder(plan.TaskId), "registration"));
            await RollbackAsync(plan, GameStage(plan), journal.Files);
        }

        RootAccess.ReleaseDownloadCommit(plan.TaskId);
        File.Delete(PackRollbackMarker(plan.TaskId));
    }
}

internal sealed class ResourceDownloadAdapter : IDownloadPlanAdapter, IDownloadCommitGuard
{
    internal static ResourceIntent Intent(DownloadPlan plan) => JsonSerializer.Deserialize(plan.SourceState!, ResourceJson.Default.ResourceIntent) ?? throw new InvalidDataException("资源任务缺少来源。");
    private sealed class NoGuard : IDisposable
    {
        public void Dispose()
        {
        }
    }

    public IDisposable HoldForCommit(DownloadPlan plan, CancellationToken ct) => Intent(plan).Scope.World is { } w ? WorldResourceService.HoldForDataPackWrite(w) : new NoGuard();
    public async Task ValidateAsync(DownloadPlan plan, CancellationToken ct)
    {
        var intent = Intent(plan);
        var world = intent.Items.Any(i => i.Route == "datapacks");
        if (intent.Scope.Target != plan.Target || ResourceLibrary.Root(intent.Scope, world) != plan.Root || intent.Items.Length != plan.Files.Length)
            throw new IOException("目标或清单已经改变，请重新确认。");
        var registry = ResourceLibrary.Registry(plan.Root);
        for (int i = 0; i < plan.Files.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var selection = intent.Items[i];
            var file = plan.Files[i];
            if (ResourceLibrary.FilePlan(selection) != file)
                throw new IOException("资源意图与冻结文件不一致。");
            if (registry.Files.Values.Any(e => e.Locked && e.Asset.Project == selection.Asset.Project && e.Asset.Version != selection.Asset.Version))
                throw new IOException("此作品版本已锁定。");
            if (!DownloadTasks.InspectResourceBytes(plan.TaskId))
                continue;
            var material = DownloadTasks.PreparedResource(plan, i);
            var existing = RootAccess.Child(plan.Root, file.RelativePath);
            if (await VerifiedTransfer.MatchesAsync(existing, file, ct))
                material = existing;
            ResourceCompatibility.Check(selection.Route, material, plan.Target!, selection.SaveOnly);
        }
    }

    public Task CompleteAsync(DownloadPlan plan, CancellationToken ct)
    {
        var intent = Intent(plan);
        var path = ResourceLibrary.RegistryPath(plan.Root);
        AtomicJsonStore.Update(path, ResourceJson.Default.ResourceRegistry, previous =>
        {
            var ledger = previous ?? new(new(), new());
            if (!ledger.Receipts.Add(plan.TaskId))
                return ledger;
            foreach (var item in intent.Items)
            {
                var key = ResourceLibrary.Relative(item).ToUpperInvariant();
                bool locked = item.Locked || ledger.Files.TryGetValue(key, out var prior) && prior.Locked;
                ledger.Files[key] = new(item.Route, item.Asset, ResourceLibrary.Relative(item), item.Requires, locked);
            }

            return ledger;
        });
        if (!ResourceLibrary.Registry(plan.Root).Receipts.Contains(plan.TaskId))
            throw new IOException("资源登记未能读回。");
        return Task.CompletedTask;
    }
}
