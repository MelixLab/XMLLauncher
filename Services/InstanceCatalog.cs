using System.Text.Json.Serialization;
using LinxLauncher.Models;

namespace LinxLauncher.Services;

public enum RemovalMode { UnregisterOnly, RecoverableMove }
public enum RemovalPhase { Prepared, Removed, Restoring, Restored }
public sealed record FileCounts(long Worlds, long Mods, long Screenshots, long Files, long Bytes);
public sealed record RemovalPreview(InstanceTarget Target, string RecoveryPath, FileCounts InsideVersion,
    FileCounts OutsideVersion, IReadOnlyList<string> SharedWith, IReadOnlyList<string> Dependents,
    IReadOnlyList<string> Blockers, string Fingerprint, Guid RemovalId);
public sealed record RemovalEntry(Guid RemovalId, InstanceTarget Target, InstanceSettings? Settings,
    [property: JsonRequired] RemovalMode Mode, [property: JsonRequired] RemovalPhase Phase,
    string RecoveryPath, string? RestoreVersionId, DateTimeOffset CreatedAt)
{
    public string? VersionFingerprint { get; init; }
}
internal sealed record InstanceRow(InstanceTarget Target, InstanceSettings? Settings);
internal sealed class InstanceRegistry
{
    [JsonRequired]
    public int SchemaVersion { get; set; } = 1;
    [JsonRequired]
    public List<RootRef> Libraries { get; set; } = new();
    [JsonRequired]
    public Dictionary<Guid, InstanceRow> Rows { get; set; } = new();
    [JsonRequired]
    public Dictionary<Guid, RemovalEntry> Removals { get; set; } = new();
    [JsonRequired]
    public HashSet<string> ImportedKeys { get; set; } = new();
    public Dictionary<Guid, ExternalImportRecord> ExternalImports { get; set; } = null!;
    public Dictionary<Guid, MigrationRegistration> Migrations { get; set; } = null!;
    public Dictionary<Guid, MigrationReservation> MigrationReservations { get; set; } = null!;
}

public sealed partial class InstanceCatalog
{
    private static string RegistryFile => Path.Combine(Paths.AppData, "instances.json");
    private static InstanceRegistry Read()
    {
        var registry = AtomicJsonStore.Read(RegistryFile, AppJsonContext.Default.InstanceRegistry) ?? new InstanceRegistry();
        if (registry.SchemaVersion is not (1 or 2 or 3)) throw new InvalidDataException($"不支持的实例登记格式 {registry.SchemaVersion}。");
        if (registry.SchemaVersion == 1)
        {
            registry.Migrations ??= new();
            registry.MigrationReservations ??= new();
        }
        if (registry.SchemaVersion < 3) registry.ExternalImports ??= new();
        if (registry.Rows == null || registry.Libraries == null || registry.Removals == null || registry.ImportedKeys == null ||
            registry.Libraries.Any(root => !ValidRoot(root)) || registry.ImportedKeys.Any(string.IsNullOrWhiteSpace) ||
            registry.Rows.Any(p => p.Value == null || !ValidTarget(p.Value.Target) || p.Key != p.Value.Target.InstanceId) ||
            registry.Removals.Any(p => !ValidReceipt(p.Key, p.Value)) || registry.Migrations == null ||
            registry.Migrations.Any(p => p.Key == Guid.Empty || p.Value == null || !ValidTarget(p.Value.Source) || !ValidTarget(p.Value.Result)) ||
            registry.MigrationReservations == null || registry.MigrationReservations.Any(p => p.Key == Guid.Empty || !ValidReservation(p.Value)) ||
            registry.ExternalImports == null || registry.ExternalImports.Any(p => p.Key == Guid.Empty || !ValidExternalRecord(p.Value) ||
                registry.Migrations.ContainsKey(p.Key) || registry.MigrationReservations.ContainsKey(p.Key)))
            throw new InvalidDataException("实例登记缺少必要的身份或恢复信息，已保留原件。");
        var definitions = new HashSet<(string? Library, string? Version)>();
        foreach (var row in registry.Rows.Values)
            if (!definitions.Add((row.Target.LibraryRoot.PhysicalKey, row.Target.VersionRoot.PhysicalKey)))
                throw new InvalidDataException("同一版本目录有多条实例登记，需核对原件。");
        return registry;
    }

    // Check stored identities without probing the disk. A disconnected library is still a valid registration.
    private static bool ValidRoot(RootRef? root)
    {
        if (root == null || root.RootId == Guid.Empty || string.IsNullOrWhiteSpace(root.PhysicalKey) ||
            !Enum.IsDefined(root.Status) || string.IsNullOrWhiteSpace(root.FullPath)) return false;
        try { return SamePath(RootAccess.Normalize(root.FullPath), root.FullPath); }
        catch (ArgumentException) { return false; }
    }

