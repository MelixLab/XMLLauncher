using System;
using System.IO;

namespace LinxLauncher.Services;

/// <summary>启动器目录布局。游戏目录可在设置里改，其余固定跟着走。</summary>
public static class Paths
{
    private static readonly string? DataRoot = Environment.GetEnvironmentVariable("XML_LAUNCHER_DATA_ROOT") is { Length: > 0 } path
        ? RootAccess.Normalize(path) : SeedMapDiagnostics.TestRoot;

    public static string AppData { get; } = DataRoot != null ? Path.Combine(DataRoot, "data")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LinxLauncher");
    internal static string DefaultGameDir { get; } = DataRoot != null ? Path.Combine(DataRoot, "game")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".linx");
    private static string _gameDir = DefaultGameDir;

    /// <summary>Minecraft 游戏根目录（.minecraft 的等价物）</summary>
    public static string GameDir
    {
        get => _gameDir;
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            _gameDir = RootAccess.Normalize(value);
        }
    }

    public static string VersionsDir => Path.Combine(GameDir, "versions");
    public static string LibrariesDir => Path.Combine(GameDir, "libraries");
    public static string AssetsDir => Path.Combine(GameDir, "assets");
    public static string AssetsIndexes => Path.Combine(AssetsDir, "indexes");
    public static string AssetsObjects => Path.Combine(AssetsDir, "objects");
    public static string AssetsVirtual => Path.Combine(AssetsDir, "virtual");
    public static string ModsDir => Path.Combine(GameDir, "mods");
    public static string RuntimeDir => Path.Combine(AppData, "runtime");
    public static string CacheDir => Path.Combine(AppData, "cache");
    public static string SettingsFile => Path.Combine(AppData, "settings.json");

    /// <summary>多账户列表（含正版令牌、离线名字、各自皮肤）。</summary>
    public static string AccountsFile => Path.Combine(AppData, "accounts.json");

    /// <summary>皮肤库：每个账户一张 64×64 PNG（文件名记在账户里）。</summary>
    public static string SkinsDir => Path.Combine(AppData, "skins");

    /// <summary>由皮肤渲染出来的头像缓存。</summary>
    public static string AvatarsDir => Path.Combine(AppData, "avatars");

    public static string VersionDir(string id) => Path.Combine(VersionsDir, RootAccess.Segment(id));
    public static string VersionJson(string id) => Path.Combine(VersionDir(id), id + ".json");
    public static string VersionJar(string id) => Path.Combine(VersionDir(id), id + ".jar");
    public static string VersionNatives(string id) => Path.Combine(VersionDir(id), "natives");

    internal static void EnsureAppData()
    {
        foreach (var directory in new[] { AppData, CacheDir, SkinsDir, AvatarsDir }) Directory.CreateDirectory(directory);
    }

    public static void EnsureCore()
    {
        EnsureAppData();
        if (!Directory.Exists(GameDir) && InstanceCatalog.SamePath(GameDir, DefaultGameDir) && !InstanceCatalog.WasRegistered(GameDir))
        {
            using var parent = RootAccess.Pin(GameDir, allowMissing: true);
            Directory.CreateDirectory(GameDir);
        }
        if (!InstanceCatalog.CanUseLibrary(GameDir)) throw new IOException($"游戏目录失联或身份已变：{GameDir}");
        using var root = RootAccess.Pin(GameDir);
        foreach (var d in new[] { GameDir, VersionsDir, LibrariesDir, AssetsDir, AssetsIndexes, AssetsObjects })
        {
            using var checkedPath = RootAccess.Pin(d, allowMissing: true);
            Directory.CreateDirectory(d);
        }
    }

    /// <summary>asset 对象路径：objects/ab/abcdef...</summary>
    public static string AssetObjectPath(string hash) =>
        Path.Combine(AssetsObjects, hash.Length >= 2 ? hash[..2] : "00", hash);

    public static string ToLocal(this string relative) =>
        Path.Combine(LibrariesDir, relative.Replace('/', Path.DirectorySeparatorChar));
}
