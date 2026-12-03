using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace LinxLauncher.Services;

internal sealed record ImportInstance(InstanceTarget Target, string DefinitionFile, string Reason, InstanceSettings? Settings);
internal sealed record PclLibrary(string Name, string Path);

// Only directory and game settings are interpreted. Third-party launch commands are never executed.
internal static class ImportOrigins
{
    internal static JsonObject? Json(string path)
    {
        if (!File.Exists(path)) return null;
        using var parent = ImportDirectoryGuard.Pin(Path.GetDirectoryName(path)!);
        using var input = ImportDirectoryGuard.Read(path);
        if (input.Length > 32 * 1024 * 1024) throw new IOException("配置文件过大：" + path);
        return JsonNode.Parse(input) as JsonObject ?? throw new InvalidDataException("不是 JSON 对象：" + path);
    }

    private static Dictionary<string, string> Ini(string path, string? onlyKey = null)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return result;
        using var parent = ImportDirectoryGuard.Pin(Path.GetDirectoryName(path)!);
        using var input = ImportDirectoryGuard.Read(path);
        if (input.Length > 4 * 1024 * 1024) throw new IOException("设置文件过大：" + path);
        using var reader = new StreamReader(input);
        while (reader.ReadLine() is { } line)
        {
            int split = line.IndexOf(':');
            if (split <= 0) continue;
            string key = line[..split].Trim();
            if (onlyKey == null || key.Equals(onlyKey, StringComparison.OrdinalIgnoreCase)) result[key] = line[(split + 1)..].Trim();
        }
        return result;
    }

    private static string Resolve(string value, string? context)
    {
        if (Path.IsPathFullyQualified(value)) return RootAccess.Normalize(value);
        if (context == null || Path.IsPathRooted(value)) throw new InvalidDataException("相对数据目录需要来源启动器工作目录：" + value);
        return RootAccess.Normalize(Path.GetFullPath(value, context));
    }

    private static JsonObject? Settings(string path, string schema)
    {
        var settings = Json(path);
        if (settings?["$schema"] is { } tag && !tag.ToString().Contains("/" + schema + "/1.", StringComparison.Ordinal))
            throw new InvalidDataException("需确认来源配置格式：" + tag);
        return settings;
    }

    internal static List<PclLibrary> FindPclLibraries(string workspace, ICollection<string> notices)
    {
        var choices = new Dictionary<string, PclLibrary>(StringComparer.OrdinalIgnoreCase);
        workspace = RootAccess.Normalize(workspace);
        if (string.Equals(Path.GetFileName(Path.GetDirectoryName(workspace)), "versions", StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(Path.Combine(workspace, "PCL"))) return [];
        using var root = ImportDirectoryGuard.Pin(workspace);
        foreach (var branch in new[] { "PCL", "PCLDebug" })
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\" + branch, writable: false);
                if (key?.GetValue("LaunchFolders", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string registered) continue;
                foreach (var entry in registered.Split('|', StringSplitOptions.RemoveEmptyEntries))
                {
                    int separator = entry.IndexOf('>');
                    if (separator < 1) { notices.Add("PCL 有一项游戏库登记缺少名称或路径。"); continue; }
                    var name = entry[..separator].Trim();
                    Add(branch == "PCL" ? name : $"PCL 开源版 · {name}", entry[(separator + 1)..]);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { notices.Add($"无法读取本机 {branch} 游戏库登记：{ex.Message}"); }
        }
        try
        {
            string? selected = Ini(Path.Combine(workspace, "PCL", "Setup.ini"), "LaunchFolderSelect").GetValueOrDefault("LaunchFolderSelect");
            if (!string.IsNullOrWhiteSpace(selected))
            {
                if (selected.StartsWith('$')) selected = Path.Join(workspace, selected[1..].TrimStart('\\', '/'));
                Add("PCL 所选游戏库", selected);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { notices.Add("无法读取 PCL 所选游戏库：" + ex.Message); }
        return choices.Values.ToList();

        void Add(string name, string path)
        {
            try
            {
                path = RootAccess.Normalize(path.Trim());
                choices.TryAdd(path, new(name.Trim(), path));
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
            { notices.Add($"PCL 游戏库路径无效：{name} · {path}"); }
        }
    }

    internal static List<ImportInstance> Scan(string selected, CancellationToken ct, ICollection<string>? notices = null, PclLibrary? pclLibrary = null)
    {
        selected = RootAccess.Normalize(selected);
        using var pin = ImportDirectoryGuard.Pin(selected);
        var libraries = new Dictionary<string, JsonObject?>(StringComparer.OrdinalIgnoreCase);
        string? onlyVersion = null;
        string? parent = Path.GetDirectoryName(selected);
        string? workspace = Path.GetFileName(selected).Equals(".hmcl", StringComparison.OrdinalIgnoreCase) ? parent : selected;
        if (pclLibrary != null)
        {
            workspace = selected;
            libraries.Add(RootAccess.Normalize(pclLibrary.Path), null);
        }
        else if (parent != null && Path.GetFileName(parent).Equals("versions", StringComparison.OrdinalIgnoreCase))
        {
            onlyVersion = Path.GetFileName(selected);
            libraries.Add(Path.GetDirectoryName(parent)!, null);
            workspace = null;
        }
        else if (Directory.Exists(Path.Combine(selected, "versions")))
        {
            libraries.Add(selected, null);
            workspace = parent != null && (Directory.Exists(Path.Combine(parent, ".hmcl")) || File.Exists(Path.Combine(parent, "hmcl.json")) || Directory.Exists(Path.Combine(parent, "PCL"))) ? parent : null;
        }
        if (workspace != null && pclLibrary == null)
        {
            var legacy = Json(Path.Combine(workspace, "hmcl.json"));
            if (legacy?["configurations"] is JsonObject profiles)
                foreach (var pair in profiles)
                    if (pair.Value?["gameDir"]?.ToString() is { Length: > 0 } game)
                        libraries[Resolve(game, workspace)] = pair.Value["global"] as JsonObject;
            foreach (var file in new[] { "game-directories.json", "user-game-directories.json" })
            {
                var store = Settings(Path.Combine(workspace, ".hmcl", "config", file), "game-directories");
                if (store?["directories"] is JsonArray dirs)
                    foreach (var item in dirs)
                        if (item?["path"]?.ToString() is { Length: > 0 } path) libraries.TryAdd(Resolve(path, workspace), null);
            }
            if (Directory.Exists(Path.Combine(workspace, ".minecraft", "versions"))) libraries.TryAdd(Path.Combine(workspace, ".minecraft"), null);
            if (Directory.Exists(Path.Combine(workspace, "PCL")))
                foreach (var dir in Directory.EnumerateDirectories(workspace))
                    if (Directory.Exists(Path.Combine(dir, "versions"))) libraries.TryAdd(dir, null);
        }
        if (libraries.Count == 0) throw new IOException("请选择含 versions 的游戏库、版本目录或启动器工作目录。");
        var result = new List<ImportInstance>();
        foreach (var (lib, global) in libraries)
        {
            if (libraries.ContainsKey(selected) && !lib.Equals(selected, StringComparison.OrdinalIgnoreCase)) continue;
            var library = RootAccess.Inspect(lib);
            if (library.Status != RootStatus.Available) { notices?.Add("游戏库需要重新定位：" + lib); continue; }
            string? packageVersion = null;
            if (pclLibrary == null && Json(RootAccess.Child(library, "xml-instance.json")) is { } manifest)
            {
                if ((int?)manifest["format"] != 1 || (string?)manifest["version"] is not { Length: > 0 } id)
                    throw new InvalidDataException("XML 模板缺少可识别的格式或实例标识。");
                packageVersion = RootAccess.Segment(id);
            }
            string versions = RootAccess.Child(library, "versions");
            if (!Directory.Exists(versions)) { notices?.Add("缺少版本目录：" + versions); continue; }
            using var versionPin = ImportDirectoryGuard.Pin(versions);
            foreach (var dir in Directory.EnumerateDirectories(versions).Order(StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                string id = Path.GetFileName(dir);
                if (onlyVersion != null && !id.Equals(onlyVersion, StringComparison.OrdinalIgnoreCase)) continue;
                if (packageVersion != null && !id.Equals(packageVersion, StringComparison.OrdinalIgnoreCase)) continue;
                using var vp = ImportDirectoryGuard.Pin(dir);
                string file = id + ".json";
                var version = RootAccess.Inspect(dir);
                var target = new InstanceTarget(Guid.Empty, 0, id, id, null, null, InstanceLayout.Shared, library, version, library);
                try
                {
                    if (!File.Exists(Path.Combine(dir, file)))
                    {
                        var alternatives = Directory.EnumerateFiles(dir, "*.json").Where(f =>
                        {
                            if (ImportService.IsPrivate(Path.GetFileName(f))) return false;
                            var def = Json(f);
                            return def?["id"] != null && def["mainClass"] != null && def["type"] != null;
                        }).ToArray();
                        if (alternatives.Length != 1) throw new IOException("缺少唯一版本定义");
                        file = Path.GetFileName(alternatives[0]);
                    }
                    var definition = Json(Path.Combine(dir, file))!;
                    var (gameDir, reason, overrides) = GameDirectory(dir, lib, workspace, global, definition, pclLibrary != null);
                    var game = RootAccess.Inspect(gameDir);
                    result.Add(new(target with { GameRoot = game, Layout = game.RootId == library.RootId ? InstanceLayout.Shared : game.RootId == version.RootId ? InstanceLayout.Isolated : InstanceLayout.Custom,
                        BaseVersionId = definition["inheritsFrom"]?.ToString() ?? definition["id"]?.ToString() }, file, reason, overrides));
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or System.Text.Json.JsonException or InvalidOperationException)
                {
                    result.Add(new(target with { GameRoot = library with { Status = RootStatus.NeedsRelink } }, file, ex.Message, null));
                }
            }
        }
        return result;
    }

    private static (string Path, string Reason, InstanceSettings? Overrides) GameDirectory(string v, string lib, string? workspace, JsonObject? global, JsonObject definition, bool fromPcl)
    {
        bool modpack = !fromPcl && File.Exists(Path.Combine(v, "modpack.cfg"));
        if (!fromPcl && Json(Path.Combine(lib, "xml-instance.json")) is { } package)
        {
            if ((int?)package["format"] != 1) throw new IOException("未知 XML 模板格式");
            var overrides = new InstanceSettings { MemoryMb = (int?)package["memoryMb"], Width = (int?)package["width"], Height = (int?)package["height"], Fullscreen = (bool?)package["fullscreen"] };
            return (v, "XML 导出实例", overrides);
        }
        string modernPath = Path.Combine(v, ".hmcl", "config", "instance-game-settings.json");
        var modern = fromPcl ? null : Settings(modernPath, "instance-game-settings");
        var old = fromPcl ? null : Json(Path.Combine(v, "hmclversion.cfg"));
        if (!fromPcl && (modern != null || old == null && workspace != null && Directory.Exists(Path.Combine(workspace, ".hmcl", "config"))))
        {
            bool own = modern?["overrideProperties"] is JsonArray keys && keys.Any(k => k?.ToString() == "runningDirectory");
            JsonObject? preset = null;
            if (workspace != null || !own)
            {
                if (workspace == null && modpack) return (v, "HMCL 整合包使用版本目录；父预设需手动核对", null);
                if (workspace == null) throw new IOException("需选择 HMCL 工作目录以读取父预设");
                var config = Path.Combine(workspace, ".hmcl", "config");
                string? presetId = modern?["parent"]?.ToString() ?? Settings(Path.Combine(config, "launcher-settings.json"), "launcher-settings")?["defaultGameSettingsPreset"]?.ToString();
                var presets = Settings(Path.Combine(config, "game-settings.json"), "game-settings")?["presets"] as JsonArray;
                preset = presets?.OfType<JsonObject>().FirstOrDefault(p => p["id"]?.ToString() == presetId);
                if (!modpack && !own && preset == null && (presetId != null || presets?.Count > 0)) throw new IOException("需定位 HMCL 父预设");
            }
            JsonNode? Effective(string key) => modern?["overrideProperties"] is JsonArray overrides && overrides.Any(k => k?.ToString() == key) ? modern[key] : preset?[key];
            string? value = Effective("runningDirectory")?.ToString();
            var settings = MapSettings(Effective);
            if (modpack) return (v, "HMCL 整合包使用版本目录", settings);
            return (string.IsNullOrWhiteSpace(value) ? own ? v : lib : Resolve(value, workspace), own ? "HMCL 实例覆盖" : "HMCL 父预设", settings);
        }
        if (old != null || global != null)
        {
            var effective = old == null || (bool?)old["usesGlobal"] == true ? global : old;
            if (modpack) return (v, "HMCL 整合包使用版本目录", effective == null ? null : MapSettings(key => effective[key]));
            if (effective == null) throw new IOException("需定位 HMCL 全局配置");
            int type = (int?)effective["gameDirType"] ?? 0;
            return (type switch { 0 => lib, 1 => v, 2 => Resolve((string?)effective["gameDir"] ?? throw new IOException("缺少外部路径"), workspace), _ => throw new IOException("未知 HMCL 游戏目录类型") }, "HMCL 旧版目录设置", MapSettings(key => effective[key]));
        }
        if (modpack) return (v, "HMCL 整合包使用版本目录", null);
        var local = Ini(Path.Combine(v, "PCL", "Setup.ini"));
        bool pcl = local.Count > 0 || Directory.Exists(Path.Combine(v, "PCL")) || workspace != null && Directory.Exists(Path.Combine(workspace, "PCL"));
        if (pcl)
        {
            bool isolated;
            if (local.TryGetValue("VersionArgumentIndieV2", out var raw)) isolated = raw.ToLowerInvariant() switch { "true" or "1" => true, "false" or "0" => false, _ => throw new IOException("未知 PCL 隔离值") };
            else if (local.GetValueOrDefault("VersionArgumentIndie") is "1" or "2") isolated = local["VersionArgumentIndie"] == "1";
            else if (HasData(v)) isolated = true;
            else
            {
                var policy = workspace == null ? null : Ini(Path.Combine(workspace, "PCL", "Setup.ini"), "LaunchArgumentIndieV2").GetValueOrDefault("LaunchArgumentIndieV2");
                bool modded = definition["libraries"] is JsonArray libs && libs.Any(n => n?["name"]?.ToString() is { } name && new[] { "net.fabricmc:fabric-loader:", "net.minecraftforge:forge:", "org.quiltmc:quilt-loader:", "net.neoforged:neoforge:" }.Any(name.StartsWith));
                bool prerelease = (string?)definition["type"] is "snapshot" or "old_alpha" or "old_beta";
                isolated = policy switch { "0" => false, "1" => modded, "2" => prerelease, "3" => modded || prerelease, "4" => true, null when workspace != null => true, _ => throw new IOException("需确认 PCL 默认隔离策略或手选数据目录") };
            }
            var settings = new InstanceSettings();
            if (local.GetValueOrDefault("VersionRamType") == "1" && int.TryParse(local.GetValueOrDefault("VersionRamCustom"), out var value) && value is >= 0 and <= 100)
            {
                double gib = value switch { <= 12 => value * .1 + .3, <= 25 => (value - 12) * .5 + 1.5, <= 33 => value - 25 + 8, _ => (value - 33) * 2 + 16 };
                settings.MemoryMb = (int)Math.Round(gib * 1024);
            }
            return (isolated ? v : lib, "PCL 版本隔离", settings);
        }
        if (HasData(v)) throw new IOException("发现版本内数据，请确认实际游戏目录");
        return (lib, "标准共享游戏目录", null);
    }

    private static InstanceSettings MapSettings(Func<string, JsonNode?> read)
    {
        static int? Positive(JsonNode? value) => double.TryParse(value?.ToString(), System.Globalization.CultureInfo.InvariantCulture, out double n) && n is >= 1 and <= int.MaxValue ? (int)n : null;
        var mode = read("windowType")?.ToString().ToLowerInvariant();
        return new InstanceSettings { Width = Positive(read("width")), Height = Positive(read("height")),
            MemoryMb = (bool?)read("autoMemory") == false ? Positive(read("maxMemory")) : null,
            Fullscreen = mode switch { "fullscreen" => true, "windowed" => false, _ => (bool?)read("fullscreen") } };
    }

    private static bool HasData(string version)
    {
        foreach (var name in new[] { "mods", "saves" })
        {
            var path = Path.Combine(version, name);
            if (!Directory.Exists(path)) continue;
            using var pin = ImportDirectoryGuard.Pin(path);
            if (name == "mods" ? Directory.EnumerateFiles(path).Any() : Directory.EnumerateDirectories(path).Any()) return true;
        }
        return false;
    }
}
