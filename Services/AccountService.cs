using System.IO;
using System.Net.Http;
using Microsoft.UI.Xaml.Media;

namespace LinxLauncher.Services;

public sealed record GameIdentity(string AccountId, string Name, string Uuid, bool IsMicrosoft, Guid Generation);

// A class deliberately has no generated ToString which could include a credential.
public sealed class GameCredentials
{
    internal GameCredentials(GameAccount account)
    {
        Identity = AccountService.IdentityOf(account);
        AccessToken = account.IsMicrosoft ? account.AccessToken! : "0";
        ExpiresAt = account.ExpiresAt;
        Xuid = account.IsMicrosoft ? account.Xuid ?? "" : "";
    }

    public GameIdentity Identity { get; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string AccessToken { get; }
    public string UserType => Identity.IsMicrosoft ? "msa" : "legacy";
    public string Xuid { get; }
    public DateTime? ExpiresAt { get; }
    public bool IsUsable => !Identity.IsMicrosoft || ExpiresAt > DateTime.Now.AddMinutes(2);
    public string ClientId => Identity.IsMicrosoft ? MsAuthService.ClientId : "";
}

public sealed class GameReauthenticationRequiredException(string message) : Exception(message) { }

public static class AccountService
{
    public static AccountStore Store => AccountStore.Instance;
    public static GameAccount? Current => Store.Current;
    public static bool IsMicrosoft => Current?.IsMicrosoft == true;
    public static string DisplayName => Current?.Name ?? "未选择游戏角色";
    public static string Uuid => Current?.EffectiveUuid ?? "";
    public static string AvatarCacheFile => Path.Combine(Paths.AppData, "ms-avatar.png");

    internal static GameIdentity IdentityOf(GameAccount account) =>
        new(account.Id, account.Name, account.EffectiveUuid, account.IsMicrosoft, account.Generation);
    public static GameIdentity? Capture(string accountId) => Store.FindById(accountId) is { } a ? IdentityOf(a) : null;
    public static GameIdentity? CaptureCurrent() => Current is { } a ? IdentityOf(a) : null;
    public static bool IsValid(GameIdentity identity) => Store.Matches(identity);

    private static GameAccount Require(GameIdentity identity)
    {
        var a = Store.FindById(identity.AccountId);
        if (a == null || a.Generation != identity.Generation) throw new OperationCanceledException("该游戏角色已变更或移除。");
        return a;
    }

    public static Task<GameCredentials> ResolveForLaunchAsync(GameIdentity identity, CancellationToken ct) =>
        ResolveAsync(identity, false, ct);

