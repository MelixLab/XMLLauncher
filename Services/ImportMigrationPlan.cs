using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace LinxLauncher.Services;

internal enum ImportAction { Clone, Move, Foreign, Export, Template, Share, UseVersion, Fresh, CopyData }
internal sealed record ImportRequest(Guid Id, Guid ResultId, ImportInstance Source, RootRef TargetLibrary, string Name,
    string VersionId, ImportAction Action, ImportCategory[] Categories, RootRef? LinkedGameRoot = null, RootRef? ComponentSource = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? SelectedWorlds = null);
internal sealed record ImportEntry(string Relative, RootRef? Source, string? SourceFile, bool Directory, long Size, string Hash, string? Text = null);
internal sealed record MigrationPlan(ImportRequest Request, string Folder, ImportEntry[] Contents, ImportEntry[] Dependencies, string[] Notes, string? SourceRevision = null);
internal sealed record MigrationJob(int Schema, MigrationPlan Plan, string? StagedKey, bool Complete, bool Registering = false, bool RolledBack = false, string? TransferKey = null, bool ExternalReserved = false);
[JsonSerializable(typeof(MigrationJob))]
internal sealed partial class ImportJsonContext : JsonSerializerContext { }

public static partial class ImportService
{
    internal static bool IsPackage(ImportAction action) => action is ImportAction.Export or ImportAction.Template;
    internal static bool IsIsolation(ImportAction action) => action is ImportAction.Share or ImportAction.UseVersion or ImportAction.Fresh or ImportAction.CopyData;

    internal static ImportCategory CategoryOf(MigrationPlan plan, ImportEntry entry)
    {
        if (entry.SourceFile is { } path && entry.Source?.RootId == plan.Request.Source.Target.GameRoot.RootId &&
            Personal.TryGetValue(path.Split(Path.DirectorySeparatorChar)[0], out var category)) return category;
        if (entry.SourceFile is { } dependency && dependency.Split(Path.DirectorySeparatorChar)[0] is "assets" or "libraries") return ImportCategory.Dependencies;
        if (entry.Relative.Split(Path.DirectorySeparatorChar)[0].Equals("mods", StringComparison.OrdinalIgnoreCase)) return ImportCategory.Mod;
        return ImportCategory.Version;
    }

