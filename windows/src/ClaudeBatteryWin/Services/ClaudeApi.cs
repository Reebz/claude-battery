using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClaudeBatteryWin.Models;

// Test-only seam: lets ClaudeApiTests inject a stub HttpMessageHandler (to capture the outbound
// HttpRequestMessage and script responses) without exposing the transport ctor publicly. Declared
// here rather than in the csproj so U1's project file is untouched.
[assembly: InternalsVisibleTo("ClaudeBatteryWin.Tests")]

namespace ClaudeBatteryWin.Services;

/// <summary>
/// The default <see cref="IClaudeApi"/> transport: a <c>SocketsHttpHandler</c> with a shared
/// <c>CookieContainer</c>. Mirrors the Mac <c>ClaudeAPI</c> (Services/ClaudeAPI.swift) request
/// surface verbatim - same base URL, same endpoints, same header set and values.
///
/// Cookie handling parity with the Mac jar: <c>UseCookies=true</c> + the injected shared
/// <see cref="CookieContainer"/> means the handler auto-applies every <c>Set-Cookie</c>, so a
/// rotating Cloudflare <c>__cf_bm</c> is absorbed passively and the next request carries the new
/// value - no explicit <c>Cookie</c> header is ever set (an explicit one would suppress the jar's
/// rotation-updated cookies, the same trap the Mac avoids).
///
/// Credential-prompt safety: <c>Credentials=null</c>, <c>UseDefaultCredentials=false</c>,
/// <c>PreAuthenticate=false</c> ensure a 401/403 never raises a Windows credential dialog (the
/// .NET analog of the Mac ephemeral-session fix). A refusal is mapped to
/// <see cref="ClaudeAuthException"/> with its reason, for the poll and both sign-in routes.
///
/// Per the U2 spike verdict, this <c>SocketsHttpHandler</c> transport is used when an
/// out-of-process <c>HttpClient</c> poll clears Cloudflare; if the TLS/JA3 fingerprint gates it
/// (403), an in-WebView2 implementation of <see cref="IClaudeApi"/> is substituted instead.
/// </summary>
public sealed class ClaudeApi : IClaudeApi, IDisposable
{
    /// <summary>Base URL for every claude.ai endpoint. Matches Mac <c>ClaudeAPI.baseURL</c>.</summary>
    public const string BaseUrl = "https://claude.ai";

    // --- Header values, copied verbatim from Mac ClaudeAPI.swift (the single source of truth). ---
    private const string ClientPlatformValue = "web_claude_ai";
    private const string ClientVersionValue = "1.0.0";
    private const string SecFetchDestValue = "empty";
    private const string SecFetchModeValue = "cors";
    private const string SecFetchSiteValue = "same-origin";
    private const string RefererValue = BaseUrl + "/settings/usage";

