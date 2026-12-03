using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using LinxLauncher.Models;

namespace LinxLauncher.Services;

public sealed class JavaInfo
{
    public string Home { get; set; } = "";
    public string Exe { get; set; } = "";
    public int Major { get; set; }
    public string Version { get; set; } = "";
    public string Arch { get; set; } = "";
    public bool Is64 { get; set; }
    public string Label => $"Java {Major} · {Arch} · {Home}";
    public override string ToString() => Label;
}

public sealed record JavaRequirement(int Major, string Architecture, string Source);
public sealed record JavaSelection(JavaInfo? Runtime, string Message);

public static class JavaService
{
    private static readonly object Gate = new();
    private static List<JavaInfo>? _cache;
    internal static string Architecture => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

    public static JavaRequirement Requirement(VersionDetail merged, string? loader = null)
    {
        var major = merged.JavaVersion?.MajorVersion ?? 0;
        var source = string.IsNullOrWhiteSpace(loader) ? merged.Id : $"{merged.Id} · {loader}";
        return new(Math.Max(major, 0), Architecture, source);
    }

    public static JavaSelection Select(JavaRequirement requirement, string? preferredHome = null)
    {
        if (requirement.Major <= 0) return new(null, $"{requirement.Source} 未声明可确认的 Java 要求。");
        var need = $"Java {requirement.Major} {requirement.Architecture}";
        if (!string.IsNullOrWhiteSpace(preferredHome))
        {
            var java = Probe(preferredHome);
            if (java == null) return new(null, $"需要 {need}。无法运行所选 Java：{preferredHome}");
            return Matches(java, requirement) ? new(java, java.Label) : new(null, $"需要 {need}，所选为 {java.Label}。");
        }
        foreach (var candidate in Detect().Where(j => Matches(j, requirement)))
        {
            var live = Probe(candidate.Home);
            if (live != null && Matches(live, requirement)) return new(live, live.Label);
        }
        return new(null, $"需要 {need}，尚未找到可运行的匹配项。");
    }

    private static bool Matches(JavaInfo java, JavaRequirement requirement) => java.Major == requirement.Major &&
        string.Equals(java.Arch, requirement.Architecture, StringComparison.OrdinalIgnoreCase);

    public static JavaInfo? Pick(int requiredMajor, string? preferredHome = null) =>
        Select(new(requiredMajor, Architecture, "游戏"), preferredHome).Runtime;

