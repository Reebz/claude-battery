using ClaudeBatteryWin.Models;

namespace ClaudeBatteryWin.Services;

/// <summary>
/// The swappable transport to claude.ai. Two implementations are possible per the U2 spike
/// verdict: a <c>SocketsHttpHandler</c> with a shared <c>CookieContainer</c>, or polling inside
/// the authenticated WebView2 if the TLS/JA3 fingerprint gates a separate <c>HttpClient</c>
/// (Cloudflare <c>__cf_bm</c> is bound to a fingerprint bundle, not the UA). Both satisfy this
/// interface so the rest of the app (U4 polling, U7 org discovery) does not know which transport
/// is in use.
///
/// All methods are cancelable. The active account's cookies must already be primed into the
/// shared cookie jar (via the AccountStore activation boundary) before these are called; the
/// transport does not take a session key per call. The one exception is
/// <see cref="GetAccountEmailAsync"/>, which is told whose session to ask about. Mirrors the Mac
/// <c>ClaudeAPI</c> request surface (Services/ClaudeAPI.swift): same endpoints, same header set.
/// </summary>
public interface IClaudeApi
{
    /// <summary>
    /// Fetch and decode <c>GET /api/organizations/{organizationId}/usage</c>. Returns the raw
    /// response shape (legacy tiers and/or the newer <c>limits[]</c>/<c>spend</c>); the caller
    /// (U4) resolves it into a <see cref="UsageSnapshot"/>.
    /// </summary>
    /// <exception cref="ClaudeAuthException">Thrown on a 401/403 so the caller can mark the
    /// account auth-failed without a credential prompt being raised.</exception>
    Task<UsageApiResponse> GetUsageAsync(string organizationId, CancellationToken cancellationToken);

    /// <summary>
    /// Fetch and decode <c>GET /api/organizations/{organizationId}/prepaid/credits</c>. Returns
    /// null when credits are unavailable (any non-2xx, decode failure, transport error, or request
    /// timeout), so the caller degrades silently to no-credits (R13); it does not throw for the
    /// credits path. The one exception is the caller's own cancellation, which propagates as
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    Task<Credits?> GetCreditsAsync(string organizationId, CancellationToken cancellationToken);

    /// <summary>
    /// The signed-in address, from <c>GET /api/account</c> (R19).
    ///
    /// Returns null on anything at all that goes wrong - a non-200, a Cloudflare block, a decode
    /// failure, a timeout - because this is a cosmetic label lookup and a sign-in must never fail
    /// over it. Runs once per sign-in, never on the poll.
    ///
    /// The request goes out on a transport of its own, with only the given session's cookies. The
    /// shared jar can change hands at any moment (an account switch, a removal, a second sign-in),
    /// and the answer would then name somebody else.
    /// </summary>
    /// <param name="cookieHeader">The session's full cookie set, or null to send the session key alone.</param>
    /// <param name="userAgent">The browser the cookies were issued to, or null when that is not known,
    /// which keeps the User-Agent this transport already sends.</param>
    Task<string?> GetAccountEmailAsync(
        string sessionKey, string? cookieHeader, string? userAgent, CancellationToken cancellationToken);

    /// <summary>
    /// Fetch and decode <c>GET /api/organizations</c> for org discovery (U7). Never returns the
    /// first org as a default; the caller decides auto-select vs picker. An empty list means a 2xx
    /// response whose body decoded to an empty array: no organizations were found (a Pro/Max plan
    /// may be required). A failed request is never reported as an empty list.
    /// </summary>
    /// <exception cref="ClaudeAuthException">Thrown on a 401/403.</exception>
    /// <exception cref="System.Net.Http.HttpRequestException">Thrown when the response is any other
    /// non-2xx (5xx, 429, a non-403 Cloudflare challenge) or a 2xx with an empty body, so a transient
    /// outage reads as a connection error rather than "no organizations". The message is a constant
    /// with no body or header material (redaction gate).</exception>
    Task<IReadOnlyList<Organization>> GetOrganizationsAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Raised by <see cref="IClaudeApi"/> when claude.ai returns 401 or 403, so the polling layer
/// (U4) maps it to the auth-failed tray state (R10) instead of treating it as a transient transport
/// failure. Carries the offending status code.
/// </summary>
public sealed class ClaudeAuthException : Exception
{
    public int StatusCode { get; }

    /// <summary>
    /// What the 401/403 most likely means. Only <see cref="AuthFailureKind.Session"/> is a sign-out;
    /// the poller (U4) backs off on the other two. Derived from headers, plus a bool-only read of a
    /// small JSON 403 body for <see cref="AuthFailureKind.RegionUnavailable"/>; nothing else from the
    /// response is retained (redaction gate). Defaults to <see cref="AuthFailureKind.Session"/>, so
    /// a block is never assumed where the tells are not computed. When a response carries both a
    /// region body and a Cloudflare tell, <see cref="AuthFailureKind.RegionUnavailable"/> wins.
    /// </summary>
    public AuthFailureKind Kind { get; }

    public ClaudeAuthException(int statusCode, AuthFailureKind kind = AuthFailureKind.Session)
        : base($"claude.ai returned HTTP {statusCode} (authentication failure)")
    {
        StatusCode = statusCode;
        Kind = kind;
    }
}

/// <summary>Why claude.ai answered 401/403. See <see cref="ClaudeAuthException.Kind"/>.</summary>
public enum AuthFailureKind
{
    /// <summary>A genuine auth rejection (e.g. <c>account_session_invalid</c>): sign in again.</summary>
    Session,

    /// <summary>
    /// A Cloudflare bot-block tell (a <c>cf-mitigated: challenge</c> header, or a 403 with an HTML
    /// content type). The poller gives the FIRST restored poll one penalty-free retry - the shared
    /// jar re-earns a fresh <c>__cf_bm</c> via <c>Set-Cookie</c> - then backs off. Header-only and
    /// status-independent, so the poller still requires a 403 before trusting it.
    /// </summary>
    CloudflareBlock,

    /// <summary>
    /// A 403 whose JSON body carries <c>error.details.error_code == "region_unavailable"</c>:
    /// claude.ai refusing an unsupported region (a VPN that dropped). Backs off, never signs out.
    /// </summary>
    RegionUnavailable,
}
