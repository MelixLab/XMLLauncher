using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LinxLauncher.Services;

/// <summary>The version root's physical ID identifies a foreign installation. SHA-256 freezes its definition revision and selected manifest.</summary>
public sealed record ExternalImportSource(RootRef Library, RootRef VersionRoot, RootRef? GameRoot, string VersionId,
    string DefinitionFile, string DefinitionSha256, string ManifestSha256);
public sealed record ExternalImportIntent(ExternalImportSource Source, Guid ResultInstanceId, string DisplayName, RootRef Library,
    string VersionId, InstanceLayout Layout, RootRef? LinkedGameRoot, string PreparedPhysicalKey, string OutputDefinitionSha256, InstanceSettings? Overrides);
internal enum ExternalImportPhase { Reserved, Committed, Withdrawn }
internal sealed record ExternalImportRecord(ExternalImportIntent Intent, [property: JsonRequired] ExternalImportPhase Phase,
    [property: JsonRequired] InstanceTarget? Result);

public sealed partial class InstanceCatalog
{
    private static bool ValidExternalIntent(ExternalImportIntent? intent)
    {
        static bool Digest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
        if (intent?.Source is not { } src || intent.ResultInstanceId == Guid.Empty || string.IsNullOrWhiteSpace(intent.DisplayName) ||
            !ValidRoot(src.Library) || !ValidRoot(src.VersionRoot) || src.GameRoot != null && !ValidRoot(src.GameRoot) || !ValidRoot(intent.Library) ||
            !Digest(src.DefinitionSha256) || !Digest(src.ManifestSha256) || !Digest(intent.OutputDefinitionSha256) ||
            string.IsNullOrWhiteSpace(intent.PreparedPhysicalKey) || string.IsNullOrWhiteSpace(src.VersionId) || string.IsNullOrWhiteSpace(intent.VersionId) ||
            string.IsNullOrWhiteSpace(src.DefinitionFile) || !Enum.IsDefined(intent.Layout)) return false;
        RootAccess.Segment(src.DefinitionFile);
        RootAccess.Segment(intent.VersionId);
        if (!SamePath(src.VersionRoot.FullPath, Path.Combine(src.Library.FullPath, "versions", RootAccess.Segment(src.VersionId)))) return false;
        return intent.Layout == InstanceLayout.Isolated ? intent.LinkedGameRoot == null : ValidRoot(intent.LinkedGameRoot) &&
            (intent.Layout != InstanceLayout.Shared || SameLocation(intent.Library, intent.LinkedGameRoot!));
    }

    private static bool ValidExternalRecord(ExternalImportRecord? entry) => entry != null && ValidExternalIntent(entry.Intent) && Enum.IsDefined(entry.Phase) &&
        (entry.Phase == ExternalImportPhase.Committed ? ValidTarget(entry.Result) && entry.Result!.InstanceId == entry.Intent.ResultInstanceId &&
            SameLocation(entry.Result.LibraryRoot, entry.Intent.Library) && entry.Result.VersionRoot.PhysicalKey == entry.Intent.PreparedPhysicalKey &&
            SamePath(entry.Result.VersionId, entry.Intent.VersionId) && entry.Result.Layout == entry.Intent.Layout && entry.Result.PathRevision == 1 &&
            entry.Result.DisplayName == entry.Intent.DisplayName && (entry.Intent.LinkedGameRoot == null || SameLocation(entry.Result.GameRoot, entry.Intent.LinkedGameRoot)) : entry.Result == null);

    public void ReserveExternalImport(Guid operationId, ExternalImportIntent intent, RootRef stagedDefinition) =>
        UpdateExternalImport(operationId, intent, ExternalImportPhase.Reserved, stagedDefinition);

    public InstanceTarget CommitExternalImport(Guid operationId, ExternalImportIntent intent) =>
        UpdateExternalImport(operationId, intent, ExternalImportPhase.Committed, null)!;

    public void ReleaseExternalImportReservation(Guid operationId, ExternalImportIntent intent) =>
        UpdateExternalImport(operationId, intent, ExternalImportPhase.Withdrawn, null);