    public static List<JavaInfo> Detect(bool force = false)
    {
        lock (Gate)
        {
            if (!force && _cache != null) return new(_cache);
            var found = new Dictionary<string, JavaInfo>(StringComparer.OrdinalIgnoreCase);
            void Add(string? directory)
            {
                if (string.IsNullOrWhiteSpace(directory)) return;
                var info = Inspect(directory);
                if (info != null) found.TryAdd(info.Home, info);
            }
            Add(Environment.GetEnvironmentVariable("JAVA_HOME"));
            foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
                if (Directory.Exists(entry.Trim('"')) && File.Exists(Path.Combine(entry.Trim('"'), "java.exe")))
                    Add(Path.GetDirectoryName(entry.Trim('"', '\\')));
            if (Directory.Exists(Paths.RuntimeDir))
            {
                foreach (var directory in Directories(Paths.RuntimeDir))
                {
                    if (Path.GetFileName(directory).StartsWith('.')) continue;
                    var receipt = Path.Combine(directory, "java-home.txt");
                    if (File.Exists(receipt)) Add(ReadRegistered(directory));
                    else foreach (var home in Homes(directory, 3)) Add(home);
                }
            }
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            foreach (var vendor in new[] { "Java", "Eclipse Adoptium", "Eclipse Foundation", "Amazon Corretto", "Microsoft", "Zulu", "BellSoft", "Semeru" })
                foreach (var home in Directories(Path.Combine(programs, vendor))) Add(home);
            foreach (var root in new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Eclipse Adoptium"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Java"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft", "runtime"), Path.Combine(Paths.GameDir, "runtime") })
                foreach (var home in Homes(root, 3)) Add(home);
            _cache = found.Values.OrderByDescending(j => j.Major).ThenBy(j => j.Home).ToList();
            return new(_cache);
        }
    }

    internal static string? ReadRegistered(string root)
    {
        try
        {
            var rel = File.ReadAllText(Path.Combine(root, "java-home.txt")).Trim();
            if (rel.Length == 0 || Path.IsPathRooted(rel)) return null;
            var full = Path.GetFullPath(Path.Combine(root, rel));
            return full.Equals(root, StringComparison.OrdinalIgnoreCase) || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? full : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static string[] Directories(string dir)
    {
        try { return Directory.GetDirectories(dir, "*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true }); }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    internal static IEnumerable<string> Homes(string root, int depth)
    {
        if (File.Exists(Path.Combine(root, "bin", "java.exe"))) { yield return root; yield break; }
        if (depth == 0) yield break;
        foreach (var sub in Directories(root))
            foreach (var item in Homes(sub, depth - 1)) yield return item;
    }

    private static JavaInfo? Inspect(string home)
    {
        try
        {
            home = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home.Trim().Trim('"')));
            var console = Path.Combine(home, "bin", "java.exe");
            var windows = Path.Combine(home, "bin", "javaw.exe");
            var arch = Machine(console);
            if (arch == null || (File.Exists(windows) && Machine(windows) != arch)) return null;
            var version = File.ReadLines(Path.Combine(home, "release")).FirstOrDefault(l => l.StartsWith("JAVA_VERSION=", StringComparison.Ordinal))?[13..].Trim('"', ' ');
            return MakeInfo(home, version, arch);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    private static JavaInfo? MakeInfo(string home, string? version, string arch)
    {
        var match = Regex.Match(version ?? "", @"^(?:1\.)?(\d+)");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var major) || major <= 0) return null;
        var windows = Path.Combine(home, "bin", "javaw.exe");
        return new() { Home = home, Exe = File.Exists(windows) ? windows : Path.Combine(home, "bin", "java.exe"),
            Version = version!, Major = major, Arch = arch, Is64 = arch is "x64" or "arm64" };
    }

    private static string? Machine(string exe)
    {
        using var f = File.OpenRead(exe);
        using var r = new BinaryReader(f);
        if (f.Length < 64 || r.ReadUInt16() != 0x5a4d) return null;
        f.Position = 60;
        var offset = r.ReadInt32();
        if (offset < 64 || offset > f.Length - 6) return null;
        f.Position = offset;
        if (r.ReadUInt32() != 0x4550) return null;
        return r.ReadUInt16() switch { 0x8664 => "x64", 0x014c => "x86", 0xaa64 => "arm64", _ => null };
    }

    public static JavaInfo? Probe(string? homeOrExecutable)
    {
        if (string.IsNullOrWhiteSpace(homeOrExecutable)) return null;
        try
        {
            var input = Path.GetFullPath(homeOrExecutable.Trim().Trim('"'));
            var bin = Directory.Exists(input) ? Path.Combine(input, "bin") : Path.GetDirectoryName(input)!;
            if (!Directory.Exists(input) && !(Path.GetFileName(input).Equals("java.exe", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(input).Equals("javaw.exe", StringComparison.OrdinalIgnoreCase))) return null;
            if (!Directory.Exists(input) && !File.Exists(input)) return null;
            var console = Path.Combine(bin, "java.exe");
            var arch = Machine(console);
            if (arch == null) return null;
            var start = new ProcessStartInfo(console) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true, WorkingDirectory = bin };
            foreach (var key in new[] { "JAVA_TOOL_OPTIONS", "JDK_JAVA_OPTIONS", "_JAVA_OPTIONS" }) start.Environment.Remove(key);
            foreach (var arg in new[] { "-XX:-UsePerfData", "-XshowSettings:properties", "-version" }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start);
            if (process == null) return null;
            var stderr = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(5000)) { process.Kill(true); return null; }
            if (process.ExitCode != 0) return null;
            var lines = (stderr.GetAwaiter().GetResult() + "\n" + stdout.GetAwaiter().GetResult()).Split('\n');
            string? Value(string key) => lines.Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(key + " = ", StringComparison.Ordinal))?[(key.Length + 3)..];
            var home = Value("java.home");
            if (string.IsNullOrWhiteSpace(home) || !Path.IsPathFullyQualified(home)) return null;
            var runtimeArch = Value("os.arch")?.ToLowerInvariant() switch { "amd64" or "x86_64" or "x64" => "x64", "x86" or "i386" => "x86", "aarch64" or "arm64" => "arm64", _ => "" };
            if (runtimeArch != arch || Machine(Path.Combine(home, "bin", "java.exe")) != arch) return null;
            var result = MakeInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(home)), Value("java.version"), arch);
            return result != null && Machine(result.Exe) == arch ? result : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return null; }
    }
}
