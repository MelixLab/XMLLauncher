using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace LinxLauncher.Services;

public sealed record XmlPrincipal(string ServiceId, string UserName, Guid Generation);

public sealed record XmlSignInRecovery(string PreviousUser, string Message);

public static partial class LinxAccountService
{
    private static readonly object PrincipalGate = new();
    private static Guid _generation = Guid.NewGuid();
    private static string? _observedRoot;
    private static string? _observedBinding;
    private static long _attempt;
    private static bool _hadPrincipal;
    private static XmlSignInRecovery? _recovery;
    private static CancellationTokenSource _session = new();
    private static string BindingPath => Path.Combine(Paths.AppData, "xml-session.binding");
    public static event Action? PrincipalChanged;

    // The binding contains a random login id and a digest. The credential lives only in the existing settings store.
    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string Binding(string serviceId, string user, string token) => Digest($"{serviceId}\n{user.Length}:{user}{token}");

    private static Uri ServiceRoot()
    {
        if (!Uri.TryCreate(RemoteService.BaseUrl, UriKind.Absolute, out var uri) || !SafeAddress(uri) ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("XML 服务地址无效。");
        return new UriBuilder(uri) { Host = uri.IdnHost.ToLowerInvariant(), Port = uri.IsDefaultPort ? -1 : uri.Port }.Uri;
    }

    private static bool SafeAddress(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp ||
            uri.UserInfo.Length != 0 || uri.OriginalString.Contains('\\')) return false;
        // Reject ambiguous path segments before supplying a bearer credential.
        foreach (var part in uri.AbsolutePath.Split('/'))
        {
            string decoded = Uri.UnescapeDataString(part);
            if (decoded is "." or ".." || decoded.IndexOfAny(['/', '\\', '%']) >= 0) return false;
        }
        return true;
    }

    private static string Key(Uri root) => Digest(root.AbsoluteUri.TrimEnd('/'));
    private static string? ReadBinding()
    {
        try { return File.ReadAllText(BindingPath); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void RotateGeneration()
    {
        _generation = Guid.NewGuid();
        _attempt++;
        var previous = _session;
        _session = new();
        _ = CancelPreviousAsync(previous);
    }

    private static async Task CancelPreviousAsync(CancellationTokenSource previous)
    {
        try { await previous.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException) { Log.Warn("一个 XML 会话取消处理器未完成。"); }
        finally { previous.Dispose(); }
    }

    private static XmlPrincipal? Observe(Uri root, bool notify = true)
    {
        var service = Key(root);
        var binding = ReadBinding();
        var s = AppState.Settings;
        var parts = binding?.Split(':');
        bool knownBinding = parts is ["v1", { Length: 64 }, { Length: 32 }, { Length: 64 }];
        bool sameService = knownBinding && parts![1] == service;
        bool active = sameService && !string.IsNullOrWhiteSpace(s.ServerUser) && !string.IsNullOrWhiteSpace(s.ServerToken) &&
            parts![3] == Binding(service, s.ServerUser, s.ServerToken);
        _recovery = null;
        if (!active)
        {
            string message = knownBinding && !sameService
                ? "XML 服务地址已变更。请登录当前服务，再确认原操作。"
                : "原 XML 会话缺少可核实的服务或账号归属，请重新登录。";
            RequireSignIn(message);
        }
        if (service != _observedRoot || binding != _observedBinding || active != _hadPrincipal)
        {
            bool wasObserved = _observedRoot != null;
            RotateGeneration();
            _observedRoot = service;
            _observedBinding = binding;
            _hadPrincipal = active;
            if (wasObserved && notify) ThreadPool.QueueUserWorkItem(_ => PrincipalChanged?.Invoke());
        }
        return active ? new XmlPrincipal(service, s.ServerUser!, _generation) : null;
    }

    private static void RequireSignIn(string message)
    {
        var s = AppState.Settings;
        _recovery = string.IsNullOrWhiteSpace(s.ServerUser) ? null : new(s.ServerUser, message);
        // Older callers read ServerToken directly. Keep only the local name as a sign-in hint.
        if (s.ServerToken == null && s.ServerAvatarPath == null) return;
        s.ServerToken = s.ServerAvatarPath = null;
        SettingsService.TrySave();
    }

    public static XmlPrincipal? CapturePrincipal()
    {
        lock (PrincipalGate)
        {
            try { return Observe(ServiceRoot()); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or UriFormatException)
            {
                RequireSignIn("无法核实原 XML 会话。请检查服务地址与配置目录，然后重新登录。");
                if (_observedRoot != null)
                {
                    _observedRoot = null;
                    _hadPrincipal = false;
                    RotateGeneration();
                    ThreadPool.QueueUserWorkItem(_ => PrincipalChanged?.Invoke());
                }
                return null;
            }
        }
    }

    public static XmlSignInRecovery? GetSignInRecovery()
    {
        lock (PrincipalGate)
        {
            CapturePrincipal();
            return _recovery;
        }
    }

    public static bool IsCurrent(XmlPrincipal principal) => CapturePrincipal() is { } active && active == principal;

    public static CancellationToken GetSessionCancellation(XmlPrincipal principal)
    {
        lock (PrincipalGate)
        {
            if (!IsCurrent(principal)) throw new OperationCanceledException("XML 账号或服务地址已变更。");
            return _session.Token;
        }
    }

    /// <summary>将短暂的本地提交与本进程的登录/退出串行化；准备、网络和等待在调用前完成。</summary>
    public static void CommitIfCurrent(XmlPrincipal principal, CancellationToken ct, Action commit)
    {
        lock (PrincipalGate)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsCurrent(principal)) throw new OperationCanceledException("XML 账号或服务地址已变更。");
            commit();
        }
    }

