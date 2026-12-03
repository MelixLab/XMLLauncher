using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LinxLauncher.Services;

public sealed partial class InstanceCatalog
{
    private static readonly FileCounts Zero = new(0, 0, 0, 0, 0);
    private static string RecoveryPath(InstanceTarget target, Guid removalId) =>
        Path.Combine(target.LibraryRoot.FullPath, ".xml-recovery", removalId.ToString("N"), "version");
    private static string DefinitionPath(InstanceTarget target, string id) =>
        Path.Combine(target.LibraryRoot.FullPath, "versions", RootAccess.Segment(id));
    private static string ReceiptLock(Guid id) => Path.Combine(Paths.AppData, "removal-locks", id.ToString("N") + ".lock");

    public Task<RemovalPreview> PreviewRemovalAsync(InstanceTarget target, CancellationToken ct) =>
        Task.Run(() => Preview(target, Guid.NewGuid(), ct), ct);

    private RemovalPreview Preview(InstanceTarget expected, Guid removalId, CancellationToken ct)
    {
        var target = Capture(expected.InstanceId);
        if (expected.PathRevision != target.PathRevision) throw new IOException("实例路径已更改，请重新打开移除预览。");
        var others = List().Where(t => target.InstanceId != t.InstanceId).ToArray();
        var shared = others.Where(t => SameRoot(target.GameRoot, t.GameRoot)).Select(t => t.DisplayName).ToArray();
        var blockers = new List<string>();
        var dependents = new List<string>();
        var inside = Zero;
        var outside = Zero;
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            ValidateAvailable(target);
            inside = Inventory(target.VersionRoot, true, digest, ct);
            if (!ContainsPath(target.VersionRoot.FullPath, target.GameRoot.FullPath))
                outside = Inventory(target.GameRoot, false, digest, ct);
            dependents = Dependents(target, ct);
            if (dependents.Count > 0) blockers.Add("依赖此版本的安装：" + string.Join("、", dependents));
            foreach (var other in others)
                if (SameRoot(other.GameRoot, target.VersionRoot) || ContainsPath(target.VersionRoot.FullPath, other.GameRoot.FullPath))
                    blockers.Add($"{other.DisplayName} 的游戏数据位于此版本目录。");
            RootAccess.Child(target.LibraryRoot, Path.GetRelativePath(target.LibraryRoot.FullPath, RecoveryPath(target, removalId)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { blockers.Add(ex.Message); }
        return new RemovalPreview(target, RecoveryPath(target, removalId), inside, outside, shared, dependents,
            blockers, Convert.ToHexString(digest.GetHashAndReset()), removalId);
    }

    private static void ValidateAvailable(InstanceTarget t)
    {
        if (!SamePath(t.VersionRoot.FullPath, DefinitionPath(t, t.VersionId)) ||
            RootAccess.Refresh(t.LibraryRoot).Status != RootStatus.Available || RootAccess.Refresh(t.VersionRoot).Status != RootStatus.Available ||
            RootAccess.Refresh(t.GameRoot).Status != RootStatus.Available) throw new IOException("目录失联、已更换或无法确认边界。");
    }

    private static FileCounts Inventory(RootRef root, bool wholeVersion, IncrementalHash digest, CancellationToken ct, string? oldId = null, string? newId = null, bool readContents = false)
    {
        var buffer = readContents ? new byte[128 * 1024] : Array.Empty<byte>();
        long worlds = 0, mods = 0, screenshots = 0, files = 0, bytes = 0;
        void Visit(string path, string relative)
        {
            ct.ThrowIfCancellationRequested();
            using var pins = RootAccess.Pin(path);
            var attrs = File.GetAttributes(path);
            var parts = relative.Split(Path.DirectorySeparatorChar);
            var category = parts[0].ToLowerInvariant();
            bool directory = (attrs & FileAttributes.Directory) != 0;
            if (directory && parts.Length == 2 && category == "saves") worlds++;
            if (!directory)
            {
                if (parts.Length == 2 && category == "mods" && (path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
                    path.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase))) mods++;
                if (category == "screenshots") screenshots++;
                files++;
                var file = new FileInfo(path);
                bytes = checked(bytes + file.Length);
                if (wholeVersion && SamePath(file.Name, "session.lock"))
                {
                    // A game outside XML may hold this file with an exclusive byte-range lock.
                    using var check = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    _ = check.ReadByte();
                }
                digest.AppendData(Encoding.UTF8.GetBytes($"F\0{relative}\0{file.Length}\0{file.LastWriteTimeUtc.Ticks}\0"));
                if (readContents)
                {
                    using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    int count;
                    while ((count = input.Read(buffer)) > 0) { ct.ThrowIfCancellationRequested(); digest.AppendData(buffer.AsSpan(0, count)); }
                }
                return;
            }
            digest.AppendData(Encoding.UTF8.GetBytes($"D\0{relative}\0"));
            if (!wholeVersion && ((category == "saves" && parts.Length == 2) || category == "mods" && parts.Length > 1)) return;
            var children = Directory.EnumerateFileSystemEntries(path).Select(child =>
            {
                var name = Path.GetFileName(child);
                var display = relative.Length == 0 && newId != null && SamePath(name, newId + ".jar") ? oldId + ".jar" : name;
                return (Path: child, Name: display, Actual: name);
            }).OrderBy(child => child.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var child in children)
            {
                if (!wholeVersion && relative.Length == 0 && child.Name.ToLowerInvariant() is not ("mods" or "saves" or "screenshots")) continue;
                if (relative.Length == 0 && newId != null && SamePath(child.Actual, newId + ".json")) continue;
                Visit(child.Path, Path.Combine(relative, child.Name));
            }
        }
        Visit(root.FullPath, "");
        return new FileCounts(worlds, mods, screenshots, files, bytes);
    }

    private static bool TryProperty(JsonElement obj, string name, out JsonElement value)
    {
        value = default;
        bool present = false;
        foreach (var property in obj.EnumerateObject())
            if (SamePath(property.Name, name))
            {
                if (present) throw new InvalidDataException($"版本定义包含重复字段 {name}。");
                value = property.Value;
                present = true;
            }
        return present;
    }

    private static List<string> Dependents(InstanceTarget target, CancellationToken ct)
    {
        var versions = RootAccess.Child(target.LibraryRoot, "versions");
        using var pin = RootAccess.Pin(versions);
        var edges = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in Directory.EnumerateDirectories(versions))
        {
            ct.ThrowIfCancellationRequested();
            var id = Path.GetFileName(folder);
            if (SamePath(target.VersionId, id)) continue;
            using var definitionPin = RootAccess.Pin(folder);
            var json = Path.Combine(folder, id + ".json");
            if (!File.Exists(json))
            {
                if (Directory.EnumerateFiles(folder, "*.json").Any()) throw new IOException($"无法确认 {id} 的版本定义和父依赖。");
                continue;
            }
            using var filePin = RootAccess.Pin(json);
            using var stream = File.OpenRead(json);
            using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            foreach (var field in new[] { "inheritsFrom", "jar" })
            {
                if (!TryProperty(doc.RootElement, field, out var value) || value.ValueKind == JsonValueKind.Null) continue;
                var parent = value.GetString();
                if (string.IsNullOrWhiteSpace(parent)) continue;
                RootAccess.Segment(parent);
                if (!edges.TryGetValue(parent, out var children)) edges[parent] = children = new();
                children.Add(id);
            }
            if (TryProperty(doc.RootElement, "patches", out var patches) && patches.ValueKind != JsonValueKind.Null) throw new IOException($"需要先核对 {id} 的补丁依赖。");
        }
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { target.VersionId };
        var queue = new Queue<string>();
        queue.Enqueue(target.VersionId);
        while (queue.TryDequeue(out var parent))
            if (edges.TryGetValue(parent, out var children)) foreach (var id in children) if (result.Add(id)) queue.Enqueue(id);
        result.Remove(target.VersionId);
        return result.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<RemovalEntry> RemoveAsync(RemovalPreview preview, RemovalMode mode, CancellationToken ct)
    {
        using var operation = await Task.Run(() => AtomicJsonStore.Lock(ReceiptLock(preview.RemovalId), ct), ct).ConfigureAwait(false);
        var existing = Read().Removals.GetValueOrDefault(preview.RemovalId);
        if (existing != null)
        {
            if (existing.Target.InstanceId != preview.Target.InstanceId || existing.Mode != mode) throw new IOException("移除标识与现有记录冲突。");
            Reconcile(existing);
            var settled = Read().Removals.GetValueOrDefault(preview.RemovalId);
            if (settled?.Phase == RemovalPhase.Removed) return settled;
            if (settled != null) throw new IOException("上次操作尚待核对，请打开恢复列表。");
        }
        var t = Capture(preview.Target.InstanceId);
        if (t.PathRevision != preview.Target.PathRevision) throw new IOException("实例路径已更改，请重新预览。");
        var dest = RecoveryPath(t, preview.RemovalId);
        RootLease? lease = null;
        string? versionFingerprint = null;
        try
        {
            if (mode == RemovalMode.RecoverableMove)
            {
                ValidateAvailable(t);
                var claims = new[] { new RootClaim(t.VersionRoot, "", RootScope.Tree, RootAccessMode.Write),
                    new RootClaim(t.GameRoot, "", RootScope.GameData, RootAccessMode.Write),
                    new RootClaim(t.LibraryRoot, "versions", RootScope.Tree, RootAccessMode.Read),
                    new RootClaim(t.LibraryRoot, Path.GetRelativePath(t.LibraryRoot.FullPath, dest), RootScope.Tree, RootAccessMode.Write) };
                lease = await RootAccess.AcquireAsync(preview.RemovalId, new[] { t }, claims, ct).ConfigureAwait(false);
                var current = await Task.Run(() => Preview(t, preview.RemovalId, ct), ct).ConfigureAwait(false);
                if (current.Blockers.Count > 0) throw new IOException(string.Join(Environment.NewLine, current.Blockers));
                if (preview.Blockers.Count > 0 || preview.Fingerprint != current.Fingerprint ||
                    !preview.SharedWith.Order().SequenceEqual(current.SharedWith.Order())) throw new IOException("实际目录或共用者已变化，请重新预览。");
                using var verified = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                Inventory(t.VersionRoot, true, verified, ct, readContents: true);
                versionFingerprint = Convert.ToHexString(verified.GetHashAndReset());
            }
            ct.ThrowIfCancellationRequested();
            var receipt = Edit(state =>
            {
                if (!state.Rows.TryGetValue(t.InstanceId, out var row) || row.Target.PathRevision != t.PathRevision || Pending(state, t.InstanceId))
                    throw new IOException("实例已变更，请刷新后重试。");
                var phase = mode == RemovalMode.UnregisterOnly ? RemovalPhase.Removed : RemovalPhase.Prepared;
                var entry = new RemovalEntry(preview.RemovalId, row.Target, row.Settings, mode, phase, dest, null, DateTimeOffset.UtcNow)
                    { VersionFingerprint = versionFingerprint };
                state.Removals.Add(entry.RemovalId, entry);
                if (phase == RemovalPhase.Removed) state.Rows.Remove(t.InstanceId);
                return entry;
            });
            if (mode == RemovalMode.UnregisterOnly) return receipt;
            using var parent = RootAccess.Pin(Path.GetDirectoryName(dest)!, allowMissing: true);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            RootAccess.MoveDirectory(t.VersionRoot.FullPath, dest, t.VersionRoot.PhysicalKey!);
            Reconcile(receipt);
            var final = Read().Removals[receipt.RemovalId];
            if (final.Phase != RemovalPhase.Removed) throw new IOException("已记录移除，实际目录仍待核对。");
            return final;
        }
        finally { lease?.Dispose(); }
    }

    // Replay only observations. Any filesystem change during restore requires an explicit RestoreAsync call.
    public void ReconcileInterrupted()
    {
        foreach (var receipt in ListRemovals().Where(r => r.Phase is RemovalPhase.Prepared or RemovalPhase.Restoring))
        {
            try
            {
                using var guard = new FileStream(ReceiptLock(receipt.RemovalId), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                Reconcile(receipt);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception) { Log.Warn("实例恢复待核对：" + ex.Message); }
        }
    }

    private static void Reconcile(RemovalEntry r)
    {
        if (r.Phase is not (RemovalPhase.Prepared or RemovalPhase.Restoring)) return;
        var t = r.Target;
        if (RootAccess.Refresh(t.LibraryRoot).Status != RootStatus.Available || !SamePath(r.RecoveryPath, RecoveryPath(t, r.RemovalId))) return;
        var original = RootAccess.Inspect(DefinitionPath(t, t.VersionId));
        var recovery = RootAccess.Inspect(r.RecoveryPath);
        if (r.Phase == RemovalPhase.Prepared)
        {
            if (SameRoot(recovery, t.VersionRoot) && !SameRoot(original, t.VersionRoot) && MatchesInventory(r, recovery, t.VersionId))
                Edit(state => { state.Rows.Remove(t.InstanceId); return state.Removals[r.RemovalId] = r with { Phase = RemovalPhase.Removed }; });
            else if (SameRoot(original, t.VersionRoot) && recovery.Status == RootStatus.Missing)
                Edit(state => state.Removals.Remove(r.RemovalId));
            return;
        }
        var id = r.RestoreVersionId ?? t.VersionId;
        var restored = RootAccess.Inspect(DefinitionPath(t, id));
        if (SameRoot(restored, t.VersionRoot) && recovery.Status == RootStatus.Missing && DefinitionReady(t, restored, id) && MatchesInventory(r, restored, id))
            FinishRestore(r, restored, id);
    }

    private static bool MatchesInventory(RemovalEntry receipt, RootRef root, string id)
    {
        if (receipt.Mode == RemovalMode.UnregisterOnly) return true;
        if (receipt.VersionFingerprint == null) return false;
        var alternate = SamePath(receipt.Target.VersionId, id) ? null : id;
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Inventory(root, true, digest, default, receipt.Target.VersionId, alternate, readContents: true);
        return receipt.VersionFingerprint == Convert.ToHexString(digest.GetHashAndReset());
    }

    private static bool DefinitionReady(InstanceTarget t, RootRef root, string id)
    {
        var json = RootAccess.Child(root, id + ".json");
        if (!File.Exists(json)) return false;
        if (SamePath(t.VersionId, id)) return true;
        if (File.Exists(RootAccess.Child(root, t.VersionId + ".jar"))) return false;
        using var pin = RootAccess.Pin(json);
        using var stream = File.OpenRead(json);
        using var doc = JsonDocument.Parse(stream);
        return TryProperty(doc.RootElement, "id", out var v) && v.GetString() == id;
    }

    public async Task<InstanceTarget> RestoreAsync(Guid removalId, string? alternateVersionId, CancellationToken ct)
    {
        using var operation = await Task.Run(() => AtomicJsonStore.Lock(ReceiptLock(removalId), ct), ct).ConfigureAwait(false);
        var entry = Read().Removals.GetValueOrDefault(removalId) ?? throw new IOException("找不到移除记录。");
        Reconcile(entry);
        var r = Read().Removals.GetValueOrDefault(removalId);
        if (r == null || r.Phase == RemovalPhase.Restored) return Capture(entry.Target.InstanceId);
        if (r.Phase == RemovalPhase.Prepared) throw new IOException("原目录与恢复目录仍待核对；请先重新连接原磁盘。");
        var t = r.Target;
        if (RootAccess.Refresh(t.LibraryRoot).Status != RootStatus.Available || !SamePath(r.RecoveryPath, RecoveryPath(t, removalId)))
            throw new IOException("恢复位置与原游戏库不符或原磁盘失联。");
        var id = RootAccess.Segment(alternateVersionId ?? r.RestoreVersionId ?? t.VersionId);
        if (r.Phase == RemovalPhase.Restoring && !SamePath(r.RestoreVersionId ?? t.VersionId, id)) throw new IOException("请继续先前选定的恢复位置。");
        var dest = DefinitionPath(t, id);
        var src = r.Mode == RemovalMode.UnregisterOnly ? DefinitionPath(t, t.VersionId) : r.RecoveryPath;
        var claims = new[] { src, dest }.Select(p => new RootClaim(t.LibraryRoot, Path.GetRelativePath(t.LibraryRoot.FullPath, p), RootScope.Tree, RootAccessMode.Write)).ToArray();
        using var lease = await RootAccess.AcquireAsync(removalId, Array.Empty<InstanceTarget>(), claims, ct).ConfigureAwait(false);
        var source = RootAccess.Inspect(src);
        var destination = RootAccess.Inspect(dest);
        if (r.Mode == RemovalMode.UnregisterOnly && (!SamePath(t.VersionId, id) || !SameRoot(t.VersionRoot, source)))
            throw new IOException("仅解除登记的实例需要原目录仍在原位，才能恢复登记。");
        bool inPlace = SameRoot(destination, t.VersionRoot) && (r.Phase == RemovalPhase.Restoring || r.Mode == RemovalMode.UnregisterOnly);
        if (!inPlace && (destination.Status != RootStatus.Missing || File.Exists(dest))) throw new IOException("同名位置已被占用，请输入其他恢复名称。");
        if (!inPlace && !SameRoot(source, t.VersionRoot)) throw new IOException("恢复副本失联或身份已变。");
        if (!MatchesInventory(r, inPlace ? destination : source, inPlace ? id : t.VersionId)) throw new IOException("恢复副本与移除时的文件清单不符，已保留现场。");
        if (!SamePath(t.VersionId, id) && !inPlace) ValidateAlternate(source, t.VersionId, id);
        ct.ThrowIfCancellationRequested();
        var restoring = r with { Phase = RemovalPhase.Restoring, RestoreVersionId = id };
        Edit(state => state.Removals[removalId] = restoring);
        if (!inPlace) RootAccess.MoveDirectory(src, dest, t.VersionRoot.PhysicalKey!);
        var actual = RootAccess.Inspect(dest);
        if (!SameRoot(actual, t.VersionRoot)) throw new IOException("恢复后的目录身份不符，原登记已保留。");
        if (!SamePath(t.VersionId, id)) AdaptDefinition(actual, t.VersionId, id);
        if (!DefinitionReady(t, actual, id) || !MatchesInventory(r, actual, id)) throw new IOException("恢复的版本定义尚不完整。");
        return FinishRestore(restoring, actual, id);
    }

    private static void ValidateAlternate(RootRef root, string oldId, string id)
    {
        foreach (var extension in new[] { ".jar", ".json" })
        {
            var name = RootAccess.Child(root, id + extension);
            if (File.Exists(name) || Directory.Exists(name)) throw new IOException($"恢复名称与副本内已有文件冲突：{name}");
        }
        using var source = File.OpenRead(RootAccess.Child(root, oldId + ".json"));
        if (JsonNode.Parse(source) is not JsonObject) throw new IOException("无法为该定义创建其他安装名称。");
    }

    private static void AdaptDefinition(RootRef root, string oldId, string id)
    {
        using var pinned = RootAccess.Pin(root.FullPath);
        var oldJson = RootAccess.Child(root, oldId + ".json");
        var json = RootAccess.Child(root, id + ".json");
        using var sourcePin = RootAccess.Pin(oldJson);
        var node = JsonNode.Parse(File.ReadAllBytes(oldJson))!.AsObject();
        var idKey = node.Select(p => p.Key).SingleOrDefault(key => SamePath(key, "id")) ?? "id";
        node[idKey] = id;
        var jarKey = node.Select(p => p.Key).SingleOrDefault(key => SamePath(key, "jar"));
        if (jarKey != null && node[jarKey]?.GetValue<string>() is { } jar && SamePath(jar, oldId)) node[jarKey] = id;
        if (!File.Exists(json))
        {
            var tmp = json + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    using var writer = new Utf8JsonWriter(output);
                    node.WriteTo(writer); writer.Flush(); output.Flush(true);
                }
                File.Move(tmp, json);
            }
            finally { File.Delete(tmp); }
        }
        else if (!JsonNode.DeepEquals(node, JsonNode.Parse(File.ReadAllBytes(json)))) throw new IOException("恢复位置已有不同的版本定义。");
        var oldJar = RootAccess.Child(root, oldId + ".jar");
        if (File.Exists(oldJar)) File.Move(oldJar, RootAccess.Child(root, id + ".jar"));
    }

    private static InstanceTarget FinishRestore(RemovalEntry r, RootRef definition, string id) => Edit(state =>
    {
        var old = r.Target;
        var game = old.Layout == InstanceLayout.Isolated ? definition : old.GameRoot;
        var target = old with { VersionId = id, VersionRoot = definition, GameRoot = game,
            BaseVersionId = SamePath(old.BaseVersionId ?? "", old.VersionId) ? id : old.BaseVersionId, PathRevision = checked(old.PathRevision + 1) };
        state.Rows[old.InstanceId] = new InstanceRow(target, r.Settings);
        state.Removals[r.RemovalId] = r with { Phase = RemovalPhase.Restored };
        return target;
    });
}
