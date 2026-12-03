using System.Text.Json.Serialization;
using LinxLauncher.Models;

namespace LinxLauncher.Services;

internal sealed record VersionInstallDraft(string Game, LoaderKind Loader, string? Build, string Library, string Name,
    string? AccountId, Guid? AccountGeneration, string Query, int Filter, Guid? ResultId = null,
    string? PreferredHome = null, Guid? TaskId = null, RootRef? ConfirmedRoot = null, InstanceTarget? ReinstallTarget = null,
    string? InstallerUrl = null, int DownloadJava = 0, bool UpdateJavaOverride = false);

[JsonSerializable(typeof(VersionInstallDraft))]
internal sealed partial class VersionDraftJson : JsonSerializerContext { }

internal sealed record InstalledComponents(string Base, LoaderKind Kind, string? Build, string? Issue)
{
    internal static InstalledComponents Read(ResolvedVersion version)
    {
        var components = new HashSet<(LoaderKind Kind, string Build)>();
        foreach (var library in version.Detail.Libraries ?? [])
        {
            var parts = library.Name.Split(':');
            if (parts.Length < 3) continue;
            var kind = (parts[0],parts[1]) switch
            {
                ("net.fabricmc", "fabric-loader") => LoaderKind.Fabric,
                ("org.quiltmc", "quilt-loader") => LoaderKind.Quilt,
                ("net.minecraftforge", "forge" or "fmlloader") => LoaderKind.Forge,
                ("net.neoforged", "neoforge") => LoaderKind.NeoForge,
                _ => LoaderKind.Vanilla
            };
            if (kind == LoaderKind.Vanilla) continue;
            var build = parts[2];
            if (kind == LoaderKind.Forge && build.StartsWith(version.BaseId + "-", StringComparison.Ordinal)) build = build[(version.BaseId.Length + 1)..];
            if (build.Length != 0) components.Add((kind, build));
        }
        if (components.Count == 1)
        {
            var loader = components.Single();
            return new(version.BaseId, loader.Kind, loader.Build, null);
        }
        bool vanilla = components.Count == 0 && version.Detail.MainClass is "net.minecraft.client.main.Main" or "net.minecraft.client.Minecraft";
        if (vanilla) return new(version.BaseId, LoaderKind.Vanilla, null, null);
        return new(version.BaseId, LoaderKind.Vanilla, null, "未能从版本元数据确定唯一的加载器与构建。可检查并修复文件，或从获取版本选择新目标。");
    }
}

internal static class VersionLibraryLayout
{
    internal static double ListWidth(double available, double textScale)
    {
        var scale = Math.Max(1, textScale);
        if (available < (280 + 480) * scale + 16) return 0;
        return Math.Clamp((available - 16) / 3, 280 * scale, 360 * scale);
    }
}
