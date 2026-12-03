using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using LinxLauncher.Models;

namespace LinxLauncher.Services;

// Launch repair fetches executable files. Bind a publisher URL to the exact artifact being repaired.
internal static class RuntimeSources
{
    internal static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(12), PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = TimeSpan.FromSeconds(40) };

    internal static bool IsSha1(string? digest) => digest is { Length: 40 } && digest.All(Uri.IsHexDigit);

    internal static string? LibraryUrl(GameInstaller.LibraryFile file)
    {
        if (file.Path != file.CoordinatePath || !file.Path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) return null;
        string[] repositories = ["https://libraries.minecraft.net/", "https://maven.neoforged.net/releases/",
            "https://maven.minecraftforge.net/", "https://maven.fabricmc.net/", "https://maven.quiltmc.org/repository/release/"];
        return repositories.Select(repo => repo + file.Path).FirstOrDefault(candidate => candidate == file.Url);
    }

    internal static string? ClientUrl(DownloadInfo? info)
    {
        if (!IsSha1(info?.Sha1)) return null;
        return new[] { "https://piston-data.mojang.com", "https://launcher.mojang.com" }
            .Select(host => $"{host}/v1/objects/{info!.Sha1}/client.jar").FirstOrDefault(u => u == info!.Url);
    }

    internal static async Task<TaskFile> FetchAsync(TaskFile file, string destination, CancellationToken ct)
    {
        if (file.Url == null) throw new IOException("缺少可核实的官方下载源：" + file.RelativePath);
        if (file.Sha1 == null)
        {
            var sha1 = (await Client.GetStringAsync(file.Url + ".sha1", ct)).Trim();
            file = file with { Sha1 = sha1 };
        }
        if (!IsSha1(file.Sha1)) throw new InvalidDataException("官方文件缺少有效 SHA-1：" + file.RelativePath);
        using var permit = await Http.TakeTransferSlotAsync(ct);
        await VerifiedTransfer.FetchAsync(Client, file.Url, destination, file, null, ct);
        return file;
    }

    internal static async Task<string> VanillaProfileAsync(string id, CancellationToken ct)
    {
        var manifest = Json.Parse<VersionManifest>(await Client.GetStringAsync("https://piston-meta.mojang.com/mc/game/version_manifest_v2.json", ct));
        var entry = manifest?.Versions.SingleOrDefault(v => v.Id == id);
        if (entry == null || !IsSha1(entry.Sha1) || !Uri.TryCreate(entry.Url, UriKind.Absolute, out var uri) ||
            uri.GetLeftPart(UriPartial.Authority) != "https://piston-meta.mojang.com" || !uri.AbsolutePath.StartsWith($"/v1/packages/{entry.Sha1}/", StringComparison.Ordinal))
            throw new IOException($"官方清单中找不到可核实的原版 {id}，请恢复同版本配置。");
        var bytes = await Client.GetByteArrayAsync(uri, ct);
        if (!Convert.ToHexString(SHA1.HashData(bytes)).Equals(entry.Sha1, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("原版配置 SHA-1 校验失败：" + id);
        return Encoding.UTF8.GetString(bytes);
    }

    internal static async Task PublishAsync(RootRef root, string relative, Stream input, CancellationToken ct)
    {
        string dest = RootAccess.Child(root, relative);
        string parent = Path.GetDirectoryName(dest)!;
        using var ancestors = RootAccess.Pin(parent, allowMissing: true);
        Directory.CreateDirectory(parent);
        using var held = RootAccess.Pin(parent);
        string temp = Path.Combine(parent, ".launch-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { await input.CopyToAsync(output, ct); output.Flush(true); }
            using (RootAccess.PinWriteTarget(root, relative)) ct.ThrowIfCancellationRequested();
            File.Move(temp, dest, true);
        }
        finally { File.Delete(temp); }
    }
}
