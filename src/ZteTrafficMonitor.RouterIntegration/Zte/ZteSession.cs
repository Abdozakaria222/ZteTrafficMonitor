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

    /// <summary>
    /// Scheme and host the session talks to. Starts from the options; switches to HTTPS when the
    /// router redirects its web interface there (its HTTP and HTTPS sessions use separate cookies,
    /// so a login over HTTP is not valid on the HTTPS pages it redirects to).
    /// </summary>
    public string BaseUrl { get; private set; }

    /// <summary>Address that answered the last GET after redirects.</summary>
    public Uri? LastFinalUri { get; private set; }

    private bool AdoptRedirectedScheme()
    {
        var target = RedirectedBase(LastFinalUri, _options.Host, BaseUrl);
        if (target is null)
        {
            return false;
        }

        BaseUrl = target;
        return true;
    }

    /// <summary>The HTTPS address to continue on when the router redirected the same host there; otherwise null.</summary>
    public static string? RedirectedBase(Uri? final, string host, string baseUrl)
    {
        if (final is null
            || !string.Equals(final.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(final.Host, host, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var target = final.Scheme + "://" + final.Authority;
        return string.Equals(target, baseUrl, StringComparison.OrdinalIgnoreCase) ? null : target;
    }

    public string Host => _options.Host;

    public string UiFamily { get; private set; } = "unknown";

    public bool IsLoggedIn { get; private set; }

    public string? SessionToken { get; private set; }

    public string? ObservedCertificateSha256 { get; private set; }

    public string? RootPageHtml { get; private set; }

    public DateTimeOffset? LoginBlockedUntilUtc { get; private set; }

    public string? LastView { get; private set; }

    public int RequestCount { get; private set; }

    /// <summary>
    /// Step-by-step record of the last login attempt for the diagnostic report. It contains HTTP
    /// statuses, response formats, JSON key names and page markers - never passwords, tokens or
    /// cookie values.
    /// </summary>
    public List<string> LoginTrace { get; } = new();

    private void TraceStep(string message, bool withHttpNote = true)
    {
        if (LoginTrace.Count < 80)
        {
            LoginTrace.Add(withHttpNote && LastHttpNote.Length > 0 ? message + "; " + LastHttpNote : message);
        }
    }

    /// <summary>
    /// Cookies the router set and redirects followed by the last request: cookie names, value
    /// lengths and attribute names, and the redirect path. Never cookie values or query strings.
    /// </summary>
    public string LastHttpNote { get; private set; } = string.Empty;

    public static string HttpNote(Uri requested, HttpResponseMessage response)
    {
        var notes = new List<string>();
        var final = response.RequestMessage?.RequestUri;
        if (final is not null && (!string.Equals(final.AbsolutePath, requested.AbsolutePath, StringComparison.Ordinal)
                                  || !string.Equals(final.Scheme, requested.Scheme, StringComparison.OrdinalIgnoreCase)
                                  || final.Port != requested.Port))
        {
            notes.Add("redirected to " + final.Scheme + "://" + final.Authority + final.AbsolutePath);
        }

        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            var described = new List<string>();
            foreach (var raw in cookies)
            {
                var parts = raw.Split(';');
                var pair = parts[0];
                var eq = pair.IndexOf('=');
                var name = (eq >= 0 ? pair[..eq] : pair).Trim();
                var valueLength = eq >= 0 ? pair[(eq + 1)..].Trim().Length : 0;
                var attributes = parts.Skip(1).Select(a => a.Split('=')[0].Trim().ToLowerInvariant()).Where(a => a.Length > 0).ToList();
                described.Add(Shorten(name, 30) + "(" + valueLength.ToString(CultureInfo.InvariantCulture) + " chars"
                              + (attributes.Count > 0 ? "; " + string.Join(",", attributes) : string.Empty) + ")");
            }

            notes.Add("set-cookie: " + string.Join(" ", described));
        }

        return string.Join("; ", notes);
    }

    private static readonly string[] PageMarkerNames =
    {
        "_sessionTmpToken", "loginsceneData", "login_token_json", "login_token", "login_entry", "logout_entry",
        "Frm_Username", "Frm_Password", "IF_LogOff", "menuView", "menuData", "mainFrame", "frameset", "sha256", "SessionTimeout",
        "logintoken_lua", "function_module", "Frm_Logintoken", "UserRandomNum", "_vueSessionTOKEN", "webSubmitForm", "getpage.lua",
    };

    /// <summary>Names of well-known login/console markers present in a page (no page content).</summary>
    public static List<string> PageMarkers(string? html)
    {
        var found = new List<string>();
        if (string.IsNullOrEmpty(html))
        {
            return found;
        }

        foreach (var name in PageMarkerNames)
        {
            if (html.Contains(name, StringComparison.OrdinalIgnoreCase))
            {
                found.Add(name);
            }
        }

        if (Regex.IsMatch(html, @"(?i)type\s*=\s*[""']?password"))
        {
            found.Add("password-input");
        }

        return found;
    }

    /// <summary>Safe one-line description of a response: status, format, size, title, JSON key names.</summary>
    public static string Describe(int status, string? body)
    {
        var doc = ZteResponseParser.Parse(body);
        var parts = new List<string> { "HTTP " + status.ToString(CultureInfo.InvariantCulture), doc.Format, (body?.Length ?? 0).ToString(CultureInfo.InvariantCulture) + " bytes" };
        if (doc.LooksLikeLoginPage)
        {
            parts.Add("login page");
        }

        if (doc.ErrorString is { } err)
        {
            parts.Add("IF_ERRORSTR=" + Shorten(err, 40));
        }

        if (doc.Format == "xml" && doc.RootText is { } rootText)
        {
            parts.Add("root text " + rootText.Length.ToString(CultureInfo.InvariantCulture) + " chars");
        }

        if (doc.InstanceCount > 0)
        {
            parts.Add(doc.InstanceCount.ToString(CultureInfo.InvariantCulture) + " records");
        }

        if (doc.Format == "json")
        {
            var obj = ParseJsonObject(body);
            if (obj.Count > 0)
            {
                // Key names only, plus the values of a few non-secret status fields.
                var keys = obj.Keys.Select(k => k switch
                {
                    _ when k.Equals("loginErrMsg", StringComparison.OrdinalIgnoreCase) || k.Equals("promptMsg", StringComparison.OrdinalIgnoreCase)
                        || k.Equals("lockingTime", StringComparison.OrdinalIgnoreCase) || k.Equals("login_need_refresh", StringComparison.OrdinalIgnoreCase)
                        || k.Equals("loginErrType", StringComparison.OrdinalIgnoreCase)
                        => k + "='" + Shorten(GetJsonString(obj, k) ?? string.Empty, 60) + "'",
                    _ => k,
                });
                parts.Add("keys: " + string.Join(",", keys));
            }
        }

        var title = Regex.Match(body ?? string.Empty, @"(?is)<title[^>]*>(.*?)</title>");
        if (title.Success)
        {
            parts.Add("title '" + Shorten(Regex.Replace(title.Groups[1].Value, @"\s+", " ").Trim(), 40) + "'");
        }

        return string.Join(", ", parts);
    }

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..max] + "...";

    private string CookieNames()
    {
        try
        {
            var names = _handler.CookieContainer.GetCookies(new Uri(BaseUrl + "/")).Select(c => c.Name).Distinct().ToList();
            return names.Count == 0 ? "none" : string.Join(",", names);
        }
        catch (UriFormatException)
        {
            return "?";
        }
    }

    /// <summary>
    /// The pre-login session token the landing page embeds: a script variable
    /// (<c>_sessionTmpToken = "..."</c> or <c>g_sessionTmpToken = '...'</c>, often JS hex-escaped)
    /// or, on older pages, a hidden <c>_sessionTOKEN</c> form field.
    /// </summary>
    public static string? ExtractTmpToken(string? html)
    {
        if (string.IsNullOrEmpty(html))
        {
            return null;
        }

        var m = SessionTmpToken().Match(html);
        if (m.Success)
        {
            return ZteResponseParser.DecodeJsHexEscapes(m.Groups["t"].Value);
        }

        foreach (Match input in HiddenInput().Matches(html))
        {
            var tag = input.Value;
            if (Regex.IsMatch(tag, @"(?i)\bname\s*=\s*[""']?_sessionTOKEN[""'\s/>]"))
            {
                var value = Regex.Match(tag, @"(?i)\bvalue\s*=\s*(?<q>[""'])(?<v>.*?)\k<q>");
                if (value.Success)
                {
                    return value.Groups["v"].Value;
                }
            }
        }

        return null;
    }

    [GeneratedRegex(@"_sessionTmpToken\s*=\s*(?<q>[""'])(?<t>.*?)\k<q>")]
    private static partial Regex SessionTmpToken();

    [GeneratedRegex(@"(?is)<input\b[^>]*>")]
    private static partial Regex HiddenInput();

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
            var requested = request.RequestUri!; // the handler replaces RequestUri when it follows a redirect
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            RequestCount++;
            CaptureXsrf(response);
            LastHttpNote = HttpNote(requested, response);
            LastFinalUri = response.RequestMessage?.RequestUri ?? requested;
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
            var requested = request.RequestUri!; // the handler replaces RequestUri when it follows a redirect
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            RequestCount++;
            CaptureXsrf(response);
            LastHttpNote = HttpNote(requested, response);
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
        AdoptRedirectedScheme();
        RootPageHtml = body;
        if (status >= 400 && string.IsNullOrEmpty(body))
        {
            UiFamily = "unknown";
            return UiFamily;
        }

        UiFamily = ClassifyFamily(body);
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

        LoginTrace.Clear();

        // A fresh landing page: the router issues a new pre-login token with it.
        var (rootStatus, rootBody, _) = await GetAsync("/", ct).ConfigureAwait(false);
        if (AdoptRedirectedScheme())
        {
            TraceStep("The router redirects its web interface to " + BaseUrl + "; the login continues there.", withHttpNote: false);
        }

        RootPageHtml = rootBody;
        if (UiFamily == "unknown")
        {
            UiFamily = ClassifyFamily(rootBody);
        }

        var tmpToken = ExtractTmpToken(rootBody);
        TraceStep("GET / -> " + Describe(rootStatus, rootBody) + "; markers: [" + string.Join(",", PageMarkers(rootBody))
                  + "]; _sessionTmpToken " + (tmpToken is null ? "absent" : "present") + "; cookies: " + CookieNames());

        // Try the login the landing page itself uses first. A second method is tried only when the
        // first one could not be performed or the router accepted it without opening a session;
        // an explicit refusal (wrong password, lock, too many sessions) stops immediately.
        var vueFirst = UiFamily == "vue"
                       || rootBody.Contains("login_token_json", StringComparison.OrdinalIgnoreCase)
                       || rootBody.Contains("loginsceneData", StringComparison.OrdinalIgnoreCase);
        LoginOutcome outcome = new() { Family = UiFamily, Message = "No login method could be performed." };
        var attempts = new List<string>();
        var decisive = false;
        foreach (var method in vueFirst ? new[] { "vue", "classic" } : new[] { "classic", "vue" })
        {
            outcome = method == "vue"
                ? await LoginVueAsync(username, password, tmpToken, ct).ConfigureAwait(false)
                : await LoginClassicAsync(username, password, tmpToken, ct).ConfigureAwait(false);
            attempts.Add(method + " login: " + outcome.Message);
            if (outcome.Success || outcome.WrongCredentials || outcome.MaxSessionsReached || outcome.LockedForSeconds is > 0)
            {
                decisive = true;
                break;
            }
        }

        if (!decisive && attempts.Count > 1)
        {
            // Neither method worked: report both, the one the landing page uses first.
            outcome = new LoginOutcome { Family = UiFamily, Message = string.Join(" | ", attempts) };
        }

        if (!outcome.Success && (outcome.WrongCredentials || outcome.LockedForSeconds is > 0))
        {
            var wait = Math.Max(600, outcome.LockedForSeconds ?? 0);
            LoginBlockedUntilUtc = DateTimeOffset.UtcNow.AddSeconds(wait);
        }

        IsLoggedIn = outcome.Success;
        TraceStep("Result: " + (outcome.Success ? "logged in" : "not logged in") + " - " + outcome.Message, withHttpNote: false);
        return outcome;
    }

    private static string ClassifyFamily(string body)
    {
        var vue = VueMarkers().IsMatch(body);
        var classic = ClassicMarkers().IsMatch(body);
        return vue && !body.Contains("_sessionTmpToken", StringComparison.Ordinal) ? "vue" : classic ? "classic" : vue ? "vue" : "unknown";
    }

    /// <summary>Clears the protective login pause (call after the user saved new credentials).</summary>
    public void ResetLoginBlock() => LoginBlockedUntilUtc = null;

    private async Task<LoginOutcome> LoginClassicAsync(string username, string password, string? tmpToken, CancellationToken ct)
    {
        var (entryStatus, entryBody, _) = await GetAsync("/?_type=loginData&_tag=login_entry", ct).ConfigureAwait(false);
        TraceStep("classic: GET login_entry -> " + Describe(entryStatus, entryBody));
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

        // The router's own page posts one of these as _sessionTOKEN, depending on the firmware.
        var candidates = new List<(string Source, string Token)>();
        if (!string.IsNullOrEmpty(sessToken))
        {
            candidates.Add(("login_entry sess_token", sessToken));
        }

        if (!string.IsNullOrEmpty(tmpToken) && tmpToken != sessToken)
        {
            candidates.Add(("landing page _sessionTmpToken", tmpToken));
        }

        if (candidates.Count == 0)
        {
            candidates.Add(("none (empty)", string.Empty));
        }

        foreach (var (source, sessionToken) in candidates)
        {
            var (tokenStatus, tokenBody, _) = await GetAsync("/?_type=loginData&_tag=login_token&_=" + NextCacheBuster(), ct).ConfigureAwait(false);
            TraceStep("classic: GET login_token -> " + Describe(tokenStatus, tokenBody));
            var loginToken = ZteResponseParser.Parse(tokenBody).RootText;
            if (tokenStatus >= 400 || string.IsNullOrWhiteSpace(loginToken))
            {
                return new LoginOutcome { Family = "classic", Message = "The router did not issue a login token (login_token endpoint unavailable)." };
            }

            var form = new List<KeyValuePair<string, string>>
            {
                new("action", "login"),
                new("Password", Sha256Hex(password + loginToken)),
                new("Username", username),
                new("_sessionTOKEN", sessionToken),
            };

            var (postStatus, postBody) = await PostFormAsync("/?_type=loginData&_tag=login_entry", form, ct).ConfigureAwait(false);
            TraceStep("classic: POST login_entry (_sessionTOKEN from " + source + ") -> " + Describe(postStatus, postBody) + "; cookies: " + CookieNames());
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

            if (await VerifyLoggedInAsync(ct).ConfigureAwait(false))
            {
                return new LoginOutcome { Success = true, Family = "classic", Message = "Logged in with the router's SHA-256 token login (session token from " + source + ")." };
            }
        }

        return new LoginOutcome { Family = "classic", Message = "The router accepted the login request but did not open an authenticated session (see the login trace in the report)." };
    }

    private async Task<LoginOutcome> LoginVueAsync(string username, string password, string? tmpToken, CancellationToken ct)
    {
        var (status, body, _) = await GetAsync("/?_type=loginsceneData&_tag=login_token_json&_=" + NextCacheBuster(), ct).ConfigureAwait(false);
        TraceStep("vue: GET login_token_json -> " + Describe(status, body));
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
            new("_sessionTOKEN", sessionToken ?? tmpToken ?? SessionToken ?? string.Empty),
        };

        var (postStatus, postBody) = await PostFormAsync("/?_type=loginData&_tag=login_entry", form, ct).ConfigureAwait(false);
        TraceStep("vue: POST login_entry (_sessionTOKEN from " + (sessionToken is not null ? "login_token_json" : tmpToken is not null ? "landing page _sessionTmpToken" : "none") + ") -> "
                  + Describe(postStatus, postBody) + "; cookies: " + CookieNames());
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

    /// <summary>
    /// After the login POST the router's own page simply reloads; the session is authenticated
    /// when the landing page has turned into the console (no login form, console data calls)
    /// and a status view does not answer with the login form. Only the real login form counts
    /// as "login page": console pages also contain password inputs and session-timeout code.
    /// </summary>
    public async Task<bool> VerifyLoggedInAsync(CancellationToken ct)
    {
        var (status, body, _) = await GetAsync("/", ct).ConfigureAwait(false);
        TraceStep("verify: GET / -> " + Describe(status, body) + "; markers: [" + string.Join(",", PageMarkers(body)) + "]");
        if (status >= 400)
        {
            return false;
        }

        RootPageHtml = body;
        var tmp = ExtractTmpToken(body);
        if (tmp is not null)
        {
            SessionToken = tmp;
        }

        var rootIsLogin = ZteResponseParser.IsLoginPage(body);

        if (UiFamily == "vue")
        {
            var (vueStatus, vueBody, _) = await GetAsync("/?_type=vueData&_tag=vue_home_device_data_no_update_sess&_=" + NextCacheBuster(), ct).ConfigureAwait(false);
            var vueDoc = ZteResponseParser.Parse(vueBody);
            TraceStep("verify: vueData home -> " + Describe(vueStatus, vueBody));
            if (vueStatus < 400 && vueDoc.Format is "json" or "xml" && !vueDoc.IsSessionTimeout && !vueDoc.IsError)
            {
                return true;
            }
        }

        var (viewStatus, viewBody) = await GetViewAsync("statusMgr", ct).ConfigureAwait(false);
        var viewDoc = ZteResponseParser.Parse(viewBody);
        TraceStep("verify: menuView statusMgr -> " + Describe(viewStatus, viewBody) + "; markers: [" + string.Join(",", PageMarkers(viewBody)) + "]");
        var viewIsLogin = viewStatus < 400 && viewDoc.LooksLikeLoginPage;

        if (rootIsLogin || viewIsLogin)
        {
            // The router still shows its login form: the session was not accepted.
            return false;
        }

        if (body.Contains("menuData", StringComparison.OrdinalIgnoreCase))
        {
            // The landing page is the console itself (it loads its data pages via menuData).
            return true;
        }

        // Neither the login form nor the console: the status view decides.
        return viewStatus < 400 && viewBody.Length > 0 && !viewDoc.IsSessionTimeout;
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
            if (ZteResponseParser.Parse(body).LooksLikeLoginPage)
            {
                // The router answered with its login page: the session is no longer valid.
                IsLoggedIn = false;
            }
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