    /// <summary>
    /// The fallback outbound User-Agent for an account whose sign-in brought none. It matches a current
    /// Chromium-Edge WebView2 UA shape so its polls are plausible; the UA of its next sign-in through the
    /// window replaces it. UA match is necessary, not sufficient, for Cloudflare.
    /// </summary>
    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) "
        + "Chrome/124.0.0.0 Safari/537.36 Edg/124.0.0.0";

    /// <summary>
    /// The User-Agent an account's requests carry: the one of the browser its session was captured in, else
    /// the frozen <see cref="DefaultUserAgent"/>. An empty stored one counts as none, because the ctor
    /// rejects it. An account stored before the app kept it has none until its next sign-in.
    /// </summary>
    internal static string ResolveSeedUserAgent(Account? account) =>
        account?.UserAgent is { Length: > 0 } ua ? ua : DefaultUserAgent;

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _userAgent;

    // Test-only origin override. Production always targets BaseUrl; the cookie-rotation test
    // points the real SocketsHttpHandler at a loopback HttpListener so the shared CookieContainer's
    // Set-Cookie absorption can be exercised end-to-end. Null in every production path.
    private readonly string _origin;

    // Builds a transport like this one on another cookie jar and User-Agent, for ForSession below.
    private readonly Func<CookieContainer, string, ClaudeApi> _createSibling;

    /// <summary>
    /// JSON options for the stable-shape endpoints (credits, organizations): <c>convertFromSnakeCase</c>
    /// (so <c>billing_type</c>, <c>amount_minor</c> map to the C# record properties), case-insensitive
    /// names, and number-from-string tolerance. Unknown keys are ignored so a server-side shape drift
    /// degrades rather than throwing the decode. The <c>/usage</c> body does not use these options - it
    /// decodes via <see cref="UsageResponseParser"/>, whose <c>resets_at</c> handling lives in the one
    /// shared <see cref="ResetDateParser"/> (KTD2).
    /// </summary>
    private static readonly JsonSerializerOptions JsonOptions = BuildJsonOptions();

    /// <summary>
    /// Production ctor. Builds the <c>SocketsHttpHandler</c> with the fixed cookie/credential
    /// configuration and owns the resulting <see cref="HttpClient"/>.
    /// </summary>
    /// <param name="cookieJar">The process-wide shared cookie container primed at the account
    /// activation boundary (U5). Must be the same instance the AccountStore primes, so cookie
    /// rotation and account switches are reflected here.</param>
    /// <param name="userAgent">The WebView2 session User-Agent, read as soon as the sign-in
    /// browser is up and handed in here. UA match is necessary (not sufficient)
    /// for Cloudflare; it must equal the login session's UA verbatim.</param>
    public ClaudeApi(CookieContainer cookieJar, string userAgent)
        : this(cookieJar, userAgent, CreateHandler)
    {
    }

    /// <summary>
    /// The production construction with the handler left to the caller, so a test can stand in for
    /// claude.ai and still see which cookie jar each request was given.
    /// </summary>
    internal ClaudeApi(CookieContainer cookieJar, string userAgent, Func<CookieContainer, HttpMessageHandler> createHandler)
    {
        ArgumentNullException.ThrowIfNull(cookieJar);
        if (string.IsNullOrEmpty(userAgent))
        {
            throw new ArgumentException("User-Agent must be the non-empty WebView2-captured UA.", nameof(userAgent));
        }

        _userAgent = userAgent;
        _httpClient = new HttpClient(createHandler(cookieJar), disposeHandler: true)
        {
            // Mirrors the Mac timeoutIntervalForRequest = 30.
            Timeout = TimeSpan.FromSeconds(30),
        };
        _ownsHttpClient = true;
        _origin = BaseUrl;
        _createSibling = (jar, agent) => new ClaudeApi(jar, agent, createHandler);
    }

    private static HttpMessageHandler CreateHandler(CookieContainer cookieJar) => new SocketsHttpHandler
    {
        UseCookies = true,
        CookieContainer = cookieJar,
        // No credential path: a 401/403 must surface as data, never as a Windows credential
        // prompt (the .NET analog of the Mac ephemeral-session urlCredentialStorage = nil).
        Credentials = null,
        PreAuthenticate = false,
        AutomaticDecompression = DecompressionMethods.All,
    };

    /// <summary>
    /// Test seam. Accepts a caller-built <see cref="HttpMessageHandler"/> (e.g. a stub that
    /// captures the request and scripts the response) so the header set, auth-error mapping, and
    /// cookie rotation can be asserted without a network. The handler is responsible for its own
    /// cookie behavior; this ctor does not dispose the supplied <see cref="HttpClient"/>.
    /// </summary>
    internal ClaudeApi(HttpClient httpClient, string userAgent, string? originOverride = null, bool ownsHttpClient = false)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _userAgent = string.IsNullOrEmpty(userAgent)
            ? throw new ArgumentException("User-Agent must be non-empty.", nameof(userAgent))
            : userAgent;
        _ownsHttpClient = ownsHttpClient;
        _origin = originOverride ?? BaseUrl;
        _createSibling = (_, agent) => new ClaudeApi(httpClient, agent, originOverride);
    }

    /// <summary>
    /// Test-only factory: a <see cref="ClaudeApi"/> over a real <c>SocketsHttpHandler</c> with the
    /// exact production cookie/credential configuration, but targeting <paramref name="origin"/>
    /// (a loopback server) so the shared <see cref="CookieContainer"/>'s <c>Set-Cookie</c>
    /// absorption (the <c>__cf_bm</c> rotation path) is exercised end-to-end. Disposes its handler.
    /// </summary>
    internal static ClaudeApi CreateForLoopbackTest(CookieContainer cookieJar, string userAgent, string origin)
    {
        var client = new HttpClient(CreateHandler(cookieJar), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        return new ClaudeApi(client, userAgent, origin, ownsHttpClient: true);
    }

    /// <inheritdoc />
    public async Task<UsageApiResponse> GetUsageAsync(string organizationId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(organizationId);
        // Escape the server-supplied org id before interpolating it into the path (U20/#23): a
        // path-special character would otherwise reach the URL unescaped. Same-origin GET, low risk,
        // but a defensive default.
        var path = $"/api/organizations/{Uri.EscapeDataString(organizationId)}/usage";
        var (status, bytes) = await SendAsync(
            path, throwOnAuth: true, cancellationToken, asksAboutOneOrganization: true).ConfigureAwait(false);

        // Decode /usage through the tolerant per-field parser (Mac KTD1), NOT strict STJ: a drifted
        // field type (is_active as a string, percent as a non-numeric string, scope as a scalar)
        // degrades to null rather than throwing the whole body. UsageResponseParser delegates
        // resets_at to ResetDateParser (AssumeUniversal | AdjustToUniversal), so an offset-naive ISO
        // value resolves as UTC. The 25 UsageParsingTests exercise this exact parser, so the tested
        // decode is the shipped decode.
        // A null/empty body here means SendAsync saw a non-success, non-auth status (5xx, 429,
        // a non-403 Cloudflare challenge) or an empty 2xx - NOT a usable usage payload. Throw so the
        // poller's catch-all arm classifies it as a hard failure with backoff (review #5): the old
        // `new UsageApiResponse()` fallback published an empty snapshot as a SUCCESSFUL poll,
        // masking server incidents with fresh-looking data. Message is a constant - no body or
        // header material (redaction gate). A body that is not JSON ends here too, and the parser's own
        // exception is left out because it can quote the body.
        if (bytes is { Length: > 0 })
        {
            try
            {
                return UsageResponseParser.Parse(bytes);
            }
            catch (JsonException)
            {
            }
        }

        throw NothingUsable("claude.ai /usage returned no usable body (non-success status, empty response or no JSON).", status);
    }

    /// <summary>
    /// The failure for an answer with nothing usable in it. It carries the status, because that is how a
    /// caller tells it from no answer at all.
    /// </summary>
    private static HttpRequestException NothingUsable(string message, int status) =>
        new(message, inner: null, (HttpStatusCode)status);

    /// <inheritdoc />
    public async Task<Credits?> GetCreditsAsync(string organizationId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(organizationId);
        var path = $"/api/organizations/{Uri.EscapeDataString(organizationId)}/prepaid/credits";

        // Credits degrade silently to null on ANY failure (non-2xx, decode error, transport throw)
        // so the caller renders no-credits rather than failing the whole poll (R13). The Mac uses
        // try? on both the fetch and the decode; mirror that by swallowing here.
        try
        {
            return await SendAndDecodeAsync<Credits>(path, throwOnAuth: false, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw; // Honor the CALLER's cancellation; only credits-specific failures degrade to null.
        }
        catch
        {
            // Includes a request timeout: SendAsync's own 30s deadline cancels only its linked
            // token, so the TaskCanceledException it raises arrives with the caller's token still
            // un-cancelled. That is a credits failure like any other and degrades to null (R13).
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Organization>> GetOrganizationsAsync(
        string sessionKey, string? cookieHeader, string? userAgent, CancellationToken cancellationToken)
    {
        const string path = "/api/organizations";
        using var session = ForSession(sessionKey, cookieHeader, userAgent);
        var (status, bytes) = await session.SendAsync(path, throwOnAuth: true, cancellationToken).ConfigureAwait(false);

        // A null/empty body means SendAsync saw a non-success, non-auth status (5xx, 429, a
        // non-403 Cloudflare challenge) or an empty 2xx - an outage, NOT "this login has no
        // organizations". Mapping it to an empty list told the user a Pro or Max plan may be required
        // during a transient incident. Throw a plain transport error instead so org discovery shows
        // "Connection error" and the manual paste reports a connection error, mirroring GetUsageAsync.
        // Only a 2xx body that decodes to an empty array is a real "no organizations". Message is a
        // constant - no body or header material (redaction gate).
        if (bytes is not { Length: > 0 })
        {
            throw NothingUsable("claude.ai /api/organizations returned no usable body (non-success status or empty response).", status);
        }

        var orgs = JsonSerializer.Deserialize<List<Organization>>(bytes, JsonOptions);
        return orgs ?? new List<Organization>();
    }

    /// <summary>
    /// A second transport for asking about one session, on a cookie jar that holds nothing else.
    /// Whatever the user does to the shared jar meanwhile cannot reach it, and cookies claude.ai
    /// sends back to it cannot reach the shared jar. The caller disposes it.
    /// </summary>
    private ClaudeApi ForSession(string sessionKey, string? cookieHeader, string? userAgent) =>
        _createSibling(
            AccountStore.CreateCookieJar(sessionKey, cookieHeader),
            string.IsNullOrEmpty(userAgent) ? _userAgent : userAgent);

    /// <inheritdoc />
    public async Task<SessionOwner> GetSessionOwnerAsync(
        string sessionKey, string? cookieHeader, string? userAgent, CancellationToken cancellationToken)
    {
        int status;
        byte[]? body;
        try
        {
            using var session = ForSession(sessionKey, cookieHeader, userAgent);
            (status, body) = await session.SendAsync("/api/account", throwOnAuth: true, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ClaudeAuthException refusal) when (refusal.Kind == AuthFailureKind.Session)
        {
            return new SessionOwner(SessionOwnerKind.Refused);
        }
        catch (Exception)
        {
            // A region block, a Cloudflare check, a timeout or no connection. This never touches the
            // poll path's block counter.
            return new SessionOwner(SessionOwnerKind.CannotTell);
        }

        if (status is 429 or >= 500)
        {
            return new SessionOwner(SessionOwnerKind.CannotTell);
        }

        return AddressIn(body) is { } email
            ? new SessionOwner(SessionOwnerKind.Named, email)
            : new SessionOwner(SessionOwnerKind.Unnamed);
    }

    /// <inheritdoc />
    public async Task<SessionOwner> GetStoredSessionOwnerAsync(
        string sessionKey, string? cookieHeader, string? userAgent, bool accountEndpointRefusesEveryone,
        CancellationToken cancellationToken)
    {
        var owner = await GetSessionOwnerAsync(sessionKey, cookieHeader, userAgent, cancellationToken).ConfigureAwait(false);
        if (owner.Kind == SessionOwnerKind.Refused && accountEndpointRefusesEveryone)
        {
            owner = new SessionOwner(SessionOwnerKind.CannotTell);
        }

        if (owner.Kind is SessionOwnerKind.Named or SessionOwnerKind.Refused)
        {
            return owner;
        }

        try
        {
            // Not on the first request's transport, because its answer may have cleared the session
            // cookie from that jar. A request without one is refused however well the session works.
            await GetOrganizationsAsync(sessionKey, cookieHeader, userAgent, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ClaudeAuthException refusal) when (refusal.Kind == AuthFailureKind.Session)
        {
            return new SessionOwner(SessionOwnerKind.Refused);
        }
        catch (Exception)
        {
            // Not a refusal, so the session is not known to have ended.
        }

        return owner;
    }

    /// The address in an <c>/api/account</c> body, or null when the body has another shape. One of the app's own
    /// labels is no address: an entry that got it would still count as unnamed, and get it again without end.
    private static string? AddressIn(byte[]? body)
    {
        if (body is not { Length: > 0 })
        {
            return null;
        }

        try
        {
            var email = JsonSerializer.Deserialize<AccountProfile>(body, JsonOptions)?.EmailAddress?.Trim();
            return email is null || AuthManager.IsPlaceholderEmail(email) ? null : email;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The one field <c>GET /api/account</c> is called for. Chosen over the bootstrap
    /// endpoint, which returns roughly fifteen times as much for the same address.</summary>
    private sealed record AccountProfile
    {
        public string? EmailAddress { get; init; }
    }

    /// <summary>
    /// Build, send, and STJ-decode a GET to <paramref name="path"/> for the small, stable-shape
    /// endpoints (credits). The polymorphic, drift-prone <c>/usage</c> body does NOT
    /// use this path - it decodes via <see cref="UsageResponseParser"/> for per-field tolerance.
    /// Maps a refusal to <see cref="ClaudeAuthException"/> when <paramref name="throwOnAuth"/> is set;
    /// any other non-2xx returns the default (null) so the caller can treat it as a soft failure.
    /// </summary>
    private async Task<T?> SendAndDecodeAsync<T>(string path, bool throwOnAuth, CancellationToken cancellationToken)
    {
        var (_, bytes) = await SendAsync(path, throwOnAuth, cancellationToken).ConfigureAwait(false);
        if (bytes is not { Length: > 0 })
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(bytes, JsonOptions);
    }

    /// <summary>
    /// Build, send, and return the status and raw response body bytes for a GET to <paramref name="path"/>.
    /// Maps a refusal to <see cref="ClaudeAuthException"/> when <paramref name="throwOnAuth"/> is set;
    /// any other non-2xx (or a refusal when <paramref name="throwOnAuth"/> is false) returns a
    /// null body so the caller treats it as a soft failure. The body is read in full so the caller can
    /// choose its own decoder (strict STJ for stable shapes, the tolerant parser for <c>/usage</c>).
    /// </summary>
    /// <param name="asksAboutOneOrganization">Whether a 404 can mean that the session cannot see the
    /// organization. On any other path it means that the endpoint moved, which refuses nobody.</param>
    private async Task<(int Status, byte[]? Body)> SendAsync(
        string path, bool throwOnAuth, CancellationToken cancellationToken, bool asksAboutOneOrganization = false)
    {
        using var request = BuildRequest(path);

        // HttpClient.Timeout stops applying once SendAsync returns at the ResponseHeadersRead boundary,
        // so on its own it does NOT bound the body read below - a server that returns 200 headers then
        // stalls the body would hang ReadAsByteArrayAsync indefinitely (the poll token is not cancelled
        // during a healthy poll), silently wedging the whole chained poll loop. A linked CTS with an
        // explicit deadline covers the entire transfer (headers + body), restoring Mac URLSession
        // timeoutIntervalForRequest = 30 parity. The deadline cancels timeoutCts only; the caller's
        // cancellationToken stays un-cancelled, so a body stall surfaces to the poller as a hard
        // failure with backoff (UsageService's cancellationToken.IsCancellationRequested filter is
        // false) rather than as a benign "poll cancelled" no-op.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
        var timeoutToken = timeoutCts.Token;

        // Never on the caller's thread, which can be the UI thread: a request starts with Windows looking for a
        // proxy, and that can take seconds and freezes every window meanwhile. A cancel does not end the search.
        // This waits for it all the same, so that an answer that still comes is disposed here and no request
        // outlives its call.
        using var response = await Task.Run(
            () => _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutToken), timeoutToken)
            .ConfigureAwait(false);

        var status = (int)response.StatusCode;

        if (throwOnAuth && (status is 401 or 403 || (status == 404 && asksAboutOneOrganization)))
        {
            // The tells are the headers and two short strings from a small JSON body. Only the reason they
            // lead to reaches the exception (redaction gate). A 401 needs none: it means the same whatever its body says.
            var (errorCode, errorType) = status == 401
                ? default
                : await ReadErrorAsync(response, timeoutToken).ConfigureAwait(false);
            if (RefusedAnswer.ReasonFor(status, LooksLikeCloudflareBlock(response), errorCode, errorType) is { } reason)
            {
                throw new ClaudeAuthException(status, reason);
            }
        }

        if (!response.IsSuccessStatusCode)
        {
            DebugLogUnexpectedStatus(status);
            return (status, null);
        }

        return (status, await response.Content.ReadAsByteArrayAsync(timeoutToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Whether Cloudflare, or another box on the way, answered instead of claude.ai, told from RESPONSE
    /// HEADERS ONLY. True when Cloudflare's documented challenge-mitigation header
    /// <c>cf-mitigated: challenge</c> is present (its only valid value), or when the content type is
    /// anything but <c>application/json</c>, the type of claude.ai's own refusals. So HTML, plain text,
    /// <c>application/problem+json</c> and no content type at all are a block, and an empty body is one
    /// unless the header says <c>application/json</c>. Cloudflare sends that type only to a request that asks
    /// for it with an Accept header, and <see cref="BuildRequest"/> sets none.
    ///
    /// In doubt it is a block. Calling a block an ended session stops the poll and lets another person's
    /// sign-in replace a working entry. The other way round, the card still offers to sign in again.
    ///
    /// Bare <c>cf-ray</c>/<c>Server: cloudflare</c> are deliberately NOT used: claude.ai sits entirely
    /// behind Cloudflare, so those are on every response (a 200, a genuine 401, a real auth 403 alike)
    /// and add no discrimination.
    /// Means something on a 403 only, which <see cref="RefusedAnswer.ReasonFor"/> sees to.
    /// </summary>
    private static bool LooksLikeCloudflareBlock(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("cf-mitigated", out var values))
        {
            foreach (var value in values)
            {
                if (string.Equals(value?.Trim(), "challenge", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return !SaysItIsJson(response);
    }

    /// <summary>
    /// Whether the content type is <c>application/json</c>. It reads the response HEADER, not the body (no
    /// ReadAsStringAsync/ByteArrayAsync). A missing header is null and so another type.
    /// </summary>
    private static bool SaysItIsJson(HttpResponseMessage response) =>
        string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The <c>error.details.error_code</c> and <c>error.type</c> of a refusal's JSON body, such as
    /// <c>{"error":{"type":"permission_error","details":{"error_code":"region_unavailable"}}}</c> (captured
    /// live from a Moscow IP on 2026-10-06). An expired session is ALSO a JSON 403
    /// (<c>account_session_invalid</c>), so the headers cannot tell them apart and the body has to be read.
    /// Only these two strings leave this method, and no further than <see cref="RefusedAnswer"/>; the bytes
    /// are dropped here and never logged (redaction gate). A body with anything else in it answers null,
    /// which names no reason. One that is cut off throws, because the reason was in it: calling that an
    /// ended session would stop the poll, and would let another person's sign-in replace a working entry.
    /// Caller cancellation still propagates.
    /// </summary>
    private static async Task<(string? Code, string? Type)> ReadErrorAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!SaysItIsJson(response))
        {
            return default;
        }

        // The error body is a few hundred bytes; refuse anything that announces itself as large.
        if (response.Content.Headers.ContentLength is > 64 * 1024)
        {
            return default;
        }

        try
        {
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !UsageResponseParser.TryGetObject(doc.RootElement, "error", out var error))
            {
                return default;
            }

            var code = UsageResponseParser.TryGetObject(error, "details", out var details)
                ? UsageResponseParser.GetString(details, "error_code")
                : null;
            return (code, UsageResponseParser.GetString(error, "type"));
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or HttpRequestException))
        {
            return default;
        }
    }

    /// <summary>
    /// Construct the request with the exact header set and values from Mac <c>ClaudeAPI.swift</c>.
    /// Restricted headers (<c>User-Agent</c>, <c>Referer</c>, <c>Origin</c>, the <c>sec-fetch-*</c>
    /// set) go through <c>TryAddWithoutValidation</c> so .NET does not reject or reformat them.
    /// No <c>Cookie</c> header is set: the handler supplies it from the shared jar and updates the
    /// jar from <c>Set-Cookie</c>, preserving <c>__cf_bm</c> rotation (Mac makeRequest contract).
    /// </summary>
    private HttpRequestMessage BuildRequest(string path)
    {
        // The request target uses _origin (BaseUrl in production; a loopback origin only under the
        // cookie-rotation test). The origin/referer header VALUES stay the claude.ai literals so
        // the wire headers always match the Mac verbatim regardless of transport target.
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_origin + path));
        var headers = request.Headers;

        headers.TryAddWithoutValidation("anthropic-client-platform", ClientPlatformValue);
        headers.TryAddWithoutValidation("anthropic-client-version", ClientVersionValue);
        headers.TryAddWithoutValidation("User-Agent", _userAgent);
        headers.TryAddWithoutValidation("sec-fetch-dest", SecFetchDestValue);
        headers.TryAddWithoutValidation("sec-fetch-mode", SecFetchModeValue);
        headers.TryAddWithoutValidation("sec-fetch-site", SecFetchSiteValue);
        headers.TryAddWithoutValidation("origin", BaseUrl);
        headers.TryAddWithoutValidation("referer", RefererValue);

        return request;
    }

    private static JsonSerializerOptions BuildJsonOptions()
    {
        return new JsonSerializerOptions
        {
            // Mac decoder.keyDecodingStrategy = .convertFromSnakeCase.
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
        };
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    // --- Debug-only logging (Mac critical-pattern 4). -------------------------------------------
    // Every method that could touch a secret (cookie values, sessionKey, __cf_bm, raw bodies, raw
    // headers) is gated behind [Conditional("DEBUG")] so it is compiled out of Release builds
    // entirely - the release-build test asserts no such string can reach a log sink.

    [Conditional("DEBUG")]
    private static void DebugLogUnexpectedStatus(int status)
    {
        // Status code only - never the body, which may echo cookie/session material.
        Debug.WriteLine($"[ClaudeApi] Unexpected HTTP status: {status}");
    }
}
