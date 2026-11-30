using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ZteTrafficMonitor.RouterIntegration.Zte;

public sealed class ZteSessionOptions
{
    public string Host { get; init; } = Core.AppInfo.DefaultRouterHost;

    public bool UseHttps { get; init; }

    public bool AcceptSelfSignedCertificate { get; init; } = true;

    public string? PinnedCertificateSha256 { get; init; }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Small pause between requests so the router's web server is never stressed.</summary>
    public TimeSpan RequestSpacing { get; init; } = TimeSpan.FromMilliseconds(60);
}

public sealed class LoginOutcome
{
    public bool Success { get; init; }

    public string Family { get; init; } = "unknown";

    public string Message { get; init; } = string.Empty;

    public bool WrongCredentials { get; init; }

    public bool MaxSessionsReached { get; init; }

    public int? LockedForSeconds { get; init; }
}

/// <summary>
/// HTTP session with the ZTE web console using the router's own login procedure:
/// SHA-256(password + one-time login token) and the session token issued by the router.
/// This class only performs read-only GET requests plus the login/logout form posts that the
/// router's own web page performs. It never changes router configuration and it never retries a
/// failed login automatically (to avoid triggering the router's lockout).
/// </summary>
public sealed partial class ZteSession : IDisposable
{
    private readonly ZteSessionOptions _options;
    private readonly HttpClientHandler _handler;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _cacheBuster = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public ZteSession(ZteSessionOptions options)
    {
        _options = options;
        _handler = new HttpClientHandler
        {
            CookieContainer = new CookieContainer(),
            UseCookies = true,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ServerCertificateCustomValidationCallback = ValidateCertificate,
        };
        _http = new HttpClient(_handler)
        {
            Timeout = options.Timeout,
            MaxResponseContentBufferSize = 16 * 1024 * 1024,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) ZteTrafficMonitor/1.0");
        _http.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        _http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.8");
        BaseUrl = (options.UseHttps ? "https://" : "http://") + options.Host;
    }

    public string BaseUrl { get; }

    public string Host => _options.Host;

    public string UiFamily { get; private set; } = "unknown";

    public bool IsLoggedIn { get; private set; }

    public string? SessionToken { get; private set; }

    public string? ObservedCertificateSha256 { get; private set; }

    public string? RootPageHtml { get; private set; }

    public DateTimeOffset? LoginBlockedUntilUtc { get; private set; }

    public string? LastView { get; private set; }

    public int RequestCount { get; private set; }

    [GeneratedRegex(@"_sessionTmpToken\s*=\s*""(?<t>[^""]*)""")]
    private static partial Regex SessionTmpToken();

    [GeneratedRegex(@"(?i)(loginsceneData|login_token_json|chunk-vendors|/js/app\.[0-9a-f]+\.js|vue)")]
    private static partial Regex VueMarkers();

    [GeneratedRegex(@"(?i)(_sessionTmpToken|loginData|Frm_Username|Frm_Password|login_token)")]
    private static partial Regex ClassicMarkers();

