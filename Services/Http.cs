using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

namespace LinxLauncher.Services;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(AppJsonContext.Default.Options)
    {
        // 源生成上下文优先（Native AOT 靠它）；没登记的类型再退回反射，
        // 这样非 AOT 版行为不变，AOT 版缺登记时会明确报错而不是静默写坏文件。
        TypeInfoResolver = JsonTypeInfoResolver.Combine(
            AppJsonContext.Default,
            new DefaultJsonTypeInfoResolver())
    };

    public static T? Parse<T>(string text) => JsonSerializer.Deserialize<T>(text, Options);
    public static string Write<T>(T value, bool indented = true) =>
        JsonSerializer.Serialize(value, new JsonSerializerOptions(Options) { WriteIndented = indented });
}

/// <summary>一个待下载的文件</summary>
public sealed class DownloadItem
{
    public string Url { get; init; } = "";
    public string Dest { get; init; } = "";
    /// <summary>期望字节数，0 表示未知</summary>
    public long Size { get; init; }
    public string? Sha1 { get; init; }
    /// <summary>展示用名称（相对路径）</summary>
    public string Label { get; init; } = "";
    /// <summary>所属阶段：客户端 / 依赖库 / 资源文件</summary>
    public string Stage { get; init; } = "";
    /// <summary>下载后解压到该目录（natives）</summary>
    public string? ExtractTo { get; init; }
    public List<string>? ExcludeFromExtract { get; init; }
}

public readonly record struct DownloadTick(
    long DoneBytes,
    long TotalBytes,
    int DoneFiles,
    int TotalFiles,
    string CurrentFile,
    string Stage);

internal sealed class DownloadFileException(string fileId, string? sourceHost, string detail, Exception inner)
    : IOException(detail, inner)
{
    internal string FileId { get; } = fileId;
    internal string? SourceHost { get; } = sourceHost;
}

public static class Http
{
    internal static int TransferLimit => Math.Clamp(AppState.Settings.DownloadThreads, 1, 32);
    private static string? _lastHost;
    private static string? _lastTlsProblem;
    internal static string? LastHost => Volatile.Read(ref _lastHost);
    internal static string? LastTlsProblem => Volatile.Read(ref _lastTlsProblem);

    internal static void ObserveSource(string host) => Volatile.Write(ref _lastHost, host);

    internal static string? TlsProblem(string url, Exception error)
    {
        if (error is not HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } &&
            error.GetBaseException() is not System.Security.Authentication.AuthenticationException) return null;
        string host = Uri.TryCreate(url, UriKind.Absolute, out var address) ? address.Host : "";
        string detail = $"{host} 的 TLS 身份验证失败。{error.GetBaseException().Message} 请核对系统时间、系统代理、证书链与所选下载源。";
        Volatile.Write(ref _lastTlsProblem, detail);
        return detail;
    }

    // All launcher processes on this account contend for the same numbered transfer permits.
    // Live handles are released by the OS on exit. Metadata requests do not occupy file slots.
    internal static async ValueTask<IDisposable> TakeTransferSlotAsync(CancellationToken ct)
    {
        string dir = Path.Combine(RootAccess.LeaseDirectory, "transfer-slots");
        Directory.CreateDirectory(dir);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int limit = TransferLimit;
            for (int i = 0; i < limit; i++)
            {
                try { return new FileStream(Path.Combine(dir, i.ToString()), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { }
            }
            await Task.Delay(80, ct).ConfigureAwait(false);
        }
    }

    public static readonly HttpClient Client = Create(true);
    internal static readonly HttpClient TransferClient = Create(false);

    private static HttpClient Create(bool decompress)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = decompress ? DecompressionMethods.GZip | DecompressionMethods.Deflate : DecompressionMethods.None,
            MaxConnectionsPerServer = 64,
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(6),
            ConnectTimeout = TimeSpan.FromSeconds(20),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 8,
        };

        // ★ 本机 IPv6 通不了，而 DNS 会同时返回 A/AAAA。.NET 默认挨个试，
        //   卡在 IPv6 上要等十几秒才失败 —— 客户端表现就是「登录超时 / A task was canceled」，
        //   但同一台机器用浏览器（自动回退 IPv4）却秒开。这里强制先走 IPv4。
        handler.ConnectCallback = async (context, ct) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
            var ordered = addresses
                .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
                .ToArray();

            Exception? last = null;
            foreach (var address in ordered)
            {
                ct.ThrowIfCancellationRequested();
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true
                };

                try
                {
                    await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    socket.Dispose();
                    throw;
                }
                catch (Exception ex)
                {
                    last = ex;
                    socket.Dispose();
                }
            }

            ct.ThrowIfCancellationRequested();
            throw new HttpRequestException($"无法连接 {context.DnsEndPoint.Host}:{context.DnsEndPoint.Port}，请检查网络、代理或下载源。", last);
        };

        HttpMessageHandler pipeline = handler;
