using System.Security.Cryptography;
using System.Text.Json;
using System.Text;

namespace LinxLauncher.Services;

public static partial class ImportService
{
    private static string JobDirectory => Path.Combine(Paths.AppData, "migration-jobs");
    private static string JobFile(Guid id) => Path.Combine(JobDirectory, id.ToString("N") + ".json");
    private static MigrationJob? ReadJob(Guid id) => AtomicJsonStore.Read(JobFile(id), ImportJsonContext.Default.MigrationJob);

    internal static IEnumerable<MigrationJob> MigrationHistory()
    {
        if (!Directory.Exists(JobDirectory)) yield break;
        foreach (var path in Directory.EnumerateFiles(JobDirectory, "*.json").OrderByDescending(File.GetLastWriteTimeUtc))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id)) continue;
            var job = ReadJob(id);
            if (job?.Schema != 1 || job.Plan.Request.Id != id) throw new InvalidDataException("迁移日志无法识别：" + path);
            yield return job;
        }
    }

    internal static async Task<InstanceTarget?> RunMigrationAsync(MigrationPlan plan, IProgress<string>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var launcher = GameSession.KeepLauncherOpen("实例迁移进行中，可在迁移窗口暂停或等待完成");
        return await Task.Run(() => RunMigrationCoreAsync(plan, progress, ct), ct).ConfigureAwait(false);
    }

    private static async Task<InstanceTarget?> RunMigrationCoreAsync(MigrationPlan plan, IProgress<string>? progress, CancellationToken ct)
    {
        var request = plan.Request;
        // Serialize recovery, cancellation and commit for this intent across UI processes.
        using var activity = UpdateService.HoldActivity();
        using var owner = AtomicJsonStore.Lock(JobFile(request.Id) + ".owner", ct);
        var saved = ReadJob(request.Id);
        if (saved != null && (saved.Schema != 1 || PlanDigest(saved.Plan) != PlanDigest(plan)))
            throw new InvalidDataException("操作标识已绑定另一份迁移清单。");
        MigrationJob job = saved ?? new(1, plan, null, false);
        var library = request.TargetLibrary;
        var expected = request.Source.Target;
        bool package = IsPackage(request.Action);
        if (job.RolledBack) throw new IOException("此作业已撤回。");
        void Save() => AtomicJsonStore.Update(JobFile(request.Id), ImportJsonContext.Default.MigrationJob, _ => job);
        if (!package && (job.Registering || job.Complete) && AppState.Instances.GetMigrationReceipt(request.Id) is { } receipt)
        {
            if (receipt.InstanceId != request.ResultId || receipt.LibraryRoot.RootId != library.RootId ||
                !Names.Equals(receipt.VersionId, request.VersionId) || receipt.DisplayName != request.Name)
                throw new InvalidDataException("登记回执与作业的目标不符。");
            if (!job.Complete) { job = job with { Complete = true }; Save(); }
            return receipt;
        }
        if (job.Complete)
        {
            if (package) return null;
            throw new InvalidDataException("已完成的作业缺少登记回执。");
        }
        Save();
        var claims = MigrationClaims(plan);
        string versionId = IsIsolation(request.Action) ? expected.VersionId : request.VersionId;
        using var lease = await RootAccess.AcquireAsync(request.Id, request.Action == ImportAction.Foreign ? [] : [expected], claims, ct).ConfigureAwait(false);
        using var libraryPin = ImportDirectoryGuard.Pin(library.FullPath);
        var pins = new Stack<IDisposable>();
        try
        {
            foreach (var root in new[] { expected.LibraryRoot, expected.VersionRoot, expected.GameRoot }.Where(r => r.Status == RootStatus.Available).DistinctBy(r => r.RootId))
                pins.Push(RootAccess.PinChild(root, ""));
            string final = RootAccess.Child(library, plan.Folder);
            string stageRelative = ".xml-migration-" + request.Id.ToString("N");
            string stage = RootAccess.Child(library, stageRelative);
            bool published = plan.Folder.Length > 0 && job.StagedKey != null && RootAccess.Inspect(final).PhysicalKey == job.StagedKey;
            if (!package && request.Action != ImportAction.Foreign) AppState.Instances.ReserveMigration(request.Id, expected, library, versionId);
            if (published)
            {
                PinWorlds();
                VerifySource(job.StagedKey);
            }
            if (!published && plan.Folder.Length != 0)
            {
                if (Path.Exists(final)) throw new IOException("目标已被占用，保留原件：" + final);
                progress?.Report("正在核对来源与空间…");
                VerifySource(null);
                PinWorlds();
                if (job.StagedKey == null)
                {
                    if (Path.Exists(stage)) throw new IOException("发现未登记的暂存目录，请保留并另建作业：" + stage);
                    ImportDirectoryGuard.CreateStage(stage);
                    var key = RootAccess.Inspect(stage).PhysicalKey ?? throw new IOException("无法识别暂存根");
                    job = job with { StagedKey = key };
                    Save();
                }
                if (RootAccess.Inspect(stage).PhysicalKey != job.StagedKey) throw new IOException("暂存目录已替换或失联：" + stage);
                using (ImportDirectoryGuard.Pin(stage))
                {
                    long required = plan.Contents.Where(e => !e.Directory && !Matches(Path.Combine(stage, e.Relative), e, ct)).Sum(e => e.Size)
                        + plan.Dependencies.Where(e => !Matches(RootAccess.Child(library, e.Relative), e, ct)).Sum(e => e.Size);
                    if (ImportDirectoryGuard.AvailableSpace(library.FullPath) < required) throw new IOException($"目标卷空间不足，仍需 {required:N0} 字节。");
                    int count = 0;
                    foreach (var entry in plan.Contents)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (count++ % 100 == 0) progress?.Report($"暂存 {count} / {plan.Contents.Length} · {entry.Relative}");
                        Materialize(stage, entry);
                    }
                    foreach (var entry in plan.Dependencies) Materialize(library.FullPath, entry);
                    VerifyTree(stage);
                    VerifySource(null);
                }
                ct.ThrowIfCancellationRequested();
                EnsureStagingParent(library.FullPath, Path.GetDirectoryName(final)!);
                if (request.Action == ImportAction.Foreign)
                {
                    job = job with { ExternalReserved = true };
                    Save();
                    AppState.Instances.ReserveExternalImport(request.Id, ExternalIntent(plan, job.StagedKey!), RootAccess.Inspect(stage));
                }
                RootAccess.MoveDirectory(stage, final, job.StagedKey!);
                published = true;
                progress?.Report("已发布，正在核对目标目录…");
            }
            if (published)
            {
                pins.Push(ImportDirectoryGuard.Pin(final));
                if (RootAccess.Inspect(final).PhysicalKey != job.StagedKey) throw new IOException("待登记目录已更换。");
                VerifyTree(final);
                foreach (var entry in plan.Dependencies)
                    if (!Matches(RootAccess.Child(library, entry.Relative), entry, ct)) throw new IOException("依赖已更改：" + entry.Relative);
            }
            InstanceTarget? result = null;
            if (!package)
            {
                var layout = request.Action switch { ImportAction.Share => InstanceLayout.Shared, ImportAction.Fresh or ImportAction.CopyData => InstanceLayout.Custom, _ => InstanceLayout.Isolated };
                var game = layout == InstanceLayout.Shared ? library : request.Action == ImportAction.UseVersion ? expected.VersionRoot : RootAccess.Inspect(final);
                if (request.LinkedGameRoot is { } linkedRoot)
                {
                    game = RootAccess.Inspect(RootAccess.Child(linkedRoot, ""));
                    layout = game.RootId == library.RootId ? InstanceLayout.Shared : InstanceLayout.Custom;
                }
                job = job with { Registering = true };
                Save();
                result = request.Action == ImportAction.Foreign ? AppState.Instances.CommitExternalImport(request.Id, ExternalIntent(plan, job.StagedKey!)) :
                    AppState.Instances.CommitMigration(request.Id, expected, request.ResultId, request.Name, library, versionId, layout, game, request.Source.Settings);
            }
            if (result != null) progress?.Report("已登记，正在保存作业回执…");
            if (job.TransferKey != null)
            {
                string scratch = RootAccess.Child(library, ".xml-transfer-" + request.Id.ToString("N"));
                if (RootAccess.Inspect(scratch).PhysicalKey == job.TransferKey && !Directory.EnumerateFileSystemEntries(scratch).Any())
                    Directory.Delete(scratch, recursive: false);
            }
            job = job with { Complete = true };
            Save();
            return result;

            void VerifySource(string? publishedKey)
            {
                var current = PlanMigration(request, ct, publishedKey);
                if (current.SourceRevision != plan.SourceRevision || !current.Contents.SequenceEqual(plan.Contents) ||
                    !current.Dependencies.SequenceEqual(plan.Dependencies) || !current.Notes.SequenceEqual(plan.Notes))
                    throw new IOException("来源内容、授权补件或依赖自预览后已变化，请撤回并重新预览。");
            }

            void PinWorlds()
            {
                var game = expected.GameRoot;
                if (game.Status != RootStatus.Available) return;
                // An existing session.lock is evidence to probe, not evidence that a world is idle.
                var worlds = plan.Contents.Where(e => e.Source?.RootId == game.RootId && e.SourceFile != null)
                    .Select(e => e.SourceFile!.Split(Path.DirectorySeparatorChar)).Where(parts => parts.Length >= 2 && Names.Equals(parts[0], "saves"))
                    .Select(parts => Path.Combine(parts[0], parts[1])).Distinct(Names);
                foreach (var world in worlds)
                {
                    var marker = RootAccess.Child(game, Path.Combine(world, "session.lock"));
                    if (!File.Exists(marker)) continue;
                    var stream = ImportDirectoryGuard.Read(marker);
                    pins.Push(stream);
                    stream.ReadByte();
                }
            }

            void VerifyTree(string root)
            {
                var planned = plan.Contents.ToDictionary(e => e.Relative, Names);
                var directories = new HashSet<string>(Names);
                foreach (var e in plan.Contents)
                {
                    for (var dir = e.Directory ? e.Relative : Path.GetDirectoryName(e.Relative); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir)) directories.Add(dir);
                    if (!Matches(Path.Combine(root, e.Relative), e, ct)) throw new IOException("目标清单校验失败：" + e.Relative);
                }
                var pending = new Stack<string>();
                pending.Push(root);
                while (pending.TryPop(out var dir))
                {
                    using var pinned = ImportDirectoryGuard.Pin(dir);
                    foreach (var child in Directory.EnumerateFileSystemEntries(dir))
                    {
                        ct.ThrowIfCancellationRequested();
                        string rel = Path.GetRelativePath(root, child);
                        if (Attributes(child).HasFlag(FileAttributes.Directory) && directories.Contains(rel)) pending.Push(child);
                        else if (!planned.ContainsKey(rel)) throw new IOException("暂存或目标目录出现额外内容：" + rel);
                    }
                }
            }

            void Materialize(string root, ImportEntry entry)
            {
                ct.ThrowIfCancellationRequested();
                RootAccess.ValidateSegments(entry.Relative);
                string path = Path.Combine(root, entry.Relative);
                if (Path.Exists(path))
                {
                    if (Matches(path, entry, ct)) return;
                    throw new IOException("保留内容不同的文件：" + path);
                }
                if (entry.Directory) { EnsureStagingParent(root, path); return; }
                string parent = Path.GetDirectoryName(path)!;
                EnsureStagingParent(root, parent);
                using var destPin = ImportDirectoryGuard.Pin(parent);
                string scratch = RootAccess.Child(library, ".xml-transfer-" + request.Id.ToString("N"));
                if (job.TransferKey == null)
                {
                    ImportDirectoryGuard.CreateStage(scratch);
                    job = job with { TransferKey = RootAccess.Inspect(scratch).PhysicalKey ?? throw new IOException("无法识别临时传输目录。") };
                    Save();
                }
                using var scratchPin = ImportDirectoryGuard.Pin(scratch);
                if (RootAccess.Inspect(scratch).PhysicalKey != job.TransferKey) throw new IOException("传输目录已改变：" + scratch);
                string temporary = Path.Combine(scratch, "current.part");
                if (Path.Exists(temporary))
                {
                    if (Matches(temporary, entry, ct)) { File.Move(temporary, path, false); return; }
                    // Retain an interrupted transfer intact. A new copy can resume the original manifest.
                    File.Move(temporary, Path.Combine(scratch, "interrupted-" + Guid.NewGuid().ToString("N") + ".part"), false);
                }
                using var sourcePin = entry.Source == null ? null : ImportDirectoryGuard.Pin(Path.GetDirectoryName(RootAccess.Child(entry.Source, entry.SourceFile!))!);
                using Stream input = entry.Source == null ? new MemoryStream(Encoding.UTF8.GetBytes(entry.Text!)) : ImportDirectoryGuard.Read(RootAccess.Child(entry.Source, entry.SourceFile!));
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[128 * 1024];
                    int n;
                    while ((n = input.Read(buffer)) > 0) { ct.ThrowIfCancellationRequested(); output.Write(buffer, 0, n); }
                    output.Flush(true);
                }
                if (!Matches(temporary, entry, ct)) throw new IOException("暂存文件摘要与预览不符：" + temporary);
                File.Move(temporary, path, false);
            }
        }
        finally { while (pins.TryPop(out var pin)) pin.Dispose(); }
    }
}