    private bool ValidateCertificate(HttpRequestMessage request, System.Security.Cryptography.X509Certificates.X509Certificate2? certificate,
        System.Security.Cryptography.X509Certificates.X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        if (!_options.AcceptSelfSignedCertificate || certificate is null)
        {
            return false;
        }

        // Self-signed certificates are trusted only for the configured router address.
        if (!string.Equals(request.RequestUri?.Host, _options.Host, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var thumb = Convert.ToHexString(SHA256.HashData(certificate.RawData));
        ObservedCertificateSha256 = thumb;
        if (!string.IsNullOrWhiteSpace(_options.PinnedCertificateSha256))
        {
            return string.Equals(thumb, _options.PinnedCertificateSha256, StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    private string NextCacheBuster() =>
        Interlocked.Increment(ref _cacheBuster).ToString(CultureInfo.InvariantCulture);

    public async Task<(int Status, string Body, string? ContentType)> GetAsync(string pathAndQuery, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Delay(_options.RequestSpacing, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + pathAndQuery);
            request.Headers.Referrer = new Uri(BaseUrl + "/");
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            RequestCount++;
            CaptureXsrf(response);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ((int)response.StatusCode, body, response.Content.Headers.ContentType?.MediaType);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<(int Status, string Body)> PostFormAsync(string pathAndQuery, IEnumerable<KeyValuePair<string, string>> form, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Delay(_options.RequestSpacing, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + pathAndQuery);
            request.Headers.Referrer = new Uri(BaseUrl + "/");
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            request.Content = new FormUrlEncodedContent(form);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            RequestCount++;
            CaptureXsrf(response);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ((int)response.StatusCode, body);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void CaptureXsrf(HttpResponseMessage response)
    {
        foreach (var name in new[] { "X_XSRF_TOKEN", "X-XSRF-TOKEN" })
        {
            if (response.Headers.TryGetValues(name, out var values))
            {
                var v = values.FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(v))
                {
                    SessionToken = v;
                }
            }
        }
    }

    /// <summary>Loads the landing page and works out which console generation the firmware uses.</summary>
    public async Task<string> DetectFamilyAsync(CancellationToken ct)
    {
        var (status, body, _) = await GetAsync("/", ct).ConfigureAwait(false);
        RootPageHtml = body;
        if (status >= 400 && string.IsNullOrEmpty(body))
        {
            UiFamily = "unknown";
            return UiFamily;
        }

        var vue = VueMarkers().IsMatch(body);
        var classic = ClassicMarkers().IsMatch(body);
        UiFamily = vue && !body.Contains("_sessionTmpToken", StringComparison.Ordinal) ? "vue" : classic ? "classic" : vue ? "vue" : "unknown";
        return UiFamily;
    }

    public static string Sha256Hex(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    public async Task<LoginOutcome> LoginAsync(string username, string password, CancellationToken ct)
    {
        if (LoginBlockedUntilUtc is { } blocked && blocked > DateTimeOffset.UtcNow)
        {
            return new LoginOutcome
            {
                Success = false,
                Family = UiFamily,
                Message = "Login paused after a refused attempt (protects against router lockout). Retry after " + blocked.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture) + ".",
            };
        }

        if (UiFamily == "unknown")
        {
            await DetectFamilyAsync(ct).ConfigureAwait(false);
        }

        LoginOutcome outcome;
        if (UiFamily == "vue")
        {
            outcome = await LoginVueAsync(username, password, ct).ConfigureAwait(false);
            if (!outcome.Success && !outcome.WrongCredentials && !outcome.MaxSessionsReached && outcome.LockedForSeconds is null)
            {
                // Token endpoint missing: the firmware may still use the classic login.
                outcome = await LoginClassicAsync(username, password, ct).ConfigureAwait(false);
            }
        }
        else
        {
            outcome = await LoginClassicAsync(username, password, ct).ConfigureAwait(false);
        }

        if (!outcome.Success && (outcome.WrongCredentials || outcome.LockedForSeconds is > 0))
        {
            var wait = Math.Max(600, outcome.LockedForSeconds ?? 0);
            LoginBlockedUntilUtc = DateTimeOffset.UtcNow.AddSeconds(wait);
        }

        IsLoggedIn = outcome.Success;
        return outcome;
    }

    /// <summary>Clears the protective login pause (call after the user saved new credentials).</summary>
    public void ResetLoginBlock() => LoginBlockedUntilUtc = null;

    private async Task<LoginOutcome> LoginClassicAsync(string username, string password, CancellationToken ct)
    {
        var (entryStatus, entryBody, _) = await GetAsync("/?_type=loginData&_tag=login_entry", ct).ConfigureAwait(false);
        if (entryStatus >= 400)
        {
            return new LoginOutcome { Family = "classic", Message = $"login_entry returned HTTP {entryStatus}." };
        }

        var entry = ParseJsonObject(entryBody);
        var sessToken = GetJsonString(entry, "sess_token", "_sessionToken", "sessionToken");
        var locking = GetJsonInt(entry, "lockingTime");
        if (locking is > 0)
        {
            return new LoginOutcome { Family = "classic", LockedForSeconds = locking, Message = $"The router has locked logins for {locking} s (too many failed attempts)." };
        }

        var (tokenStatus, tokenBody, _) = await GetAsync("/?_type=loginData&_tag=login_token&_=" + NextCacheBuster(), ct).ConfigureAwait(false);
        var tokenDoc = ZteResponseParser.Parse(tokenBody);
        var loginToken = tokenDoc.RootText;
        if (tokenStatus >= 400 || string.IsNullOrWhiteSpace(loginToken))
        {
            return new LoginOutcome { Family = "classic", Message = "The router did not issue a login token (login_token endpoint unavailable)." };
        }

        var form = new List<KeyValuePair<string, string>>
        {
            new("action", "login"),
            new("Password", Sha256Hex(password + loginToken)),
            new("Username", username),
            new("_sessionTOKEN", sessToken ?? string.Empty),
        };

        var (postStatus, postBody) = await PostFormAsync("/?_type=loginData&_tag=login_entry", form, ct).ConfigureAwait(false);
        var result = ParseJsonObject(postBody);
        var err = GetJsonString(result, "loginErrMsg", "loginErrType", "errMsg");
        var newToken = GetJsonString(result, "sess_token", "_sessionToken");
        if (!string.IsNullOrWhiteSpace(newToken))
        {
            SessionToken = newToken;
        }

        if (postStatus >= 400)
        {
            return new LoginOutcome { Family = "classic", Message = $"Login POST returned HTTP {postStatus}." };
        }

        if (!string.IsNullOrWhiteSpace(err))
        {
            return Classify(err, "classic", GetJsonInt(result, "lockingTime"));
        }

        var verified = await VerifyLoggedInAsync(ct).ConfigureAwait(false);
        return verified
            ? new LoginOutcome { Success = true, Family = "classic", Message = "Logged in with the router's SHA-256 token login." }
            : new LoginOutcome { Family = "classic", Message = "The router accepted the request but the session is not authenticated." };
    }

    private async Task<LoginOutcome> LoginVueAsync(string username, string password, CancellationToken ct)
    {
        var (status, body, _) = await GetAsync("/?_type=loginsceneData&_tag=login_token_json&_=" + NextCacheBuster(), ct).ConfigureAwait(false);
        if (status >= 400)
        {
            return new LoginOutcome { Family = "vue", Message = $"login_token_json returned HTTP {status}." };
        }

        var json = ParseJsonObject(body);
        var loginToken = GetJsonString(json, "logintoken", "login_token", "loginToken", "token");
        var sessionToken = GetJsonString(json, "_sessionToken", "sess_token", "sessionToken", "_sessionTOKEN");
        if (string.IsNullOrWhiteSpace(loginToken))
        {
            return new LoginOutcome { Family = "vue", Message = "No login token in login_token_json." };
        }

        var form = new List<KeyValuePair<string, string>>
        {
            new("action", "login"),
            new("Username", username),
            new("Password", Sha256Hex(password + loginToken)),
            new("_sessionTOKEN", sessionToken ?? SessionToken ?? string.Empty),
        };

        var (postStatus, postBody) = await PostFormAsync("/?_type=loginData&_tag=login_entry", form, ct).ConfigureAwait(false);
        var result = ParseJsonObject(postBody);
        var errType = GetJsonString(result, "loginErrType", "loginErrMsg", "errMsg");
        var newToken = GetJsonString(result, "sess_token", "_sessionToken");
        if (!string.IsNullOrWhiteSpace(newToken))
        {
            SessionToken = newToken;
        }

        if (postStatus >= 400)
        {
            return new LoginOutcome { Family = "vue", Message = $"Login POST returned HTTP {postStatus}." };
        }

        if (!string.IsNullOrWhiteSpace(errType))
        {
            return Classify(errType, "vue", GetJsonInt(result, "lockingTime"));
        }

        var verified = await VerifyLoggedInAsync(ct).ConfigureAwait(false);
        return verified
            ? new LoginOutcome { Success = true, Family = "vue", Message = "Logged in with the router's SHA-256 token login (Vue console)." }
            : new LoginOutcome { Family = "vue", Message = "The router accepted the request but the session is not authenticated." };
    }

    private static LoginOutcome Classify(string error, string family, int? locking)
    {
        var e = error.ToLowerInvariant();
        var maxUsers = e.Contains("preempt") || e.Contains("exceed") || e.Contains("max") && e.Contains("user") || e.Contains("limit");
        var wrong = !maxUsers && (e.Contains("password") || e.Contains("user") || e.Contains("err") || e.Contains("incorrect") || e.Contains("wrong"));
        if (maxUsers)
        {
            return new LoginOutcome
            {
                Family = family,
                MaxSessionsReached = true,
                Message = "The router reports that the maximum number of admin sessions is in use. Close the router web page in your browser and try again. (This application never forces other sessions out.)",
            };
        }

        return new LoginOutcome
        {
            Family = family,
            WrongCredentials = wrong,
            LockedForSeconds = locking is > 0 ? locking : null,
            Message = "The router refused the login: " + error,
        };
    }

    /// <summary>A session is authenticated when the root page no longer shows the login form.</summary>
    public async Task<bool> VerifyLoggedInAsync(CancellationToken ct)
    {
        var (status, body, _) = await GetAsync("/", ct).ConfigureAwait(false);
        if (status >= 400)
        {
            return false;
        }

        RootPageHtml = body;
        var m = SessionTmpToken().Match(body);
        if (m.Success)
        {
            SessionToken = ZteResponseParser.DecodeJsHexEscapes(m.Groups["t"].Value);
        }

        var hasPasswordInput = Regex.IsMatch(body, @"(?i)type\s*=\s*[""']password[""']");
        var hasLoginForm = body.Contains("Frm_Username", StringComparison.OrdinalIgnoreCase)
                           || body.Contains("login_entry", StringComparison.OrdinalIgnoreCase) && hasPasswordInput;
        if (!hasLoginForm)
        {
            return true;
        }

        // Some firmwares keep the same landing page; confirm with a harmless status read instead.
        var (viewStatus, _) = await GetViewAsync("statusMgr", ct).ConfigureAwait(false);
        if (viewStatus >= 400)
        {
            return false;
        }

        var (dataStatus, doc, _) = await GetDataAsync("menuData", "devmgr_statusmgr_lua.lua", ct).ConfigureAwait(false);
        return dataStatus < 400 && doc.Format == "xml" && !doc.IsSessionTimeout && doc.InstanceCount > 0;
    }

    /// <summary>Best-effort logout so the router's limited admin sessions are released.</summary>
    public async Task<bool> LogoutAsync(CancellationToken ct)
    {
        if (!IsLoggedIn)
        {
            return true;
        }

        try
        {
            var form = new List<KeyValuePair<string, string>>
            {
                new("IF_LogOff", "1"),
                new("_sessionTOKEN", SessionToken ?? string.Empty),
            };
            var (status, _) = await PostFormAsync("/?_type=loginData&_tag=logout_entry", form, ct).ConfigureAwait(false);
            IsLoggedIn = false;
            LastView = null;
            return status < 400;
        }
        catch (HttpRequestException)
        {
            IsLoggedIn = false;
            return false;
        }
        catch (TaskCanceledException)
        {
            IsLoggedIn = false;
            return false;
        }
    }

    public string ViewUrl(string view) =>
        "/?_type=menuView&_tag=" + view + "&Menu3Location=0&_=" + NextCacheBuster();

    public string DataUrl(string type, string tag) =>
        "/?_type=" + type + "&_tag=" + tag + "&_=" + NextCacheBuster();

    /// <summary>Requests a classic menuView page (needed before its menuData tags).</summary>
    public async Task<(int Status, string Body)> GetViewAsync(string view, CancellationToken ct)
    {
        var (status, body, _) = await GetAsync(ViewUrl(view), ct).ConfigureAwait(false);
        if (status < 400)
        {
            LastView = view;
        }

        return (status, body);
    }

    public async Task<(int Status, ZteDocument Document, string Raw)> GetDataAsync(string type, string tag, CancellationToken ct)
    {
        var (status, body, _) = await GetAsync(DataUrl(type, tag), ct).ConfigureAwait(false);
        var doc = ZteResponseParser.Parse(body);
        if (doc.IsSessionTimeout && doc.ErrorString is null && doc.Format == "html")
        {
            // An HTML login page instead of data means the session expired.
            IsLoggedIn = false;
        }
        else if (doc.ErrorString is not null && doc.ErrorString.Contains("SessionTimeout", StringComparison.OrdinalIgnoreCase))
        {
            // Classic consoles answer SessionTimeout both for expired sessions and for tags not
            // advertised by the last menuView; the caller decides which one it was.
        }

        return (status, doc, body);
    }

    private static Dictionary<string, JsonElement> ParseJsonObject(string? body)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(body))
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            foreach (var p in doc.RootElement.EnumerateObject())
            {
                result[p.Name] = p.Value.Clone();
            }
        }
        catch (JsonException)
        {
        }

        return result;
    }

    private static string? GetJsonString(Dictionary<string, JsonElement> obj, params string[] names)
    {
        foreach (var n in names)
        {
            if (obj.TryGetValue(n, out var v))
            {
                var s = v.ValueKind switch
                {
                    JsonValueKind.String => v.GetString(),
                    JsonValueKind.Number => v.GetRawText(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => null,
                };
                if (!string.IsNullOrWhiteSpace(s))
                {
                    return s;
                }
            }
        }

        return null;
    }

    private static int? GetJsonInt(Dictionary<string, JsonElement> obj, string name)
    {
        var s = GetJsonString(obj, name);
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : null;
    }

    public void Dispose()
    {
        _http.Dispose();
        _handler.Dispose();
        _gate.Dispose();
    }
}
