using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LinxLauncher.Services;

internal static class WardrobeOfficial
{
    private const string ProfileUrl = "https://api.minecraftservices.com/minecraft/profile";
    private sealed record Profile(Uri? Texture, string Model);

    private static async Task<Profile> ProfileAsync(GameIdentity identity, string token, CancellationToken ct)
    {
        if (!identity.IsMicrosoft || !AccountService.IsValid(identity)) throw new OperationCanceledException();
        using var req = new HttpRequestMessage(HttpMethod.Get, ProfileUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await Http.Client.SendAsync(req, ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        var root = doc.RootElement;
        if (!Guid.TryParse(root.GetProperty("id").GetString(), out var actual) ||
            !Guid.TryParse(identity.Uuid, out var expected) || actual != expected || !AccountService.IsValid(identity))
            throw new InvalidOperationException("返回的 Microsoft 游戏档案与所选角色不符。");
        foreach (var skin in root.GetProperty("skins").EnumerateArray())
        {
            if (skin.GetProperty("state").GetString() != "ACTIVE") continue;
            var model = skin.GetProperty("variant").GetString()?.ToLowerInvariant();
            var uri = new Uri(skin.GetProperty("url").GetString()!);
            if (model is not ("slim" or "classic") || uri.Host != "textures.minecraft.net" || !uri.IsDefaultPort ||
                uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0) throw new InvalidDataException("无法识别官方档案中的皮肤。");
            return new(new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri, model);
        }
        return new(null, "classic");
    }

    private static async Task<byte[]> TextureAsync(Profile profile, CancellationToken ct)
    {
        if (profile.Texture is null) throw new InvalidOperationException("该角色未设置官方皮肤。");
        using var response = await Http.Client.GetAsync(profile.Texture, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(WardrobeService.MaxBytes, ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    public static async Task<WardrobeLook> ImportAsync(GameCredentials credentials, CancellationToken ct)
    {
        var identity = credentials.Identity;
        var profile = await ProfileAsync(identity, credentials.AccessToken, ct);
        var bytes = await TextureAsync(profile, ct);
        ct.ThrowIfCancellationRequested();
        return await WardrobeService.StoreAsync(bytes, profile.Model, identity.Name, ct, () =>
        {
            if (!AccountService.IsValid(identity)) throw new OperationCanceledException();
        });
    }

    public static async Task<string> ApplyAsync(GameCredentials credentials, WardrobeLook look, bool checkOnly, CancellationToken ct)
    {
        var identity = credentials.Identity;
        var bytes = await WardrobeService.VerifiedAsync(look, ct);
        var (hash, _) = await WardrobeService.IdentifyAsync(bytes, ct);
        var key = identity.AccountId + "/" + Guid.Parse(identity.Uuid).ToString("N");
        var locks = Path.Combine(WardrobeService.Root, "profiles");
        Directory.CreateDirectory(locks);
        using var gate = new FileStream(Path.Combine(locks, Guid.Parse(identity.Uuid).ToString("N") + ".lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        async Task<bool> MatchesAsync()
        {
            var profile = await ProfileAsync(identity, credentials.AccessToken, ct);
            return profile.Texture is not null && profile.Model == look.Model &&
                (await WardrobeService.IdentifyAsync(await TextureAsync(profile, ct), ct)).hash == hash;
        }
        void Mark(bool pending, bool confirmed = false) => WardrobeService.Update(book =>
        {
            ct.ThrowIfCancellationRequested();
            if (!AccountService.IsValid(identity)) throw new OperationCanceledException();
            if (confirmed) book.ConfirmedProfiles[key] = new(look.Id, DateTimeOffset.UtcNow);
            if (pending) book.PendingProfiles[key] = look.Id;
            else if (book.PendingProfiles.GetValueOrDefault(key) == look.Id) book.PendingProfiles.Remove(key);
        });
        if (await MatchesAsync()) { Mark(false, confirmed: true); return $"已回读「{identity.Name}」的官方档案，纹理和模型一致。"; }
        if (checkOnly)
        {
            Mark(false);
            return $"「{identity.Name}」当前的官方皮肤与试穿不同。需要更换时可再次确认上传。";
        }
        var book = WardrobeService.Read();
        if (book.PendingProfiles.TryGetValue(key, out var pending))
            return $"上次上传待核对，请先选择「{book.Looks.GetValueOrDefault(pending)?.Name ?? pending}」并回读官方档案。";
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "file", "skin.png");
        form.Add(new StringContent(look.Model), "variant");
        using var request = new HttpRequestMessage(HttpMethod.Post, ProfileUrl + "/skins") { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.AccessToken);
        if (!credentials.IsUsable) throw new GameReauthenticationRequiredException("请重新授权所选 Microsoft 角色。");
        Mark(true);
        try
        {
            using var response = await Http.Client.SendAsync(request, ct);
            if ((int)response.StatusCode is >= 400 and < 500)
            {
                Mark(false);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    return "官方服务限流，请稍后再试。" + response.Headers.RetryAfter;
            }
            response.EnsureSuccessStatusCode();
            if (await MatchesAsync()) { Mark(false, confirmed: true); return $"已回读「{identity.Name}」的官方档案，纹理和模型一致。"; }
            return "官方已接收上传，当前档案尚未显示本次外观。可稍后回读。";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return "官方请求超时，请回读同一角色的档案再决定是否重试。"; }
        catch (HttpRequestException ex) when (ex.StatusCode is null || (int)ex.StatusCode >= 500)
        { return "上传结果待核对。请回读同一角色的官方档案。"; }
    }
}