    internal static MigrationPlan PlanMigration(ImportRequest request, CancellationToken ct, string? publishedKey = null)
    {
        var source = request.Source.Target;
        var action = request.Action;
        var library = request.TargetLibrary;
        RootAccess.Child(library, "");
        RootAccess.Segment(request.VersionId);
        if (request.Id == Guid.Empty || request.ResultId == Guid.Empty || string.IsNullOrWhiteSpace(request.Name)) throw new IOException("实例名称或操作身份缺失。");
        bool package = IsPackage(action), isolation = IsIsolation(action);
        string folder = action switch
        {
            ImportAction.Share or ImportAction.UseVersion => "",
            ImportAction.Fresh or ImportAction.CopyData => Path.Combine(".xml-instance-data", request.Id.ToString("N")),
            _ when package => request.VersionId,
            _ => Path.Combine("versions", request.VersionId)
        };
        var selected = request.Categories.ToHashSet();
        var contents = new List<ImportEntry>();
        var deps = new List<ImportEntry>();
        var notes = new List<string>();
        var excluded = new List<string>();
        var refs = new JsonArray();
        var parents = new HashSet<string>(Names);
        bool hasData = selected.Any(v => v != ImportCategory.Version && v != ImportCategory.Dependencies);
        if (source.GameRoot.Status != RootStatus.Available && hasData) throw new IOException("请定位实际游戏数据目录，或仅选择版本定义。");
        string gamePrefix = package ? Path.Combine("versions", request.VersionId) : "";
        if (folder.Length > 0)
        {
            string final = RootAccess.Child(library, folder);
            if (Path.Exists(final) && (publishedKey == null || RootAccess.Inspect(final).PhysicalKey != publishedKey))
                throw new IOException("同名目录或文件已存在，原件已保留。请选择其他名称：" + final);
            using var destination = ImportDirectoryGuard.Pin(library.FullPath);
            string physical = Path.Combine(destination.PhysicalPath(), folder);
            foreach (var root in new[] { source.LibraryRoot, source.VersionRoot, source.GameRoot }.Where(r => r.Status == RootStatus.Available))
            {
                using var pin = ImportDirectoryGuard.Pin(root.FullPath);
                if (InstanceCatalog.ContainsPath(physical, pin.PhysicalPath()) || (package || root.RootId != library.RootId) && InstanceCatalog.ContainsPath(pin.PhysicalPath(), physical))
                    throw new IOException("来源与目标目录重叠：" + root.FullPath);
            }
        }
        if (request.LinkedGameRoot is { } linked)
        {
            if (action != ImportAction.Foreign || hasData) throw new IOException("关联已有数据根时只能导入版本与运行依赖。");
            RootAccess.Child(linked, "");
            notes.Add("下次启动直接读取和写入：" + linked.FullPath);
        }
        if (action is ImportAction.Share or ImportAction.UseVersion) return new(request, folder, [], [], []);
        string? sourceRevision = null;
        if (!isolation)
        {
            string file = RootAccess.Segment(request.Source.DefinitionFile);
            using var definitionPin = RootAccess.PinChild(source.VersionRoot, file);
            using var definitionInput = ImportDirectoryGuard.Read(RootAccess.Child(source.VersionRoot, file));
            if (definitionInput.Length > 32 * 1024 * 1024) throw new IOException("版本定义过大：" + file);
            sourceRevision = Convert.ToHexString(Hash(definitionInput, new byte[65536], ct));
            definitionInput.Position = 0;
            var json = JsonNode.Parse(definitionInput) as JsonObject ?? throw new IOException("缺少版本定义：" + file);
            json["id"] = request.VersionId;
            Generated(Path.Combine(gamePrefix, request.VersionId + ".json"), json.ToJsonString(), contents);
            string jar = source.VersionId + ".jar";
            if (File.Exists(RootAccess.Child(source.VersionRoot, jar))) ScanEntry(source.VersionRoot, jar, Path.Combine(gamePrefix, request.VersionId + ".jar"), false, package, contents);
            if (json["patches"] != null) notes.Add("此定义包含 HMCL patches，导入后需核对或重新安装对应加载器。");
            var visited = new HashSet<string>(Names) { source.VersionId };
            var parent = (string?)json["inheritsFrom"];
            while (!string.IsNullOrEmpty(parent) && source.LibraryRoot.RootId != library.RootId)
            {
                RootAccess.Segment(parent);
                if (!visited.Add(parent)) throw new IOException("版本定义存在循环继承：" + parent);
                parents.Add(parent);
                string dir = Path.Combine("versions", parent);
                string parentJson = Path.Combine(dir, parent + ".json");
                var definition = ImportOrigins.Json(RootAccess.Child(source.LibraryRoot, parentJson));
                if (definition == null) { notes.Add("缺少父版本，需补装：" + parent); break; }
                if (package && Names.Equals(request.VersionId, parent)) throw new IOException("新实例标识与依赖的父版本同名。");
                var dest = package ? contents : deps;
                ScanEntry(source.LibraryRoot, parentJson, parentJson, false, false, dest);
                string parentJar = Path.Combine(dir, parent + ".jar");
                if (File.Exists(RootAccess.Child(source.LibraryRoot, parentJar))) ScanEntry(source.LibraryRoot, parentJar, parentJar, false, package, dest);
                parent = (string?)definition["inheritsFrom"];
            }
            if (source.LibraryRoot.RootId != library.RootId && !package && selected.Contains(ImportCategory.Dependencies))
            {
                foreach (string name in new[] { "assets", "libraries" })
                {
                    if (Directory.Exists(RootAccess.Child(source.LibraryRoot, name))) ScanEntry(source.LibraryRoot, name, name, false, false, deps, sharedDependency: true);
                }
            }
            else if (source.LibraryRoot.RootId != library.RootId) notes.Add("公共资源和运行库可在目标启动器中校验补齐。");
        }
        if (action != ImportAction.Fresh && hasData)
        {
            foreach (var (name, category) in Personal)
            {
                if (!selected.Contains(category)) continue;
                string path = RootAccess.Child(source.GameRoot, name);
                if (category == ImportCategory.World && request.SelectedWorlds is { } worlds)
                {
                    foreach (var world in worlds)
                    {
                        string relative = Path.Combine(name, RootAccess.Segment(world));
                        using var pinned = RootAccess.PinChild(source.GameRoot, relative);
                        if (!Directory.Exists(RootAccess.Child(source.GameRoot, relative))) throw new IOException("选中的世界目录已改变：" + world);
                        ScanEntry(source.GameRoot, relative, Path.Combine(gamePrefix, relative), true, false, contents);
                    }
                    continue;
                }
                if (Path.Exists(path)) ScanEntry(source.GameRoot, name, Path.Combine(gamePrefix, name), category == ImportCategory.World,
                    package && category == ImportCategory.Mod, contents);
            }
        }
        string sourcePackage = RootAccess.Child(source.LibraryRoot, "xml-instance.json");
        if (action == ImportAction.Foreign && ImportOrigins.Json(sourcePackage) is { } prior && prior["requiredFiles"] is JsonArray required && required.Count > 0)
        {
            var missing = new List<string>();
            foreach (var item in required)
            {
                ct.ThrowIfCancellationRequested();
                string logical = ((string?)item?["path"] ?? "").Replace('/', Path.DirectorySeparatorChar);
                RootAccess.ValidateSegments(logical);
                var parts = logical.Split(Path.DirectorySeparatorChar);
                if (parts.Length < 3 || !Names.Equals(parts[0], "versions")) throw new InvalidDataException("模板组件路径无法识别：" + logical);
                bool current = Names.Equals(parts[1], source.VersionId);
                string leaf = Path.Combine(parts[2..]);
                bool mod = parts.Length >= 4 && Names.Equals(parts[2], "mods");
                if (!current && (mod || !parents.Contains(parts[1]))) throw new InvalidDataException("模板组件不属于选中的实例或其父版本：" + logical);
                if (mod && !selected.Contains(ImportCategory.Mod)) continue;
                if (!mod && (parts.Length != 3 || !Names.Equals(parts[2], parts[1] + ".jar"))) throw new InvalidDataException("无法映射模板组件：" + logical);
                string digest = (string?)item?["sha256"] ?? "";
                long size = (long?)item?["size"] ?? -1;
                if (digest.Length != 64 || !digest.All(Uri.IsHexDigit) || size < 0) throw new InvalidDataException("模板缺少有效组件摘要：" + logical);
                if (request.ComponentSource is not { } supply) { missing.Add(logical + " · SHA-256 " + digest); continue; }
                string original = current ? RootAccess.Segment((string?)prior["sourceVersion"] ?? source.VersionId) : parts[1];
                string local = mod ? leaf : original + ".jar";
                string destination = current ? (mod ? leaf : request.VersionId + ".jar") : logical;
                ImportEntry? file = null;
                bool found = false;
                foreach (string candidate in new[] { logical, local, Path.Combine("versions", original, local) }.Distinct(Names))
                {
                    string path = RootAccess.Child(supply, candidate);
                    if (!File.Exists(path)) continue;
                    found = true;
                    var entry = new ImportEntry(destination, supply, candidate, false, size, digest.ToUpperInvariant());
                    if (Matches(path, entry, ct)) { file = entry; break; }
                }
                if (file == null)
                {
                    if (found) throw new IOException("手动补件与清单摘要不符：" + logical);
                    missing.Add(logical + " · SHA-256 " + digest);
                    continue;
                }
                (current ? contents : deps).Add(file);
            }
            if (missing.Count > 0) notes.Add("需从授权来源补齐后再启动：\n" + string.Join("\n", missing));
        }
        if (package)
        {
            var settings = request.Source.Settings;
            var manifest = new JsonObject { ["format"] = 1, ["kind"] = action.ToString(), ["name"] = request.Name, ["version"] = request.VersionId, ["sourceVersion"] = source.VersionId,
                ["memoryMb"] = settings?.MemoryMb, ["width"] = settings?.Width, ["height"] = settings?.Height,
                ["fullscreen"] = settings?.Fullscreen, ["requiredFiles"] = refs };
            Generated("xml-instance.json", manifest.ToJsonString(), contents);
            if (refs.Count > 0) notes.Add("需从授权来源补齐：\n" + string.Join("\n", refs.Select(x => (string?)x?["path"])));
        }
        if (excluded.Count > 0) notes.Add("排除的启动器私有文件及非标准公共依赖：\n" + string.Join("\n", excluded));
        foreach (var list in new[] { contents, deps })
        {
            list.Sort((a, b) => Names.Compare(a.Relative, b.Relative));
            if (list.Select(e => e.Relative).Distinct(Names).Count() != list.Count) throw new IOException("多个来源映射至同一目标，请重新选择。");
        }
        foreach (var e in deps)
        {
            if (InstanceCatalog.ContainsPath(Path.Combine(library.FullPath, folder), Path.Combine(library.FullPath, e.Relative))) throw new IOException("目标实例名称与父版本冲突。");
            string existing = RootAccess.Child(library, e.Relative);
            if (Path.Exists(existing) && !Matches(existing, e, ct)) throw new IOException("目标已有不同内容，保留现有文件：" + existing);
        }
        return new(request, folder, contents.ToArray(), deps.ToArray(), notes.ToArray(), sourceRevision);

        void ScanEntry(RootRef root, string from, string to, bool world, bool reference, List<ImportEntry> list, bool sharedDependency = false)
        {
            ct.ThrowIfCancellationRequested();
            string path = RootAccess.Child(root, from);
            string leaf = Path.GetFileName(from);
            if (!world && IsPrivate(leaf)) { excluded.Add(from); return; }
            if (Attributes(path).HasFlag(FileAttributes.Directory))
            {
                using var pin = ImportDirectoryGuard.Pin(path);
                if (!sharedDependency && !reference) list.Add(new(to, root, from, true, 0, ""));
                foreach (var child in Directory.EnumerateFileSystemEntries(path).Order(Names))
                {
                    var name = Path.GetFileName(child);
                    if (sharedDependency && Names.Equals(from, "assets") && !Names.Equals(name, "objects") && !Names.Equals(name, "indexes")) { excluded.Add(Path.Combine(from, name)); continue; }
                    ScanEntry(root, Path.Combine(from, name), Path.Combine(to, name), world, reference, list, sharedDependency);
                }
            }
            else
            {
                if (sharedDependency && !AllowedDependency(from)) { excluded.Add(from); return; }
                using var parentPin = ImportDirectoryGuard.Pin(Path.GetDirectoryName(path)!);
                using var file = ImportDirectoryGuard.Read(path);
                string digest = Convert.ToHexString(Hash(file, new byte[65536], ct));
                if (reference) refs.Add((JsonNode)new JsonObject { ["path"] = to, ["size"] = file.Length, ["sha256"] = digest });
                else list.Add(new(to, root, from, false, file.Length, digest));
            }
        }
    }