    private static bool ValidTarget(InstanceTarget? target) =>
        target != null && target.InstanceId != Guid.Empty && target.PathRevision > 0 &&
        !string.IsNullOrWhiteSpace(target.DisplayName) && !string.IsNullOrWhiteSpace(target.VersionId) &&
        Enum.IsDefined(target.Layout) && ValidRoot(target.LibraryRoot) && ValidRoot(target.VersionRoot) && ValidRoot(target.GameRoot) &&
        SamePath(target.VersionRoot.FullPath, DefinitionPath(target, target.VersionId)) &&
        (target.Layout != InstanceLayout.Shared || SameRoot(target.LibraryRoot, target.GameRoot)) &&
        (target.Layout != InstanceLayout.Isolated || SameRoot(target.VersionRoot, target.GameRoot));

    private static bool ValidReceipt(Guid key, RemovalEntry? entry)
    {
        if (entry == null || key == Guid.Empty || key != entry.RemovalId || !ValidTarget(entry.Target) ||
            !Enum.IsDefined(entry.Mode) || !Enum.IsDefined(entry.Phase) || !SamePath(entry.RecoveryPath, RecoveryPath(entry.Target, key))) return false;
        if (entry.RestoreVersionId != null) RootAccess.Segment(entry.RestoreVersionId);
        return true;
    }

    internal static T Edit<T>(Func<InstanceRegistry, T> action)
    {
        using var gate = AtomicJsonStore.Lock(RegistryFile + ".lock");
        var registry = Read();
        var result = action(registry);
        AtomicJsonStore.WriteLocked(RegistryFile, registry, AppJsonContext.Default.InstanceRegistry);
        return result;
    }

    internal static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    internal static bool ContainsPath(string parent, string child) => SamePath(parent, child) ||
        child.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    internal static bool SameRoot(RootRef a, RootRef b) => a.PhysicalKey != null && a.PhysicalKey == b.PhysicalKey;
    internal static bool Pending(InstanceRegistry state, Guid id) => state.Removals.Values.Any(r =>
        r.Target.InstanceId == id && r.Phase is RemovalPhase.Prepared or RemovalPhase.Restoring);

    private static InstanceTarget Refreshed(InstanceTarget t) => t with
    {
        LibraryRoot = RootAccess.Refresh(t.LibraryRoot), VersionRoot = RootAccess.Refresh(t.VersionRoot), GameRoot = RootAccess.Refresh(t.GameRoot)
    };

    public IReadOnlyList<InstanceTarget> List()
    {
        var state = Read();
        return state.Rows.Values.Where(x => !Pending(state, x.Target.InstanceId)).Select(x => Refreshed(x.Target)).ToArray();
    }

    public InstanceTarget Capture(Guid instanceId)
    {
        var state = Read();
        if (!state.Rows.TryGetValue(instanceId, out var row) || Pending(state, instanceId))
            throw new IOException("实例已解除登记或正在更改，请重新选择。");
        return Refreshed(row.Target);
    }

    internal static void ValidateCurrent(InstanceTarget target)
        => ValidateCurrent(Read(), target);

    private static void ValidateCurrent(InstanceRegistry state, InstanceTarget target)
    {
        if (!state.Rows.TryGetValue(target.InstanceId, out var row) || Pending(state, target.InstanceId))
            throw new IOException("实例已解除登记或正在更改，请重新选择。");
        var now = Refreshed(row.Target);
        if (now.PathRevision != target.PathRevision || now.LibraryRoot != target.LibraryRoot || now.VersionRoot != target.VersionRoot || now.GameRoot != target.GameRoot || now.LibraryRoot.Status != RootStatus.Available || now.VersionRoot.Status != RootStatus.Available ||
            now.GameRoot.Status != RootStatus.Available) throw new IOException("实例路径或修订已变，请重新确认目标。");
    }

    public InstanceSettings? GetSettings(InstanceTarget target)
    {
        var state = Read();
        if (!state.Rows.TryGetValue(target.InstanceId, out var row) || Pending(state, target.InstanceId) || row.Target.PathRevision != target.PathRevision)
            throw new IOException("实例已移除或路径已更改，请重新确认目标。");
        return row.Settings == null ? null : SettingsService.CloneInstance(row.Settings);
    }

    public InstanceSettings? GetOverrides(InstanceTarget target) => GetSettings(target);

    public InstanceTarget? FindInstalled(string libraryPath, string versionId)
    {
        var library = RootAccess.Inspect(libraryPath);
        var state = Read();
        return state.Rows.Values.Select(x => x.Target).Where(t => SameRoot(library, t.LibraryRoot) && SamePath(t.VersionId, versionId)
            && !Pending(state, t.InstanceId)).Select(Refreshed).SingleOrDefault(t => t.VersionRoot.Status == RootStatus.Available);
    }

