using System.Security.Cryptography;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace LinxLauncher.Services;

public static class WardrobeService
{
    internal const int MaxBytes = 4 * 1024 * 1024;
    internal static string Root => Path.Combine(Paths.AppData, "wardrobe");
    private static string Index => Path.Combine(Root, "wardrobe.json");
    // Decoded BGRA hashes of Assets/Skins. An imported copy shares the same look and metadata.
    private static readonly WardrobeLook Steve = new("4ef745b76c2e0ee74d19650ef33a72eeb73a8a4c35f02bd94fa9322d557b986d", "classic", 64, "Steve");
    private static readonly WardrobeLook Alex = new("96f49f03ddad21776ac34eec3f26158a66f630138ab88c8bf135c41e9c8fe079", "slim", 64, "Alex");
    public static event Action<string>? DisplayChanged;

    internal static WardrobeBook Read() => AtomicJsonStore.Read(Index, WardrobeJsonContext.Default.WardrobeBook) is { } book ? Check(book) : new();

    private static WardrobeBook Check(WardrobeBook? book) => book is { Schema: 1, Looks: not null, Display: not null,
        Migrated: not null, InstanceWrites: not null, PendingProfiles: not null, ConfirmedProfiles: not null } ? book : throw new InvalidDataException("衣柜索引无法读取。");

    internal static void Update(Action<WardrobeBook> edit)
    {
        Directory.CreateDirectory(Root);
        AtomicJsonStore.Update(Index, WardrobeJsonContext.Default.WardrobeBook, existing =>
        {
            var book = existing is null ? new WardrobeBook() : Check(existing);
            edit(book);
            return book;
        });
    }

    public static IReadOnlyList<WardrobeLook> List() => Read().Looks.Values.Concat([Steve, Alex])
        .DistinctBy(look => look.Id).OrderByDescending(x => x.Favorite)
        .ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(x => x.Id, StringComparer.Ordinal)
        .ToArray();

    internal static WardrobeLook Default(string model) => model == "slim" ? Alex : Steve;
    private static WardrobeLook? FindLook(WardrobeBook book, string id) => book.Looks.GetValueOrDefault(id)
        ?? (id == Steve.Id ? Steve : id == Alex.Id ? Alex : null);
    internal static WardrobeLook? Bound(string accountId, WardrobeBook book) =>
        book.Display.TryGetValue(accountId, out var id) ? FindLook(book, id) : null;

    internal static string PathOf(WardrobeLook look)
    {
        var stored = Blob("textures", look.Texture);
        if (File.Exists(stored)) return stored;
        if (look.Texture == Steve.Texture) return SkinService.DefaultSkinPath(Steve.Model);
        if (look.Texture == Alex.Texture) return SkinService.DefaultSkinPath(Alex.Model);
        return stored;
    }

    internal static string Blob(string directory, string hash)
    {
        if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException("衣柜资源标识无效。");
        return Path.Combine(Root, directory, hash + ".png");
    }