    public static void Authorize(XmlPrincipal principal, HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(principal);
        lock (PrincipalGate)
        {
            var root = ServiceRoot();
            if (Observe(root) != principal) throw new OperationCanceledException("XML 账号或服务地址已变更。");
            var uri = request.RequestUri;
            if (uri == null || !SafeAddress(uri) || !IsServiceTarget(root, uri, request.Headers.Host))
                throw new InvalidOperationException("请求地址不属于该 XML 服务。");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AppState.Settings.ServerToken);
        }
    }

    private static bool IsServiceTarget(Uri root, Uri target, string? hostHeader)
    {
        if (target.Scheme != root.Scheme || target.Port != root.Port ||
            !string.Equals(target.IdnHost, root.IdnHost, StringComparison.OrdinalIgnoreCase)) return false;
        if (hostHeader != null && !string.Equals(hostHeader, target.Authority, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(hostHeader, target.GetComponents(UriComponents.HostAndPort, UriFormat.UriEscaped), StringComparison.OrdinalIgnoreCase)) return false;
        string prefix = root.AbsolutePath.TrimEnd('/');
        return target.AbsolutePath == prefix || target.AbsolutePath.StartsWith(prefix + "/", StringComparison.Ordinal);
    }

    internal static (long Id, Uri Root) BeginLogin()
    {
        lock (PrincipalGate)
        {
            var root = ServiceRoot();
            Observe(root);
            return (++_attempt, root);
        }
    }

    internal static void CheckAttempt((long Id, Uri Root) attempt, CancellationToken ct)
    {
        lock (PrincipalGate)
        {
            ct.ThrowIfCancellationRequested();
            Observe(ServiceRoot());
            if (attempt.Id != _attempt) throw new OperationCanceledException("XML 登录已失效。");
        }
    }

    private static XmlPrincipal CommitLogin((long Id, Uri Root) attempt, string user, string token, CancellationToken ct)
    {
        XmlPrincipal principal;
        lock (PrincipalGate)
        {
            CheckAttempt(attempt, ct);
            var service = Key(attempt.Root);
            var binding = $"v1:{service}:{Guid.NewGuid():N}:{Binding(service, user, token)}";
            Directory.CreateDirectory(Paths.AppData);
            using var writer = new FileStream(BindingPath + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            CheckAttempt(attempt, ct);
            var temp = BindingPath + ".tmp";
            var s = AppState.Settings;
            var previous = (s.ServerUser, s.ServerToken, s.ServerAvatarPath);
            bool settingsUpdated = false;
            try
            {
                File.WriteAllText(temp, binding);
                CheckAttempt(attempt, ct);
                s.ServerUser = user;
                s.ServerToken = token;
                s.ServerAvatarPath = null;
                if (!SettingsService.TrySave()) throw new IOException("保存 XML 账号失败，请重新登录。");
                settingsUpdated = true;
                ct.ThrowIfCancellationRequested();
                if (Key(ServiceRoot()) != service) throw new OperationCanceledException("XML 服务地址已变更。");
                File.Move(temp, BindingPath, true);
            }
            catch
            {
                (s.ServerUser, s.ServerToken, s.ServerAvatarPath) = previous;
                if (settingsUpdated) SettingsService.Save();
                throw;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            principal = Observe(attempt.Root, false) ?? throw new IOException("XML 登录状态保存失败。");
        }
        PrincipalChanged?.Invoke();
        return principal;
    }

    public static void Logout()
    {
        lock (PrincipalGate)
        {
            Directory.CreateDirectory(Paths.AppData);
            using var writer = new FileStream(BindingPath + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            File.Delete(BindingPath);
            RotateGeneration();
            _observedRoot = _observedBinding = null;
            _hadPrincipal = false;
            _recovery = null;
            var s = AppState.Settings;
            s.ServerUser = s.ServerToken = s.ServerAvatarPath = null;
            SettingsService.Save();
        }
        PrincipalChanged?.Invoke();
    }
}
