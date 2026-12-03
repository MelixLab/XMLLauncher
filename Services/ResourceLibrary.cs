using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LinxLauncher.Services;

internal sealed record ResourceAsset(
    string Project, string Version, string Name, string? Url, long Size, string? Sha1, string? Sha512,
    string? Sha256, string? Local = null);
internal sealed record ResourceDependency(string Kind, string? Project, string? Version);
internal sealed record ResourceRelease(
    string Id, string Project, string Number, string Channel, string Notes, string[] Games,
    string[] Loaders, ResourceAsset[] Files, ResourceDependency[] Dependencies);
internal sealed record ResourceSelection(
    string Route, ResourceAsset Asset, string[] Requires, bool Locked = false, string? Destination = null,
    string? OldHash = null, bool SaveOnly = false);
internal sealed record ResourceScope(
    InstanceTarget? Target, Guid? WorldId, string? WorldKey, string? WorldPath,
    WorldResourceTarget? World = null);
internal sealed record ResourceDraft(
    Guid Id, string Route, string Query, string Channel, ResourceScope Scope, ResourceSelection[] Items,
    string? Project = null, string? Version = null, Guid? Submitted = null, string? File = null,
    double Offset = 0, string? PackHash = null, string? PackName = null,
    Dictionary<string, bool>? PackOptions = null, string? SelectedFile = null, int Sort = 1,
    int ResultCount = 0, Guid? PackUpdate = null);
internal sealed record ResourceIntent(ResourceScope Scope, ResourceSelection[] Items);
internal sealed record ResourceEntry(string Route, ResourceAsset Asset, string Path, string[] Requires, bool Locked);
internal sealed record ResourceRegistry(Dictionary<string, ResourceEntry> Files, HashSet<Guid> Receipts);
internal sealed record ResourceView(Guid Draft);
internal sealed record ResourceBackoff(long Until);

[JsonSerializable(typeof(ResourceBackoff))]
[JsonSerializable(typeof(ResourceView))]
[JsonSerializable(typeof(ResourceDraft))]
[JsonSerializable(typeof(ResourceIntent))]
[JsonSerializable(typeof(ResourceRegistry))]
[JsonSerializable(typeof(PackIntent))]
[JsonSerializable(typeof(PackBaseline))]
internal partial class ResourceJson : JsonSerializerContext
{
}

internal static class ResourceLibrary
{
    internal static string Store => Path.Combine(Paths.AppData, "resource-library");

    internal static string Label(string route) => route switch
    {
        "mods" => "Mod",
        "shaders" => "光影包",
        "resourcepacks" => "资源包",
        "datapacks" => "数据包",
        "modpacks" => "整合包",
        "maps" => "地图",
        _ => throw new ArgumentException("未知资源类别。")
    };
    internal static string Folder(string route) => route switch
    {
        "mods" => "mods",
        "shaders" => "shaderpacks",
        "resourcepacks" => "resourcepacks",
        "datapacks" => "datapacks",
        _ => throw new ArgumentException("请选择资源目录。")
    };
    internal static string Type(string route) => route switch
    {
        "mods" => "mod",
        "shaders" => "shader",
        "resourcepacks" => "resourcepack",
        "datapacks" => "datapack",
        "modpacks" => "modpack",
        _ => throw new ArgumentException("未知作品类型。")
    };
    internal static string Game(InstanceTarget target) => target.BaseVersionId ?? target.VersionId;
    internal static string Relative(ResourceSelection s) => Folder(s.Route) + "/" + RootAccess.Segment(s.Destination ?? s.Asset.Name);
    internal static string DraftPath(Guid id) => Path.Combine(Store, "drafts", id.ToString("N") + ".json");
    internal static void Save(ResourceDraft draft) => AtomicJsonStore.Update(DraftPath(draft.Id), ResourceJson.Default.ResourceDraft, _ => draft);
    internal static ResourceDraft? Load(Guid id) => AtomicJsonStore.Read(DraftPath(id), ResourceJson.Default.ResourceDraft);
    private static string ViewPath(string route) => Path.Combine(Store, "views", RootAccess.Segment(route) + ".json");
    internal static void RememberView(ResourceDraft draft)
    {
        Save(draft);
        AtomicJsonStore.Update(ViewPath(draft.Route), ResourceJson.Default.ResourceView, _ => new(draft.Id));
    }

    internal static ResourceDraft? LastView(string route) => AtomicJsonStore.Read(ViewPath(route), ResourceJson.Default.ResourceView) is { } view ? Load(view.Draft) : null;
    internal static ResourceDraft? Recent(string route, Guid? instance, Guid? world)
    {
        var dir = Path.Combine(Store, "drafts");
        if (!Directory.Exists(dir))
            return null;
        return Directory.EnumerateFiles(dir, "*.json").OrderByDescending(File.GetLastWriteTimeUtc).Select(p => AtomicJsonStore.Read(p, ResourceJson.Default.ResourceDraft)).FirstOrDefault(d => d != null && d.Route == route && d.Scope.Target?.InstanceId == instance && d.Scope.WorldId == world && d.Submitted == null);
    }

