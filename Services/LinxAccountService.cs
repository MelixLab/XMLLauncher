using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace LinxLauncher.Services;

/// <summary>
/// 服务器账号（和启动器的离线/正版账号是两码事）：
/// 只用来证明"你是本站用户"，联机房间、流量额度都挂在它上面。
/// </summary>
public static partial class LinxAccountService
{
    public static bool IsLoggedIn => CapturePrincipal() != null;
    public static string DisplayName => CapturePrincipal()?.UserName ?? "";

    /// <summary>
    /// 注册。服务端现在强制邮箱验证（LINX_REQUIRE_EMAIL 默认开），
    /// 必须带 email + 邮箱验证码，否则直接被拒。
    /// </summary>
    public static Task<string> RegisterAsync(string username, string password, string email, string code, CancellationToken ct) =>
        RegisterAsync(ServiceRoot(), username, password, email, code, ct);

    internal static async Task<string> RegisterAsync(Uri root, string username, string password, string email, string code, CancellationToken ct)
    {
        var (ok, body) = await PostAsync("/api/account/register", new JsonObject
        {
            ["username"] = username,
            ["password"] = password,
            ["email"] = email,
            ["code"] = code
        }, ct, root);

        using var response = body;
        if (!ok) throw new IOException2(ErrorMessage(body));
        return GetString(body, "message", "注册成功。");
    }

    /// <summary>
    /// 发邮箱验证码。测试服会把码直接返回（debug_code），正式服要靠收信。
    /// 返回 (给用户看的提示, 可能的测试码)。
    /// </summary>
    public static Task<(string Message, string? DebugCode)> SendEmailCodeAsync(string email, string purpose, CancellationToken ct) =>
        SendEmailCodeAsync(ServiceRoot(), email, purpose, ct);

    internal static async Task<(string Message, string? DebugCode)> SendEmailCodeAsync(Uri root, string email, string purpose, CancellationToken ct)
    {
        var (ok, body) = await PostAsync("/api/account/email/send", new JsonObject
        {
            ["email"] = email,
            ["purpose"] = purpose
        }, ct, root);

        using var response = body;
        if (!ok) throw new IOException2(ErrorMessage(body));

        var message = GetString(body, "message", "验证码已发送，请查收邮件（垃圾箱也看一眼）。");
        string? debug = null;
        try
        {
            if (body is not null &&
                body.RootElement.TryGetProperty("debug_code", out var dc) &&
                dc.ValueKind == JsonValueKind.String)
                debug = dc.GetString();
        }
        catch { }

        return (message, debug);
    }

    /// <summary>登录结果。NeedCode=true 表示服务端开了邮箱二次验证，得再补一次验证码。</summary>
    public readonly record struct LoginResult(bool LoggedIn, bool NeedCode, string Hint)
    {
        public XmlPrincipal? Principal { get; init; }
    }

    /// <summary>
    /// 登录。code 为空时如果服务端要求邮箱二次验证，会返回 NeedCode 并触发一次发码。
    /// </summary>
    public static Task<LoginResult> LoginAsync(string username, string password, string? code, CancellationToken ct) =>
        LoginAsync(BeginLogin(), username, password, code, ct);

    internal static async Task<LoginResult> LoginAsync((long Id, Uri Root) attempt, string username, string password, string? code, CancellationToken ct)
    {
        CheckAttempt(attempt, ct);
        var payload = new JsonObject { ["username"] = username, ["password"] = password };
        if (!string.IsNullOrWhiteSpace(code)) payload["code"] = code;

        var (ok, body) = await PostAsync("/api/account/login", payload, ct, attempt.Root);
        using var response = body;
        CheckAttempt(attempt, ct);
        if (!ok) throw new IOException2(ErrorMessage(body));

        var needCode = false;
        try
        {
            needCode = body is not null &&
                       body.RootElement.TryGetProperty("need_code", out var n) &&
                       n.ValueKind == JsonValueKind.True;
        }
        catch { }

        if (needCode)
            return new LoginResult(false, true, GetString(body, "hint", "验证码已发送到邮箱，请查收。"));

        var token = GetString(body, "token");
        if (string.IsNullOrEmpty(token)) throw new IOException2("服务器没有返回登录令牌。");

        var user = GetString(body, "username", username);
        var principal = CommitLogin(attempt, user, token, ct);
        return new LoginResult(true, false, "") { Principal = principal };
    }

    /// <summary>把本地头像上传到服务器（网页端和别的设备都能看到）。</summary>
    public static Task<bool> UploadAvatarAsync(string filePath, CancellationToken ct) =>
        CapturePrincipal() is { } p ? UploadAvatarAsync(p, filePath, ct) : Task.FromResult(false);

