using System.Net;
using System.Text.Json.Nodes;

namespace LinxLauncher.Services;

public static partial class ModrinthService
{
    private static string RateFile => Path.Combine(ResourceLibrary.Store, "modrinth-rate.json");
    private static async Task<JsonNode> Get(string path, CancellationToken ct)
    {
        CheckRateLimit();
        using var request = new HttpRequestMessage(HttpMethod.Get, Api + path);
        request.Headers.UserAgent.ParseAdd($"MelixLab-XMLLauncher/{RemoteService.ClientVersion} (+https://github.com/MelixLab/XMLLauncher)");
        using var response = await Http.Client.SendAsync(request, ct);
        ObserveRateLimit(response);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new FileNotFoundException("Modrinth 找不到对应作品、版本或文件。");
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonNode.ParseAsync(stream, cancellationToken: ct) ?? throw new InvalidDataException("来源返回空内容。");
    }

    internal static void CheckRateLimit()
    {
        var deadline = AtomicJsonStore.Read(RateFile, ResourceJson.Default.ResourceBackoff)?.Until ?? 0;
        long remaining = deadline - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (remaining > 0) throw new IOException($"Modrinth 限流，请在 {remaining} 秒后重试。已保留选择。");
    }

    internal static void ObserveRateLimit(HttpResponseMessage response)
    {
        bool rejected = response.StatusCode == HttpStatusCode.TooManyRequests;
        bool exhausted = response.Headers.TryGetValues("X-Ratelimit-Remaining", out var remaining) &&
            remaining.FirstOrDefault() == "0";
        if (!rejected && !exhausted) return;

        var now = DateTimeOffset.UtcNow;
        var wait = response.Headers.RetryAfter?.Delta?.TotalSeconds ?? (response.Headers.RetryAfter?.Date - now)?.TotalSeconds;
        if (wait == null && response.Headers.TryGetValues("X-Ratelimit-Reset", out var values) &&
            long.TryParse(values.FirstOrDefault(), out var reset)) wait = reset;
        long seconds = (long)Math.Clamp(Math.Ceiling(wait ?? 60), 1, DateTimeOffset.MaxValue.ToUnixTimeSeconds() - now.ToUnixTimeSeconds());
        long deadline = now.ToUnixTimeSeconds() + seconds;
        var stored = AtomicJsonStore.Update(RateFile, ResourceJson.Default.ResourceBackoff,
            previous => new(Math.Max(previous?.Until ?? 0, deadline)));
        if (rejected) throw new IOException($"Modrinth 限流，请在 {stored.Until - now.ToUnixTimeSeconds()} 秒后重试。");
    }

    private static string Esc(string value) => Uri.EscapeDataString(value);
    private static string[] Strings(JsonNode? node) => node?.AsArray().Select(v => (string)v!).ToArray() ?? [];
    internal static async Task<(List<ModHit> hits, int total)> SearchAsync(string route, string query, string? loader, string? game, string sort, int offset, int limit, CancellationToken ct)
    {
        var page = await SearchPage(route, query, loader, game, sort, offset, limit, ct);
        return (page.Hits, page.Total);
    }

    internal static async Task<(List<ModHit> Hits, int Total, int Scanned)> SearchPage(string route, string query,
        string? loader, string? game, string sort, int offset, int limit, CancellationToken ct)
    {
        var facets = new JsonArray();
        void AddFacet(string filter) => facets.Add((JsonNode)new JsonArray(filter));
        AddFacet("all_project_types:" + ResourceLibrary.Type(route));
        if (route == "mods" && loader != null)
            AddFacet("categories:" + loader);
        if (game != null)
            AddFacet("versions:" + game);
        var index = sort switch
        {
            "下载量" => "downloads",
            "最近更新" => "updated",
            "最新发布" => "newest",
            _ => "relevance"
        };
        var data = await Get($"/search?facets={Esc(facets.ToJsonString())}&query={Esc(query)}&index={index}&offset={offset}&limit={limit}", ct);
        var entries = data["hits"]!.AsArray();
        var hits = entries.Where(n => (string?)n!["client_side"] != "unsupported").Select(n => new ModHit
        {
            ProjectId = (string)n!["project_id"]!, Slug = (string)n["slug"]!, Title = (string)n["title"]!,
            Description = (string?)n["description"] ?? "", Author = (string?)n["author"] ?? "",
            Downloads = (long?)n["downloads"] ?? 0, IconUrl = (string?)n["icon_url"]
        }).ToList();
        return (hits, (int)data["total_hits"]!, entries.Count);
    }

