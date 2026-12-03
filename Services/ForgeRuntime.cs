using System.IO.Compression;
using System.Text.Json;
using LinxLauncher.Models;

namespace LinxLauncher.Services;

internal sealed record ForgeRuntime(LoaderKind Kind, string Game, string Version, string? NeoForm, string? Mcp)
{
    internal static ForgeRuntime? Identify(VersionDetail detail, List<string> args)
    {
        string? Value(string key)
        {
            int index = args.IndexOf(key);
            return index >= 0 && index + 1 < args.Count ? args[index + 1] : null;
        }
        string? game = Value("--fml.mcVersion"), neo = Value("--fml.neoForgeVersion");
        if (neo != null && game != null) return new(LoaderKind.NeoForge, game, neo, Value("--fml.neoFormVersion"), null);
        var forge = Value("--fml.forgeVersion");
        if (forge != null && game != null) return new(LoaderKind.Forge, game, forge, null, Value("--fml.mcpVersion"));
        var coordinate = detail.Libraries?.Select(l => l.Name.Split('@')[0].Split(':')).FirstOrDefault(p =>
            p.Length >= 3 && p[0] == "net.minecraftforge" && p[1] == "forge");
        var pair = coordinate?[2].Split('-', 2);
        return pair is { Length: 2 } ? new(LoaderKind.Forge, pair[0], pair[1], null, null) : null;
    }

    internal IEnumerable<string> ImplicitLibraries()
    {
        // FML's production client locators load these after BootstrapLauncher has started.
        if (Kind == LoaderKind.NeoForge && NeoForm != null)
        {
            yield return GameInstaller.MavenToPath($"net.minecraft:client:{Game}-{NeoForm}:srg");
            yield return GameInstaller.MavenToPath($"net.minecraft:client:{Game}-{NeoForm}:extra");
            yield return GameInstaller.MavenToPath($"net.neoforged:neoforge:{Version}:client");
            yield return GameInstaller.MavenToPath($"net.neoforged:neoforge:{Version}:universal");
        }
        if (Kind == LoaderKind.Forge && Mcp != null && System.Version.TryParse(Game, out var mc) && mc >= new System.Version(1, 17))
        {
            yield return GameInstaller.MavenToPath($"net.minecraft:client:{Game}-{Mcp}:extra");
            yield return GameInstaller.MavenToPath($"net.minecraftforge:forge:{Game}-{Version}:client");
            yield return GameInstaller.MavenToPath($"net.minecraftforge:forge:{Game}-{Version}:universal");
        }
    }

    internal async Task<LoaderService.ForgeOutput> RestoreAsync(string stage, string clientJar, JavaInfo java, CancellationToken ct)
    {
        if (new[] { Game, Version }.Any(v => v.Length == 0 || v.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))))
            throw new InvalidDataException("加载器版本号无效。");
        string coordinate = Kind == LoaderKind.NeoForge ? $"net.neoforged:neoforge:{Version}:installer" : $"net.minecraftforge:forge:{Game}-{Version}:installer";
        string repo = Kind == LoaderKind.NeoForge ? "https://maven.neoforged.net/releases/" : "https://maven.minecraftforge.net/";
        string installer = Path.Combine(stage, "installer.jar");
        var receipt = await RuntimeSources.FetchAsync(new("installer", coordinate, repo + GameInstaller.MavenToPath(coordinate), null), installer, ct);
        using var held = File.OpenRead(installer);
        if (!await VerifiedTransfer.MatchesAsync(installer, receipt, ct)) throw new IOException("官方安装器 SHA-1 校验失败。");
        using (var zip = ZipFile.OpenRead(installer))
        {
            using var stream = (zip.GetEntry("install_profile.json") ?? throw new IOException("官方安装器缺少处理器清单。")).Open();
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.TryGetProperty("minecraft", out var baseId) && baseId.GetString() != Game)
                throw new IOException("安装器的基础版本与启动目标不一致。");
        }
        string profile = Path.Combine(stage, "vanilla.json");
        string text = await RuntimeSources.VanillaProfileAsync(Game, ct);
        var entry = Json.Parse<VersionDetail>(text)?.Downloads?.GetValueOrDefault("client");
        var client = new TaskFile("client", Game + ".jar", RuntimeSources.ClientUrl(entry), entry?.Size, entry?.Sha1);
        if (client.Url == null) throw new IOException("官方原版配置缺少可信客户端。");
        if (!await VerifiedTransfer.MatchesAsync(clientJar, client, ct))
        {
            clientJar = Path.Combine(stage, "vanilla.jar");
            await RuntimeSources.FetchAsync(client, clientJar, ct);
        }
        await File.WriteAllTextAsync(profile, text, ct);
        return await LoaderService.PrepareForgeAsync(stage, Kind, Game, Version, null, profile, clientJar, ct, repairRuntime: java);
    }
}
