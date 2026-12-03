using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace LinxLauncher.Services;

/// <summary>
/// 一个游戏账户。
///
/// 微软账户：Name / Uuid 来自角色档案，AccessToken + RefreshToken 用来进游戏和续期。
/// 离线账户：只有名字，Uuid 按 Java 的 OfflinePlayer 规则算（同 HMCL / PCL2）。
/// 两种账户都能挂一张皮肤（64×64 PNG，本地皮肤库），头像由这张皮肤实时渲染。
/// </summary>
public sealed class GameAccount
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n");

    /// <summary>"microsoft" 或 "offline"。</summary>
    public string Kind { get; set; } = "offline";

    public string Name { get; set; } = "";

    /// <summary>32 位无横线小写 UUID；离线账户为空，由 <see cref="EffectiveUuid"/> 现算。</summary>
    public string? Uuid { get; set; }

    public string? AccessToken { get; set; }
    public string? RefreshToken { get; set; }
    public string? Xuid { get; set; }

    [JsonIgnore]
    internal Guid Generation { get; set; } = Guid.NewGuid();

    [JsonIgnore]
    internal SemaphoreSlim RefreshGate { get; set; } = new(1, 1);

    [JsonIgnore]
    internal long TokenRevision { get; set; }

    [JsonIgnore]
    internal long SkinRevision { get; set; }
    public DateTime? ExpiresAt { get; set; }

    /// <summary>"classic" 或 "slim"（细手臂）。</summary>
    public string SkinModel { get; set; } = "classic";

    /// <summary>皮肤库里的文件名（不含目录）。为空表示还没设置皮肤。</summary>
    public string? SkinFile { get; set; }

    /// <summary>皮肤来源："local"（自己导入）/ "mojang"（从正版账号拉下来的）。</summary>
    public string? SkinSource { get; set; }

    public DateTime AddedAt { get; set; } = DateTime.Now;

    [JsonIgnore]
    public bool IsMicrosoft => string.Equals(Kind, "microsoft", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public string KindText => IsMicrosoft ? "正版账号" : "离线账号";

    [JsonIgnore]
    public string ModelText => SkinModel == "slim" ? "Slim · 细手臂" : "Classic · 经典";

    /// <summary>进游戏 / 显示用的 UUID：正版用档案里的，离线按名字算。</summary>
    [JsonIgnore]
    public string EffectiveUuid => IsMicrosoft ? NormalizeUuid(Uuid) : OfflineUuid(Name);

    /// <summary>皮肤 PNG 的完整路径；没设置或文件被删了返回空串。</summary>
    [JsonIgnore]
    public string SkinPath
    {
        get
        {
            if (string.IsNullOrWhiteSpace(SkinFile)) return "";
            var full = Path.Combine(Paths.SkinsDir, SkinFile!);
            return File.Exists(full) ? full : "";
        }
    }

    [JsonIgnore]
    public bool HasSkin => SkinPath.Length > 0;

    /// <summary>令牌还能不能直接用（留 2 分钟余量）。</summary>
    [JsonIgnore]
    public bool HasUsableToken =>
        IsMicrosoft && !string.IsNullOrWhiteSpace(AccessToken) && AccessToken != "0" &&
        ExpiresAt is { } exp && exp > DateTime.Now.AddMinutes(2);

    /// <summary>Java 的 OfflinePlayer UUID（nameUUIDFromBytes("OfflinePlayer:" + name)）。</summary>
    public static string OfflineUuid(string name)
    {
        try
        {
            using var md5 = MD5.Create();
            var hash = md5.ComputeHash(Encoding.UTF8.GetBytes("OfflinePlayer:" + (name ?? "")));
            hash[6] = (byte)((hash[6] & 0x0F) | 0x30);   // version 3
            hash[8] = (byte)((hash[8] & 0x3F) | 0x80);   // variant
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        catch
        {
            return "";
        }
    }

    /// <summary>正版 UUID 从接口拿到时可能带横线，统一去掉。</summary>
    public static string NormalizeUuid(string? uuid) =>
        string.IsNullOrWhiteSpace(uuid) ? "" : uuid!.Replace("-", "").Trim().ToLowerInvariant();

    // Strings are immutable. Clones intentionally share only the per-role refresh lock.
    public GameAccount Clone() => (GameAccount)MemberwiseClone();
}

/// <summary>accounts.json 的磁盘格式。</summary>
public sealed class AccountBook
{
    public int SchemaVersion { get; set; }
    public Guid Revision { get; set; }
    public string? CurrentId { get; set; }
    public List<GameAccount> Accounts { get; set; } = new();
}

/// <summary>只发布已落盘的账号表。调用方拿到的是独立副本。</summary>
public sealed class AccountStore
{
    private static readonly Lazy<AccountStore> Shared = new(Load);
    internal readonly object Gate = new();
    private AccountBook _book = new();
    private long _loginAttempt;
    private long _selectionRevision;

    public string? LoadError { get; private set; }
    public static AccountStore Instance => Shared.Value;
    public List<GameAccount> Accounts { get { lock (Gate) return _book.Accounts.Select(a => a.Clone()).ToList(); } }
    public string? CurrentId { get { lock (Gate) return _book.CurrentId; } }
    public GameAccount? Current { get { lock (Gate) return FindById(_book.CurrentId); } }
    public event Action? Changed;

    private static AccountBook ReadBook()
    {
        try
        {
            return Json.Parse<AccountBook>(File.ReadAllText(Paths.AccountsFile))
                ?? throw new IOException("账号列表无法读取，原文件已保留。");
        }
        catch (System.Text.Json.JsonException) { throw new IOException("账号文件格式有误，原文件已保留。"); }
    }

    public static AccountStore Load()
    {
        try { return LoadCore(); }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException or InvalidDataException)
        {
            return new AccountStore { LoadError = "无法读取或保存游戏账号列表。请检查账号文件与目录权限后重新打开启动器。" };
        }
    }

    private static AccountStore LoadCore()
    {
        var store = new AccountStore();
        bool exists = File.Exists(Paths.AccountsFile);
        var book = exists ? ReadBook() : new AccountBook();
        store._book = book;
        if (book.SchemaVersion > 1) throw new InvalidDataException("请使用支持此账号列表的启动器版本。");
        if (book.Accounts == null || book.Accounts.Any(a => a == null)) throw new InvalidDataException("账号列表损坏。");
        bool dirty = book.SchemaVersion == 0;
        // 旧版本每次创建 accounts.json 都已迁移。已存在的列表（包括空列表）优先于旧设置。
        if (!exists)
        {
            var s = AppState.Settings;
            var offline = new GameAccount { Name = string.IsNullOrWhiteSpace(s.PlayerName) ? "Steve" : s.PlayerName.Trim() };
            book.Accounts.Add(offline);
            book.CurrentId = offline.Id;
            if (Guid.TryParse(s.MsUuid, out var uuid) && !string.IsNullOrEmpty(s.MsRefreshToken))
            {
                var ms = new GameAccount { Kind = "microsoft", Name = s.MsName ?? "Player", Uuid = uuid.ToString("N"),
                    AccessToken = s.MsAccessToken, RefreshToken = s.MsRefreshToken, ExpiresAt = s.MsExpiresAt };
                book.Accounts.Add(ms);
                if (s.UseMsAccount) book.CurrentId = ms.Id;
            }
        }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var account in book.Accounts)
        {
            if (string.IsNullOrWhiteSpace(account.Id) || !ids.Add(account.Id))
            {
                account.Id = Guid.NewGuid().ToString("N");
                ids.Add(account.Id);
                dirty = true;
            }
        }
        if (book.CurrentId != null && !ids.Contains(book.CurrentId) || book.CurrentId == null && ids.Count > 0)
        {
            book.CurrentId = book.Accounts.FirstOrDefault()?.Id;
            dirty = true;
        }
        if (dirty) store.Publish(book.Accounts, book.CurrentId, exists);
        var settings = AppState.Settings;
        if (settings.MsRefreshToken != null || settings.MsAccessToken != null || settings.MsUuid != null)
        {
            // The migration marker is already durable. A failed legacy cleanup is retried on the next load.
            settings.MsRefreshToken = settings.MsAccessToken = settings.MsUuid = null;
            settings.MsExpiresAt = null;
            SettingsService.Save();
        }
        return store;
    }

    // Serialize local writers and reject an outdated process before replacing the book.
    private void Publish(List<GameAccount> accounts, string? currentId, bool expectedFile = true, CancellationToken ct = default)
    {
        if (LoadError != null) throw new IOException(LoadError);
        Directory.CreateDirectory(Paths.AppData);
        using var writer = new FileStream(Paths.AccountsFile + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        bool exists = File.Exists(Paths.AccountsFile);
        if (exists != expectedFile || exists && ReadBook().Revision != _book.Revision)
            throw new IOException("另一个启动器已更新账号。请重新打开账号列表所在的启动器。");
        var next = new AccountBook { SchemaVersion = 1, Revision = Guid.NewGuid(), CurrentId = currentId, Accounts = accounts };
        string temp = Paths.AccountsFile + ".tmp";
        try
        {
            File.WriteAllText(temp, Json.Write(next));
            ct.ThrowIfCancellationRequested();
            File.Move(temp, Paths.AccountsFile, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        _book = next;
    }

    public GameAccount? FindById(string? id)
    {
        lock (Gate) return _book.Accounts.Find(a => a.Id == id)?.Clone();
    }

    internal (long Attempt, long Selection) BeginLogin()
    {
        lock (Gate) return (++_loginAttempt, _selectionRevision);
    }

    internal void CheckLogin((long Attempt, long Selection) ticket, GameIdentity? expected)
    {
        if (ticket.Attempt != _loginAttempt || (expected == null ? ticket.Selection != _selectionRevision : !Matches(expected)))
            throw new OperationCanceledException("游戏账号操作已失效。");
    }

    internal bool Matches(GameIdentity identity)
    {
        lock (Gate) return _book.Accounts.Any(a => a.Id == identity.AccountId && a.Generation == identity.Generation);
    }

    internal GameAccount Put(GameAccount account, bool select, CancellationToken ct = default)
    {
        lock (Gate)
        {
            var accounts = _book.Accounts.ToList();
            var index = accounts.FindIndex(a => a.Id == account.Id);
            if (index < 0) accounts.Add(account.Clone());
            else accounts[index] = account.Clone();
            Publish(accounts, select ? account.Id : _book.CurrentId, ct: ct);
            if (select) _selectionRevision++;
        }
        Changed?.Invoke();
        return account;
    }

    public void SetCurrent(string id)
    {
        lock (Gate)
        {
            if (id == _book.CurrentId || !_book.Accounts.Any(a => a.Id == id)) return;
            Publish(_book.Accounts, id);
            _selectionRevision++;
        }
        Changed?.Invoke();
    }

    public void Remove(string id)
    {
        lock (Gate)
        {
            var accounts = _book.Accounts.Where(a => a.Id != id).ToList();
            if (accounts.Count == _book.Accounts.Count) return;
            Publish(accounts, id == _book.CurrentId ? accounts.FirstOrDefault()?.Id : _book.CurrentId);
            // 添加流程此时还不知道浏览器选了哪个 UUID。删除任意账号使在途添加请求作废。
            _selectionRevision++;
        }
        Changed?.Invoke();
    }

    public void Touch(GameAccount edited)
    {
        lock (Gate)
        {
            var stored = FindById(edited.Id);
            if (stored == null || edited.Generation != stored.Generation || edited.SkinRevision != stored.SkinRevision)
                throw new OperationCanceledException("该角色或皮肤已变更，请重新选择。");
            stored.SkinFile = edited.SkinFile;
            stored.SkinSource = edited.SkinSource;
            stored.SkinModel = edited.SkinModel;
            stored.SkinRevision++;
            Put(stored, false);
            edited.SkinRevision = stored.SkinRevision;
        }
    }
}