    private static ResourceRelease Parse(JsonNode n, string route)
    {
        string id = (string)n["id"]!, project = (string)n["project_id"]!;
        var files = n["files"]!.AsArray().Where(f => f!["file_type"] == null && ResourceLibrary.Extension(route, (string)f["filename"]!)).OrderByDescending(f => (bool?)f!["primary"] == true).Select(f =>
        {
            var name = RootAccess.Segment((string)f!["filename"]!);
            string? sha1 = (string?)f["hashes"]?["sha1"], sha512 = (string?)f["hashes"]?["sha512"];
            if (sha512?.Length != 128 || !sha512.All(Uri.IsHexDigit) || sha1?.Length != 40 || !sha1.All(Uri.IsHexDigit))
                throw new IOException("发布文件缺少可核对的摘要：" + name);
            return new ResourceAsset(project, id, name, ResourceLibrary.PublicUrl((string?)f["url"]), (long)f["size"]!, sha1, sha512, null);
        }).ToArray();
        return new(id, project, (string)n["version_number"]!, (string)n["version_type"]!, (string?)n["changelog"] ?? "", Strings(n["game_versions"]), Strings(n["loaders"]), files, n["dependencies"]!.AsArray().Select(d => new ResourceDependency((string)d!["dependency_type"]!, (string?)d["project_id"], (string?)d["version_id"])).ToArray());
    }

    private static bool Compatible(ResourceRelease r, string route, string? loader, string? game, string channel)
    {
        bool channelOk = r.Channel == "release" || channel == "alpha" || channel == "beta" && r.Channel == "beta";
        bool kindOk = route switch
        {
            "mods" => loader == null ? r.Loaders.Any(l => l is "fabric" or "forge" or "quilt" or "neoforge") : r.Loaders.Contains(loader),
            "datapacks" => r.Loaders.Contains("datapack"),
            "resourcepacks" => r.Loaders.Contains("minecraft") || r.Loaders.Contains("canvas") || r.Loaders.Contains("iris") || r.Loaders.Contains("optifine") || r.Loaders.Contains("vanilla"),
            "shaders" => r.Loaders.Any(l => l is "iris" or "optifine" or "canvas" or "vanilla"),
            _ => true
        };
        return channelOk && kindOk && (game == null || r.Games.Contains(game)) && r.Files.Length > 0;
    }

    internal static async Task<ResourceRelease[]> Releases(string route, string project, string? loader, string? game, string channel, CancellationToken ct)
    {
        var array = await Get("/project/" + Esc(project) + "/version" + (game == null ? "" : "?game_versions=" + Esc(new JsonArray(game).ToJsonString())), ct);
        return array.AsArray().Select(n => Parse(n!, route)).Where(r => Compatible(r, route, loader, game, channel)).ToArray();
    }

