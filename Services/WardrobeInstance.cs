using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace LinxLauncher.Services;

internal sealed record WardrobeDestination(GameIdentity Role, InstanceTarget Instance, string Relative, string SiteModel, string ConfigHash, bool TransparentSkin)
{
    public string FilePath => RootAccess.Child(Instance.GameRoot, Relative);
    public string Key => Instance.GameRoot.RootId.ToString("N") + "/" + Relative.ToUpperInvariant();
}

internal static class WardrobeInstance
{
    // Official Universal v15.1 release. Other loader/config formats require their own verified adapter.
    private const string JarHash = "c8769a38b3cc1da2a7b2f5827d1a53a24cd1ef6d0784b1eb545569f5882a2ffb";
    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static InvalidOperationException Unsupported(string reason) => new(reason + "。仍可使用本机展示或导出 PNG。");

    public static WardrobeDestination Inspect(GameIdentity role, InstanceTarget expected)
    {
        var instance = AppState.Instances.Capture(expected.InstanceId);
        if (role.IsMicrosoft || !AccountService.IsValid(role) || instance != expected || instance.GameRoot.PhysicalKey is null)
            throw new InvalidOperationException("所选角色或实例已变化，请重新选择。");
        if (role.Name.Length is < 1 or > 16 || role.Name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
            throw Unsupported("该角色名无法用于此模组的文件模板");
        if (instance.Loader?.ToLowerInvariant() is not ("fabric" or "forge" or "neoforge"))
            throw Unsupported("此加载器没有已验证的本地皮肤适配");
        var root = instance.GameRoot;
        var mods = RootAccess.Child(root, "mods");
        if (!Directory.Exists(mods) || !Directory.EnumerateFiles(mods, "*.jar").Any(p =>
        {
            var jar = new FileInfo(p);
            if (jar.Name.StartsWith('.') || !jar.Extension.Equals(".jar", StringComparison.OrdinalIgnoreCase) ||
                jar.Attributes.HasFlag(FileAttributes.Hidden) || jar.Length != 222917) return false;
            using var file = File.OpenRead(RootAccess.Child(root, Path.GetRelativePath(root.FullPath, p)));
            return Convert.ToHexStringLower(SHA256.HashData(file)) == JarHash;
        })) throw Unsupported("实际游戏目录未找到已启用的 CustomSkinLoader Universal 15.1");
        var config = RootAccess.Child(root, Path.Combine("CustomSkinLoader", "CustomSkinLoader.json"));
        if (!File.Exists(config) || new FileInfo(config).Length > 1024 * 1024) throw Unsupported("缺少可识别的模组配置");
        var bytes = File.ReadAllBytes(config);
        using var json = JsonDocument.Parse(bytes);
        var cfg = json.RootElement;
        if (!cfg.TryGetProperty("version", out var v) || v.GetString() != "15.1" ||
            !cfg.TryGetProperty("loadlist", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
            throw Unsupported("无法识别模组配置版本或加载顺序");
        var first = list[0];
        if (!first.TryGetProperty("type", out var t) || !string.Equals(t.GetString(), "Legacy", StringComparison.OrdinalIgnoreCase) ||
            !first.TryGetProperty("skin", out var s) || s.GetString() is not string template)
            throw Unsupported("首个皮肤站点不是可确认优先的本地 Legacy 模板");
        template = template.Replace('\\', '/');
        if (!template.StartsWith("LocalSkin/", StringComparison.Ordinal) || !template.EndsWith("/{USERNAME}.png", StringComparison.Ordinal) ||
            template[..^"/{USERNAME}.png".Length].IndexOfAny(['{','}']) >= 0) throw Unsupported("该站点的皮肤路径模板尚未适配");
        var model = first.TryGetProperty("model", out var m) ? m.GetString() : "auto";
        if (model is not ("auto" or "default" or "slim")) throw Unsupported("无法确认该站点的模型配置");
        var relative = Path.Combine("CustomSkinLoader", template.Replace("{USERNAME}", role.Name).Replace('/', Path.DirectorySeparatorChar));
        var dest = new WardrobeDestination(role, instance, relative, model, Digest(bytes),
            !cfg.TryGetProperty("enableTransparentSkin", out var transparent) || transparent.GetBoolean());
        if (!Directory.Exists(Path.GetDirectoryName(dest.FilePath))) throw Unsupported("模组尚未建立模板指定的目录");
        return dest;
    }

    public static WardrobeDestination UndoTarget(GameIdentity role, InstanceTarget instance)
    {
        if (!AccountService.IsValid(role) || role.IsMicrosoft || AppState.Instances.Capture(instance.InstanceId) != instance)
            throw new OperationCanceledException();
        var entries = WardrobeService.Read().InstanceWrites.Values.Where(r => r.AccountId == role.AccountId && r.Uuid == role.Uuid &&
            r.InstanceId == instance.InstanceId && r.RootId == instance.GameRoot.RootId && r.PhysicalKey == instance.GameRoot.PhysicalKey).ToArray();
        if (entries.Length != 1) throw new InvalidOperationException("未找到唯一匹配的原写入记录，请核对角色与实例。");
        var relative = entries[0].Relative;
        if (!relative.StartsWith(Path.Combine("CustomSkinLoader", "LocalSkin") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(relative), role.Name + ".png", StringComparison.OrdinalIgnoreCase))
            throw new IOException("原文件位置与角色不符。");
        return new(role, instance, relative, "", "", false);
    }

    // v15.1 FakeSkinBuffer samples the two unused columns of the right arm against the background.
    // Some texture paths preprocess the arm; accept auto only if both readings select this model.
    private static string AutoModel(byte[] bgra, bool transparentSkin)
    {
        uint Pixel(int x, int y) => BinaryPrimitives.ReadUInt32LittleEndian(bgra.AsSpan((y * 64 + x) * 4));
        var background = Pixel(63, 20);
        bool Matches(uint pixel) => background >> 24 == 0 ? pixel >> 24 == 0 : pixel == background;
        var first = Pixel(40, 16);
        bool blank = first is 0xff000000 or 0xffffffff;
        for (int y = 16; blank && y < 32; y++)
            for (int x = 40; blank && x < 56; x++) blank = Pixel(x, y) == first;
        bool rawSlim = true, processedSlim = true;
        for (int y = 20; y < 32; y++)
            for (int x = 54; x < 56; x++)
            {
                var pixel = Pixel(x, y);
                rawSlim &= Matches(pixel);
                if (!transparentSkin) pixel |= 0xff000000;
                else if (blank) pixel &= 0x00ffffff;
                processedSlim &= Matches(pixel);
            }
        if (rawSlim != processedSlim) throw Unsupported("此纹理在不同的模组处理阶段会得到不同的自动模型");
        return processedSlim ? "slim" : "classic";
    }

    private static string? FileDigest(string path) => File.Exists(path) ? Digest(ReadOriginal(path)) : null;
    private static byte[] ReadOriginal(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > WardrobeService.MaxBytes) throw new IOException("原文件超过可备份大小，已保留现场。");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    public static async Task<string> ChangeAsync(WardrobeDestination selected, WardrobeLook look, bool undo, CancellationToken ct)
    {
        var target = selected.Instance;
        using var lease = await RootAccess.AcquireAsync(Guid.NewGuid(), [target],
            [new RootClaim(target.GameRoot, "", RootScope.GameData, RootAccessMode.Write)], ct);
        void Validate()
        {
            ct.ThrowIfCancellationRequested();
            if ((undo ? UndoTarget(selected.Role, target) : Inspect(selected.Role, target)) != selected) throw new IOException("角色、实例、模组或配置已变更，请重新确认目标。");
        }
        Validate();
        var path = selected.FilePath;
        using var parent = RootAccess.PinChild(target.GameRoot, Path.GetDirectoryName(selected.Relative)!);
        var old = WardrobeService.Read().InstanceWrites.GetValueOrDefault(selected.Key);
        if (old is not null && (old.AccountId != selected.Role.AccountId || old.Uuid != selected.Role.Uuid ||
            old.InstanceId != target.InstanceId || old.RootId != target.GameRoot.RootId || old.Relative != selected.Relative ||
            old.PhysicalKey != target.GameRoot.PhysicalKey)) throw new IOException("该目标文件已有其他角色或实例的写入记录。");
        var current = FileDigest(path);
        if (undo)
        {
            if (old is null) throw new InvalidOperationException("该角色在此位置没有可撤回的衣柜写入。");
            if (current != old.Before)
            {
                if (current != old.After) throw new IOException("文件已在衣柜外更改，已保留现有文件及原备份。");
                if (old.Before is null) { Guard(current); File.Delete(path); }
                else
                {
                    var backup = ReadOriginal(WardrobeService.Blob("backups", old.Before));
                    if (Digest(backup) != old.Before) throw new IOException("原文件备份校验失败。");
                    await WardrobeService.WriteFileAsync(path, backup, true, ct, () => Guard(current));
                }
            }
            if (FileDigest(path) != old.Before) throw new IOException("撤回后文件核对失败，请保留备份。");
            WardrobeService.Update(book => book.InstanceWrites.Remove(selected.Key));
            return old.Before is null ? "已撤回本次新建的实例皮肤文件。" : "已恢复并核对实例原文件。";
        }
        if (selected.SiteModel != "auto" && (selected.SiteModel == "slim") != (look.Model == "slim"))
            throw Unsupported("站点固定模型与所选模型不符");
        var bytes = await WardrobeService.VerifiedAsync(look, ct);
        if (selected.SiteModel == "auto" && AutoModel((await WardrobeService.DecodeAsync(bytes, ct)).pixels, selected.TransparentSkin) != look.Model)
            throw Unsupported("此纹理的自动模型与试穿模型不符");
        var after = Digest(bytes);
        Validate();
        void Guard(string? expected)
        {
            Validate();
            if (FileDigest(path) != expected) throw new IOException("实例文件已改变，已保留现场。");
        }
        Guard(current);
        if (old is not null && (old.LookId != look.Id || old.After != after || (current != old.Before && current != after)))
            throw new IOException("请先撤回该位置上一次写入，再更换外观。外部更改会保留。");
        if (old is null)
        {
            if (WardrobeService.Read().InstanceWrites.Values.Any(r => r.InstanceId == target.InstanceId && r.AccountId == selected.Role.AccountId))
                throw new IOException("此角色在该实例的旧位置仍有写入记录，请先撤回。");
            if (current is not null)
            {
                var backup = WardrobeService.Blob("backups", current);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                if (!File.Exists(backup))
                {
                    try { await WardrobeService.WriteFileAsync(backup, ReadOriginal(path), false, ct); }
                    catch (IOException) when (File.Exists(backup)) { }
                }
                if (FileDigest(backup) != current) throw new IOException("实例原文件备份校验失败。");
            }
            Guard(current);
            var record = new WardrobeWrite(target.InstanceId, target.GameRoot.RootId, target.GameRoot.PhysicalKey!, selected.Relative,
                selected.Role.AccountId, selected.Role.Uuid, current, after, look.Id);
            WardrobeService.Update(book => book.InstanceWrites.Add(selected.Key, record));
        }
        if (current != after) await WardrobeService.WriteFileAsync(path, bytes, current is not null, ct, () => Guard(current));
        if (FileDigest(path) != after) throw new IOException("实例写入待核对，请保留原文件备份。");
        return $"已写入并核对「{target.DisplayName}」的文件。{(selected.SiteModel == "auto" ? "已核对站点的自动模型。" : "")}可在游戏内查看。";
    }
}