    internal static ResourceDraft[] Group(ResourceDraft active)
    {
        if (active.Submitted != null)
            return [active];
        var dir = Path.Combine(Store, "drafts");
        var drafts = Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*.json").Select(p => AtomicJsonStore.Read(p, ResourceJson.Default.ResourceDraft)).OfType<ResourceDraft>() : Enumerable.Empty<ResourceDraft>();
        return drafts.Where(draft => draft.Id != active.Id && draft.Submitted == null && draft.Items.Length > 0 &&
            draft.Route is not ("modpacks" or "maps") && draft.Scope == active.Scope &&
            (draft.Route == "datapacks") == (active.Route == "datapacks")).Prepend(active).ToArray();
    }

    internal static ResourceDraft Combine(ResourceDraft[] group)
    {
        var items = new Dictionary<string, ResourceSelection>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in group.SelectMany(d => d.Items))
        {
            var key = Relative(s);
            if (items.TryGetValue(key, out var existing) && (existing.Asset.Project != s.Asset.Project || existing.Asset.Version != s.Asset.Version || existing.Asset.Name != s.Asset.Name))
                throw new IOException("不同清单选择了同名文件：" + key);
            items[key] = s;
        }

        return group[0] with
        {
            Items = items.Values.ToArray()
        };
    }

    internal static IReadOnlyList<WorldResourceTarget> Worlds(InstanceTarget t) => WorldResourceService.ListWorlds(t);
    internal static ResourceScope Scope(InstanceTarget? t, WorldResourceTarget? w) => new(t, w?.WorldId, w?.WorldRoot.PhysicalKey, w?.WorldRoot.FullPath, w);
    internal static RootRef Root(ResourceScope scope, bool world)
    {
        var t = scope.Target ?? throw new IOException("请选择目标实例。");
        InstanceCatalog.ValidateCurrent(t);
        if (!world)
            return t.GameRoot;
        var w = scope.World ?? throw new IOException("请选择目标世界。");
        if (w.Instance != t || w.WorldId != scope.WorldId)
            throw new IOException("世界与实例归属不符。");
        WorldResourceService.Validate(w);
        return w.WorldRoot;
    }

    internal static string RegistryPath(RootRef root) => Path.Combine(Store, "roots", root.RootId.ToString("N") + ".json");
    internal static ResourceRegistry Registry(RootRef root) => AtomicJsonStore.Read(RegistryPath(root), ResourceJson.Default.ResourceRegistry) ?? new(new(), new());
    internal static async Task<string> Digest(string path, CancellationToken ct, bool sha512 = false)
    {
        using var f = File.OpenRead(path);
        return Convert.ToHexString(sha512 ? await SHA512.HashDataAsync(f, ct) : await SHA256.HashDataAsync(f, ct));
    }

    internal static string? PublicUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var u) && u.Scheme == "https" && u.UserInfo.Length + u.Query.Length + u.Fragment.Length == 0 ? u.AbsoluteUri : null;
    internal static bool Extension(string route, string name) => Path.GetExtension(name).Equals(route switch
    {
        "mods" => ".jar",
        "modpacks" => ".mrpack",
        _ => ".zip"
    }, StringComparison.OrdinalIgnoreCase);
    internal static async Task<ResourceAsset> Local(string file, string route, CancellationToken ct)
    {
        if (!Extension(route, file) && !(route == "modpacks" && Path.GetExtension(file).Equals(".zip", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("所选文件的类型与入口不符。");
        string hash = await Digest(file, ct);
        return new("local-" + hash, hash, Path.GetFileName(file), null, new FileInfo(file).Length, null, null, hash, file);
    }

    internal static TaskFile FilePlan(ResourceSelection s) => new(s.Asset.Project + "/" + s.Asset.Version, Relative(s), PublicUrl(s.Asset.Url), s.Asset.Size, s.Asset.Sha1, s.Asset.Sha512, s.Asset.Sha256, s.OldHash);
    internal static DownloadPlan Plan(ResourceDraft draft, Guid id)
    {
        if (draft.Items.Length == 0)
            throw new IOException("待安装清单为空。");
        var world = draft.Items.Any(i => i.Route == "datapacks");
        if (world && draft.Items.Any(i => i.Route != "datapacks"))
            throw new IOException("请按世界和实例分别确认清单。");
        var root = Root(draft.Scope, world);
        var state = new ResourceIntent(draft.Scope, draft.Items.Select(s => s with { Asset = s.Asset with { Local = null, Url = PublicUrl(s.Asset.Url) } }).ToArray());
        return new(id, "resources", $"{draft.Scope.Target!.DisplayName} · {draft.Items.Length} 项资源", root, draft.Scope.Target, draft.Items.Select(FilePlan).ToArray(), draft.Route, JsonSerializer.Serialize(state, ResourceJson.Default.ResourceIntent));
    }

    internal static async Task<Guid> Submit(ResourceDraft draft, CancellationToken ct)
    {
        var id = draft.Submitted ?? Guid.NewGuid();
        var plan = Plan(draft, id);
        if (!DownloadTasks.HasPlan(id))
            DownloadTasks.Enqueue(plan);
        foreach (var part in Group(draft))
            Save(part with { Submitted = id });
        foreach (var s in draft.Items.Where(s => s.Asset.Local != null))
            await DownloadTasks.SupplyAsync(id, FilePlan(s).FileId, s.Asset.Local!, ct);
        return id;
    }
}
