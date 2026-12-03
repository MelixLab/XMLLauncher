using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LinxLauncher.Models;

namespace LinxLauncher.Services;

public sealed class LaunchOptions
{
    public string PlayerName { get; set; } = "Steve";
    public string Uuid { get; set; } = "";
    public string AccessToken { get; set; } = "0";
    public int MemoryMb { get; set; } = 4096;
    public string? JavaHome { get; set; }
    public string? ExtraJvmArgs { get; set; }
    public string? ExtraGameArgs { get; set; }
    public int WindowWidth { get; set; } = 925;
    public int WindowHeight { get; set; } = 520;
    public string UserType { get; set; } = "legacy";
    public string ClientId { get; set; } = "";
    public string Xuid { get; set; } = "";
    public bool Fullscreen { get; set; }
}

/// <summary>启动过程中的一个阶段。Step 对应 LaunchJob.Captions 的下标（0–4）。</summary>
public readonly record struct LaunchProgress(int Step, string Detail);

// This payload is only serialized into the private inherited recorder pipe.
internal sealed class JavaLaunchPlan
{
    public required Guid SessionId { get; init; }
    public required string BaseVersionId { get; init; }
    public required JavaRequirement Requirement { get; init; }
    public required string JavaHome { get; init; }
    public required string MainClass { get; init; }
    public required List<string> JvmArguments { get; init; }
    public required List<string> GameArguments { get; init; }
    public required string Secret { get; init; }
    public bool QuickTargetSupported { get; init; }
    public bool EntryLogSupported { get; init; }
}