    internal static async Task<ResourceRelease?> Identify(string path, CancellationToken ct)
    {
        using var file = File.OpenRead(path);
        var hash = Convert.ToHexString(await System.Security.Cryptography.SHA1.HashDataAsync(file, ct)).ToLowerInvariant();
        try
        {
            return Parse(await Get("/version_file/" + hash + "?algorithm=sha1", ct), "mods");
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    internal static async Task<ResourceSelection[]> Resolve(string route, ResourceRelease first, ResourceAsset chosen, InstanceTarget target, string channel, IReadOnlyList<ResourceSelection> queued, IReadOnlySet<string> optional, CancellationToken ct)
    {
        string? loader = LoaderTag(target.Loader);
        if (route == "mods" && loader == null)
            throw new IOException("此实例缺少兼容的加载器。可先创建实例再返回本作品。");
        var installed = ResourceLibrary.Registry(target.GameRoot).Files.Values.Where(e => File.Exists(RootAccess.Child(target.GameRoot, e.Path))).ToArray();
        return await ResolveGraph(route, first, chosen, loader, ResourceLibrary.Game(target), channel, queued, installed, optional, ct);
    }

    private static async Task<ResourceSelection[]> ResolveGraph(string route, ResourceRelease first, ResourceAsset chosen, string? loader, string? game, string channel, IReadOnlyList<ResourceSelection> queued, ResourceEntry[] installed, IReadOnlySet<string> optional, CancellationToken ct)
    {
        if (!Compatible(first, route, loader, game, channel) || !first.Files.Contains(chosen))
            throw new IOException("所选版本或文件与目标不匹配。");
        var pins = new Dictionary<string, string>();
        void Pin(string p, string v)
        {
            if (pins.TryGetValue(p, out var old) && old != v)
                throw new IOException($"{p} 的版本要求冲突：{old} / {v}");
            pins[p] = v;
        }

        foreach (var item in queued)
            Pin(item.Asset.Project, item.Asset.Version);
        foreach (var entry in installed.Where(e => e.Locked))
            Pin(entry.Asset.Project, entry.Asset.Version);
        Pin(first.Project, first.Id);
        var byId = new Dictionary<string, ResourceRelease>
        {
            [first.Id] = first
        };
        async Task<ResourceRelease> Exact(string id)
        {
            if (!byId.TryGetValue(id, out var v))
                byId[id] = v = Parse(await Get("/version/" + Esc(id), ct), route);
            return v;
        }

        var latest = new Dictionary<string, ResourceRelease>();
        var checkedProjects = new HashSet<string>();
        for (int round = 0; round < 64; round++)
        {
            int previous = pins.Count;
            var result = new Dictionary<string, ResourceSelection>();
            var forbidden = new List<ResourceDependency>();
            var todo = new Queue<ResourceRelease>();
            todo.Enqueue(first);
            while (todo.TryDequeue(out var release))
            {
                if (result.ContainsKey(release.Project))
                    continue;
                if (result.Count >= 512)
                    throw new IOException("依赖超过解析预算，清单仍未确认。");
                if (!Compatible(release, route, loader, game, channel))
                    throw new IOException("依赖版本不兼容：" + release.Project + " / " + release.Id);
                if (checkedProjects.Add(release.Project))
                {
                    var p = await Get("/project/" + Esc(release.Project), ct);
                    if ((string?)p["client_side"] == "unsupported")
                        throw new IOException("此作品仅支持服务端：" + release.Project);
                }

                var required = new List<string>();
                foreach (var dep in release.Dependencies)
                {
                    if (dep.Kind == "incompatible")
                    {
                        forbidden.Add(dep);
                        continue;
                    }

                    if (dep.Kind == "embedded" || dep.Kind == "optional" && !optional.Contains(dep.Project ?? dep.Version ?? ""))
                        continue;
                    if (dep.Kind is not ("required" or "optional"))
                        throw new IOException("未知依赖关系：" + dep.Kind);
                    var version = dep.Version == null ? null : await Exact(dep.Version);
                    var project = version?.Project ?? dep.Project ?? throw new IOException("必需依赖没有可解析的作品或版本标识。");
                    if (version != null)
                    {
                        if (dep.Project != null && version.Project != dep.Project)
                            throw new IOException("依赖作品与指定版本不符。");
                        Pin(project, version.Id);
                    }

                    if (pins.TryGetValue(project, out var pinned))
                        version = await Exact(pinned);
                    if (version == null && !latest.TryGetValue(project, out version))
                        latest[project] = version = (await Releases(route, project, loader, game, channel, ct)).FirstOrDefault() ?? throw new IOException("缺少兼容依赖：" + project);
                    required.Add(project);
                    todo.Enqueue(version);
                }

                var file = release.Id == first.Id ? chosen : release.Files[0];
                result.Add(release.Project, new(route, file, required.ToArray()));
            }

            if (previous != pins.Count)
                continue;
            foreach (var dep in forbidden)
                if (result.Values.Concat(queued).Any(e => Match(e.Asset, dep)) || installed.Any(e => Match(e.Asset, dep)))
                    throw new IOException("存在互斥依赖：" + (dep.Project ?? dep.Version));
            return result.Values.ToArray();
        }

        throw new IOException("版本约束尚未收敛，请检查所选版本。");
    }

    public static Task<(List<ModHit> hits, int total)> SearchAsync(string query, string? loader, string? gameVersion, string sort, int offset, int limit, CancellationToken ct) => SearchAsync("mods", query, loader, gameVersion, sort, offset, limit, ct);
    public static async Task<ModFile?> ResolveAsync(string projectId, string? loader, string? gameVersion, CancellationToken ct)
    {
        var first = (await Releases("mods", projectId, loader, gameVersion, "release", ct)).FirstOrDefault();
        if (first == null)
            return null;
        var resolved = await ResolveGraph("mods", first, first.Files[0], loader, gameVersion, "release", [], [], new HashSet<string>(), ct);
        var files = resolved.Select(s => new ModFile { ProjectId = s.Asset.Project, VersionName = s.Asset.Version, FileName = s.Asset.Name, Url = s.Asset.Url ?? "", Sha1 = s.Asset.Sha1 ?? "", Size = s.Asset.Size, RequiredProjectIds = s.Requires.ToList() }).ToList();
        files[0].Dependencies.AddRange(files.Skip(1));
        return files[0];
    }

    private static bool Match(ResourceAsset a, ResourceDependency d) => (d.Project == null || a.Project == d.Project) && (d.Version == null || a.Version == d.Version);
}
