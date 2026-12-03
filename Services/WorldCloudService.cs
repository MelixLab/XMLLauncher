using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LinxLauncher.Services;

internal sealed record CloudWorldRevision(long Id, string World, string Version, long Size, long UpdatedAt);
internal sealed record CloudWorldList(long Quota, long Used, CloudWorldRevision[] Items)
{
    internal CloudWorldRevision? Named(string world) => Items.SingleOrDefault(i => string.Equals(i.World, world, StringComparison.OrdinalIgnoreCase));
}

/// <summary>一次 XML 主体下的调用。请求复核原主体，不从当前选中的角色或版本取得参数。</summary>
internal sealed class WorldCloudService(XmlPrincipal principal, CancellationToken token)
{
    internal XmlPrincipal Principal { get; } = principal;
    internal CancellationToken Token => token;
    private readonly string _server = RemoteService.BaseUrl;

    internal void Check()
    {
        token.ThrowIfCancellationRequested();
        if (!LinxAccountService.IsCurrent(Principal) || _server != RemoteService.BaseUrl)
            throw new OperationCanceledException("XML 主体或服务端已改变。");
    }

    internal void Commit(Action action) => LinxAccountService.CommitIfCurrent(Principal, token, action);

    private CancellationTokenSource Connect() => CancellationTokenSource.CreateLinkedTokenSource(token, LinxAccountService.GetSessionCancellation(Principal));

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        Check();
        var request = new HttpRequestMessage(method, _server + path);
        LinxAccountService.Authorize(Principal, request);
        return request;
    }

    internal async Task<CloudWorldList> ListAsync()
    {
        using var connection = Connect();
        var ct = connection.Token;
        using var request = Request(HttpMethod.Get, "/api/cloud/saves");
        using var response = await Http.Client.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
        var root = doc.RootElement;
        var items = root.GetProperty("items").EnumerateArray().Select(item => new CloudWorldRevision(item.GetProperty("id").GetInt64(),
            item.GetProperty("world").GetString() ?? "", item.TryGetProperty("version", out var version) ? version.GetString() ?? "" : "",
            item.GetProperty("size").GetInt64(), item.GetProperty("updated_at").GetInt64())).ToArray();
        if (items.Any(i => i.Id <= 0 || i.Size < 0 || i.UpdatedAt <= 0 || string.IsNullOrWhiteSpace(i.World)) || items.DistinctBy(i => i.Id).Count() != items.Length)
            throw new InvalidDataException("云端返回了不完整或重复的存档修订。");
        Check();
        return new(root.TryGetProperty("quota", out var q) ? q.GetInt64() : 0, root.TryGetProperty("used", out var u) ? u.GetInt64() : 0, items);
    }

    internal async Task VerifyAsync(CloudWorldRevision expected)
    {
        if ((await ListAsync().ConfigureAwait(false)).Items.SingleOrDefault(i => i.Id == expected.Id) != expected)
            throw new IOException("云存档已改变，请重新选择并确认修订。");
    }

    internal async Task DownloadAsync(CloudWorldRevision revision, string path, IProgress<(long, long)>? progress = null)
    {
        using var connection = Connect();
        var ct = connection.Token;
        using var request = Request(HttpMethod.Get, $"/api/cloud/saves/{revision.Id}/download");
        using var response = await Http.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length != revision.Size) throw new IOException("下载大小与确认的修订不符。");
        WorldArchive.Space(path, revision.Size);
        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
        byte[] buffer = new byte[81920];
        long total = 0;
        int n;
        while ((n = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
        {
            Check();
            total = checked(total + n);
            if (total > revision.Size) throw new IOException("下载超出确认的修订大小。");
            await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            progress?.Report((total, revision.Size));
        }
        if (total != revision.Size) throw new IOException("下载中断，归档不完整。");
        Check();
    }

    internal async Task UploadAsync(string name, string version, string path, CloudWorldRevision? previous, IProgress<(long, long)> progress)
    {
        using var connection = Connect();
        var ct = connection.Token;
        var listing = await ListAsync().ConfigureAwait(false);
        if (listing.Named(name) != previous) throw new IOException("同名云记录已改变，请重新确认。");
        using var request = Request(HttpMethod.Post, "/api/cloud/saves");
        using var file = File.OpenRead(path);
        if (listing.Quota > 0 && file.Length - (previous?.Size ?? 0) > listing.Quota - listing.Used) throw new IOException("云空间不足。");
        using var form = new MultipartFormDataContent();
        var content = new UploadContent(file, this, progress);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        form.Add(content, "file", name + ".zip");
        form.Add(new StringContent(name), "world");
        form.Add(new StringContent(version), "version");
        form.Add(new StringContent(""), "mods_hash");
        request.Content = form;
        try
        {
            using var response = await Http.Client.SendAsync(request, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            Check();
        }
        catch (Exception ex) { throw new IOException("上传已发出，云端结果需重新核对。", ex); }
    }

    private sealed class UploadContent(FileStream source, WorldCloudService owner, IProgress<(long, long)> progress) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = source.Length; return true; }
        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            source.Position = 0;
            var buffer = new byte[81920];
            int n;
            while ((n = await source.ReadAsync(buffer, owner.Token).ConfigureAwait(false)) != 0)
            {
                owner.Check();
                await stream.WriteAsync(buffer.AsMemory(0, n), owner.Token).ConfigureAwait(false);
                progress.Report((source.Position, source.Length));
            }
        }
    }

    internal async Task DeleteAsync(CloudWorldRevision revision)
    {
        using var connection = Connect();
        var ct = connection.Token;
        await VerifyAsync(revision).ConfigureAwait(false);
        using var request = Request(HttpMethod.Delete, $"/api/cloud/saves/{revision.Id}");
        using var response = await Http.Client.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        Check();
    }

    private string MarkPath(Guid world, long cloudId) => Path.Combine(WorldRestoreService.Store, "bindings",
        WorldRestoreService.Hash(Principal.ServiceId + "\0" + Principal.UserName), world.ToString("N"), cloudId + ".json");

    internal void Mark(Guid world, CloudWorldRevision revision, string digest)
    {
        Check();
        Commit(() => WorldRestoreService.Save(MarkPath(world, revision.Id), new JsonObject { ["schema"] = 1, ["digest"] = digest,
            ["cloud"] = revision.Id, ["name"] = revision.World, ["version"] = revision.Version, ["size"] = revision.Size, ["updated"] = revision.UpdatedAt }));
    }

    internal string State(LocalWorld world, CloudWorldList list, string digest)
    {
        Check();
        foreach (var revision in list.Items)
        {
            var mark = WorldRestoreService.Load(MarkPath(world.WorldId, revision.Id));
            if (mark == null) continue;
            bool changed = (string?)mark["digest"] != digest;
            bool remote = (long?)mark["updated"] != revision.UpdatedAt || (long?)mark["size"] != revision.Size ||
                (string?)mark["version"] != revision.Version || (string?)mark["name"] != revision.World;
            if (changed && remote) return "本地与云端均已更改";
            if (remote) return "云端已更改";
            return changed ? "本地已更改" : "与已核对的云修订一致";
        }
        return list.Items.Any(x => string.Equals(x.World, world.Name, StringComparison.OrdinalIgnoreCase)) ? "同名云存档，需要比较" : "尚无共同修订";
    }
}