    internal static HashSet<string> ClaimedLegacy(string libraryPath)
    {
        var state = Read();
        var library = state.Libraries.FirstOrDefault(r => SamePath(r.FullPath, libraryPath));
        var prefix = library?.RootId.ToString("N") + "/";
        return state.ImportedKeys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Select(k => k[prefix.Length..])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    internal static bool WasRegistered(string path) => Read().Libraries.Any(r => SamePath(r.FullPath, path));

    internal static bool CanUseLibrary(string path)
    {
        var registry = Read();
        var root = RootAccess.Inspect(path);
        return root.Status == RootStatus.Available && (!registry.Libraries.Any(r => SamePath(r.FullPath, root.FullPath)) ||
            registry.Libraries.Any(r => SamePath(r.FullPath, root.FullPath) && SameRoot(root, r)));
    }

    internal static List<LocalVersion> Discover(string libraryPath, List<LocalVersion> versions, AppSettings settings)
    {
        var library = RootAccess.Inspect(libraryPath);
        if (library.Status != RootStatus.Available) return new();
        using var coordinator = RootAccess.Coordinator();
        using var gate = AtomicJsonStore.Lock(RegistryFile + ".lock");
        var state = Read();
        var paths = state.Libraries.Where(r => SamePath(r.FullPath, library.FullPath)).ToArray();
        if (paths.Length > 0 && !paths.Any(r => SameRoot(library, r))) return new();
        bool dirty = paths.Length == 0;
        if (dirty) state.Libraries.Add(library);
        var visible = new List<LocalVersion>();
        LeaseClaim[]? writers = null;
        foreach (var version in versions)
        {
            if (!SamePath(version.Directory, Path.Combine(library.FullPath, "versions", RootAccess.Segment(version.Id)))) continue;
            var definition = RootAccess.Inspect(version.Directory);
            if (definition.Status != RootStatus.Available) continue;
            if (state.Removals.Values.Any(r => r.Phase != RemovalPhase.Restored &&
                (SameRoot(r.Target.VersionRoot, definition) || (r.Phase == RemovalPhase.Restoring &&
                SameRoot(library, r.Target.LibraryRoot) && SamePath(r.RestoreVersionId ?? r.Target.VersionId, version.Id))))) continue;
            var row = state.Rows.Values.FirstOrDefault(r => SameRoot(library, r.Target.LibraryRoot) && SameRoot(definition, r.Target.VersionRoot));
            if (row == null)
            {
                if (!File.Exists(Path.Combine(definition.FullPath, version.Id + ".json"))) continue;
                if (ReservedForMigration(state, library, version.Id)) continue;
                if (state.Migrations.Values.Any(m => m.Source.InstanceId == m.Result.InstanceId &&
                    SameRoot(m.Source.LibraryRoot, library) && SameRoot(m.Source.VersionRoot, definition))) continue;
                writers ??= RootAccess.LiveWriteClaims();
                if (RootAccess.DiscoveryReserved(definition, writers)) continue;
                var key = library.RootId.ToString("N") + "/" + version.Id.ToUpperInvariant();
                InstanceSettings? overrides = null;
                if (SamePath(settings.LegacyInstanceRoot ?? settings.GameDir, library.FullPath) && state.ImportedKeys.Add(key))
                    settings.LegacyInstances?.TryGetValue(version.Id, out overrides);
                var isolated = overrides?.Isolated == true;
                var target = new InstanceTarget(Guid.NewGuid(), 1, version.Id, version.Id, version.BaseVersion ?? version.Detail?.Id,
                    version.DisplayKind, isolated ? InstanceLayout.Isolated : InstanceLayout.Shared, library, definition, isolated ? definition : library);
                state.Rows.Add(target.InstanceId, new InstanceRow(target, overrides));
                dirty = true;
            }
            else if (!SamePath(row.Target.VersionRoot.FullPath, definition.FullPath) || !SamePath(row.Target.VersionId, version.Id))
                continue; // An out-of-band move needs explicit relinking.
            visible.Add(version);
        }
        if (dirty) AtomicJsonStore.WriteLocked(RegistryFile, state, AppJsonContext.Default.InstanceRegistry);
        return visible;
    }

    private static bool ReservedForMigration(InstanceRegistry state, RootRef library, string versionId, Guid? owner = null) =>
        state.MigrationReservations.Any(p => p.Key != owner && SameRoot(p.Value.Library, library) && SamePath(p.Value.VersionId, versionId)) ||
        state.ExternalImports.Any(p => p.Key != owner && p.Value.Phase == ExternalImportPhase.Reserved &&
            SameRoot(p.Value.Intent.Library, library) && SamePath(p.Value.Intent.VersionId, versionId));

    internal static Dictionary<string, InstanceRow> Projection(string libraryPath)
    {
        var state = Read();
        var library = RootAccess.Inspect(libraryPath);
        return state.Rows.Values.Where(r => SameRoot(library, r.Target.LibraryRoot) && !Pending(state, r.Target.InstanceId) &&
                RootAccess.Refresh(r.Target.VersionRoot).Status == RootStatus.Available)
            .ToDictionary(r => r.Target.VersionId, StringComparer.OrdinalIgnoreCase);
    }

    public InstanceTarget RenameDisplay(Guid instanceId, string displayName) => Edit(state =>
    {
        if (string.IsNullOrWhiteSpace(displayName)) throw new ArgumentException("显示名不能为空。");
        var row = state.Rows[instanceId];
        if (Pending(state, instanceId)) throw new IOException("实例正在处理中。");
        var target = row.Target with { DisplayName = displayName.Trim() };
        state.Rows[instanceId] = row with { Target = target };
        return target;
    });

    /// <summary>Relink an existing installation after the user has confirmed all three directory locations.</summary>
    public async Task<InstanceTarget> RelinkAsync(InstanceTarget expected, RootRef library, string versionId,
        InstanceLayout layout, RootRef gameRoot, CancellationToken ct)
    {
        var old = Capture(expected.InstanceId);
        if (old.PathRevision != expected.PathRevision) throw new IOException("实例映射已更改，请重新确认。");
        var relative = Path.Combine("versions", RootAccess.Segment(versionId));
        var definition = RootAccess.Inspect(RootAccess.Child(library, relative));
        var desired = layout switch { InstanceLayout.Shared => library, InstanceLayout.Isolated => definition, _ => gameRoot };
        if (desired.Status != RootStatus.Available || !File.Exists(RootAccess.Child(definition, versionId + ".json")))
            throw new IOException("所选位置缺少版本定义或游戏数据根。");
        var claims = new List<RootClaim> { new(library, relative, RootScope.Tree, RootAccessMode.Write),
            new(desired, "", RootScope.GameData, RootAccessMode.Write) };
        if (old.VersionRoot.Status == RootStatus.Available) claims.Add(new(old.VersionRoot, "", RootScope.Tree, RootAccessMode.Write));
        if (old.GameRoot.Status == RootStatus.Available) claims.Add(new(old.GameRoot, "", RootScope.GameData, RootAccessMode.Write));
        using var lease = await RootAccess.AcquireAsync(Guid.NewGuid(), Array.Empty<InstanceTarget>(), claims, ct).ConfigureAwait(false);
        using var verified = RootAccess.PinChild(definition, versionId + ".json");
        if (RootAccess.Refresh(desired).Status != RootStatus.Available) throw new IOException("数据根在确认后已更换。");
        return Edit(state =>
        {
            if (!state.Rows.TryGetValue(old.InstanceId, out var row) || row.Target.PathRevision != old.PathRevision || Pending(state, old.InstanceId))
                throw new IOException("原登记已变更。");
            if (ReservedForMigration(state, library, versionId) || state.Rows.Values.Any(r => r.Target.InstanceId != old.InstanceId && SameRoot(r.Target.VersionRoot, definition)) ||
                state.Removals.Values.Any(r => r.Phase != RemovalPhase.Restored && SameRoot(r.Target.VersionRoot, definition)))
                throw new IOException("所选版本目录已绑定其他登记或恢复操作。");
            if (!state.Libraries.Any(r => SamePath(library.FullPath, r.FullPath) && SameRoot(library, r))) state.Libraries.Add(library);
            var next = row.Target with { PathRevision = checked(row.Target.PathRevision + 1), LibraryRoot = library,
                VersionId = versionId, VersionRoot = definition, GameRoot = desired, Layout = layout };
            if (row.Settings != null || layout == InstanceLayout.Isolated)
            {
                var settings = row.Settings ?? new InstanceSettings();
                settings.Isolated = layout == InstanceLayout.Isolated;
                row = row with { Settings = settings };
            }
            state.Rows[old.InstanceId] = row with { Target = next };
            return next;
        });
    }

    internal static bool IsStorageError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException;

    internal static string DescribeReadIssue(Exception failure) =>
        $"实例登记暂不可用，已暂停实例写入。请保留并核对 {RegistryFile} 及其 .bak 副本。\n{failure.Message}";

    internal static void CheckReadable() => _ = Read();

    public bool TryListRemovals(out IReadOnlyList<RemovalEntry> entries, out string? issue)
    {
        try { entries = ListRemovals(); issue = null; return true; }
        catch (Exception ex) when (IsStorageError(ex))
        { entries = Array.Empty<RemovalEntry>(); issue = DescribeReadIssue(ex); return false; }
    }

    public IReadOnlyList<RemovalEntry> ListRemovals() => Read().Removals.Values.Where(r => r.Phase != RemovalPhase.Restored)
        .OrderByDescending(r => r.CreatedAt).ToArray();
}