    private static void Generated(string path, string text, List<ImportEntry> files)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        files.Add(new(path, null, null, false, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), text));
    }

    private static bool AllowedDependency(string relative)
    {
        var parts = relative.Split(Path.DirectorySeparatorChar);
        string name = parts[^1];
        return Names.Equals(parts[0], "libraries") ? parts.Length >= 5 && name.StartsWith(parts[^3] + "-" + parts[^2], StringComparison.OrdinalIgnoreCase) && name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
            : parts.Length == 3 && Names.Equals(parts[1], "indexes") && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            || parts.Length == 4 && Names.Equals(parts[1], "objects") && name.Length == 40 && name.All(Uri.IsHexDigit) && Names.Equals(parts[2], name[..2]);
    }

    private static bool Matches(string path, ImportEntry entry, CancellationToken ct)
    {
        if (!Path.Exists(path) || Attributes(path).HasFlag(FileAttributes.Directory) != entry.Directory) return false;
        if (entry.Directory) return true;
        using var parent = ImportDirectoryGuard.Pin(Path.GetDirectoryName(path)!);
        using var stream = ImportDirectoryGuard.Read(path);
        return stream.Length == entry.Size && Convert.ToHexString(Hash(stream, new byte[65536], ct)) == entry.Hash;
    }
}