public static partial class ImportService
{
    private static string PlanDigest(MigrationPlan plan) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(plan, ImportJsonContext.Default.MigrationPlan)));

    private static ExternalImportIntent ExternalIntent(MigrationPlan plan, string stagedKey)
    {
        var request = plan.Request;
        var origin = request.Source.Target;
        var fingerprint = PlanDigest(plan);
        var source = new ExternalImportSource(origin.LibraryRoot, origin.VersionRoot, origin.GameRoot.Status == RootStatus.Available ? origin.GameRoot : null,
            origin.VersionId, request.Source.DefinitionFile, plan.SourceRevision!, fingerprint);
        var linked = request.LinkedGameRoot;
        var layout = linked == null ? InstanceLayout.Isolated : linked.RootId == request.TargetLibrary.RootId ? InstanceLayout.Shared : InstanceLayout.Custom;
        return new(source, request.ResultId, request.Name, request.TargetLibrary, request.VersionId, layout, linked, stagedKey,
            plan.Contents.Single(e => Names.Equals(e.Relative, request.VersionId + ".json")).Hash, request.Source.Settings);
    }

    private static List<RootClaim> MigrationClaims(MigrationPlan plan)
    {
        var request = plan.Request;
        var source = request.Source.Target;
        var claims = new List<RootClaim> { new(request.TargetLibrary, "", RootScope.Tree, RootAccessMode.Write),
            new(source.LibraryRoot, Path.Combine("versions", source.VersionId), RootScope.Tree, RootAccessMode.Read),
            new(source.LibraryRoot, "", RootScope.Tree, RootAccessMode.Read) };
        if (source.GameRoot.Status == RootStatus.Available)
            claims.Add(new(source.GameRoot, "", RootScope.Tree, IsIsolation(request.Action) || request.Action == ImportAction.Move ? RootAccessMode.Write : RootAccessMode.Read));
        if (request.ComponentSource is { } supply) claims.Add(new(supply, "", RootScope.Tree, RootAccessMode.Read));
        if (request.LinkedGameRoot is { } linked) claims.Add(new(linked, "", RootScope.Tree, RootAccessMode.Write));
        if (!IsPackage(request.Action)) claims.Add(new(request.TargetLibrary,
            Path.Combine("versions", IsIsolation(request.Action) ? source.VersionId : request.VersionId), RootScope.Tree, RootAccessMode.Write));
        return claims;
    }

    internal static async Task WithdrawMigrationAsync(MigrationJob selected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var launcher = GameSession.KeepLauncherOpen("正在撤回实例迁移，请等待撤回完成");
        await Task.Run(() => WithdrawMigrationCoreAsync(selected, ct), ct).ConfigureAwait(false);
    }

    private static async Task WithdrawMigrationCoreAsync(MigrationJob selected, CancellationToken ct)
    {
        var request = selected.Plan.Request;
        using var activity = UpdateService.HoldActivity();
        using var owner = AtomicJsonStore.Lock(JobFile(request.Id) + ".owner", ct);
        var job = ReadJob(request.Id) ?? throw new IOException("缺少迁移日志。");
        if (job.RolledBack) return;
        if (job.Schema != 1 || PlanDigest(selected.Plan) != PlanDigest(job.Plan)) throw new InvalidDataException("待撤回的作业身份不匹配。");
        if (job.Complete || AppState.Instances.GetMigrationReceipt(request.Id) != null) throw new IOException("已完成登记，请继续原作业以取回回执。");
        var plan = job.Plan;
        request = plan.Request;
        var source = request.Source.Target;
        var library = request.TargetLibrary;
        using var lease = await RootAccess.AcquireAsync(request.Id, request.Action == ImportAction.Foreign ? [] : [source], MigrationClaims(plan), ct).ConfigureAwait(false);
        using var lib = RootAccess.PinChild(library, "");
        if (job.StagedKey != null && plan.Folder.Length > 0)
        {
            var keep = RootAccess.Child(library, ".xml-migration-recovery-" + request.Id.ToString("N"));
            if (RootAccess.Inspect(keep).PhysicalKey != job.StagedKey)
            {
                var current = new[] { plan.Folder, ".xml-migration-" + request.Id.ToString("N") }
                    .Select(rel => RootAccess.Child(library, rel)).SingleOrDefault(p => RootAccess.Inspect(p).PhysicalKey == job.StagedKey);
                if (current == null) throw new IOException("暂存或已发布目录身份已改变，请手动核对原件。");
                RootAccess.MoveDirectory(current, keep, job.StagedKey);
            }
        }
        if (request.Action == ImportAction.Foreign)
        {
            if (job.ExternalReserved && job.StagedKey != null) AppState.Instances.ReleaseExternalImportReservation(request.Id, ExternalIntent(plan, job.StagedKey));
        }
        else if (!IsPackage(request.Action)) AppState.Instances.ReleaseMigrationReservation(request.Id, source, library,
            IsIsolation(request.Action) ? source.VersionId : request.VersionId);
        AtomicJsonStore.Update(JobFile(request.Id), ImportJsonContext.Default.MigrationJob, _ => job with { RolledBack = true });
    }
}
