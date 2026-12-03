using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LinxLauncher.Services;

internal static class ResourceCompatibility
{
    internal static JsonNode? ReadEntry(ZipArchive archive, string name)
    {
        var entry = archive.GetEntry(name);
        if (entry == null)
            return null;
        if (entry.Length > 4 * 1024 * 1024)
            throw new IOException("元数据过大：" + name);
        using var stream = entry.Open();
        return JsonNode.Parse(stream);
    }

    private static (int major, int minor) Format(JsonNode? node, int fallbackMinor = 0)
    {
        if (node is JsonArray a && a.Count is 1 or 2)
            return ((int)a[0]!, a.Count == 2 ? (int)a[1]! : fallbackMinor);
        if (node is JsonValue v && v.TryGetValue<int>(out var i))
            return (i, fallbackMinor);
        throw new IOException("包格式未声明或未知。");
    }

    private static (int, int) GameFormat(InstanceTarget target, bool data)
    {
        var id = RootAccess.Segment(ResourceLibrary.Game(target));
        var file = RootAccess.Child(target.LibraryRoot, $"versions/{id}/{id}.jar");
        using var zip = ZipFile.OpenRead(file);
        var format = ReadEntry(zip, "version.json")?["pack_version"];
        if (format is JsonObject o)
        {
            var key = data ? "data" : "resource";
            return Format(o[key], (int?)o[key + "_minor"] ?? 0);
        }

        return Format(format);
    }

    internal static string Check(string route, string path, InstanceTarget target, bool saveOnly = false)
    {
        using var zip = ZipFile.OpenRead(path);
        var names = zip.Entries.Select(e => e.FullName).ToArray();
        if (route == "mods")
        {
            var loader = ModrinthService.LoaderTag(target.Loader);
            bool matches = loader switch
            {
                "fabric" => names.Contains("fabric.mod.json"),
                "quilt" => names.Contains("quilt.mod.json") || names.Contains("fabric.mod.json"),
                "forge" => names.Contains("META-INF/mods.toml") || names.Contains("mcmod.info"),
                "neoforge" => names.Contains("META-INF/neoforge.mods.toml") || names.Contains("META-INF/mods.toml"),
                _ => false
            };
            if (!matches)
                throw new IOException("JAR 与目标加载器不匹配或元数据无法识别。");
            if ((string?)ReadEntry(zip, "fabric.mod.json")?["environment"] == "server")
                throw new IOException("该 Mod 只支持服务端。");
            return "已核对加载器；本地自定义 JAR 的游戏版本约束仍须核实。";
        }

        if (route == "shaders")
        {
            if (!names.Any(n => n.StartsWith("shaders/", StringComparison.Ordinal) && !n.EndsWith('/')))
                throw new IOException("未识别此光影包的目录格式。");
            if (!saveOnly && !HasRenderer(target))
                throw new IOException("需要 Iris 或 OptiFine，可先添加渲染器，或选择仅保存文件。");
            return saveOnly ? "仅保存光影包文件" : "在游戏的视频设置中选择光影包";
        }

        bool data = route == "datapacks";
        if (!names.Any(n => n.StartsWith(data ? "data/" : "assets/", StringComparison.Ordinal) && !n.EndsWith('/')))
            throw new IOException("包内缺少对应资源目录。");
        var p = ReadEntry(zip, "pack.mcmeta")?["pack"] ?? throw new IOException("包内缺少 pack.mcmeta。");
        var actual = GameFormat(target, data);
        var lo = p["min_format"];
        var hi = p["max_format"];
        if (lo == null && hi == null)
        {
            var supported = p["supported_formats"];
            if (supported is JsonObject obj)
            {
                lo = obj["min_inclusive"];
                hi = obj["max_inclusive"];
            }
            else if (supported is JsonArray arr && arr.Count == 2)
            {
                lo = arr[0];
                hi = arr[1];
            }
            else
                lo = hi = supported ?? p["pack_format"];
        }

        if (actual.CompareTo(Format(lo)) < 0 || actual.CompareTo(Format(hi, int.MaxValue)) > 0)
            throw new IOException($"包格式与实例 {actual.Item1}.{actual.Item2} 不匹配。");
        if (data && names.Any(n => n.Contains("/worldgen/", StringComparison.Ordinal)))
            return "含世界生成内容，需在游戏创建世界时核对所需数据包。";
        return data ? "在游戏内核对数据包启用状态" : "在游戏资源包设置中选择并排序";
    }

    internal static bool HasRenderer(InstanceTarget t)
    {
        if (t.VersionId.Contains("OptiFine", StringComparison.OrdinalIgnoreCase))
        {
            var profile = JsonNode.Parse(File.ReadAllText(RootAccess.Child(t.VersionRoot, RootAccess.Segment(t.VersionId) + ".json")));
            if (profile?["libraries"]?.AsArray().Any(l => ((string?)l?["name"])?.StartsWith("optifine:OptiFine:", StringComparison.OrdinalIgnoreCase) == true) == true)
                return true;
        }

        var mods = RootAccess.Child(t.GameRoot, "mods");
        if (!Directory.Exists(mods))
            return false;
        foreach (var jar in Directory.EnumerateFiles(mods, "*.jar"))
        {
            try
            {
                using var z = ZipFile.OpenRead(jar);
                if ((string?)ReadEntry(z, "fabric.mod.json")?["id"] == "iris" || z.GetEntry("optifine/OptiFineClassTransformer.class") != null || z.GetEntry("net/irisshaders/iris/Iris.class") != null)
                    return true;
            }
            catch (InvalidDataException)
            {
            }
        }

        return false;
    }
}