    internal static async Task<GameCredentials> ResolveAsync(GameIdentity identity, bool forceRefresh, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var account = Require(identity);
        if (!account.IsMicrosoft) return new GameCredentials(account);
        if (!Guid.TryParse(account.Uuid, out _)) throw new GameReauthenticationRequiredException("保存的正版角色 UUID 无效。");
        if (!forceRefresh && account.HasUsableToken) return new GameCredentials(account);
        var gate = account.RefreshGate;
        await gate.WaitAsync(ct);
        try
        {
            var latest = Require(identity);
            if (latest.HasUsableToken && (!forceRefresh || latest.TokenRevision != account.TokenRevision))
                return new GameCredentials(latest);
            if (string.IsNullOrWhiteSpace(latest.RefreshToken)) throw new GameReauthenticationRequiredException("请重新登录此 Microsoft 角色。");
            MsAccount? refreshed;
            try { refreshed = await MsAuthService.RefreshAsync(latest.RefreshToken, ct); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { throw new GameReauthenticationRequiredException("Microsoft 续期超时。"); }
            catch (Exception ex) when (ex is IOException or HttpRequestException or System.Text.Json.JsonException)
            { throw new GameReauthenticationRequiredException("暂时无法验证此 Microsoft 角色。"); }
            lock (Store.Gate)
            {
                ct.ThrowIfCancellationRequested();
                latest = Require(identity);
                if (refreshed == null || !refreshed.IsUsable || GameAccount.NormalizeUuid(refreshed.Uuid) != identity.Uuid)
                    throw new GameReauthenticationRequiredException("未取得这个角色的有效授权，请重新登录。");
                CopyTokens(latest, refreshed);
                Store.Put(latest, false, ct);
                return new GameCredentials(latest);
            }
        }
        finally { gate.Release(); }
    }

    public static async Task<(string name, string uuid, string token)> ResolveForLaunchAsync(CancellationToken ct)
    {
        var target = CaptureCurrent() ?? throw new InvalidOperationException("请先添加游戏角色。");
        var result = await ResolveForLaunchAsync(target, ct);
        return (result.Identity.Name, result.Identity.Uuid, result.AccessToken);
    }

    public static GameAccount AddOffline(string name)
    {
        name = string.IsNullOrWhiteSpace(name) ? "Steve" : name.Trim();
        lock (Store.Gate)
        {
            var account = Store.Accounts.Find(a => !a.IsMicrosoft && a.Name == name) ?? new GameAccount { Name = name };
            Store.Put(account, true);
            SyncLegacySettings();
            return account;
        }
    }

    // Old MainWindow callers start a device-code flow before calling Apply. Tie that entry to its own cancellation/attempt.
    private sealed record LoginAttempt(long Attempt, long Selection, CancellationToken Token);
    private static readonly AsyncLocal<LoginAttempt?> LegacyAttempt = new();
    internal static void BeginLegacyLogin(CancellationToken ct)
    {
        var ticket = Store.BeginLogin();
        LegacyAttempt.Value = new(ticket.Attempt, ticket.Selection, ct);
    }

    public static GameAccount Apply(MsAccount account)
    {
        var attempt = LegacyAttempt.Value ?? throw new OperationCanceledException("请重新开始登录。");
        LegacyAttempt.Value = null;
        return CompleteLogin((attempt.Attempt, attempt.Selection), null, account, attempt.Token);
    }

    internal static GameAccount CompleteLogin((long Attempt, long Selection) ticket, GameIdentity? expected, MsAccount result, CancellationToken ct)
    {
        lock (Store.Gate)
        {
            ct.ThrowIfCancellationRequested();
            Store.CheckLogin(ticket, expected);
            if (!result.IsUsable || string.IsNullOrWhiteSpace(result.Name) || !Guid.TryParse(result.Uuid, out var uuid))
                throw new InvalidDataException("Microsoft 未返回有效的游戏角色。");
            var id = uuid.ToString("N");
            if (expected != null && (!expected.IsMicrosoft || expected.Uuid != id))
                throw new InvalidDataException($"需要角色「{expected.Name}」，此次登录的是「{result.Name}」。");
            var account = expected != null ? Require(expected) : Store.Accounts.Find(a => a.IsMicrosoft && a.EffectiveUuid == id);
            account ??= new GameAccount { Kind = "microsoft", SkinModel = result.SkinVariant == "slim" ? "slim" : "classic" };
            account.Generation = Guid.NewGuid();
            CopyTokens(account, result);
            account.RefreshToken = result.RefreshToken;
            Store.Put(account, expected == null, ct);
            Store.BeginLogin(); // Consume this result exactly once.
            SyncLegacySettings();
            return account;
        }
    }

    private static void CopyTokens(GameAccount account, MsAccount result)
    {
        account.Name = result.Name;
        account.Uuid = GameAccount.NormalizeUuid(result.Uuid);
        account.AccessToken = result.AccessToken;
        if (!string.IsNullOrWhiteSpace(result.RefreshToken)) account.RefreshToken = result.RefreshToken;
        account.ExpiresAt = result.ExpiresAt;
        account.Xuid = result.Xuid ?? account.Xuid;
        account.TokenRevision++;
    }

    public static void SetCurrent(string accountId)
    {
        lock (Store.Gate) { Store.SetCurrent(accountId); SyncLegacySettings(); }
    }

    public static bool RenameCurrentOffline(string name)
    {
        if (CaptureCurrent() is not { IsMicrosoft: false } role) return false;
        try { RenameOffline(role, name); return true; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
        {
            // The general settings page may already have saved the draft to the old field.
            SyncLegacySettings();
            return false;
        }
    }

    public static void RenameOffline(GameIdentity role, string name)
    {
        name = name.Trim();
        lock (Store.Gate)
        {
            var a = Require(role);
            if (a.IsMicrosoft || name.Length == 0 || a.Name == name) return;
            if (Store.Accounts.Any(other => other.Id != a.Id && !other.IsMicrosoft && other.Name == name))
                throw new InvalidDataException("已有同名离线角色，请选择其他名字。");
            a.Name = name;
            a.Uuid = GameAccount.OfflineUuid(name);
            a.Generation = Guid.NewGuid();
            Store.Put(a, false);
            SyncLegacySettings();
        }
    }

    public static void UseOffline()
    {
        if (Store.Accounts.Find(a => !a.IsMicrosoft) is { } a) SetCurrent(a.Id);
        else AddOffline(AppState.Settings.PlayerName ?? "Steve");
    }

    public static void SwitchToMicrosoft()
    {
        if (Store.Accounts.Find(a => a.IsMicrosoft) is { } a) SetCurrent(a.Id);
    }

    public static void Logout() { if (Current is { IsMicrosoft: true } a) Remove(a.Id); }
    public static void Remove(string accountId)
    {
        lock (Store.Gate) { Store.Remove(accountId); SyncLegacySettings(); }
    }

    public static void Save(GameAccount account) => Store.Touch(account);
    public static Task<string?> EnsureAvatarAsync(CancellationToken ct) => Task.FromResult<string?>(null);
    public static Task<ImageSource?> GetAvatarAsync(int size = 60)
    {
        var a = Current;
        return SkinService.RenderAvatarAsync(a?.SkinPath, size, a?.SkinModel ?? "classic");
    }

    internal static void SyncLegacySettings()
    {
        var a = Current;
        var s = AppState.Settings;
        s.UseMsAccount = a?.IsMicrosoft == true;
        s.MsName = a?.IsMicrosoft == true ? a.Name : null;
        s.MsUuid = null;
        s.MsAccessToken = null;
        s.MsRefreshToken = null;
        s.MsExpiresAt = null;
        if (a?.IsMicrosoft == false) s.PlayerName = a.Name;
        SettingsService.Save();
    }
}
