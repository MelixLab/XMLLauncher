using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace LinxLauncher.Services;

internal static class VerifiedTransfer
{
    internal static string Key(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static bool HasDigest(TaskFile file) => file.Sha512 != null || file.Sha256 != null || file.Sha1 != null;

    internal static async Task<bool> MatchesAsync(string path, TaskFile file, CancellationToken ct)
    {
        if (!File.Exists(path)) return false;
        await using var stream = File.OpenRead(path);
        if (file.Size is long size && stream.Length != size) return false;
        foreach (var (algorithm, expected) in new[] { (HashAlgorithmName.SHA512, file.Sha512),
            (HashAlgorithmName.SHA256, file.Sha256), (HashAlgorithmName.SHA1, file.Sha1) })
        {
            if (expected == null) continue;
            stream.Position = 0;
            byte[] actual = await CryptographicOperations.HashDataAsync(algorithm, stream, ct).ConfigureAwait(false);
            if (!Convert.ToHexString(actual).Equals(expected, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    // Resume metadata contains only fingerprints of URLs. A signed URL never leaks into the sidecar.
    internal static async Task FetchAsync(HttpClient client, string url, string dest, TaskFile file,
        Action<long>? bytes, CancellationToken ct, Action<string>? sourceChanged = null)
    {
        string parent = Path.GetDirectoryName(Path.GetFullPath(dest))!;
        Directory.CreateDirectory(parent);
        string prefix = Path.Combine(parent, ".xml-transfer-" + Key(Path.GetFileName(dest).ToUpperInvariant()));
        string part = prefix + ".part", stamp = prefix + ".range";
        using var owner = new FileStream(prefix + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        var identity = Key(string.Join("\n", url, file.Size, file.Sha512, file.Sha256, file.Sha1));
        var saved = File.Exists(stamp) ? await File.ReadAllLinesAsync(stamp, ct).ConfigureAwait(false) : [];
        long have = File.Exists(part) ? new FileInfo(part).Length : 0;
        bool resume = have > 0 && saved.Length == 4 && saved[0] == identity &&
            EntityTagHeaderValue.TryParse(saved[2], out var etag) && !etag.IsWeak && etag.Tag != "*";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.AcceptEncoding.ParseAdd("identity");
        if (resume)
        {
            request.Headers.Range = new RangeHeaderValue(have, null);
            request.Headers.IfRange = new RangeConditionHeaderValue(EntityTagHeaderValue.Parse(saved[2]));
        }
        using var resp = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        sourceChanged?.Invoke((resp.RequestMessage?.RequestUri ?? new Uri(url)).Host);
        var headers = resp.Content.Headers;
        var range = headers.ContentRange;
        string source = Key(resp.RequestMessage?.RequestUri?.AbsoluteUri ?? url);
        if (headers.ContentEncoding.Any(e => !e.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("服务器返回了不同的字节编码。");
        if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            File.Delete(stamp);
            if (!resume || saved[1] != source || range?.Unit != "bytes" || range.HasRange || range.Length != have ||
                !HasDigest(file) || !await MatchesAsync(part, file, ct).ConfigureAwait(false))
                throw new InvalidDataException("服务器拒绝续传，已有片段需要重新下载。");
        }
        else
        {
            resp.EnsureSuccessStatusCode();
            bool append = resp.StatusCode == HttpStatusCode.PartialContent;
            long? total = append ? range?.Length : headers.ContentLength;
            if (append && (!resume || saved[1] != source || range?.Unit != "bytes" || range.From != have ||
                !total.HasValue || total <= have || range.To != total - 1 ||
                (saved[3].Length > 0 && saved[3] != total.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)) ||
                (headers.ContentLength is long length && length != total - have) ||
                (resp.Headers.ETag != null && resp.Headers.ETag.ToString() != saved[2])))
            {
                File.Delete(stamp);
                throw new InvalidDataException("服务器返回的分段范围或文件标识不符。");
            }
            if ((!append && resp.StatusCode != HttpStatusCode.OK) || (total.HasValue && file.Size.HasValue && total != file.Size))
            {
                File.Delete(stamp);
                throw new InvalidDataException("文件状态或长度与清单不符。");
            }
            if (!append) File.Delete(stamp);
            await using (var output = new FileStream(part, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
            {
                if (!append && resp.Headers.ETag is { IsWeak: false } tag && tag.Tag != "*")
                {
                    output.Flush(true);
                    await File.WriteAllLinesAsync(stamp, [identity, source, tag.ToString(), total?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ""], ct).ConfigureAwait(false);
                }
                await using var input = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                byte[] buffer = new byte[65536];
                long? limit = file.Size ?? total;
                // ResponseHeadersRead ends HttpClient.Timeout at the headers. Bound each network read,
                // allowing large, steadily progressing files to take longer than one timeout interval.
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                while (true)
                {
                    idle.CancelAfter(client.Timeout);
                    int read = await input.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                    idle.CancelAfter(Timeout.InfiniteTimeSpan);
                    if (read == 0) break;
                    if (limit.HasValue && output.Position > limit.Value - read)
                    {
                        File.Delete(stamp);
                        throw new InvalidDataException("文件超过清单长度。");
                    }
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    bytes?.Invoke(read);
                }
                output.Flush(true);
                if (limit.HasValue && output.Length != limit.Value) throw new EndOfStreamException("传输提前结束。");
            }
            if (!await MatchesAsync(part, file, ct).ConfigureAwait(false))
            {
                File.Delete(stamp);
                throw new InvalidDataException("文件摘要与清单不符。");
            }
        }
        File.Move(part, dest, true);
        File.Delete(stamp);
    }
}
