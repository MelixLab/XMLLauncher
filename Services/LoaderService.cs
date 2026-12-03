using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LinxLauncher.Models;

namespace LinxLauncher.Services;

/// <summary>
/// 加载器列表接口的 DTO。
/// 注意：必须是 internal/public 的顶层类型 —— 源生成器不给 private 嵌套类型生成元数据，
/// 而 AOT 下没有反射兜底，之前 Quilt 列表就是这样在运行时炸掉的
/// （Deserialization of types without a parameterless constructor…）。
/// </summary>
internal sealed class MetaEntry
{
    public string Version { get; set; } = "";
    public bool Stable { get; set; }
}

internal sealed class ForgeEntry
{
    public string Version { get; set; } = "";
    public string Mcversion { get; set; } = "";
    public long Build { get; set; }
    public List<ForgeFile>? Files { get; set; }
}

internal sealed class ForgeFile
{
    public string? Format { get; set; }
    public string? Category { get; set; }
}

internal sealed class NeoEntry
{
    public string Version { get; set; } = "";
    public string Mcversion { get; set; } = "";
    public string? InstallerPath { get; set; }
    public string? RawVersion { get; set; }
}

public sealed class LoaderService
{
    // ---------- 列表 ----------
    public async Task<List<LoaderVersion>> GetAvailableAsync(LoaderKind kind, string gameVersion, CancellationToken ct)
    {
        var list = new List<LoaderVersion>();

        switch (kind)
        {
            case LoaderKind.Fabric:
            {
                var arr = await Http.GetJsonAsync<List<MetaEntry>>(Endpoints.FabricLoaderList, ct) ?? new();
                foreach (var e in arr)
                    list.Add(new LoaderVersion
                    {
                        Name = e.Version,
                        LoaderKind = "fabric",
                        GameVersion = gameVersion,
                        IsStable = e.Stable
                    });
                break;
            }
            case LoaderKind.Quilt:
            {
                var arr = await Http.GetJsonAsync<List<MetaEntry>>($"{Endpoints.Bmcl}/quilt-meta/v3/versions/loader", ct) ?? new();
                foreach (var e in arr)
                    list.Add(new LoaderVersion
                    {
                        Name = e.Version,
                        LoaderKind = "quilt",
                        GameVersion = gameVersion,
                        IsStable = e.Stable
                    });
                break;
            }
            case LoaderKind.Forge:
            {
                var arr = await Http.GetJsonAsync<List<ForgeEntry>>(Endpoints.ForgeVersionList(gameVersion), ct) ?? new();
                foreach (var e in arr)
                {
                    bool hasInstaller = e.Files?.Any(f => string.Equals(f.Category, "installer", StringComparison.OrdinalIgnoreCase)) ?? true;
                    list.Add(new LoaderVersion
                    {
                        Name = e.Version,
                        LoaderKind = "forge",
                        GameVersion = e.Mcversion.Length > 0 ? e.Mcversion : gameVersion,
                        IsStable = true,
                        InstallerUrl = hasInstaller
                            ? $"{Endpoints.Bmcl}/maven/net/minecraftforge/forge/{gameVersion}-{e.Version}/forge-{gameVersion}-{e.Version}-installer.jar"
                            : null,
                        Description = e.Version.Contains("beta", StringComparison.OrdinalIgnoreCase) ? "测试版" : null
                    });
                }
                break;
            }
            case LoaderKind.NeoForge:
            {
                var arr = await Http.GetJsonAsync<List<NeoEntry>>($"{Endpoints.Bmcl}/neoforge/list/{gameVersion}", ct) ?? new();
                foreach (var e in arr)
                    list.Add(new LoaderVersion
                    {
                        Name = e.Version,
                        LoaderKind = "neoforge",
                        GameVersion = e.Mcversion.Length > 0 ? e.Mcversion : gameVersion,
                        IsStable = !e.Version.Contains("beta", StringComparison.OrdinalIgnoreCase),
                        InstallerUrl = e.InstallerPath is null ? null : Endpoints.Bmcl + e.InstallerPath
                    });
                break;
            }
        }

        // 稳定版在前，版本号倒序
        return list
            .OrderByDescending(v => v.IsStable)
            .ThenByDescending(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // ---------- 安装：Fabric / Quilt（纯文件，无需运行器） ----------
    public async Task<string> InstallFabricLikeAsync(LoaderKind kind, string game, string loader, IProgress<InstallProgress>? p, CancellationToken ct) =>
        (await new GameInstaller().InstallAsync(RootAccess.Inspect(Paths.GameDir), game, kind, loader, null, p, ct)).FinalId;

    public async Task<string> InstallForgeLikeAsync(LoaderKind kind, string game, string loaderVersion, string? installerUrl,
        IProgress<InstallProgress>? p, CancellationToken ct) =>
        (await new GameInstaller().InstallAsync(RootAccess.Inspect(Paths.GameDir), game, kind, loaderVersion, installerUrl, p, ct)).FinalId;

    internal sealed record ForgeOutput(string Root, string Id, string[] Files);

    internal static async Task<ForgeOutput> PrepareForgeAsync(string stage, LoaderKind kind, string game, string loader,
        string? url, string baseProfile, string baseJar, CancellationToken ct, string? preferredHome = null, JavaInfo? repairRuntime = null)
    {
        url ??= kind == LoaderKind.NeoForge
            ? $"https://maven.neoforged.net/releases/net/neoforged/neoforge/{loader}/neoforge-{loader}-installer.jar"
            : $"https://maven.minecraftforge.net/net/minecraftforge/forge/{game}-{loader}/forge-{game}-{loader}-installer.jar";
        string installer = Path.Combine(stage, "installer.jar");
        if (!File.Exists(installer)) await Http.DownloadToFileAsync(url, installer, null, ct);
        var merged = Json.Parse<VersionDetail>(await File.ReadAllTextAsync(baseProfile, ct)) ?? throw new IOException("基础游戏的 Java 要求无法解析。");
        if (merged.Id != game) throw new IOException("基础配置的版本 ID 已改变。");
        string id;
        using (var zip = System.IO.Compression.ZipFile.OpenRead(installer))
        {
            var header = zip.GetEntry("version.json") ?? zip.GetEntry("install_profile.json") ?? throw new IOException("安装器缺少版本声明。");
            using var input = header.Open();
            using var json = System.Text.Json.JsonDocument.Parse(input);
            var node = json.RootElement;
            if (node.TryGetProperty("versionInfo", out var legacy)) node = legacy;
            id = RootAccess.Segment((node.TryGetProperty("id", out var value) ? value.GetString() : node.GetProperty("version").GetString()) ?? "");
            var declared = Json.Parse<VersionDetail>(node.GetRawText());
            if (declared?.InheritsFrom != null && declared.InheritsFrom != game) throw new IOException("安装器声明的基础游戏与选择不符。");
            if (declared?.JavaVersion != null)
            {
                if (merged.JavaVersion is { MajorVersion: > 0 } parent && declared.JavaVersion.MajorVersion != parent.MajorVersion)
                    throw new IOException($"安装器要求 Java {declared.JavaVersion.MajorVersion}，与基础游戏 Java {parent.MajorVersion} 不一致。");
                merged.JavaVersion = declared.JavaVersion;
            }
            merged.Id = id;
            if (id == game) throw new IOException("加载器声明的版本与原版重名。");
        }
        // The independent waiter leaves an exit receipt even if XML closes while Java is running.
        // Only a known failed/abandoned installer attempt gets a fresh sandbox on explicit retry.
        string pointer = Path.Combine(stage, "forge-attempt.txt");
        string? name = File.Exists(pointer) ? RootAccess.Segment(await File.ReadAllTextAsync(pointer, ct)) : null;
        if (name == null || File.Exists(Path.Combine(stage, name, "retry")))
        {
            name = "forge-" + Guid.NewGuid().ToString("N");
            string sandbox = Path.Combine(stage, name);
            var vanilla = Path.Combine(sandbox, "versions", game);
            Directory.CreateDirectory(vanilla);
            File.Copy(baseProfile, Path.Combine(vanilla, game + ".json"));
            File.Copy(baseJar, Path.Combine(vanilla, game + ".jar"));
            await File.WriteAllTextAsync(Path.Combine(sandbox, "launcher_profiles.json"), "{\"profiles\":{}}", ct);
            WriteReceipt(pointer, name);
        }
        string root = Path.Combine(stage, name);
        if (repairRuntime != null) await RunRepairInstallerAsync(installer, root, repairRuntime, ct);
        else await WaitForInstallerAsync(installer, root, JavaService.Requirement(merged, kind.ToString()), preferredHome, ct);
        ValidateForgeOutput(root, id, game);
        var results = new List<string>();
        foreach (var tree in new[] { Path.Combine(root, "libraries"), Path.Combine(root, "versions", id) })
        {
            if (!Directory.Exists(tree)) continue;
            foreach (var path in Directory.EnumerateFiles(tree, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint }))
            { using var pin = RootAccess.Pin(path); results.Add(path); }
        }
        return new(root, id, results.ToArray());
    }
    // A normal launch owns this one-shot attempt. Cancellation must stop its processors before removing staging.
    private static async Task RunRepairInstallerAsync(string installer, string root, JavaInfo java, CancellationToken ct)
    {
        var tmp = Directory.CreateDirectory(Path.Combine(root, "tmp")).FullName;
        var start = new ProcessStartInfo(Path.Combine(java.Home, "bin", "java.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "-Djava.awt.headless=true", "-Duser.home=" + root, "-Djava.io.tmpdir=" + tmp,
            "-jar", installer, "--installClient", root }) start.ArgumentList.Add(arg);
        foreach (var key in new[] { "TMP", "TEMP" }) start.Environment[key] = tmp;
        start.Environment["APPDATA"] = root;
        foreach (var key in new[] { "JDK_JAVA_OPTIONS", "JAVA_TOOL_OPTIONS", "_JAVA_OPTIONS" }) start.Environment.Remove(key);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("无法启动官方安装器。");
        var recent = new Queue<string>();
        async Task Drain(StreamReader reader)
        {
            while (await reader.ReadLineAsync() is { } line)
                lock (recent) { if (recent.Count == 4) recent.Dequeue(); recent.Enqueue(line); }
        }
        var output = Task.WhenAll(Drain(process.StandardOutput), Drain(process.StandardError));
        try { await process.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync();
            ct.ThrowIfCancellationRequested();
            throw new IOException("官方安装器超时。请核对网络后重新启动。");
        }
        finally { await output; }
        if (process.ExitCode != 0) throw new IOException($"官方安装器退出码 {process.ExitCode}。{string.Join(" ", recent)}");
    }

    internal static bool HasUnsettledInstaller(RootRef stage)
    {
        var pointer = RootAccess.Child(stage, "forge-attempt.txt");
        string? current = File.Exists(pointer) ? RootAccess.Segment(File.ReadAllText(pointer)) : null;
        // The waiter may start after its launcher has exited, or orphan Java may outlive a killed waiter.
        // Cleanup therefore needs an exit receipt for each attempt that could still be writing here.
        return Directory.EnumerateDirectories(stage.FullPath, "forge-*").Any(path =>
        {
            var attempt = Path.GetFileName(path);
            using var pin = RootAccess.PinChild(stage, attempt);
            return (attempt == current || File.Exists(Path.Combine(path, "started"))) && !File.Exists(Path.Combine(path, "exit-code"));
        });
    }
    private static void WriteReceipt(string path, string text)
    {
        var tmp = path + ".tmp";
        using (var stream = File.Create(tmp)) { stream.Write(System.Text.Encoding.UTF8.GetBytes(text)); stream.Flush(true); }
        File.Move(tmp, path, true);
    }

    private static async Task WaitForInstallerAsync(string installer, string root, JavaRequirement requirement, string? preferredHome, CancellationToken ct)
    {
        string finished = Path.Combine(root, "exit-code"), started = Path.Combine(root, "started"), live = Path.Combine(root, "runner.lock");
        if (!File.Exists(finished))
        {
            bool active;
            try { using var probe = new FileStream(live, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); active = false; }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { active = true; }
            if (!active && File.Exists(started) && !File.Exists(finished))
            {
                WriteReceipt(Path.Combine(root, "retry"), "unobserved");
                throw new IOException("上次安装器的退出结果未知。已保留原暂存，再次重试会在新暂存内重建加载器。");
            }
            if (!active && !File.Exists(finished))
            {
                ct.ThrowIfCancellationRequested();
                var selection = JavaService.Select(requirement, preferredHome);
                var java = selection.Runtime;
                if (java == null && string.IsNullOrWhiteSpace(preferredHome) && requirement.Major > 0)
                    java = await JavaInstaller.EnsureAsync(requirement.Major, null, ct);
                if (java == null) throw new IOException(selection.Message);
                ct.ThrowIfCancellationRequested();
                selection = JavaService.Select(requirement, java.Home);
                java = selection.Runtime ?? throw new IOException(selection.Message);
                string exe = Path.Combine(java.Home, "bin", "java.exe");
                var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
                    { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true };
                foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(InstallerWaiter)) }) psi.ArgumentList.Add(arg);
                psi.Environment["XML_INSTALL_JAVA"] = File.Exists(exe) ? exe : java.Exe;
                psi.Environment["XML_INSTALL_JAR"] = installer;
                psi.Environment["XML_INSTALL_ROOT"] = root;
                using var activity = UpdateService.HoldActivity();
                psi.Environment["XML_INSTALL_ACTIVITY"] = UpdateService.ActivityFile;
                using var helper = Process.Start(psi) ?? throw new IOException("无法启动安装器记录进程。");
                await helper.WaitForExitAsync();
            }
            else while (!File.Exists(finished))
            {
                await Task.Delay(400);
                if (File.Exists(finished)) break;
                try { using var check = File.Open(live, FileMode.Open, FileAccess.ReadWrite, FileShare.None); break; }
                catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { }
            }
        }
        if (!File.Exists(finished)) throw new IOException("尚未取得安装器退出收据，暂存已保留。");
        var code = (await File.ReadAllTextAsync(finished)).Trim();
        if (code != "0")
        {
            WriteReceipt(Path.Combine(root, "retry"), code);
            throw new IOException($"安装器退出码 {code}。输出位于 {Path.Combine(root, "installer.log")}。");
        }
        ct.ThrowIfCancellationRequested();
    }

    // All paths are passed as environment values, never interpolated into PowerShell source.
    // Hold the kernel lock from before invoking Java through the flushed and renamed exit receipt.
    private const string InstallerWaiter = """
        $ErrorActionPreference = 'Stop'
        $work = $env:XML_INSTALL_ROOT
        $lockFile = [IO.Path]::Combine($work, 'runner.lock')
        $activity = [IO.File]::Open($env:XML_INSTALL_ACTIVITY, 'Open', 'Read', 'Read')
        try {
            $guard = [IO.File]::Open($lockFile, 'OpenOrCreate', 'ReadWrite', 'None')
            try {
                $started = [IO.Path]::Combine($work, 'started')
                if ([IO.File]::Exists($started)) { exit 2 }
                [IO.File]::Create($started).Dispose()
                $log = [IO.Path]::Combine($work, 'installer.log')
                $code = -1
                try {
                    $ErrorActionPreference = 'Continue'
                    & $env:XML_INSTALL_JAVA '-jar' $env:XML_INSTALL_JAR '--installClient' $work *> $log
                    if ($null -ne $LASTEXITCODE) { $code = $LASTEXITCODE }
                } finally {
                    $tmp = [IO.Path]::Combine($work, 'exit-code.tmp')
                    $bytes = [Text.Encoding]::UTF8.GetBytes([string]$code)
                    $stream = [IO.File]::Create($tmp)
                    try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
                    [IO.File]::Move($tmp, [IO.Path]::Combine($work, 'exit-code'))
                }
            } finally { $guard.Dispose() }
        } finally { $activity.Dispose() }
        """;

    private static void ValidateForgeOutput(string root, string id, string game)
    {
        var profile = Json.Parse<VersionDetail>(File.ReadAllText(Path.Combine(root, "versions", id, id + ".json")));
        if (profile?.Id != id || profile.InheritsFrom != game || string.IsNullOrWhiteSpace(profile.MainClass)) throw new IOException("安装器产物与内置版本声明或基础游戏不符。");
        foreach (var lib in GameInstaller.BuildLibraryItems(profile, id, root))
        {
            if (!File.Exists(lib.Dest) || new FileInfo(lib.Dest).Length == 0 || (lib.Size > 0 && new FileInfo(lib.Dest).Length != lib.Size) ||
                (lib.Sha1 != null && !Http.ComputeSha1(lib.Dest).Equals(lib.Sha1, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("安装器未生成完整的依赖：" + lib.Label);
        }
    }

}