    private static InstanceTarget? UpdateExternalImport(Guid operationId, ExternalImportIntent intent, ExternalImportPhase phase, RootRef? staged)
    {
        if (operationId == Guid.Empty || !ValidExternalIntent(intent)) throw new ArgumentException("外部导入缺少固定的来源、目标、实例标识或 SHA-256。");
        intent = intent with { Overrides = intent.Overrides == null ? null : SettingsService.CloneInstance(intent.Overrides) };
        return RootLease.WithHeldClaims<InstanceTarget?>(operationId, null, held =>
        {
            var src = intent.Source;
            string relative = Path.Combine("versions", intent.VersionId);
            using var coordinator = RootAccess.Coordinator();
            using var gate = AtomicJsonStore.Lock(RegistryFile + ".lock");
            var state = Read();
            if (state.MigrationReservations.ContainsKey(operationId) || state.Migrations.ContainsKey(operationId)) throw new IOException("操作标识已用于已登记实例的迁移。");
            RootAccess.RequireTreeClaim(held, src.VersionRoot, "", RootAccessMode.Read);
            if (src.GameRoot != null) RootAccess.RequireTreeClaim(held, src.GameRoot, "", RootAccessMode.Read);
            RootAccess.RequireTreeClaim(held, intent.Library, relative, RootAccessMode.Write);
            if (intent.LinkedGameRoot != null) RootAccess.RequireTreeClaim(held, intent.LinkedGameRoot, "", RootAccessMode.Write);
            using var libPin = RootAccess.PinChild(intent.Library, "");
            var record = state.ExternalImports.GetValueOrDefault(operationId);
            if (record != null)
            {
                var type = AppJsonContext.Default.InstanceSettings;
                if (record.Intent with { Overrides = null } != intent with { Overrides = null } ||
                    JsonSerializer.Serialize(record.Intent.Overrides, type) != JsonSerializer.Serialize(intent.Overrides, type)) throw new IOException("此操作标识已绑定另一份外部导入清单。");
                if (record.Phase == phase || record.Phase == ExternalImportPhase.Committed && phase == ExternalImportPhase.Reserved) return record.Result;
                if (record.Phase != ExternalImportPhase.Reserved) throw new IOException("已完成或撤回的导入不能改写。");
            }
            else if (phase == ExternalImportPhase.Withdrawn) return Store(new(intent, phase, null)); // The journal can reach disk before the reservation.
            else if (phase != ExternalImportPhase.Reserved) throw new IOException("外部实例尚未预留。");
            var finalPath = RootAccess.Child(intent.Library, relative);
            if (phase == ExternalImportPhase.Withdrawn)
            {
                if (Path.Exists(finalPath)) throw new IOException("请先撤回发布目录或核对同名占用，再释放预留。");
                return Store(new(intent, phase, null));
            }
            using var sourceLibrary = RootAccess.PinChild(src.Library, "");
            using var sourceDefinition = RootAccess.PinChild(src.VersionRoot, src.DefinitionFile);
            using var gamePin = src.GameRoot == null ? null : RootAccess.PinChild(src.GameRoot, "");
            using var linkedPin = intent.LinkedGameRoot == null ? null : RootAccess.PinChild(intent.LinkedGameRoot, "");
            using var input = File.OpenRead(Path.Combine(src.VersionRoot.FullPath, src.DefinitionFile));
            if (Convert.ToHexString(SHA256.HashData(input)) != src.DefinitionSha256) throw new IOException("来源版本定义与预览修订不同。");
            if (ReservedForMigration(state, intent.Library, intent.VersionId, operationId) || state.Rows.ContainsKey(intent.ResultInstanceId) ||
                state.Migrations.Values.Any(x => x.Result.InstanceId == intent.ResultInstanceId) || state.Removals.Values.Any(x => x.Target.InstanceId == intent.ResultInstanceId) ||
                state.ExternalImports.Any(x => x.Key != operationId && x.Value.Intent.ResultInstanceId == intent.ResultInstanceId) ||
                state.Rows.Values.Any(x => SameRoot(x.Target.LibraryRoot, intent.Library) && SamePath(x.Target.VersionId, intent.VersionId)) ||
                state.Libraries.Any(x => SamePath(x.FullPath, intent.Library.FullPath) && !SameLocation(x, intent.Library))) throw new IOException("目标库、版本名或预分配的实例标识已有其他归属。");
            if (phase == ExternalImportPhase.Reserved)
            {
                if (staged == null || staged.PhysicalKey != intent.PreparedPhysicalKey || Path.Exists(finalPath) ||
                    !ContainsPath(intent.Library.FullPath, staged.FullPath) || SamePath(intent.Library.FullPath, staged.FullPath)) throw new IOException("目标已存在或暂存根不在目标库内。");
                RootAccess.RequireTreeClaim(held, staged, "", RootAccessMode.Write);
                if (SameRoot(src.VersionRoot, staged) || ContainsPath(src.VersionRoot.FullPath, staged.FullPath) ||
                    ContainsPath(staged.FullPath, src.VersionRoot.FullPath) || SameRoot(src.Library, staged) ||
                    src.GameRoot is { } game && (SameRoot(game, staged) || ContainsPath(staged.FullPath, game.FullPath) ||
                        !SameRoot(game, intent.Library) && ContainsPath(game.FullPath, staged.FullPath)) ||
                    state.Rows.Values.Any(r => SameRoot(r.Target.VersionRoot, staged) || SameRoot(r.Target.GameRoot, staged)) ||
                    state.ExternalImports.Any(r => r.Key != operationId && r.Value.Phase == ExternalImportPhase.Reserved &&
                        r.Value.Intent.PreparedPhysicalKey == staged.PhysicalKey))
                    throw new IOException("暂存目录与来源、已登记实例或其他导入作业重叠。");
                using var verified = RootAccess.PinChild(staged, intent.VersionId + ".json");
                using var stagedFile = File.OpenRead(Path.Combine(staged.FullPath, intent.VersionId + ".json"));
                if (Convert.ToHexString(SHA256.HashData(stagedFile)) != intent.OutputDefinitionSha256) throw new IOException("暂存版本定义摘要不匹配。");
                return Store(new(intent, phase, null));
            }
            var definition = RootAccess.Inspect(finalPath);
            if (definition.PhysicalKey != intent.PreparedPhysicalKey || state.Rows.Values.Any(r => SameRoot(r.Target.VersionRoot, definition)) ||
                state.Removals.Values.Any(r => r.Phase != RemovalPhase.Restored && SameRoot(r.Target.VersionRoot, definition))) throw new IOException("发布目录与预留的物理目录不符。");
            using var outputPin = RootAccess.PinChild(definition, intent.VersionId + ".json");
            using var output = File.OpenRead(Path.Combine(definition.FullPath, intent.VersionId + ".json"));
            if (Convert.ToHexString(SHA256.HashData(output)) != intent.OutputDefinitionSha256) throw new IOException("已发布的定义与预览不符。");
            output.Position = 0;
            using var json = JsonDocument.Parse(output);
            if (!TryProperty(json.RootElement, "id", out var id) || !SamePath(intent.VersionId, id.GetString()!)) throw new IOException("已发布的版本标识不匹配。");
            var baseId = TryProperty(json.RootElement, "inheritsFrom", out var parent) ? parent.GetString() : intent.VersionId;
            var target = new InstanceTarget(intent.ResultInstanceId, 1, intent.DisplayName, intent.VersionId, baseId, null, intent.Layout,
                intent.Library, definition, intent.LinkedGameRoot ?? definition);
            var settings = intent.Overrides == null ? null : SettingsService.CloneInstance(intent.Overrides);
            if (intent.Layout == InstanceLayout.Isolated) settings ??= new();
            if (settings != null) settings.Isolated = intent.Layout == InstanceLayout.Isolated;
            if (!state.Libraries.Any(l => SameLocation(l, intent.Library))) state.Libraries.Add(intent.Library);
            state.ImportedKeys.Add(intent.Library.RootId.ToString("N") + "/" + intent.VersionId.ToUpperInvariant());
            state.Rows.Add(target.InstanceId, new(target, settings));
            return Store(new(intent, phase, target));

            InstanceTarget? Store(ExternalImportRecord next)
            {
                state.ExternalImports[operationId] = next;
                state.SchemaVersion = 3;
                AtomicJsonStore.WriteLocked(RegistryFile, state, AppJsonContext.Default.InstanceRegistry);
                return next.Result;
            }
        });
    }
}
