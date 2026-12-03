using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace LinxLauncher.Services;

/// <summary>搜索结果里的一个 Mod。</summary>
[Microsoft.UI.Xaml.Data.Bindable]
public sealed class ModHit
{
    // 注意：这些属性必须是 set 而不是 init ——
    // [Bindable] 会让 XAML 编译器生成 setter 调用，init-only 属性会直接编译失败。
    public string ProjectId { get; set; } = "";
    public string Slug { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Author { get; set; } = "";
    public long Downloads { get; set; }
    public string? IconUrl { get; set; }

    public string DownloadsText => Downloads >= 100_000_000
        ? $"{Downloads / 100_000_000.0:0.#} 亿"
        : Downloads >= 10_000
            ? $"{Downloads / 10_000.0:0.#} 万"
            : Downloads.ToString("N0");

    public string AuthorText => string.IsNullOrEmpty(Author) ? "" : "by " + Author;
}

/// <summary>某个 Mod 在指定加载器 + 游戏版本下的一个可下载文件。</summary>
public sealed class ModFile
{
    public string ProjectId { get; init; } = "";
    public string Title { get; init; } = "";
    public string Url { get; init; } = "";
    public string FileName { get; init; } = "";
    public long Size { get; init; }
    public string Sha1 { get; init; } = "";
    public string VersionName { get; init; } = "";
    public List<string> RequiredProjectIds { get; init; } = new();
    public List<ModFile> Dependencies { get; init; } = new();
}

/// <summary>
/// Modrinth 公开 API（不需要密钥）。PCL2 也是这么接的：搜索带 facets，
/// 装的时候按加载器 + 游戏版本找最新 file，再把 required 依赖一起装上。
/// </summary>
public static partial class ModrinthService
{
    private const string Api = "https://api.modrinth.com/v2";

    private static HttpClient Client
    {
        get
        {
            // Modrinth 要求带一个能识别身份的 UA
            if (!Http.Client.DefaultRequestHeaders.UserAgent.Any())
            {
                Http.Client.DefaultRequestHeaders.UserAgent.ParseAdd($"XMLLauncher/{RemoteService.ClientVersion} (Minecraft launcher)");
            }
            return Http.Client;
        }
    }

    /// <summary>加载器名映射到 Modrinth 的 loader 标识。</summary>
    public static string? LoaderTag(string? displayKind) => displayKind switch
    {
        "Fabric" => "fabric",
        "Forge" => "forge",
        "NeoForge" => "neoforge",
        "Quilt" => "quilt",
        _ => null
    };

    // ================= 更新检查 =================

    /// <summary>一个可以更新的 Mod。</summary>
    public sealed class ModUpdate
    {
        public string ProjectId { get; init; } = "";
        public string Title { get; init; } = "";
        public string LocalFile { get; init; } = "";
        public string LocalName { get; init; } = "";
        public string OldVersion { get; init; } = "";
        public string NewVersion { get; init; } = "";
        public string NewFileName { get; init; } = "";
        public string NewUrl { get; init; } = "";
        public string NewSha1 { get; init; } = "";
        public long NewSize { get; init; }
    }

    /// <summary>拿本地 jar 的 sha1 反查 Modrinth，返回 文件sha1 → 项目id。</summary>
    public static async Task<Dictionary<string, string>> ResolveFileHashesAsync(
        IReadOnlyList<string> sha1s, CancellationToken ct)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (sha1s.Count == 0) return map;

        // 接口一次最多 1000 个，分批更稳
        foreach (var chunk in sha1s.Chunk(200))
        {
            // hashes 是数组，用 JsonArray 拼；匿名类型在 AOT 下没法序列化
            var hashArray = new JsonArray();
            foreach (var sha in chunk) hashArray.Add((JsonNode)JsonValue.Create(sha)!);
            var payload = new JsonObject
            {
                ["hashes"] = hashArray,
                ["algorithm"] = "sha1"
            }.ToJsonString();
            using var body = new StringContent(payload, Encoding.UTF8, "application/json");
            CheckRateLimit();
            using var resp = await Client.PostAsync($"{Api}/version_files", body, ct);
            ObserveRateLimit(resp);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode) throw new IOException("查询文件失败：" + Explain(text));