/// <summary>传输文件与已验证的保护归档分开保存。独占句柄使其他进程只清理已经失去主人的传输。</summary>
internal sealed class WorldTransferFiles : IDisposable
{
    private static string Folder => Path.Combine(WorldRestoreService.Store, "transfers");
    private readonly string _prefix;
    private readonly FileStream _handle;
    internal string Archive => _prefix + ".zip";
    internal string Readback => _prefix + ".readback";

    internal WorldTransferFiles()
    {
        WorldArchive.CheckPath(Folder);
        Directory.CreateDirectory(Folder);
        _prefix = Path.Combine(Folder, Guid.NewGuid().ToString("N"));
        _handle = new FileStream(_prefix + ".active", FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }

    internal static void Reclaim()
    {
        WorldArchive.CheckPath(Folder);
        if (WorldArchive.Attributes(Folder) == null) return;
        foreach (var file in Directory.EnumerateFiles(Folder, "*.active"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (!Guid.TryParseExact(name, "N", out _)) continue;
            try
            {
                using var handle = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
                string prefix = Path.Combine(Folder, name);
                File.Delete(prefix + ".zip");
                File.Delete(prefix + ".readback");
            }
            catch (FileNotFoundException) { }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { }
        }
    }

    public void Dispose()
    {
        try { File.Delete(Archive); File.Delete(Readback); }
        finally { _handle.Dispose(); }
        File.Delete(_prefix + ".active");
    }
}
