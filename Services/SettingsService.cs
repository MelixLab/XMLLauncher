using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace LinxLauncher.Services;

public sealed record WallpaperSettings(string? File = null, int Fill = 0, double Opacity = 35,
    bool IncludeNavigation = false, bool DimWhenInactive = true);

public class LaunchLifecycleSettings
{
    private AfterLaunchPolicy? _policy;
    public AfterLaunchPolicy AfterLaunchPolicy
    {
        get => _policy ?? AfterLaunchPolicy.Background;
        set { if (Enum.IsDefined(value)) _policy = value; }
    }

    // Import the old switch only when the file has no explicit policy, in either JSON property order.
    [JsonPropertyName("ExitLauncherAfterGameStarts"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyExitLauncherAfterGameStarts
    {
        get => null;
        set { if (value is bool exit) _policy ??= exit ? AfterLaunchPolicy.ExitLauncher : AfterLaunchPolicy.Background; }
    }
    public bool BackupBeforeLaunch { get; set; }
    public bool BackupAfterNormalExit { get; set; }
    public int AutoBackupsToKeep { get; set; } = 5;
}

public sealed class AppSettings : LaunchLifecycleSettings
{
    public string GameDir { get; set; } = "";
    public string PlayerName { get; set; } = "Steve";
    public int MemoryMb { get; set; } = 4096;
    public string? JavaHome { get; set; }
    public string? LastVersionId { get; set; }
    public bool UseMirror { get; set; } = true;
    public int DownloadThreads { get; set; } = 10;
    public string? ExtraJvmArgs { get; set; }
    public string? ExtraGameArgs { get; set; }
    public int GameWidth { get; set; } = 925;
    public int GameHeight { get; set; } = 520;

    /// <summary>
    /// 每个世界上次成功上传时，云端那条记录的 updated_at（Unix 秒）。
    /// 之后云端变了（别人传的 / 换机器传的）就能发现。
    /// </summary>
    public Dictionary<string, long> CloudSyncMarks { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 每个世界上次成功上传时，本地文件的最新修改时间（Unix 秒）。
    /// 之后本地改过就能发现。
    /// </summary>
    public Dictionary<string, long> LocalSyncMarks { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Fullscreen { get; set; }

    /// <summary>标题是否使用 Noto Sans（参考 XIGUASecurity 的字体选项）。默认开启。</summary>
    public bool UseNotoSans { get; set; } = true;

    /// <summary>反转皮肤预览的水平和垂直拖动方向；默认保留原有操作。</summary>
    public bool SkinPreviewInvertDrag { get; set; }

    // ---------------- 主题（设置页「主题」区块） ----------------

    /// <summary>深浅模式："System" / "Light" / "Dark"。</summary>
    public string ThemeMode { get; set; } = "System";

    /// <summary>窗口材质：0 纯色 / 1 云母 / 2 云母 Alt / 3 亚克力（见 ThemeMaterial）。</summary>
    public int ThemeMaterial { get; set; } = 1;

    /// <summary>内容层不透明度，0.15~1。越低越透，越能看见桌面的云母 / 亚克力。</summary>
    public double SurfaceOpacity { get; set; } = 0.5;

    /// <summary>浅色卡片内部的鼠标灰色光晕；不影响边缘追光或深色主题。</summary>
    public bool LightCardGlowEnabled { get; set; } = true;

    /// <summary>功能卡片和加载器选择卡片使用圆角；其他内容卡片不受影响。</summary>
    public bool RoundedCards { get; set; } = true;

    /// <summary>统一所有组件的边角；开启时覆盖交互卡片独立设置。保留旧字段名兼容配置。</summary>
    public bool GlobalCardCornersEnabled { get; set; }

    /// <summary>全局边角选择，默认圆角。</summary>
    public bool GlobalRoundedCards { get; set; } = true;
    public double GlobalCornerRadius { get; set; }
    public int LayoutDensity { get; set; }
    public int AnimationLevel { get; set; } = 2;
    public double AnimationStrength { get; set; } = 100;
    public WallpaperSettings Wallpaper { get; set; } = new();

    /// <summary>试用 WinUI 原生 TitleBar，默认关闭，使用旧紧凑标题栏。</summary>
    public bool UseNewTitleBar { get; set; }

    /// <summary>亚克力通透程度（0–100），反向映射到 LuminosityOpacity。</summary>
    public double AcrylicTransparency { get; set; } = 70;

    /// <summary>亚克力鲜艳程度（0–100），反向映射到 TintOpacity。</summary>
    public double AcrylicVividness { get; set; } = 70;

    /// <summary>主题色（#RRGGBB）。留空表示用品牌默认色（浅色青、深色亮青）。</summary>
    public string? AccentColor { get; set; } = "";

    /// <summary>
    /// 是否已经走完首次登录向导（跳过也算走完）。
    /// 老用户升级上来时这个字段是 false，会弹一次向导；因为本地已经有账号/版本，
    /// 向导会自动跳过已经完成的部分，不会让人重复设置。
    /// </summary>
    public bool OnboardingDone { get; set; }

    /// <summary>
    /// 用户体验改进计划：把启动器启动、开游戏这些事件匿名上报给官方服务器。
    /// 默认开启，向导第一页可以取消，设置页也能随时关。
    /// </summary>
    public bool TelemetryEnabled { get; set; } = true;

    /// <summary>设备号：第一次启动随机生成，用来在后台区分「谁在线」，不含任何个人信息。</summary>
    public string DeviceId { get; set; } = "";

    /// <summary>自定义头像图片（复制到配置目录后的路径），为空就用名字首字母。</summary>
    public string? AvatarPath { get; set; }

    /// <summary>官方服务器地址（公告 / 更新检查 / 联机）。留空则用默认本地地址。</summary>
    /// <summary>历史字段：早期允许用户自填服务器。现在固定连官方服务器，这里只为兼容旧配置保留。</summary>
    public string? ServerUrl { get; set; } = "";

    /// <summary>已隐藏的版本 id：装加载器后把原版入口藏起来，列表里只留一个。</summary>
    public List<string> HiddenVersions { get; set; } = new();

    /// <summary>服务器账号的会话令牌（联机房间需要登录）。</summary>
    public string? ServerToken { get; set; }

    /// <summary>服务器账号用户名（仅用于界面显示）。</summary>
    public string? ServerUser { get; set; }

    /// <summary>服务器账号的头像图片（和游戏账号分开，登录后优先显示这张）。</summary>
    public string? ServerAvatarPath { get; set; }

    /// <summary>桌宠：是否显示，以及用哪个账户的形象。</summary>
    public bool PetEnabled { get; set; }
    public string? PetAccountId { get; set; }
    public bool PetFollowCursor { get; set; }

    // ---- 微软正版账号 ----
    public bool UseMsAccount { get; set; }
    public string? MsName { get; set; }
    public string? MsUuid { get; set; }
    public string? MsAccessToken { get; set; }
    public string? MsRefreshToken { get; set; }
    public DateTime? MsExpiresAt { get; set; }

    /// <summary>按实例 id 存的独立配置（没存过就用全局设置）。</summary>
    [JsonIgnore]
    public Dictionary<string, InstanceSettings> Instances { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Older builds keyed overrides by version name. Only the library from that settings file may claim them.
    [JsonPropertyName("Instances"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, InstanceSettings>? LegacyInstances { get; set; }
    public string? LegacyInstanceRoot { get; set; }
}

/// <summary>单个版本的独立启动配置。</summary>
public sealed class InstanceSettings
{
    public string? JavaHome { get; set; }
    public string? ExtraJvmArgs { get; set; }
    public string? ExtraGameArgs { get; set; }
    public int? MemoryMb { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public bool? Fullscreen { get; set; }

    /// <summary>版本隔离：该版本的 mods / saves 等独立存放。</summary>
    public bool Isolated { get; set; }
}

public static class SettingsService
{
    private static readonly object Gate = new();

    private static AppSettings? _current;

    /// <summary>上一次从磁盘读到（或写回磁盘）的样子，用来算「我们到底改了哪些字段」。</summary>
    private static AppSettings? _baseline;

    private static Dictionary<string, InstanceRow> _bound = new(StringComparer.OrdinalIgnoreCase);
    private static string? _boundLibrary;
    public static AppSettings Current => _current ?? Load();

    public static AppSettings Load()
    {
        lock (Gate)
        {
            // This mixed legacy file also contains account state. A stale backup cannot authorize a login or import.
            var settings = AtomicJsonStore.Read(Paths.SettingsFile, AppJsonContext.Default.AppSettings);
            _current = settings ?? new AppSettings { GameDir = Paths.DefaultGameDir };
            if (string.IsNullOrWhiteSpace(_current.GameDir)) _current.GameDir = Paths.DefaultGameDir;
            _baseline = Clone(_current);
            if (_current.LegacyInstances?.Count > 0) _current.LegacyInstanceRoot ??= _current.GameDir;
            Paths.GameDir = _current.GameDir;
            Endpoints.UseMirror = _current.UseMirror;
            return _current;
        }
    }

    /// <summary>Read only the four lifecycle preferences for a headless recorder, without initializing UI or loading account fields.</summary>
    public static LaunchLifecycleSettings ReadLifecycleSettings() =>
        AtomicJsonStore.Read(Paths.SettingsFile, AppJsonContext.Default.LaunchLifecycleSettings) ?? new LaunchLifecycleSettings();

    internal static void BindInstances()
    {
        lock (Gate)
        {
            var settings = Current;
            _boundLibrary = Paths.GameDir;
            _bound = InstanceCatalog.Projection(_boundLibrary);
            settings.Instances.Clear();
            foreach (var pair in _bound)
                if (pair.Value.Settings != null) settings.Instances[pair.Key] = CloneInstance(pair.Value.Settings);
        }
    }

    internal static InstanceSettings CloneInstance(InstanceSettings value) => new()
    {
        JavaHome = value.JavaHome, ExtraJvmArgs = value.ExtraJvmArgs, ExtraGameArgs = value.ExtraGameArgs,
        Isolated = value.Isolated, Width = value.Width, Height = value.Height, MemoryMb = value.MemoryMb, Fullscreen = value.Fullscreen
    };

    private static AppSettings Clone(AppSettings value) => JsonSerializer.Deserialize(JsonSerializer.Serialize(value,
        AppJsonContext.Default.AppSettings), AppJsonContext.Default.AppSettings)!;

    public static void Save() => TrySave();

    public static bool TrySave()
    {
        lock (Gate)
        {
            try
            {
                InstanceCatalog.CheckReadable();
                var settings = Current;
                SaveInstanceChanges(settings);
                var type = AppJsonContext.Default.AppSettings;
                var merged = AtomicJsonStore.Update(Paths.SettingsFile, type, disk =>
                {
                    var current = JsonSerializer.SerializeToNode(settings, type);
                    var baseline = JsonSerializer.SerializeToNode(_baseline, type);
                    var latest = JsonSerializer.SerializeToNode(disk ?? new AppSettings { GameDir = Paths.GameDir }, type);
                    var result = MergeValue(baseline, current, latest)!.Deserialize(type)!;
                    // Claim legacy keys exactly once. Keep unresolved keys and their original library together.
                    if (result.LegacyInstances is { } legacy && result.LegacyInstanceRoot is { } source)
                    {
                        var claimed = InstanceCatalog.ClaimedLegacy(source);
                        foreach (var key in legacy.Keys.Where(claimed.Contains).ToArray()) legacy.Remove(key);
                        if (legacy.Count == 0) result.LegacyInstances = null;
                    }
                    return result;
                });
                foreach (var property in type.Properties)
                    if (property.Get != null && property.Set != null && property.Name != nameof(AppSettings.Instances))
                        property.Set(settings, property.Get(merged));
                settings.LegacyInstances = merged.LegacyInstances;
                _baseline = Clone(merged);
                BindInstances();
                return true;
            }
            catch (Exception ex) { Log.Warn("保存设置失败：" + ex.Message); return false; }
        }
    }

    private static JsonNode? MergeValue(JsonNode? before, JsonNode? current, JsonNode? disk)
    {
        if (JsonNode.DeepEquals(before, current)) return disk?.DeepClone();
        if (before is not JsonObject old || current is not JsonObject now || disk is not JsonObject latest) return current?.DeepClone();
        var result = (JsonObject)latest.DeepClone();
        foreach (var pair in old) if (!now.ContainsKey(pair.Key)) result.Remove(pair.Key);
        foreach (var pair in now)
            if (!old.ContainsKey(pair.Key) || !JsonNode.DeepEquals(old[pair.Key], pair.Value))
                result[pair.Key] = MergeValue(old[pair.Key], pair.Value, latest[pair.Key]);
        return result;
    }

    private static void SaveInstanceChanges(AppSettings settings)
    {
        if (_boundLibrary == null) return;
        var type = AppJsonContext.Default.InstanceSettings;
        var changes = new List<(InstanceRow Row, InstanceSettings? Value)>();
        var known = _bound;
        if (settings.Instances.Keys.Any(key => !_bound.ContainsKey(key)) && InstanceCatalog.SamePath(_boundLibrary, Paths.GameDir))
        {
            new VersionService().ScanInstalled(); // A .mrpack may have committed its version immediately before this save.
            known = InstanceCatalog.Projection(_boundLibrary);
        }
        foreach (var name in _bound.Keys.Union(settings.Instances.Keys, StringComparer.OrdinalIgnoreCase))
        {
            if (!_bound.TryGetValue(name, out var row) && !known.TryGetValue(name, out row)) continue;
            settings.Instances.TryGetValue(name, out var value);
            if (!JsonNode.DeepEquals(JsonSerializer.SerializeToNode(row.Settings, type), JsonSerializer.SerializeToNode(value, type)))
                changes.Add((row, value));
        }
        if (changes.Count == 0) return;
        var moving = changes.Where(c => (c.Value?.Isolated ?? false) != (c.Row.Settings?.Isolated ?? false)).ToArray();
        using var lease = moving.Length == 0 ? null : RootAccess.AcquireAsync(Guid.NewGuid(), moving.Select(c => c.Row.Target).ToArray(),
            moving.SelectMany(c => new[] { c.Row.Target.GameRoot, c.Value?.Isolated == true ? c.Row.Target.VersionRoot : c.Row.Target.LibraryRoot })
                .Select(r => new RootClaim(r, "", RootScope.GameData, RootAccessMode.Write)).ToArray(), default).AsTask().GetAwaiter().GetResult();
        InstanceCatalog.Edit(state =>
        {
            foreach (var (bound, value) in changes)
            {
                if (!state.Rows.TryGetValue(bound.Target.InstanceId, out var row) || InstanceCatalog.Pending(state, bound.Target.InstanceId)) continue;
                if (row.Target.PathRevision != bound.Target.PathRevision) throw new IOException("实例路径已更改，请刷新设置。");
                var baseline = JsonSerializer.SerializeToNode(bound.Settings ?? new InstanceSettings(), type);
                var latest = JsonSerializer.SerializeToNode(row.Settings ?? new InstanceSettings(), type);
                var next = value == null ? null : MergeValue(baseline, JsonSerializer.SerializeToNode(value, type), latest)!.Deserialize(type);
                var target = row.Target;
                if ((row.Settings?.Isolated ?? false) != (next?.Isolated ?? false))
                    target = target with { PathRevision = checked(target.PathRevision + 1),
                        Layout = next?.Isolated == true ? InstanceLayout.Isolated : InstanceLayout.Shared,
                        GameRoot = next?.Isolated == true ? target.VersionRoot : target.LibraryRoot };
                state.Rows[target.InstanceId] = new InstanceRow(target, next);
            }
            return true;
        });
    }
}
