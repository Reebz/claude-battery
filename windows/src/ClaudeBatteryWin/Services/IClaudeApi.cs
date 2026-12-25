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
/// shared cookie jar (via the AccountStore activation boundary) before the two a poll sends,
/// <see cref="GetUsageAsync"/> and <see cref="GetCreditsAsync"/>. The others are about one session and
/// are told which: each goes out on a transport of its own, with only that session's cookies. The
/// shared jar can change hands at any moment (an account switch, a removal, a second sign-in), and the
/// answer would then be about somebody else. Mirrors the Mac <c>ClaudeAPI</c> request surface
/// (Services/ClaudeAPI.swift): same endpoints, same header set.
/// </summary>
public interface IClaudeApi
{
    /// <summary>
    /// Fetch and decode <c>GET /api/organizations/{organizationId}/usage</c>. Returns the raw
    /// response shape (legacy tiers and/or the newer <c>limits[]</c>/<c>spend</c>); the caller
    /// (U4) resolves it into a <see cref="UsageSnapshot"/>.
    /// </summary>
    /// <exception cref="ClaudeAuthException">claude.ai refused, for the reason it carries. No credential
    /// prompt is raised.</exception>
    /// <exception cref="System.Net.Http.HttpRequestException">With a <c>StatusCode</c>, claude.ai
    /// answered with nothing usable. Without one there was no connection. A timeout throws
    /// <see cref="TaskCanceledException"/> instead.</exception>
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
    /// Who a session belongs to, from <c>GET /api/account</c>: the entry's label (R19) and what tells
    /// two people in one organization apart (#64).
    ///
    /// Never throws except on the caller's own cancellation. What went wrong is part of the answer,
    /// because a sign-in may only write over a stored entry when it knows whose entry that is. Never
    /// called by the poll.
    /// </summary>
    /// <param name="cookieHeader">The session's full cookie set, or null to send the session key alone.</param>
    /// <param name="userAgent">The browser the cookies were issued to, or null when that is not known,
    /// which keeps the User-Agent this transport already sends.</param>
    Task<SessionOwner> GetSessionOwnerAsync(
        string sessionKey, string? cookieHeader, string? userAgent, CancellationToken cancellationToken);

    /// <summary>
    /// The same question about a session that is already stored, whose session may have ended. When
    /// <c>GET /api/account</c> neither names a person nor refuses the session,
    /// <c>GET /api/organizations</c> is asked with the same cookies, and only its refusal means that
    /// the session has ended. That is at most two requests.
    /// </summary>
    /// <param name="accountEndpointRefusesEveryone">
    /// True when <c>GET /api/account</c> also refused the session that is signing in right now. That
    /// session works, so a refusal there says nothing about the stored one and the organizations
    /// request decides. Without this, a closed endpoint would make every stored session look ended,
    /// and the next person to sign in would overwrite a working entry (#64).
    /// </param>
    Task<SessionOwner> GetStoredSessionOwnerAsync(
        string sessionKey, string? cookieHeader, string? userAgent, bool accountEndpointRefusesEveryone,
        CancellationToken cancellationToken);

    /// <summary>
    /// Fetch and decode <c>GET /api/organizations</c> for the session it is given. A sign-in asks for its
    /// own, the check of a stored entry for the stored one, and the poll for the one it polls with. Never
    /// returns the first org as a default; the caller decides auto-select vs picker. An empty list means
    /// a 2xx response whose body decoded to an empty array: no organizations were found (a Pro/Max plan
    /// may be required). A failed request is never reported as an empty list.
    /// </summary>
    /// <exception cref="ClaudeAuthException">Thrown on a 401/403.</exception>
    /// <exception cref="System.Net.Http.HttpRequestException">Thrown when the response is any other
    /// non-2xx (5xx, 429, a non-403 Cloudflare challenge) or a 2xx with an empty body, so a transient
    /// outage reads as a connection error rather than "no organizations". The message is a constant
    /// with no body or header material (redaction gate). It carries the status.</exception>
    /// <remarks>The parameters are those of <see cref="GetSessionOwnerAsync"/>.</remarks>
    Task<IReadOnlyList<Organization>> GetOrganizationsAsync(
        string sessionKey, string? cookieHeader, string? userAgent, CancellationToken cancellationToken);
}

/// <summary>What claude.ai answered when asked whose session it was sent.</summary>
/// <param name="Email">The person's address. Set only for <see cref="SessionOwnerKind.Named"/>.</param>
public sealed record SessionOwner(SessionOwnerKind Kind, string? Email = null);

/// <summary>See <see cref="SessionOwner"/>.</summary>
public enum SessionOwnerKind
{
    /// <summary>Claude named the person.</summary>
    Named,

    /// <summary>
    /// Claude answered but named nobody: a 200 without an address, a 404, or anything else that is
    /// neither a refusal nor a failure. Happens if the endpoint moves or changes.
    /// </summary>
    Unnamed,

    /// <summary>Claude refused the session: a 401, or a 403 that is not one of the blocks below.</summary>
    Refused,

    /// <summary>
    /// No answer about this session: no connection, a timeout, a 429, a 5xx, a region block or a
    /// Cloudflare check. Asking again later can succeed.
    /// </summary>
    CannotTell,
}

/// <summary>
/// Raised by <see cref="IClaudeApi"/> when claude.ai refuses a request, so that the poll and the
/// sign-in can say why instead of treating it as a transient transport failure. Carries the offending
/// status code.
/// </summary>
public sealed class ClaudeAuthException : Exception
{
    public int StatusCode { get; }

    /// <summary>
    /// Why claude.ai refused, as <see cref="RefusedAnswer.ReasonFor"/> decides it. Only
    /// <see cref="AuthFailureKind.Session"/> is a sign-out; the poller backs off on the others.
    /// Nothing else from the response is retained (redaction gate). Defaults to
    /// <see cref="AuthFailureKind.Session"/>, so a block is never assumed where the tells are not computed.
    /// </summary>
    public AuthFailureKind Kind { get; }

    public ClaudeAuthException(int statusCode, AuthFailureKind kind = AuthFailureKind.Session)
        : base($"claude.ai refused the request with HTTP {statusCode}")
    {
        StatusCode = statusCode;
        Kind = kind;
    }
}

/// <summary>Why claude.ai refused a request. See <see cref="ClaudeAuthException.Kind"/>.</summary>
public enum AuthFailureKind
{
    /// <summary>
    /// The session has ended (e.g. <c>account_session_invalid</c>): sign in again. Also any other 403 from
    /// claude.ai that names no reason, because signing in again recovers from the most causes.
    /// </summary>
    Session,

    /// <summary>
    /// A 403 that Cloudflare, or another box on the way, sent instead of claude.ai (a
    /// <c>cf-mitigated: challenge</c> header, or a content type other than claude.ai's
    /// <c>application/json</c>). The poller gives the FIRST restored poll one penalty-free retry - the shared
    /// jar re-earns a fresh <c>__cf_bm</c> via <c>Set-Cookie</c> - then backs off.
    /// </summary>
    CloudflareBlock,

    /// <summary>
    /// A 403 whose JSON body carries <c>error.details.error_code == "region_unavailable"</c>:
    /// claude.ai refusing an unsupported region (a VPN that dropped). Backs off, never signs out.
    /// </summary>
    RegionUnavailable,

    /// <summary>
    /// A 403 for an organization with the API and no Claude plan. claude.ai says no more than for an
    /// ended session, so what the organization can do has to be known.
    /// </summary>
    NoPlanUsage,

    /// <summary>A 404 for an organization this session cannot see: the person has left it, say.</summary>
    OrganizationNotVisible,
}