            using var doc = JsonDocument.Parse(text);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                var projectId = Str(prop.Value, "project_id");
                if (!string.IsNullOrEmpty(projectId)) map[prop.Name] = projectId;
            }
        }

        return map;
    }

    /// <summary>
    /// 扫一遍 mods 目录，找出哪些 Mod 在 Modrinth 上有更新的版本。
    /// 判断依据是文件 sha1：本地文件能对上某个已发布版本 → 再看这个项目当前最新版是不是同一份。
    /// </summary>
    public static async Task<List<ModUpdate>> CheckUpdatesAsync(
        string modsDir, string? loader, string? gameVersion, CancellationToken ct)
    {
        var result = new List<ModUpdate>();
        if (!Directory.Exists(modsDir)) return result;

        var jars = Directory.GetFiles(modsDir, "*.jar")
            .Where(f => !f.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (jars.Count == 0) return result;

        var byHash = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var hashOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var jar in jars)
        {
            try
            {
                var sha = Http.ComputeSha1(jar);
                byHash[jar] = sha;
                hashOf[jar] = sha;
            }
            catch (Exception ex)
            {
                Log.Warn($"计算 hash 失败 {jar}: {ex.Message}");
            }
        }

        var resolved = await ResolveFileHashesAsync(byHash.Values.Distinct().ToList(), ct);

        // 项目 → 本地文件
        var projectOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (jar, sha) in byHash)
        {
            if (resolved.TryGetValue(sha, out var projectId) && !projectOf.ContainsKey(projectId))
                projectOf[projectId] = jar;
        }

        if (projectOf.Count == 0) return result;

        foreach (var (projectId, jar) in projectOf)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var latest = (await Releases("mods", projectId, loader, gameVersion, "release", ct)).FirstOrDefault()?.Files.FirstOrDefault();
                if (latest is null || string.IsNullOrEmpty(latest.Url)) continue;

                var localSha = byHash[jar];
                if (string.Equals(latest.Sha1, localSha, StringComparison.OrdinalIgnoreCase)) continue;

                result.Add(new ModUpdate
                {
                    ProjectId = projectId,
                    LocalFile = jar,
                    LocalName = Path.GetFileName(jar),
                    OldVersion = "",
                    NewFileName = latest.Name,
                    NewUrl = latest.Url,
                    NewSha1 = latest.Sha1 ?? "",
                    NewSize = latest.Size,
                    NewVersion = latest.Version
                });
            }
            catch (Exception ex)
            {
                Log.Warn($"检查更新失败 {projectId}: {ex.Message}");
            }
        }

        // 补上项目名（一次请求拿全部）
        if (result.Count > 0)
        {
            try
            {
                var ids = result.Select(r => r.ProjectId).Distinct().ToList();
                var idsJson = "[" + string.Join(",", ids.Select(id => "\"" + id + "\"")) + "]";
                var url = $"{Api}/projects?ids={Uri.EscapeDataString(idsJson)}";
                CheckRateLimit();
                using var resp = await Client.GetAsync(url, ct);
                ObserveRateLimit(resp);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                    var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var proj in doc.RootElement.EnumerateArray())
                        titles[Str(proj, "id")] = Str(proj, "title");

                    for (int i = 0; i < result.Count; i++)
                    {
                        if (titles.TryGetValue(result[i].ProjectId, out var title) && !string.IsNullOrEmpty(title))
                        {
                            var r = result[i];
                            result[i] = new ModUpdate
                            {
                                ProjectId = r.ProjectId,
                                Title = title,
                                LocalFile = r.LocalFile,
                                LocalName = r.LocalName,
                                OldVersion = r.OldVersion,
                                NewVersion = r.NewVersion,
                                NewFileName = r.NewFileName,
                                NewUrl = r.NewUrl,
                                NewSha1 = r.NewSha1,
                                NewSize = r.NewSize
                            };
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("获取 Mod 名称失败：" + ex.Message);
            }
        }

        return result;
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static string Explain(string text) =>
        text.Length > 200 ? text[..200] : text;
}
