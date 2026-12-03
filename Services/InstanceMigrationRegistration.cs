using System.Text.Json;
using System.Text.Json.Serialization;

namespace LinxLauncher.Services;

internal sealed record MigrationRegistration(InstanceTarget Source, InstanceTarget Result,
    [property: JsonRequired] InstanceSettings? RequestedOverrides);
internal sealed record MigrationReservation(InstanceTarget Source, RootRef Library, string VersionId);

public sealed partial class InstanceCatalog
{
    /// <summary>Read the durable result after a crash between catalog commit and the caller's acknowledgement.</summary>
    public InstanceTarget? GetMigrationReceipt(Guid operationId)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("缺少迁移操作标识。", nameof(operationId));
        var state = Read();
        if (state.Migrations.TryGetValue(operationId, out var migration)) return migration.Result;
        return state.ExternalImports.GetValueOrDefault(operationId)?.Result;
    }

    internal static bool SameMapping(InstanceTarget left, InstanceTarget right) =>
        left.InstanceId == right.InstanceId && left.PathRevision == right.PathRevision && left.Layout == right.Layout &&
        SamePath(left.VersionId, right.VersionId) && SameLocation(left.LibraryRoot, right.LibraryRoot) &&
        SameLocation(left.VersionRoot, right.VersionRoot) && SameLocation(left.GameRoot, right.GameRoot);

    private static bool SameLocation(RootRef left, RootRef right) =>
        left.RootId == right.RootId && SameRoot(left, right) && SamePath(left.FullPath, right.FullPath);

    private static bool ValidReservation(MigrationReservation? reservation)
    {
        if (reservation == null || !ValidTarget(reservation.Source) || !ValidRoot(reservation.Library) ||
            string.IsNullOrWhiteSpace(reservation.VersionId)) return false;
        RootAccess.Segment(reservation.VersionId);
        return true;
    }

    internal static void ValidateForLease(Guid operationId, InstanceTarget target)
    {
        var state = Read();
        if (state.Migrations.TryGetValue(operationId, out var receipt) && SameMapping(receipt.Source, target) &&
            receipt.Result.InstanceId == target.InstanceId)
        {
            ValidateCurrent(state, receipt.Result);
        }
        else if (state.MigrationReservations.TryGetValue(operationId, out var pending) && SameMapping(pending.Source, target))
        {
            if (!state.Rows.TryGetValue(target.InstanceId, out var row) || Pending(state, target.InstanceId) || !SameMapping(row.Target, target))
                throw new IOException("待核对迁移的源登记已改变。");
        }
        else { ValidateCurrent(state, target); return; }
        if (RootAccess.Refresh(target.LibraryRoot).Status != RootStatus.Available ||
            RootAccess.Refresh(target.VersionRoot).Status is not (RootStatus.Available or RootStatus.Missing) ||
            RootAccess.Refresh(target.GameRoot).Status is not (RootStatus.Available or RootStatus.Missing))
            throw new IOException("待核对迁移的源目录已失联或被替换。");
    }

    /// <summary>Reserve before publishing files so discovery also waits across a process crash.</summary>
    public void ReserveMigration(Guid operationId, InstanceTarget expected, RootRef library, string versionId) =>
        SetReservation(operationId, expected, library, versionId, release: false);

    /// <summary>Release a reservation after the migration owner has withdrawn its uncommitted definition.</summary>
    public void ReleaseMigrationReservation(Guid operationId, InstanceTarget expected, RootRef library, string versionId) =>
        SetReservation(operationId, expected, library, versionId, release: true);

    private static void SetReservation(Guid operationId, InstanceTarget expected, RootRef library, string versionId, bool release)
    {
        var relative = Path.Combine("versions", RootAccess.Segment(versionId));
        RootLease.WithHeldClaims(operationId, expected, held =>
        {
            using var coordinator = RootAccess.Coordinator();
            using var gate = AtomicJsonStore.Lock(RegistryFile + ".lock");
            var state = Read();
            if (state.ExternalImports.ContainsKey(operationId)) throw new IOException("该操作标识已用于外部实例导入。");
            if (state.Migrations.TryGetValue(operationId, out var finished))
            {
                if (!SameMapping(finished.Source, expected) || !SameLocation(finished.Result.LibraryRoot, library) ||
                    !SamePath(finished.Result.VersionId, versionId)) throw new IOException("操作标识已用于其他迁移。");
                return true;
            }
            RootAccess.RequireTreeClaim(held, library, relative, RootAccessMode.Write);
            if (state.MigrationReservations.TryGetValue(operationId, out var previous))
            {
                if (!SameMapping(expected, previous.Source) || !SameLocation(library, previous.Library) || !SamePath(versionId, previous.VersionId))
                    throw new IOException("同一操作已有不同的目标预留。");
                if (!release) return true;
                var definition = RootAccess.Inspect(Path.Combine(library.FullPath, relative));
                if (definition.Status == RootStatus.Available && !SameLocation(definition, expected.VersionRoot) &&
                    File.Exists(RootAccess.Child(definition, versionId + ".json"))) throw new IOException("需要先撤回本次发布的目标定义。");
                state.MigrationReservations.Remove(operationId);
            }
            else
            {
                if (release) return true;
                ValidateCurrent(state, expected);
                RootAccess.RequireTreeClaim(held, expected.LibraryRoot, Path.Combine("versions", expected.VersionId), RootAccessMode.Read);
                if (ReservedForMigration(state, library, versionId) || state.Rows.Values.Any(r => r.Target.InstanceId != expected.InstanceId &&
                    SameRoot(r.Target.LibraryRoot, library) && SamePath(r.Target.VersionId, versionId)))
                    throw new IOException("目标版本已由其他实例或迁移占用。");
                if (!SameLocation(library, RootAccess.Inspect(library.FullPath))) throw new IOException("预留目标游戏库的身份已改变。");
                var directory = RootAccess.Inspect(Path.Combine(library.FullPath, relative));
                if (directory.Status == RootStatus.Available && !SameLocation(directory, expected.VersionRoot) &&
                    File.Exists(RootAccess.Child(directory, versionId + ".json"))) throw new IOException("目标位置已有版本定义。");
                state.MigrationReservations.Add(operationId, new MigrationReservation(expected, library, versionId));
            }
            state.SchemaVersion = Math.Max(2, state.SchemaVersion);
            AtomicJsonStore.WriteLocked(RegistryFile, state, AppJsonContext.Default.InstanceRegistry);
            return true;
        });
    }

    /// <summary>Publish the new mapping while the caller still owns its source and destination tree leases.</summary>
    public InstanceTarget CommitMigration(Guid operationId, InstanceTarget expected, Guid resultInstanceId, string displayName,
        RootRef library, string versionId, InstanceLayout layout, RootRef gameRoot, InstanceSettings? overrides)
    {
        if (operationId == Guid.Empty || resultInstanceId == Guid.Empty || !Enum.IsDefined(layout) || string.IsNullOrWhiteSpace(displayName))
            throw new ArgumentException("迁移需要操作标识、实例标识、布局和显示名。");
        RootAccess.Segment(versionId);
        displayName = displayName.Trim();
        var requested = overrides == null ? null : SettingsService.CloneInstance(overrides);

        InstanceTarget Replay(MigrationRegistration receipt)
        {
            var result = receipt.Result;
            if (!SameMapping(receipt.Source, expected) || result.InstanceId != resultInstanceId || result.DisplayName != displayName ||
                !SamePath(result.VersionId, versionId) || result.Layout != layout || !SameLocation(result.LibraryRoot, library) ||
                !SameLocation(result.GameRoot, gameRoot) || JsonSerializer.Serialize(receipt.RequestedOverrides, AppJsonContext.Default.InstanceSettings)
                != JsonSerializer.Serialize(requested, AppJsonContext.Default.InstanceSettings))
                throw new IOException("相同操作标识已有不同的迁移结果。");
            return result;
        }

        if (Read().Migrations.TryGetValue(operationId, out var committed)) return Replay(committed);
        return RootLease.WithHeldClaims(operationId, expected, held =>
        {
            using var coordinator = RootAccess.Coordinator();
            using var catalogLock = AtomicJsonStore.Lock(RegistryFile + ".lock");
            var state = Read();
            if (state.ExternalImports.ContainsKey(operationId)) throw new IOException("该操作标识已用于外部实例导入。");
            if (state.Migrations.TryGetValue(operationId, out var prior)) return Replay(prior);
            if (ReservedForMigration(state, library, versionId, operationId) || (state.MigrationReservations.TryGetValue(operationId, out var reserved) &&
                (!SameMapping(reserved.Source, expected) || !SameLocation(reserved.Library, library) || !SamePath(reserved.VersionId, versionId))))
                throw new IOException("目标位置与迁移预留不符。");
            if (!state.Rows.TryGetValue(expected.InstanceId, out var source) || !SameMapping(source.Target, expected) ||
                Pending(state, expected.InstanceId)) throw new IOException("源实例已更改、移除或正在恢复。");

            bool clone = resultInstanceId != expected.InstanceId;
            var oldVersion = RootAccess.Refresh(expected.VersionRoot);
            var oldGame = RootAccess.Refresh(expected.GameRoot);
            if ((oldVersion.Status != RootStatus.Available && (clone || oldVersion.Status != RootStatus.Missing)) ||
                (oldGame.Status != RootStatus.Available && (clone || oldGame.Status != RootStatus.Missing)))
                throw new IOException("源版本目录已失联或被替换。");
            using var sourcePin = oldVersion.Status == RootStatus.Available ? RootAccess.PinChild(expected.VersionRoot, "") : null;
            var relative = Path.Combine("versions", versionId);
            RootAccess.RequireTreeClaim(held, expected.LibraryRoot, Path.Combine("versions", expected.VersionId), RootAccessMode.Read,
                movedSource: oldVersion.Status == RootStatus.Missing);
            RootAccess.RequireTreeClaim(held, library, relative, RootAccessMode.Write);
            using var definitionPin = RootAccess.PinChild(library, Path.Combine(relative, versionId + ".json"));
            var definition = RootAccess.Inspect(Path.Combine(library.FullPath, relative));
            using var gamePin = RootAccess.PinChild(gameRoot, "");
            if (definition.Status != RootStatus.Available || !SameLocation(library, RootAccess.Inspect(library.FullPath)) ||
                !SameLocation(gameRoot, RootAccess.Inspect(gameRoot.FullPath)) ||
                (layout == InstanceLayout.Shared && !SameLocation(library, gameRoot)) ||
                (layout == InstanceLayout.Isolated && !SameLocation(definition, gameRoot)))
                throw new IOException("目标版本目录、布局与所确认的游戏数据根不符。");
            if (state.Libraries.Any(l => SamePath(l.FullPath, library.FullPath)) &&
                !state.Libraries.Any(l => SameLocation(l, library))) throw new IOException("目标游戏库的物理身份已改变。");
            if (clone && (state.Rows.ContainsKey(resultInstanceId) || state.Removals.Values.Any(r => r.Target.InstanceId == resultInstanceId) ||
                state.Migrations.Values.Any(r => r.Result.InstanceId == resultInstanceId) ||
                state.ExternalImports.Values.Any(r => r.Intent.ResultInstanceId == resultInstanceId)))
                throw new IOException("克隆实例标识已有登记或历史记录。");
            if (state.Rows.Values.Any(r => (clone || r.Target.InstanceId != expected.InstanceId) &&
                (SameRoot(r.Target.VersionRoot, definition) || (SameRoot(r.Target.LibraryRoot, library) && SamePath(r.Target.VersionId, versionId)))) ||
                state.Removals.Values.Any(r => r.Phase != RemovalPhase.Restored && SameRoot(r.Target.VersionRoot, definition)))
                throw new IOException("目标版本位置已被其他实例或移除操作占用。");

            using var input = new FileStream(Path.Combine(definition.FullPath, versionId + ".json"), FileMode.Open, FileAccess.Read, FileShare.Read);
            using var json = JsonDocument.Parse(input, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (json.RootElement.ValueKind != JsonValueKind.Object || !TryProperty(json.RootElement, "id", out var id) ||
                id.ValueKind != JsonValueKind.String || !SamePath(versionId, id.GetString()!))
                throw new InvalidDataException("目标版本定义与提交的版本标识不符。");
            var baseId = TryProperty(json.RootElement, "inheritsFrom", out var parent) && parent.ValueKind == JsonValueKind.String
                ? parent.GetString() : versionId;
            var target = new InstanceTarget(resultInstanceId, clone ? 1 : checked(expected.PathRevision + 1), displayName, versionId,
                baseId, source.Target.Loader, layout, library, definition, gameRoot);
            var settings = requested == null ? null : SettingsService.CloneInstance(requested);
            if (layout == InstanceLayout.Isolated) settings ??= new InstanceSettings();
            if (settings != null) settings.Isolated = layout == InstanceLayout.Isolated;

            if (!state.Libraries.Any(l => SameLocation(l, library))) state.Libraries.Add(library);
            state.ImportedKeys.Add(library.RootId.ToString("N") + "/" + versionId.ToUpperInvariant());
            state.Rows[resultInstanceId] = new InstanceRow(target, settings);
            state.MigrationReservations.Remove(operationId);
            state.Migrations.Add(operationId, new MigrationRegistration(source.Target, target, requested));
            state.SchemaVersion = Math.Max(2, state.SchemaVersion);
            AtomicJsonStore.WriteLocked(RegistryFile, state, AppJsonContext.Default.InstanceRegistry);
            return target;
        });
    }
}
