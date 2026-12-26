using ClaudeBatteryWin.Models;

namespace ClaudeBatteryWin.Services;

/// <summary>
/// What a refused answer from claude.ai means. This is the only place that decides it. The poll, both
/// sign-in routes and the checks of whose session an entry holds all go by it, so the panel cannot call a
/// session expired that the sign-in window calls blocked.
/// </summary>
internal static class RefusedAnswer
{
    /// <summary>
    /// The reason, or null when nothing was refused, as with a 500. The order matters: a region is refused,
    /// and Cloudflare stops a request, before anybody looks at the session, so neither says anything about
    /// it.
    /// </summary>
    /// <param name="fromCloudflare">Cloudflare, or another box on the way, answered. The request never
    /// reached claude.ai.</param>
    /// <param name="errorCode">The body's <c>error.details.error_code</c>.</param>
    /// <param name="errorType">The body's <c>error.type</c>. Given only for a request about one
    /// organization, because on any other a 404 is an endpoint that moved.</param>
    /// <param name="capabilities">What the organization asked about can do, or null when that is not
    /// known.</param>
    public static AuthFailureKind? ReasonFor(
        int status, bool fromCloudflare = false, string? errorCode = null, string? errorType = null,
        IReadOnlyCollection<string>? capabilities = null) => status switch
        {
            403 when errorCode == "region_unavailable" => AuthFailureKind.RegionUnavailable,
            403 when fromCloudflare => AuthFailureKind.CloudflareBlock,
            403 when Organization.HasApiOnly(capabilities) => AuthFailureKind.NoPlanUsage,
            401 or 403 => AuthFailureKind.Session,
            404 when errorType == "not_found_error" => AuthFailureKind.OrganizationNotVisible,
            _ => null,
        };

    /// <summary>
    /// Whether claude.ai goes on refusing until the user does something about it, so that asking again
    /// cannot help. The icon and the card both go by this. False when nothing was refused.
    /// </summary>
    public static bool NeedsUser(this AuthFailureKind? refusal) =>
        refusal is AuthFailureKind.Session or AuthFailureKind.NoPlanUsage or AuthFailureKind.OrganizationNotVisible;
}
