using System.Net;
using System.Net.Http.Headers;

namespace LinxLauncher.Services;

/// <summary>Toolbox file transfers share a bounded range budget. An unproven range falls back to the single-stream transport.</summary>
public static class ChunkedDownloader
{
    public static async Task<(bool ok, long bytes, string note)> DownloadAsync(string url, string dest, int chunks,
        Action<long>? onBytes, CancellationToken ct)
    {
        string parent = Path.GetDirectoryName(Path.GetFullPath(dest))!;
        Directory.CreateDirectory(parent);
        string work = Path.Combine(parent, ".xml-chunks-" + Guid.NewGuid().ToString("N"));
        long reported = 0;
        try
        {
            long total = 0;
            EntityTagHeaderValue? tag = null;
            Uri? effective = null;
            if (chunks > 1)
            {
                using var slot = await Http.TakeTransferSlotAsync(ct);
                using var probe = new HttpRequestMessage(HttpMethod.Get, url);
                probe.Headers.Range = new RangeHeaderValue(0, 0);
                probe.Headers.AcceptEncoding.ParseAdd("identity");
                using var response = await Http.TransferClient.SendAsync(probe, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0, Length: > 0 } r &&
                    response.Headers.ETag is { IsWeak: false } strong && response.Content.Headers.ContentEncoding.Count == 0)
                { total = r.Length.Value; tag = strong; effective = response.RequestMessage?.RequestUri; }
            }
            int count = (int)Math.Min(Math.Clamp(chunks, 1, 16), total / (512 * 1024));
            if (count >= 2 && tag != null)
            {
                Directory.CreateDirectory(work);
                try
                {
                    await Parallel.ForEachAsync(Enumerable.Range(0, count), new ParallelOptions { MaxDegreeOfParallelism = count, CancellationToken = ct }, async (i, token) =>
                    {
                        long start = total / count * i, end = i == count - 1 ? total - 1 : total / count * (i + 1) - 1;
                        using var slot = await Http.TakeTransferSlotAsync(token);
                        using var request = new HttpRequestMessage(HttpMethod.Get, url);
                        request.Headers.Range = new RangeHeaderValue(start, end);
                        request.Headers.IfRange = new RangeConditionHeaderValue(tag);
                        request.Headers.AcceptEncoding.ParseAdd("identity");
                        using var res = await Http.TransferClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                        Http.ObserveSource((res.RequestMessage?.RequestUri ?? new Uri(url)).Host);
                        var range = res.Content.Headers.ContentRange;
                        if (res.StatusCode != HttpStatusCode.PartialContent || res.RequestMessage?.RequestUri != effective ||
                            res.Headers.ETag != null && !res.Headers.ETag.Equals(tag) || res.Content.Headers.ContentEncoding.Count != 0 ||
                            range?.Unit != "bytes" || range.From != start || range.To != end || range.Length != total ||
                            (res.Content.Headers.ContentLength is long len && len != end - start + 1)) throw new InvalidDataException("分段标识或范围发生变化。");
                        using var dst = new FileStream(Path.Combine(work, i.ToString()), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        using var src = await res.Content.ReadAsStreamAsync(token);
                        var buffer = new byte[65536];
                        int read;
                        while ((read = await src.ReadAsync(buffer, token)) != 0)
                        {
                            if (dst.Position + read > end - start + 1) throw new InvalidDataException("分段超过预期长度。");
                            await dst.WriteAsync(buffer.AsMemory(0, read), token);
                            Interlocked.Add(ref reported, read); onBytes?.Invoke(read);
                        }
                        if (dst.Length != end - start + 1) throw new EndOfStreamException("分段提前结束。");
                    });
                    string combined = Path.Combine(work, "full");
                    using (var output = File.Create(combined))
                    {
                        for (int i = 0; i < count; ++i)
                        { using var input = File.OpenRead(Path.Combine(work, i.ToString())); await input.CopyToAsync(output, ct); }
                        output.Flush(true);
                    }
                    File.Move(combined, dest, true);
                    return (true, total, "");
                }
                catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or HttpRequestException) { }
            }
            long single = 0;
            await Http.DownloadToFileAsync(url, dest, n =>
            {
                single += n;
                if (single > reported) { onBytes?.Invoke(single - reported); reported = single; }
            }, ct);
            return (true, new FileInfo(dest).Length, count >= 2 ? "已重新核对并使用单流下载" : "单流下载");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return (false, 0, Http.TlsProblem(url, ex) ?? ex.Message); }
        finally
        {
            if (Directory.Exists(work))
            {
                foreach (string file in Directory.EnumerateFiles(work)) File.Delete(file);
                Directory.Delete(work);
            }
        }
    }
}