    internal static async Task<byte[]> ReadBytesAsync(string path, CancellationToken ct)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length is <= 0 or > MaxBytes) throw new InvalidDataException("皮肤文件应为 4 MiB 以内的 PNG。");
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, ct);
        return bytes;
    }

    internal static async Task<(string hash, int height)> IdentifyAsync(byte[] png, CancellationToken ct)
    {
        var (pixels, height) = await DecodeAsync(png, ct);
        return (Convert.ToHexStringLower(SHA256.HashData(pixels)), height);
    }

    internal static async Task<(byte[] pixels, int height)> DecodeAsync(byte[] png, CancellationToken ct)
    {
        if (png.Length > MaxBytes || !png.AsSpan().StartsWith(new byte[] {137,80,78,71,13,10,26,10}))
            throw new InvalidDataException("请选择 PNG 格式的皮肤。");
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(png);
            await writer.StoreAsync().AsTask(ct);
            writer.DetachStream();
        }
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.PngDecoderId, stream).AsTask(ct);
        if (decoder.PixelWidth != 64 || decoder.PixelHeight is not (32 or 64) || decoder.FrameCount != 1)
            throw new InvalidDataException("皮肤必须是 64×64 或 64×32 的单帧 PNG。");
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(ct);
        return (data.DetachPixelData(), (int)decoder.PixelHeight);
    }

    internal static async Task WriteFileAsync(string dest, byte[] bytes, bool replace, CancellationToken ct, Action? checkTarget = null)
    {
        string parent = Path.GetDirectoryName(dest)!;
        string temp = Path.Combine(parent, ".wardrobe-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await stream.WriteAsync(bytes, ct);
                stream.Flush(true);
            }
            ct.ThrowIfCancellationRequested();
            checkTarget?.Invoke();
            File.Move(temp, dest, replace);
        }
        finally { File.Delete(temp); }
    }

    internal static async Task<byte[]> VerifiedAsync(WardrobeLook look, CancellationToken ct)
    {
        var bytes = await ReadBytesAsync(PathOf(look), ct);
        var (hash, height) = await IdentifyAsync(bytes, ct);
        if (hash != look.Texture || height != look.Height) throw new InvalidDataException("衣柜原图校验失败，请重新导入。");
        return bytes;
    }

    internal static async Task<WardrobeLook> StoreAsync(byte[] png, string model, string name, CancellationToken ct, Action? validate = null)
    {
        var (hash, height) = await IdentifyAsync(png, ct);
        if (model is not ("classic" or "slim") || (height == 32 && model == "slim")) throw new InvalidDataException("旧版 64×32 皮肤仅支持 Classic。");
        var look = new WardrobeLook(hash, model, height, CheckedName(name));
        var dest = Blob("textures", hash);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        if (!File.Exists(dest))
        {
            try { await WriteFileAsync(dest, png, false, ct); }
            catch (IOException) when (File.Exists(dest)) { /* Another import installed this texture. */ }
        }
        await VerifiedAsync(look, ct);
        ct.ThrowIfCancellationRequested();
        Update(book =>
        {
            ct.ThrowIfCancellationRequested();
            validate?.Invoke();
            if (!book.Looks.TryAdd(look.Id, look)) look = book.Looks[look.Id];
        });
        return look;
    }

    public static async Task<WardrobeLook> ImportAsync(string path, string model, string name, CancellationToken ct) =>
        await StoreAsync(await ReadBytesAsync(path, ct), model, name, ct);

    private static string CheckedName(string name) => name.Trim().Length is > 0 and <= 120 ? name.Trim()
        : throw new ArgumentException("皮肤名称须为 1 至 120 个字符。");

    public static void Edit(WardrobeLook look, string name, bool favorite) => Update(book =>
    {
        var current = FindLook(book, look.Id) ?? throw new InvalidOperationException("皮肤已移除。");
        book.Looks[look.Id] = current with { Name = CheckedName(name), Favorite = favorite };
    });

    internal static string? LegacyPath(GameAccount account)
    {
        var file = account.SkinFile;
        if (string.IsNullOrWhiteSpace(file)) return null;
        if (Path.GetFileName(file) != file || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !file.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("旧皮肤路径无效，请重新导入。");
        var path = Path.Combine(Paths.SkinsDir, file);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("旧皮肤为链接，请手动导入。");
        return path;
    }

    public static async Task MigrateAsync(GameAccount account, CancellationToken ct)
    {
        var identity = AccountService.IdentityOf(account);
        GameAccount Current()
        {
            var current = AccountService.Store.FindById(account.Id);
            return current is not null && AccountService.IdentityOf(current) == identity
                ? current : throw new OperationCanceledException();
        }
        void ValidateAccount()
        {
            var current = Current();
            if (current.SkinRevision != account.SkinRevision || current.SkinFile != account.SkinFile || current.SkinModel != account.SkinModel)
                throw new OperationCanceledException();
        }
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(Current().SkinFile)) return;
        ValidateAccount();
        var file = LegacyPath(account);
        if (file is null) return;
        var bytes = await ReadBytesAsync(file, ct);
        var (_, height) = await IdentifyAsync(bytes, ct);
        var look = await StoreAsync(bytes, height == 32 ? "classic" : Default(account.SkinModel).Model, account.Name, ct, ValidateAccount);
        var original = await ReadBytesAsync(file, ct);
        if (!bytes.AsSpan().SequenceEqual(original))
            throw new IOException("迁移期间旧皮肤发生变化，请重试。");
        Update(book =>
        {
            ct.ThrowIfCancellationRequested();
            ValidateAccount();
            if (book.Migrated.TryGetValue(account.Id, out var previous) && previous != look.Id)
                throw new IOException("旧皮肤与已记录的迁移内容不同，请核对原件。");
            if (book.Migrated.TryAdd(account.Id, look.Id)) book.Display.TryAdd(account.Id, look.Id);
        });
        var stored = Read();
        if (stored.Migrated.GetValueOrDefault(account.Id) != look.Id || FindLook(stored, look.Id) is not { } saved)
            throw new IOException("旧皮肤关联尚未保存。");
        await VerifiedAsync(saved, ct);
        ct.ThrowIfCancellationRequested();
        var detached = account.Clone();
        detached.SkinFile = null;
        detached.SkinSource = null;
        // Touch checks the captured generation and skin revision before clearing only the legacy link.
        AccountService.Save(detached);
        DisplayChanged?.Invoke(account.Id);
    }

    public static void Bind(GameIdentity target, WardrobeLook look) => ChangeDisplay(target, look);
    public static void ResetDisplay(GameIdentity target) => ChangeDisplay(target, Default(AccountService.Store.FindById(target.AccountId)?.SkinModel ?? "classic"));
    private static void ChangeDisplay(GameIdentity target, WardrobeLook look)
    {
        Update(book =>
        {
            if (!AccountService.IsValid(target)) throw new OperationCanceledException();
            if (FindLook(book, look.Id) is null) throw new InvalidOperationException("皮肤已移除。");
            book.Display[target.AccountId] = look.Id;
        });
        DisplayChanged?.Invoke(target.AccountId);
    }

    public static void Unbind(string accountId)
    {
        Update(book => { book.Display.Remove(accountId); });
        DisplayChanged?.Invoke(accountId);
    }

    public static async Task ExportAsync(WardrobeLook look, string destination, CancellationToken ct)
    {
        if (Path.GetFullPath(destination).StartsWith(Path.GetFullPath(Root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("请将皮肤导出到衣柜数据目录之外。");
        await WriteFileAsync(destination, await VerifiedAsync(look, ct), true, ct);
    }
}