#if DEBUG
        pipeline = new LocalDevelopmentHandler { InnerHandler = handler };
#endif

        var client = new HttpClient(pipeline)
        {
            Timeout = TimeSpan.FromMinutes(15)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"XMLLauncher/{RemoteService.ClientVersion} (+WinUI)");
        client.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        return client;
    }

#if DEBUG
    private sealed class LocalDevelopmentHandler : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            // 在 DNS 之前拦住私有服务器请求，其他下载源仍走原来的连接和重试逻辑。
            if (RemoteService.IsLocalDevelopment
                && request.RequestUri is { } target
                && Uri.TryCreate(RemoteService.BaseUrl, UriKind.Absolute, out var server)
                && Uri.Compare(target, server, UriComponents.SchemeAndServer,
                    UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0)
            {
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)
                {
                    RequestMessage = request,
                    ReasonPhrase = "Private server disabled for local development",
                    Content = new StringContent(
                        new System.Text.Json.Nodes.JsonObject
                        {
                            ["error"] = "本地开发模式已停用私有服务器，请使用离线账号和本地功能。"
                        }.ToJsonString(),
                        System.Text.Encoding.UTF8, "application/json")
                });
            }

            return base.SendAsync(request, ct);
        }
    }
#endif

    /// <summary>GET 文本，自动走镜像并重试</summary>
    public static Task<string> GetStringAsync(string url, CancellationToken ct, int retries = 3) =>
        GetTextAsync(Endpoints.Mirror(url), Path.GetFileName(new Uri(url).AbsolutePath), ct, retries);

    internal static async Task<string> GetTextAsync(string target, string fileId, CancellationToken ct, int retries = 3)
    {
        var address = new Uri(target);
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            string host = address.Host;
            ObserveSource(host);
            try
            {
                using var resp = await Client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, ct);
                host = (resp.RequestMessage?.RequestUri ?? address).Host;
                ObserveSource(host);
                resp.EnsureSuccessStatusCode();
                using var body = CancellationTokenSource.CreateLinkedTokenSource(ct);
                body.CancelAfter(Client.Timeout);
                return await resp.Content.ReadAsStringAsync(body.Token);
            }
            catch (Exception ex) when (Retryable(ex, ct))
            {
                var failure = RequestFailure(fileId, host, attempt, ex);
                if (attempt >= retries) throw failure;
                await Task.Delay(500 * attempt, ct);
            }
        }
    }

    private static bool Retryable(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is IOException or InvalidDataException or HttpRequestException or OperationCanceledException or TimeoutException;

    private static DownloadFileException RequestFailure(string fileId, string host, int attempts, Exception error)
    {
        string reason = error is OperationCanceledException or TimeoutException || error.GetBaseException() is TimeoutException
            ? "连接或读取响应超时"
            : TlsProblem("https://" + host, error) ?? (error is HttpRequestException { StatusCode: { } status }
                ? $"HTTP {(int)status}" : error.Message);
        return new(fileId, host, $"{fileId}（{host}）尝试 {attempts} 次后失败：{reason}。可重试。", error);
    }

    public static async Task<T?> GetJsonAsync<T>(string url, CancellationToken ct)
    {
        var text = await GetStringAsync(url, ct);
        return Json.Parse<T>(text);
    }

    /// <summary>
    /// 下载单个文件到 dest，onBytes 报告本次已写入字节。
    /// 先走镜像；镜像连不上/太慢就自动换回官方源 —— 之前只认镜像，
    /// 镜像一抽风整个安装就卡在某个文件上不动。
    /// </summary>
    public static Task DownloadToFileAsync(string url, string dest, Action<long>? onBytes, CancellationToken ct, int retries = 4) =>
        DownloadFileAsync(new TaskFile(Path.GetFileName(dest), Path.GetFileName(dest), url, null), dest, onBytes, ct, retries);

    internal static async Task DownloadFileAsync(TaskFile file, string dest, Action<long>? onBytes, CancellationToken ct, int retries = 4, Action<string>? sourceChanged = null)
    {
        var url = file.Url ?? throw new IOException("此文件需要手动提供。");
        for (int attempt = 1; ; attempt++)
        {
            string target = attempt == 1 ? Endpoints.Mirror(url) : url;
            string host = new Uri(target).Host;
            void Observe(string value) { host = value; ObserveSource(value); sourceChanged?.Invoke(value); }
            try
            {
                using var slot = await TakeTransferSlotAsync(ct).ConfigureAwait(false);
                Observe(host);
                await VerifiedTransfer.FetchAsync(TransferClient, target, dest, file, onBytes, ct, Observe).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (Retryable(ex, ct))
            {
                var failure = RequestFailure(file.FileId, host, attempt, ex);
                if (attempt >= retries) throw failure;
            }
            await Task.Delay(250 * attempt, ct).ConfigureAwait(false);
        }
    }

    public static string ComputeSha1(string path)
    {
        using var fs = File.OpenRead(path);
        using var sha = SHA1.Create();
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }
}

/// <summary>并发批量下载器：去重、跳过已存在文件、实时字节进度</summary>
public sealed class BatchDownloader
{
    public int Parallelism { get; set; } = 8;
    /// <summary>已存在文件是否重新校验 SHA1</summary>
    public bool VerifyExisting { get; set; }

    public async Task RunAsync(
        IReadOnlyList<DownloadItem> items,
        IProgress<DownloadTick>? progress,
        CancellationToken ct,
        Action<string>? onFileDone = null)
    {
        // 去重：同一目标只下一次
        var unique = new List<DownloadItem>(items.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in items)
        {
            if (string.IsNullOrEmpty(it.Dest) || !seen.Add(it.Dest)) continue;
            unique.Add(it);
        }

        long totalBytes = 0;
        var todo = new List<DownloadItem>(unique.Count);

        foreach (var it in unique)
        {
            bool ok = false;
            try
            {
                var fi = new FileInfo(it.Dest);
                if (fi.Exists && (it.Size <= 0 || fi.Length == it.Size))
                {
                    ok = true;
                    if (VerifyExisting && !string.IsNullOrEmpty(it.Sha1))
                        ok = string.Equals(Http.ComputeSha1(it.Dest), it.Sha1, StringComparison.OrdinalIgnoreCase);
                }

            }
            catch { ok = false; }

            if (ok)
            {
                if (it.ExtractTo != null) NativeExtractor.Extract(it.Dest, it.ExtractTo, it.ExcludeFromExtract);
                continue;
            }

            todo.Add(it);
            totalBytes += Math.Max(0, it.Size);
        }

        int totalFiles = todo.Count;
        int doneFiles = 0;
        long doneBytes = 0;
        string current = todo.Count > 0 ? todo[0].Label : "";
        string currentStage = todo.Count > 0 ? todo[0].Stage : "";

        var sw = Stopwatch.StartNew();
        long lastReport = 0;

        if (totalFiles == 0)
        {
            progress?.Report(new DownloadTick(0, 0, 0, 0, "", ""));
            return;
        }

        // 首帧立刻上报，让界面马上有反应
        progress?.Report(new DownloadTick(0, totalBytes, 0, totalFiles, current, currentStage));

        using var gate = new SemaphoreSlim(Math.Max(1, Parallelism));
        var errors = new List<Exception>();
        var errLock = new object();

        var tasks = todo.Select(async item =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                Volatile.Write(ref current, item.Label);
                Volatile.Write(ref currentStage, item.Stage);

                await Http.DownloadFileAsync(new TaskFile(item.Label, item.Label, item.Url, item.Size > 0 ? item.Size : null, item.Sha1), item.Dest, n =>
                {
                    Interlocked.Add(ref doneBytes, n);
                    var now = sw.ElapsedMilliseconds;
                    if (now - lastReport >= 90)
                    {
                        lastReport = now;
                        progress?.Report(new DownloadTick(
                            Interlocked.Read(ref doneBytes), totalBytes, Volatile.Read(ref doneFiles), totalFiles,
                            Volatile.Read(ref current), Volatile.Read(ref currentStage)));
                    }
                }, ct).ConfigureAwait(false);

                if (item.ExtractTo is not null)
                {
                    NativeExtractor.Extract(item.Dest, item.ExtractTo, item.ExcludeFromExtract);
                }

                var done = Interlocked.Increment(ref doneFiles);
                onFileDone?.Invoke(item.Label);
                progress?.Report(new DownloadTick(Interlocked.Read(ref doneBytes), totalBytes, done, totalFiles, item.Label, item.Stage));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lock (errLock) errors.Add(ex);
            }
            finally
            {
                gate.Release();
            }
        }).ToList();

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }

        if (errors.Count > 0)
            throw new AggregateException($"{errors.Count} 个文件下载失败，首个错误：{errors[0].Message}", errors);

        progress?.Report(new DownloadTick(doneBytes, totalBytes, doneFiles, totalFiles, "", ""));
    }
}

public static class NativeExtractor
{
    internal static bool Include(ZipArchiveEntry entry, List<string>? excludes) =>
        entry.Name.Length != 0 && !entry.FullName.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase) &&
        !(excludes?.Any(prefix => entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ?? false);

    public static void Extract(string zipPath, string targetDir, List<string>? excludes)
    {
        Directory.CreateDirectory(targetDir);
        var root = RootAccess.Inspect(targetDir);
        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries.Where(e => Include(e, excludes)))
        {
            string dest = RootAccess.Child(root, RootAccess.Segment(entry.Name));
            string temp = Path.Combine(targetDir, Guid.NewGuid().ToString("N") + ".tmp");
            try { entry.ExtractToFile(temp); File.Move(temp, dest, true); }
            finally { File.Delete(temp); }
        }
    }
}