    public static async Task<bool> UploadAvatarAsync(XmlPrincipal principal, string filePath, CancellationToken ct)
    {
        if (!IsCurrent(principal) || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, GetSessionCancellation(principal));
            cts.CancelAfter(TimeSpan.FromSeconds(30));

            using var form = new MultipartFormDataContent();
            var bytes = await File.ReadAllBytesAsync(filePath, cts.Token);
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(content, "file", Path.GetFileName(filePath));

            using var request = new HttpRequestMessage(HttpMethod.Post, RemoteService.BaseUrl + "/api/account/avatar")
            {
                Content = form
            };
            Authorize(principal, request);

            using var resp = await Http.Client.SendAsync(request, cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Warn("上传头像失败：" + (int)resp.StatusCode);
                return false;
            }

            return IsCurrent(principal);
        }
        catch (Exception ex)
        {
            Log.Warn("上传头像失败：" + ex.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// 取当前账户在服务器上的头像。BitmapImage 带不了 Authorization 头，
    /// 所以这里自己下载，交给调用方转成 ImageSource。
    /// </summary>
    public static Task<byte[]?> GetAvatarBytesAsync(CancellationToken ct = default) =>
        CapturePrincipal() is { } principal ? GetAvatarBytesAsync(principal, ct) : Task.FromResult<byte[]?>(null);

    public static async Task<byte[]?> GetAvatarBytesAsync(XmlPrincipal principal, CancellationToken ct)
    {

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, RemoteService.BaseUrl + "/api/avatar/me");
            Authorize(principal, request);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, GetSessionCancellation(principal));
            using var resp = await Http.Client.SendAsync(request, linked.Token);
            if (!resp.IsSuccessStatusCode) return null;

            var bytes = await resp.Content.ReadAsByteArrayAsync(linked.Token);
            return IsCurrent(principal) ? bytes : null;
        }
        catch
        {
            return null;
        }
    }

    public static Task<(bool ok, JsonDocument? doc, string error)> CallAsync(
        string path, JsonObject? payload, CancellationToken ct, string method = "POST") =>
        CallCoreAsync(CapturePrincipal(), path, payload, ct, method);

    public static Task<(bool ok, JsonDocument? doc, string error)> CallAsync(
        XmlPrincipal principal, string path, JsonObject? payload, CancellationToken ct, string method = "POST") =>
        CallCoreAsync(principal ?? throw new ArgumentNullException(nameof(principal)), path, payload, ct, method);

    private static async Task<(bool ok, JsonDocument? doc, string error)> CallCoreAsync(
        XmlPrincipal? principal, string path, JsonObject? payload, CancellationToken ct, string method)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, principal == null ? default : GetSessionCancellation(principal));
            cts.CancelAfter(TimeSpan.FromSeconds(15));

            using var request = new HttpRequestMessage(new HttpMethod(method), RemoteService.BaseUrl + path);

            if (principal != null) Authorize(principal, request);

            if (payload is not null && method != "GET")
                request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

            using var resp = await Http.Client.SendAsync(request, cts.Token);
            var text = await resp.Content.ReadAsStringAsync(cts.Token);

            ct.ThrowIfCancellationRequested();
            if (principal != null && !IsCurrent(principal)) throw new OperationCanceledException("XML 账号已变更。");

            JsonDocument? doc = null;
            try { doc = JsonDocument.Parse(text); } catch { /* 非 JSON 响应 */ }

            if (!resp.IsSuccessStatusCode)
            {
                var message = doc is null ? $"服务器返回 {resp.StatusCode}" : ErrorMessage(doc);
                return (false, doc, message);
            }

            return (true, doc, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || principal != null && !IsCurrent(principal)) { throw; }
        catch (OperationCanceledException)
        {
            return (false, null, "连接服务器超时。");
        }
        catch (Exception ex)
        {
            return (false, null, "连接服务器失败：" + ex.Message);
        }
    }

    // ================= 内部 =================

    private static async Task<(bool ok, JsonDocument? doc)> PostAsync(string path, JsonObject payload, CancellationToken ct, Uri? root = null)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));

            using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp = await Http.Client.PostAsync((root ?? ServiceRoot()).AbsoluteUri.TrimEnd('/') + path, content, cts.Token);
            var text = await resp.Content.ReadAsStringAsync(cts.Token);

            JsonDocument? doc = null;
            try { doc = JsonDocument.Parse(text); } catch { }

            return (resp.IsSuccessStatusCode, doc);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            throw new IOException2("暂时无法连接 XML 服务。");
        }
    }

    private static string ErrorMessage(JsonDocument? doc)
    {
        if (doc is null) return "服务器返回了无法解析的内容。";
        return GetString(doc.RootElement, "error", "操作失败。");
    }

    private static string GetString(JsonDocument? doc, string name, string fallback = "")
        => doc is null ? fallback : GetString(doc.RootElement, name, fallback);

    private static string GetString(JsonElement element, string name, string fallback = "")
        => element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? fallback
            : fallback;
}

/// <summary>带人话消息的异常（避免到处 catch Exception 再拼字符串）。</summary>
public sealed class IOException2 : Exception
{
    public IOException2(string message) : base(message) { }
}