public sealed class LaunchService
{
    internal JavaLaunchPlan Prepare(InstanceTarget target, Guid sessionId, LaunchDestination? destination,
        ResolvedVersion resolved, JavaRequirement requirement, JavaInfo java, LaunchOptions opt, CancellationToken ct, IProgress<LaunchProgress>? progress = null)
    {
        ct.ThrowIfCancellationRequested();
        var versionId = target.VersionId;
        void Step(int index, string detail) => progress?.Report(new LaunchProgress(index, detail));

        Step(1, $"读取版本 {versionId} 的信息…");

        var detail = resolved.Detail;

        Step(1, $"检查 {resolved.BaseId}.jar 与版本文件…");

        var clientJar = resolved.ClientJarPath;

        Step(2, $"使用 Java {java.Major} · {java.Home}");

        var gameDir = RootAccess.Child(target.GameRoot, "");
        var assetsDir = RootAccess.Child(target.LibraryRoot, "assets");
        var libraryDir = RootAccess.Child(target.LibraryRoot, "libraries");
        var nativesDir = RootAccess.Child(target.VersionRoot, "natives");
        var versionJson = RootAccess.Child(target.VersionRoot, versionId + ".json");
        var assetsIndexName = detail.AssetIndex?.Id ?? detail.Assets ?? "legacy";
        if (destination?.Kind == LaunchDestinationKind.World)
        {
            var folder = RootAccess.Segment(destination.Value);
            if (!File.Exists(RootAccess.Child(target.GameRoot, Path.Combine("saves", folder, "level.dat"))))
                throw new IOException("所选世界已移动或不可用。");
        }
        var quickPath = SessionHistory.QuickPath(sessionId);
        var features = new HashSet<string>(StringComparer.Ordinal) { "has_quick_plays_support" };
        if (!opt.Fullscreen && opt.WindowWidth > 0 && opt.WindowHeight > 0) features.Add("has_custom_resolution");
        if (destination != null) features.Add(destination.Kind == LaunchDestinationKind.World
            ? "is_quick_play_singleplayer" : "is_quick_play_multiplayer");

        // ---- classpath ----
        Step(3, "整理依赖库，准备启动进程…");
        // Resolve explicit module paths before expanding the manifest's classpath placeholder.
        string classpath = "${classpath}";

        // ---- 参数替换表 ----
        var uuid = string.IsNullOrEmpty(opt.Uuid) ? OfflineUuid(opt.PlayerName) : opt.Uuid;

        string Subst(string s) => s
            .Replace("${auth_player_name}", opt.PlayerName)
            .Replace("${auth_uuid}", uuid)
            .Replace("${auth_access_token}", opt.AccessToken)
            .Replace("${auth_session}", opt.AccessToken)
            .Replace("${clientid}", opt.ClientId)
            .Replace("${resolution_width}", opt.WindowWidth.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Replace("${resolution_height}", opt.WindowHeight.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Replace("${quickPlayPath}", quickPath)
            .Replace("${quickPlaySingleplayer}", destination?.Value ?? "")
            .Replace("${quickPlayMultiplayer}", destination?.Value ?? "")
            .Replace("${auth_xuid}", opt.Xuid)
            .Replace("${user_type}", opt.UserType)
            .Replace("${user_properties}", "{}")
            .Replace("${version_name}", versionId)
            .Replace("${version_type}", string.IsNullOrEmpty(detail.Type) ? "release" : detail.Type)
            .Replace("${game_directory}", gameDir)
            .Replace("${game_assets}", Path.Combine(assetsDir, "virtual"))
            .Replace("${assets_root}", assetsDir)
            .Replace("${assets_index_name}", assetsIndexName)
            .Replace("${natives_directory}", nativesDir)
            .Replace("${launcher_name}", "XMLLauncher")
            .Replace("${launcher_version}", RemoteService.DisplayVersion)
            .Replace("${classpath}", classpath)
            .Replace("${classpath_separator}", ";")
            .Replace("${library_directory}", libraryDir)
            .Replace("${primary_jar}", clientJar)
            .Replace("${version_json}", versionJson);

        // ---- JVM 参数 ----
        var jvm = new List<string>();
        int mem = Math.Clamp(opt.MemoryMb, 512, 65536);
        jvm.Add($"-Xmx{mem}M");
        jvm.Add($"-Xms{Math.Max(512, mem / 4)}M");
        jvm.Add("-XX:+UseG1GC");
        jvm.Add("-XX:+ParallelRefProcEnabled");
        jvm.Add("-XX:MaxGCPauseMillis=200");
        jvm.Add("-XX:+UnlockExperimentalVMOptions");
        jvm.Add("-XX:G1NewSizePercent=20");
        jvm.Add("-XX:G1MaxNewSizePercent=40");

        IEnumerable<string> ManifestArgs(List<JsonElement>? elements)
        {
            foreach (var el in elements ?? [])
            {
                if (el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 } value) yield return value;
                else if (el.ValueKind == JsonValueKind.Object && RulesPass(el, features, java.Arch) && el.TryGetProperty("value", out var values))
                    foreach (var item in ReadStringOrArray(values)) yield return item;
            }
        }
        if (detail.Arguments?.Jvm is { Count: > 0 } manifestJvm)
            jvm.AddRange(ManifestArgs(manifestJvm).Select(Subst));
        else
        {
            jvm.Add($"-Djava.library.path={nativesDir}");
            jvm.Add("-Dminecraft.launcher.brand=XMLLauncher");
            jvm.Add($"-Dminecraft.launcher.version={RemoteService.DisplayVersion}");
            jvm.Add("-cp");
            jvm.Add(classpath);
        }

        var extraJvm = string.IsNullOrWhiteSpace(opt.ExtraJvmArgs) ? [] : SplitArgs(opt.ExtraJvmArgs);
        var dependencies = new LaunchDependencies(target, resolved, java, features, [.. jvm, .. extraJvm]);
        classpath = string.Join(";", dependencies.Classpath.Append(clientJar));
        for (int i = 0; i < jvm.Count; i++) jvm[i] = jvm[i].Replace("${classpath}", classpath);
        dependencies.IncludeJvmPaths(jvm);
        jvm.AddRange(extraJvm);
        if (!jvm.Any(a => a.StartsWith("-Djava.library.path=", StringComparison.Ordinal))) jvm.Add($"-Djava.library.path={nativesDir}");

        // The player's JVM options may supply their own classpath. Make the bridge available on the effective one.
        string bridge = Path.Combine(AppContext.BaseDirectory, "Assets", "Launch");
        int classpathFlag = jvm.FindLastIndex(arg => arg is "-cp" or "-classpath" or "--class-path" || arg.StartsWith("--class-path=", StringComparison.Ordinal));
        if (classpathFlag < 0) jvm.AddRange(["-cp", bridge + ";" + classpath]);
        else if (jvm[classpathFlag].StartsWith("--class-path=", StringComparison.Ordinal))
            jvm[classpathFlag] = "--class-path=" + bridge + ";" + jvm[classpathFlag]["--class-path=".Length..];
        else if (classpathFlag + 1 < jvm.Count) jvm[classpathFlag + 1] = bridge + ";" + jvm[classpathFlag + 1];
        else throw new IOException("JVM 参数缺少类路径值。");

        // ---- 游戏参数 ----
        // Identify the publisher build from manifest literals before substituting account or session values.
        var declaredGame = string.IsNullOrWhiteSpace(detail.MinecraftArguments) ? new List<string>() : SplitArgs(detail.MinecraftArguments);
        declaredGame.AddRange(ManifestArgs(detail.Arguments?.Game));
        var loader = ForgeRuntime.Identify(detail, declaredGame);
        var game = declaredGame.Select(Subst).ToList();
        if (game.Count == 0 && detail.Arguments?.Game is not { Count: > 0 })
        {
            game.AddRange(new[] { "--username", opt.PlayerName, "--version", versionId, "--gameDir", gameDir,
                "--assetsDir", assetsDir, "--assetIndex", assetsIndexName, "--uuid", uuid,
                "--accessToken", opt.AccessToken, "--userType", opt.UserType, "--versionType", "release" });
        }


        string[] managed = ["--quickPlayPath", "--quickPlaySingleplayer", "--quickPlayMultiplayer", "--gameDir",
            "--width", "--height", "--accessToken", "--username", "--uuid", "--userType", "--clientId", "--xuid"];
        for (int i = 0; i < game.Count; i++)
        {
            int separator = game[i].IndexOf('=');
            if (separator <= 0 || !managed.Contains(game[i][..separator])) continue;
            var value = game[i][(separator + 1)..];
            game[i] = game[i][..separator];
            game.Insert(++i, value);
        }
        foreach (var key in managed)
        {
            int first = game.IndexOf(key);
            if (first < 0) continue;
            if (first + 1 >= game.Count) throw new IOException($"版本参数 {key} 缺少值。");
            int duplicate;
            while ((duplicate = game.IndexOf(key, first + 2)) >= 0)
            {
                if (duplicate + 1 >= game.Count || game[duplicate + 1] != game[first + 1]) throw new IOException($"版本继承中有冲突的 {key} 参数。");
                game.RemoveRange(duplicate, 2);
            }
            var value = game[first + 1];
            if (key == "--gameDir" && !InstanceCatalog.SamePath(value, gameDir) ||
                key == "--quickPlayPath" && value != quickPath ||
                key == "--quickPlaySingleplayer" && (destination?.Kind != LaunchDestinationKind.World || value != destination.Value) ||
                key == "--quickPlayMultiplayer" && (destination is not { Kind: LaunchDestinationKind.Server or LaunchDestinationKind.Room } || value != destination.Value) ||
                key == "--username" && value != opt.PlayerName || key == "--uuid" && value != uuid ||
                key == "--accessToken" && value != opt.AccessToken || key == "--userType" && value != opt.UserType)
                throw new IOException($"版本参数 {key} 与本次目标不一致。");
        }
        if (opt.Fullscreen && !game.Contains("--fullscreen")) game.Add("--fullscreen");
        if (features.Contains("has_custom_resolution") && (!string.IsNullOrWhiteSpace(detail.MinecraftArguments) || detail.Arguments?.Game is not { Count: > 0 }))
        {
            if (!game.Contains("--width")) game.AddRange(["--width", Subst("${resolution_width}")]);
            if (!game.Contains("--height")) game.AddRange(["--height", Subst("${resolution_height}")]);
        }
        if (!string.IsNullOrWhiteSpace(opt.ExtraGameArgs))
        {
            var extra = SplitArgs(opt.ExtraGameArgs);
            foreach (var argument in extra)
            {
                string key = argument.Split('=', 2)[0];
                if (key.StartsWith("--quickPlay", StringComparison.OrdinalIgnoreCase) ||
                    managed.Contains(key) || key is "--fullscreen" or "--server" or "--port")
                    throw new IOException($"额外游戏参数 {key} 与本次启动配置冲突。");
            }
            game.AddRange(extra);
        }
        if (opt.AccessToken.Length > 1 && jvm.Any(a => a.Contains(opt.AccessToken, StringComparison.Ordinal)))
            throw new IOException("版本配置在 JVM 参数中引用了游戏凭据。");
        dependencies.EnsureAsync(loader, text => Step(3, text), ct).GetAwaiter().GetResult();
        if (java.Major >= 17 && LaunchDependencies.UsesEarlyDisplay(jvm, libraryDir))
            AddEarlyPresent(jvm, bridge);
        return new JavaLaunchPlan
        {
            SessionId = sessionId, BaseVersionId = resolved.BaseId, Requirement = requirement, JavaHome = java.Home,
            MainClass = detail.MainClass ?? "net.minecraft.client.main.Main", JvmArguments = jvm,
            GameArguments = game, Secret = opt.AccessToken,
            QuickTargetSupported = destination != null && HasPair(game,
                destination.Kind == LaunchDestinationKind.World ? "--quickPlaySingleplayer" : "--quickPlayMultiplayer", destination.Value),
            EntryLogSupported = HasPair(game, "--quickPlayPath", quickPath)
        };
    }

    private static void AddEarlyPresent(List<string> jvm, string bridge)
    {
        string agent = Path.Combine(bridge, "early-present.jar");
        string argument = "-javaagent:" + agent;
        if (agent.Contains('=') || jvm.Contains(argument, StringComparer.OrdinalIgnoreCase)) return;
        try
        {
            using var stream = File.OpenRead(agent);
            if (Convert.ToHexString(SHA256.HashData(stream)) == "6BD5AB38153EF0FD4B024A72F8902E279E21732C062EA9521CCBB38ACCD1B57D")
                jvm.Add(argument);
            else
                Log.Warn("早期加载画面适配器校验失败，继续使用加载器自带的呈现方式。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"早期加载画面适配器不可用，继续使用加载器自带的呈现方式。{ex.Message}");
        }
    }

    private static bool HasPair(List<string> args, string key, string value) =>
        args.Zip(args.Skip(1)).Any(pair => pair.First == key && pair.Second == value);

    public static string OfflineUuid(string name)
    {
        // 离线模式 UUID：和原版一致的 name-based 生成方式
        using var md5 = System.Security.Cryptography.MD5.Create();
        var hash = md5.ComputeHash(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        hash[6] = (byte)((hash[6] & 0x0f) | 0x30);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        return new Guid(hash, bigEndian: true).ToString("N");
    }

    private static bool RulesPass(JsonElement obj, HashSet<string> features, string arch)
    {
        if (!obj.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array)
            return true;

        bool allowed = false;
        foreach (var r in rules.EnumerateArray())
        {
            if (r.TryGetProperty("os", out var os) && os.ValueKind == JsonValueKind.Object)
            {
                if (!PlatformMatches(os.TryGetProperty("name", out var name) ? name.GetString() : null,
                    os.TryGetProperty("arch", out var architecture) ? architecture.GetString() : null,
                    os.TryGetProperty("version", out var version) ? version.GetString() : null, arch)) continue;
            }

            if (r.TryGetProperty("features", out var requested) && requested.EnumerateObject().Any(
                f => f.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || features.Contains(f.Name) != f.Value.GetBoolean())) continue;

            var action = r.TryGetProperty("action", out var a) ? a.GetString() : "allow";
            allowed = string.Equals(action, "allow", StringComparison.OrdinalIgnoreCase);
        }
        return allowed;
    }

    internal static bool PlatformMatches(string? name, string? arch, string? version, string runtimeArch) =>
        (string.IsNullOrEmpty(name) || name.Equals("windows", StringComparison.OrdinalIgnoreCase)) &&
        (string.IsNullOrEmpty(arch) || NormalizeArch(arch) == NormalizeArch(runtimeArch)) &&
        (string.IsNullOrEmpty(version) || Regex.IsMatch(Environment.OSVersion.Version.ToString(), version,
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)));

    private static string NormalizeArch(string value) => value.ToLowerInvariant() switch
    {
        "amd64" or "x86_64" => "x64", "i386" or "i686" => "x86", "aarch64" => "arm64", _ => value.ToLowerInvariant()
    };

    private static IEnumerable<string> ReadStringOrArray(JsonElement v)
    {
        if (v.ValueKind == JsonValueKind.String)
        {
            var s = v.GetString();
            if (!string.IsNullOrEmpty(s)) yield return s;
        }
        else if (v.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in v.EnumerateArray())
            {
                var s = e.GetString();
                if (!string.IsNullOrEmpty(s)) yield return s;
            }
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);

    public static List<string> SplitArgs(string line)
    {
        var argv = CommandLineToArgvW("java " + line, out int count);
        if (argv == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
        try
        {
            var args = new List<string>(count - 1);
            for (int i = 1; i < count; i++) args.Add(Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size))!);
            return args;
        }
        finally { LocalFree(argv); }
    }
}
