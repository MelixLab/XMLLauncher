using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LinxLauncher.Services;

internal enum ImportCategory { Version, Dependencies, World, Mod, Screenshot, Config, Server, ResourcePack, ShaderPack, Character }

internal sealed record ImportGroup(string RelativeRoot, ImportCategory Category)
{
    public string Name => Category switch
    {
        ImportCategory.Version => "版本定义与客户端",
        ImportCategory.Dependencies => "公共资源与运行库",
        ImportCategory.World => "世界（含世界内的游玩进度）",
        ImportCategory.Mod => "Mod",
        ImportCategory.Screenshot => "截图",
        ImportCategory.Config => "游戏选项与配置",
        ImportCategory.Server => "服务器列表",
        ImportCategory.ResourcePack => "资源包",
        ImportCategory.ShaderPack => "光影包",
        _ => "本地角色皮肤与名称缓存"
    };
    public bool IsPersonal => Category is not (ImportCategory.Version or ImportCategory.Dependencies);
}

internal sealed record ImportFile(ImportGroup Group, string RelativePath, string Unit, long Size, long Modified, string? Conflict, bool IsDirectory = false);

internal sealed record ImportLocation(RootRef Source, RootRef Destination, IReadOnlyList<InstanceTarget> Instances)
{
    public static ImportLocation Capture(string source, string destination)
    {
        using var sourceDirectory = ImportDirectoryGuard.Pin(Path.GetFullPath(source));
        using var targetDirectory = ImportDirectoryGuard.Pin(Path.GetFullPath(destination));
        var from = RootAccess.Inspect(source);
        var to = RootAccess.Inspect(destination);
        var instances = AppState.Instances.List().Where(i => i.LibraryRoot.RootId == from.RootId || i.LibraryRoot.RootId == to.RootId).ToArray();
        return new(from, to, instances);
    }

    public string Describe(string relativeRoot, bool destination)
    {
        var library = destination ? Destination : Source;
        var instances = Instances.Where(i => i.LibraryRoot.RootId == library.RootId);
        if (relativeRoot.Length == 0)
        {
            var names = instances.Where(i => i.GameRoot.RootId == library.RootId).Select(i => i.DisplayName);
            var shared = string.Join("、", names);
            return shared.Length == 0 ? "共享游戏目录" : $"共享游戏目录（{shared}）";
        }
        string path = RootAccess.Child(library, relativeRoot);
        string id = Path.GetFileName(relativeRoot);
        var match = instances.FirstOrDefault(i => string.Equals(i.VersionRoot.FullPath, path, StringComparison.OrdinalIgnoreCase));
        if (match != null)
            return match.GameRoot.RootId == match.VersionRoot.RootId ? $"{match.DisplayName} · 隔离目录" : $"{match.DisplayName} · 版本目录遗留数据（游戏读取 {match.GameRoot.FullPath}）";
        if (destination) return $"{id} · 版本目录（未登记隔离）";
        return File.Exists(Path.Combine(path, id + ".json"))
            ? $"{id} · 版本目录（隔离状态待确认）" : $"{id} · 遗留版本目录（缺少版本定义）";
    }
}

internal sealed record ImportPlan(ImportLocation Location, IReadOnlyList<ImportFile> Files, IReadOnlyList<string> Excluded, long AvailableBytes);
