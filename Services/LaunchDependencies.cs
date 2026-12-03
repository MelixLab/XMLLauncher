using System.IO.Compression;
using System.Security.Cryptography;
using LinxLauncher.Models;

namespace LinxLauncher.Services;

internal sealed class LaunchDependencies
{
    private readonly InstanceTarget _target;
    private readonly ResolvedVersion _resolved;
    private readonly JavaInfo _java;
    private readonly Dictionary<string, TaskFile> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<GameInstaller.LibraryFile> _nativeBundles = [];
    private readonly List<string> _classpath = [];
    private readonly List<string> _modules = [];
    private readonly Dictionary<string, string> _preferredPaths = new(StringComparer.Ordinal);
    internal IReadOnlyList<string> Classpath => _classpath;
    private string Local(string relative) => RootAccess.Child(_target.LibraryRoot, relative);

    internal LaunchDependencies(InstanceTarget target, ResolvedVersion resolved, JavaInfo java, HashSet<string> features, List<string> jvm)
    {
        _target = target;
        _resolved = resolved;
        _java = java;
        var client = resolved.Detail.Downloads?.GetValueOrDefault("client");
        Add($"versions/{RootAccess.Segment(resolved.BaseId)}/{resolved.BaseId}.jar", client, RuntimeSources.ClientUrl(client));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in SelectLibraries(features, jvm))
        {
            string rel = "libraries/" + file.Path;
            Add(rel, file.Info, RuntimeSources.LibraryUrl(file));
            if (file.Classpath && seen.Add(rel))
            {
                _classpath.Add(Local(rel));
                if (MavenFamily(file.CoordinatePath) is { } family) _preferredPaths[family] = file.Path;
            }
            if (file.Native && !file.Classpath) _nativeBundles.Add(file);
        }
    }

    // Both Maven coordinates (including @jar) and -p entries are already represented as repository paths.
    // Keep the group/artifact prefix and the entire classifier/extension suffix, dropping only the version.
    private static string? MavenFamily(string path)
    {
        var parts = path.Split('/');
        if (parts.Length < 4) return null;
        string prefix = parts[^3] + "-" + parts[^2];
        string name = parts[^1];
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || name.Length <= prefix.Length || name[prefix.Length] is not ('.' or '-')) return null;
        return string.Join('/', parts[..^2]) + "/" + name[prefix.Length..];
    }

    private IEnumerable<GameInstaller.LibraryFile> SelectLibraries(HashSet<string> features, List<string> jvm)
    {
        string libraries = Local("libraries");
        var pins = new Dictionary<string, string>(StringComparer.Ordinal);
        // Java uses the last module-path option. A pin may exist even if that version was omitted from libraries.
        string? modulePath = JvmPaths(jvm).LastOrDefault(option => option.Modules).Value;
        foreach (string entry in modulePath?.Split(Path.PathSeparator) ?? [])
        {
            if (!Path.IsPathFullyQualified(entry)) continue;
            string path = Path.GetRelativePath(libraries, entry).Replace('\\', '/');
            if (path.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(path) || MavenFamily(path) is not { } key) continue;
            if (pins.TryGetValue(key, out var previous) && !previous.Equals(path, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"模块路径为同一 Maven 库指定了两个版本：{previous}、{path}");
            pins[key] = path;
            _preferredPaths[key] = path;
        }

        // Resolve after OS, architecture and feature rules. Children override parents, and a flattened
        // installer profile appends the loader's declarations after the base game's declarations.
        var layers = _resolved.LibraryLayers ?? [_resolved.Detail];
        var candidates = layers.SelectMany((layer, depth) => GameInstaller.LibraryFiles(layer, _java.Arch, features)
            .Select(file => (File: file, Depth: depth, Key: MavenFamily(file.CoordinatePath) ?? file.Path))).ToList();
        var winners = new Dictionary<string, (int Depth, string Path)>(StringComparer.Ordinal);
        foreach (var (file, depth, key) in candidates)
        {
            if (pins.TryGetValue(key, out var pin) && !pin.Equals(file.Path, StringComparison.OrdinalIgnoreCase)) continue;
            if (!winners.TryGetValue(key, out var winner) || winner.Depth == depth) winners[key] = (depth, file.Path);
        }
        foreach (var (file, depth, key) in candidates)
        {
            if (winners.TryGetValue(key, out var winner))
            {
                if (winner.Depth == depth && winner.Path.Equals(file.Path, StringComparison.OrdinalIgnoreCase)) yield return file;
            }
            else if (file.Classpath && pins.TryGetValue(key, out var pin))
            {
                // No manifest supplies metadata for the pinned version. Never use the superseded digest or URL.
                yield return new(pin, pin, null, null, true, false, null);
            }
        }
    }

    private void Add(string relative, DownloadInfo? info = null, string? url = null)
    {
        RootAccess.ValidateSegments(relative);
        if (info?.Sha1 != null && !RuntimeSources.IsSha1(info.Sha1)) throw new IOException("依赖的 SHA-1 格式无效：" + relative);
        var file = new TaskFile(relative, relative, url, info?.Size > 0 ? info.Size : null, info?.Sha1);
        if (_files.TryGetValue(relative, out var old))
        {
            if (old.Sha1 != null && file.Sha1 != null && !old.Sha1.Equals(file.Sha1, StringComparison.OrdinalIgnoreCase) ||
                old.Size.HasValue && file.Size.HasValue && old.Size != file.Size) throw new IOException("继承清单中依赖的摘要或大小冲突：" + relative);
            file = old with { Sha1 = old.Sha1 ?? file.Sha1, Url = old.Url ?? file.Url, Size = old.Size ?? file.Size };
        }
        _files[relative] = file;
    }

    private static IEnumerable<(bool Modules, int Index, string Prefix, string Value)> JvmPaths(List<string> jvm)
    {
        for (int i = 0; i < jvm.Count; i++)
        {
            var option = jvm[i].Split('=', 2);
            bool modules = option[0] is "-p" or "--module-path";
            if (!modules && option[0] is not ("-cp" or "-classpath" or "--class-path")) continue;
            string value = option.Length == 2 ? option[1] : ++i < jvm.Count ? jvm[i] : throw new IOException("JVM 路径参数缺少值。");
            yield return (modules, i, option.Length == 2 ? option[0] + "=" : "", value);
        }
    }

    internal static bool UsesEarlyDisplay(List<string> jvm, string libraries)
    {
        // The JVM uses the last classpath and the last module path independently.
        var effective = JvmPaths(jvm).GroupBy(option => option.Modules).Select(group => group.Last().Value);
        foreach (var path in effective.SelectMany(value => value.Split(Path.PathSeparator)))
        {
            if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = Path.GetRelativePath(libraries, path).Split(Path.DirectorySeparatorChar);
            if (parts is not (["net", "minecraftforge", "fmlearlydisplay", _, _] or
                ["net", "neoforged", "fancymodloader", "earlydisplay", _, _])) continue;
            if (parts[^1] == $"{parts[^3]}-{parts[^2]}.jar") return true;
        }
        return false;
    }

    internal void IncludeJvmPaths(List<string> jvm)
    {
        string libraries = Local("libraries");
        foreach (var (modules, index, prefix, value) in JvmPaths(jvm))
        {
            var paths = value.Split(Path.PathSeparator);
            for (int i = 0; i < paths.Length; i++)
            {
                string path = paths[i];
                if (path.Equals(_resolved.ClientJarPath, StringComparison.OrdinalIgnoreCase)) continue;
                if (!Path.IsPathFullyQualified(path) || !Path.GetFullPath(path).StartsWith(libraries + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("版本清单中的 JVM 路径超出实例的 libraries 目录。");
                string libraryPath = Path.GetRelativePath(libraries, path).Replace('\\', '/');
                if (!modules && MavenFamily(libraryPath) is { } family && _preferredPaths.TryGetValue(family, out var preferred) &&
                    !preferred.Equals(libraryPath, StringComparison.OrdinalIgnoreCase))
                {
                    libraryPath = preferred;
                    paths[i] = Local("libraries/" + preferred);
                }
                string relative = "libraries/" + libraryPath;
                if (!modules && relative.EndsWith("/*", StringComparison.Ordinal))
                {
                    string directory = Local(relative[..^2]);
                    if (!Directory.Exists(directory) || !Directory.EnumerateFiles(directory, "*.jar").Any())
                        throw new IOException("类路径目录中缺少 JAR：" + directory);
                    continue;
                }
                if (modules) _modules.Add(Local(relative));
                if (!_files.ContainsKey(relative) && !Directory.Exists(Local(relative))) Add(relative);
            }
            if (!modules) jvm[index] = prefix + string.Join(Path.PathSeparator, paths.Distinct(StringComparer.OrdinalIgnoreCase));
        }
    }

    private static async Task<bool> ValidAsync(string path, TaskFile file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(path)) return false;
        using var pin = RootAccess.Pin(path);
        if (new FileInfo(path).Length == 0 || !await VerifiedTransfer.MatchesAsync(path, file, ct)) return false;
        if (file.Sha1 != null || !path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            using var zip = ZipFile.OpenRead(path);
            if (file.RelativePath.StartsWith("libraries/net/minecraft/client/", StringComparison.Ordinal))
            {
                if (path.EndsWith("-srg.jar", StringComparison.Ordinal)) return zip.GetEntry("net/minecraft/client/main/Main.class") != null;
                if (path.EndsWith("-extra.jar", StringComparison.Ordinal)) return zip.Entries.Any(e => e.FullName.StartsWith("assets/minecraft/", StringComparison.Ordinal));
            }
            if (file.RelativePath.StartsWith("libraries/net/neoforged/neoforge/", StringComparison.Ordinal))
            {
                if (path.EndsWith("-client.jar", StringComparison.Ordinal)) return zip.Entries.Any(e => e.FullName.StartsWith("net/minecraft/", StringComparison.Ordinal) && e.Name.EndsWith(".class", StringComparison.Ordinal));
                if (path.EndsWith("-universal.jar", StringComparison.Ordinal)) return zip.GetEntry("META-INF/neoforge.mods.toml") != null || zip.GetEntry("META-INF/mods.toml") != null;
            }
            return zip.Entries.Count > 0;
        }
        catch (InvalidDataException) { return false; }
    }

    internal async Task EnsureAsync(ForgeRuntime? loader, Action<string> progress, CancellationToken ct)
    {
        foreach (var path in loader?.ImplicitLibraries() ?? [])
        {
            string? url = path.EndsWith("-universal.jar", StringComparison.Ordinal)
                ? (loader!.Kind == LoaderKind.NeoForge ? "https://maven.neoforged.net/releases/" : "https://maven.minecraftforge.net/") + path : null;
            Add("libraries/" + path, url: url);
        }
        var missing = new List<TaskFile>();
        foreach (var file in _files.Values)
            if (!await ValidAsync(Local(file.RelativePath), file, ct)) missing.Add(file);
        string? stage = null;
        string Stage() => stage ??= Directory.CreateDirectory(Path.Combine(Paths.CacheDir, "launch-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            if (missing.Count > 0)
            {
                var claims = missing.Select(f => f.RelativePath.StartsWith("libraries/", StringComparison.Ordinal) ? "libraries" : f.RelativePath)
                    .Distinct().Select(path => new RootClaim(_target.LibraryRoot, path, RootScope.Tree, RootAccessMode.Write)).ToArray();
                using var lease = await RootAccess.AcquireAsync(Guid.NewGuid(), [_target], claims, ct);
                RootRef? generated = null;
                foreach (var file in missing.OrderBy(f => f.Url == null))
                {
                    ct.ThrowIfCancellationRequested();
                    if (await ValidAsync(Local(file.RelativePath), file, ct)) continue;
                    progress("正在修复 " + file.RelativePath);
                    try
                    {
                        string source;
                        if (file.Url != null)
                        {
                            source = Path.Combine(Stage(), VerifiedTransfer.Key(file.RelativePath));
                            await RuntimeSources.FetchAsync(file, source, ct);
                        }
                        else
                        {
                            if (loader == null || !file.RelativePath.StartsWith("libraries/", StringComparison.Ordinal))
                                throw new IOException("清单缺少可核实的官方下载源，请恢复同版本文件或版本配置。");
                            if (generated == null)
                            {
                                progress($"正在运行官方 {loader.Kind} {loader.Version} 安装器，生成所需依赖…");
                                var output = await loader.RestoreAsync(Stage(), _resolved.ClientJarPath, _java, ct);
                                generated = RootAccess.Inspect(output.Root);
                            }
                            source = RootAccess.Child(generated, file.RelativePath);
                            if (!await ValidAsync(source, file, ct)) throw new IOException("官方安装器未生成与清单一致的文件。");
                        }
                        using var input = File.OpenRead(source);
                        await RuntimeSources.PublishAsync(_target.LibraryRoot, file.RelativePath, input, ct);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or HttpRequestException or OperationCanceledException or InvalidDataException)
                    { throw new IOException($"无法修复 {file.RelativePath}。请检查网络和可用空间后重新启动，或从可信的同版本安装恢复此文件。{ex.Message}", ex); }
                }
            }
            if (_resolved.Detail.MainClass == "cpw.mods.bootstraplauncher.BootstrapLauncher")
            {
                const string entry = "cpw/mods/bootstraplauncher/BootstrapLauncher.class";
                bool ProvidesBootstrap(string path)
                {
                    ct.ThrowIfCancellationRequested();
                    if (Directory.Exists(path)) return File.Exists(Path.Combine(path, entry));
                    using var archive = ZipFile.OpenRead(path);
                    return archive.GetEntry(entry) != null;
                }
                if (!_classpath.Concat(_modules).Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(path => Path.GetFileName(path).StartsWith("bootstraplauncher-", StringComparison.OrdinalIgnoreCase)).Any(ProvidesBootstrap))
                    throw new IOException("版本清单的 classpath 和 module-path 均缺少 BootstrapLauncher 主类，请恢复此加载器的版本配置。");
            }
            await EnsureNativesAsync(ct);
            ct.ThrowIfCancellationRequested();
        }
        finally
        {
            if (stage != null)
                try { Directory.Delete(stage, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warn("启动修复暂存待清理：" + stage); }
        }
    }

    private async Task EnsureNativesAsync(CancellationToken ct)
    {
        RootLease? lease = null;
        try
        {
            foreach (var bundle in _nativeBundles)
            {
                using var zip = ZipFile.OpenRead(Local("libraries/" + bundle.Path));
                foreach (var entry in zip.Entries.Where(e => NativeExtractor.Include(e, bundle.Excludes)))
                {
                    ct.ThrowIfCancellationRequested();
                    string rel = "natives/" + RootAccess.Segment(entry.Name);
                    string dest = RootAccess.Child(_target.VersionRoot, rel);
                    using var stream = entry.Open();
                    string digest = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
                    if (await VerifiedTransfer.MatchesAsync(dest, new(rel, rel, null, entry.Length, Sha256: digest), ct)) continue;
                    lease ??= await RootAccess.AcquireAsync(Guid.NewGuid(), [_target], [new(_target.VersionRoot, "natives", RootScope.Tree, RootAccessMode.Write)], ct);
                    using var contents = entry.Open();
                    await RuntimeSources.PublishAsync(_target.VersionRoot, rel, contents, ct);
                }
            }
        }
        finally { lease?.Dispose(); }
    }

}
