using System.Diagnostics;
using ClaudeBatteryWin.Models;

namespace ClaudeBatteryWin.Services;

/// <summary>
/// The manual-cookie sign-in floor (U11), the Windows port of the Mac
/// <c>AuthManager.manualSignIn</c> / <c>parsePastedCredentials</c> / <c>discoverAndAddManualAccount</c>
/// (Services/AuthManager.swift, "the universal paste floor"). It is the path that works without the
/// WebView2 login window, so it covers accounts the embedded flow cannot complete (Google-federated,
/// passkey-only) - the same role it plays on the Mac.
///
/// The embedded WebView2 login flow lives in <see cref="AuthManager"/> (U6/U7); this unit owns ONLY
/// the manual cookie-paste path, built on the same primitives the AuthManager reuses: the shared
/// <see cref="IClaudeApi"/> for org discovery and the <see cref="AccountStore"/> for add/re-auth
/// and cookie priming. The pure validation (<see cref="ParsePastedCredentials"/>,
/// <see cref="Sanitize"/>) is static so it unit-tests without any network or registry, and the async
/// router (<see cref="SignInAsync"/>) drives the picker contract. Org selection itself is the shared
/// <see cref="AuthManager.SelectOrg"/> rule (no duplicate here).
///
/// <para>
/// <b>Windows-added validation the Mac did not need.</b> Beyond the Mac's parse, the pasted value is
/// first run through <see cref="Sanitize"/> to STRIP any CR/LF before use. On .NET a CR/LF inside a
/// cookie value is a header-injection / request-splitting vector when the value is later replayed
/// through <c>HttpClient</c>; the Mac's Foundation cookie path tolerates it differently, but here we
/// remove it up front. Domain scope is enforced by the AccountStore's cookie priming, which only
/// ever injects to <c>.claude.ai</c>.
/// </para>
/// </summary>
public sealed class ManualSignIn
{
    /// <summary>
    /// Stops polling and waits for any in-flight poll to finish, before this paste can store an
    /// account. A late answer to that poll could write the previous account's cookies over the new ones
    /// in the shared jar.
    /// </summary>
    public Func<Task>? OnSuspendPolling { get; set; }

    /// <summary>Restarts polling. Runs on every exit, including failures and cancellation.</summary>
    public Action? OnResumePolling { get; set; }

    private readonly IClaudeApi _api;
    private readonly AccountStore _accountStore;

    /// <summary>
    /// Context stashed between <see cref="SignInAsync"/> and <see cref="CompleteWithChosenOrg"/>
    /// when a paste resolves to multiple orgs with no existing match and the user must pick one
    /// (the Mac <c>pendingManualSignIn</c>). Cleared on every fresh <see cref="SignInAsync"/> so a
    /// stale credential is never retained.
    /// </summary>
    private (string SessionKey, string? CookieHeader, IReadOnlyList<Organization> Orgs, EntryOwnerCheck Check)? _pending;

    /// Counts the pastes. Settings can be closed and opened again while one is being checked, and only the
    /// newest may leave a choice behind: the organizations on screen are its own.
    private int _latestPaste;

    public ManualSignIn(IClaudeApi api, AccountStore accountStore)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _accountStore = accountStore ?? throw new ArgumentNullException(nameof(accountStore));
    }

    // MARK: - Pure validation (static, no I/O)

    /// <summary>
    /// Strip every CR and LF from a pasted credential before any further use. A cookie value
    /// containing a CRLF is a header-injection vector once replayed through <c>HttpClient</c>; the
    /// Mac did not strip (its cookie path differs), so this is a Windows-added pre-step. Pure.
    /// </summary>
    public static string Sanitize(string raw)
        => raw.Replace("\r", string.Empty).Replace("\n", string.Empty);

    /// <summary>
    /// Parse a pasted credential into a <c>sessionKey</c> and (when present) the full cookie header.
    /// Returns null when no usable, structurally-reasonable <c>sessionKey</c> can be extracted.
    /// Pure + static for unit testing. Ported VERBATIM from the Mac
    /// <c>AuthManager.parsePastedCredentials</c>, with the CRLF sanitize applied first:
    /// <list type="bullet">
    ///   <item>A full cookie header (contains a <c>sessionKey=...</c> pair) keeps the whole header
    ///   when other cookies are present (it carries the HttpOnly <c>__cf_bm</c>); a lone
    ///   <c>sessionKey=...</c> is treated as a bare key (no header).</item>
    ///   <item>A bare token (no <c>;</c> and no whitespace) is taken as the sessionKey.</item>
    ///   <item>Anything else (a non-empty value for the sessionKey is required) -> null.</item>
    /// </list>
    /// </summary>
    public static ParsedCredentials? ParsePastedCredentials(string raw)
    {
        // CRLF is stripped before parsing so neither the returned sessionKey nor the cookie header
        // can carry an embedded newline (header-injection guard).
        var trimmed = Sanitize(raw).Trim();

        // Copied as a whole line, the header still has its name in front.
        const string headerName = "Cookie:";
        if (trimmed.StartsWith(headerName, StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[headerName.Length..].TrimStart();
        }

        if (trimmed.Length == 0)
        {
            return null;
        }

        // Full cookie header: contains a "sessionKey=..." pair somewhere in the string.
        const string keyPrefix = "sessionKey=";
        if (trimmed.Contains(keyPrefix, StringComparison.Ordinal))
        {
            foreach (var pair in trimmed.Split(';'))
            {
                var kv = pair.Trim();
                if (!kv.StartsWith(keyPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                var value = kv[keyPrefix.Length..];
                if (value.Length == 0)
                {
                    return null; // sessionKey present but empty: not usable
                }

                // Keep the full header when other cookies are present (carries HttpOnly __cf_bm);
                // otherwise treat it as a bare key. Mirrors the Mac hasOtherCookies branch.
                var hasOtherCookies = trimmed.Contains(';');
                return new ParsedCredentials(value, hasOtherCookies ? trimmed : null);
            }

            return null;
        }

        // Bare sessionKey: a single token with no cookie syntax or whitespace.
        if (!trimmed.Contains(';') && !trimmed.Any(char.IsWhiteSpace))
        {
            return new ParsedCredentials(trimmed, null);
        }

        return null;
    }

    // Org selection is the ONE pure rule in AuthManager.SelectOrg (never blindly orgs[0]; the Mac
    // multi-org 100%/100% bug), shared by the WebView and manual-paste paths. The previously-divergent
    // copy here was deleted (issue #16) so both paths cannot drift.

    // MARK: - Async router (drives org discovery + add/re-auth + the picker contract)

    /// <summary>
    /// Validate a pasted credential and add/re-auth the account, mirroring the Mac
    /// <c>manualSignIn</c> + <c>discoverAndAddManualAccount</c>. Invalid input short-circuits before
    /// any network call. A 401/403 returns <see cref="ManualSignInResult.AuthFailedResult"/> with
    /// <c>SuggestFullHeader</c> set when only a bare key was pasted (a bare key is usually blocked by
    /// Cloudflare for the missing HttpOnly <c>__cf_bm</c>). A multi-org no-match result stashes the
    /// pending context and returns <see cref="ManualSignInResult.NeedsOrgChoiceResult"/> for the
    /// picker; <see cref="CompleteWithChosenOrg"/> finishes it.
    ///
    /// The paste is checked with its own cookies. The shared jar changes only when the store saves the
    /// result, so after a failed or refused paste the active account polls on as before.
    ///
    /// <b>Threading.</b> Must be awaited from the UI thread. The org fetch resumes on the caller's
    /// synchronization context (<c>ConfigureAwait(true)</c>, as <see cref="AuthManager"/> does) so
    /// the commit - <see cref="AccountStore.UpsertAccount"/> / <see cref="AccountStore.SwitchTo"/>,
    /// which mutate the store's live account list - runs on the same thread the flyout enumerates
    /// that list on. Committing on a thread-pool thread raced a poll tick's enumeration
    /// ("Collection was modified") with no handler to catch it.
    /// </summary>
    public async Task<ManualSignInResult> SignInAsync(string pasted, CancellationToken cancellationToken = default)
    {
        _pending = null;
        var paste = ++_latestPaste;

        var parsed = ParsePastedCredentials(pasted);
        if (parsed is null)
        {
            return ManualSignInResult.InvalidInput; // nothing was written, so nothing was paused
        }

        // No poll may still be out when this stores an account, see OnSuspendPolling. The resume covers
        // every exit.
        if (OnSuspendPolling is { } suspend)
        {
            await suspend().ConfigureAwait(true);
        }

        try
        {
            return await SignInCoreAsync(parsed, paste, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            OnResumePolling?.Invoke();
        }
    }

    private async Task<ManualSignInResult> SignInCoreAsync(
        ParsedCredentials parsed, int paste, CancellationToken cancellationToken)
    {
        // The browser the header was copied from is not known here. What the open account polls with
        // stands in for it. Read once, so that every request of one paste looks like the same browser even
        // when another account is opened meanwhile.
        var userAgent = App.ResolveSeedUserAgent(_accountStore.ActiveAccount);

        IReadOnlyList<Organization> orgs;
        try
        {
            // ConfigureAwait(true): AccountStore is UI-thread-only, and everything after this await
            // commits into it. See the threading note on this method.
            //
            // The lookups are told which session to ask about, so they list the PASTED identity's orgs,
            // and an invalid paste actually 401s (issue #13).
            orgs = await _api.GetOrganizationsAsync(
                parsed.SessionKey, parsed.CookieHeader, userAgent, cancellationToken).ConfigureAwait(true);
            AuthManager.EmitOrgDiscoveryStatus("manual");
        }
        catch (ClaudeAuthException authEx)
        {
            AuthManager.EmitOrgDiscoveryStatus("manual", authEx);
            return authEx.Kind switch
            {
                AuthFailureKind.RegionUnavailable => ManualSignInResult.RegionUnavailable,
                AuthFailureKind.CloudflareBlock when parsed.CookieHeader is not null
                    => ManualSignInResult.ConnectionBlocked,
                // 401/403. A bare key (no full header) most often means a missing HttpOnly __cf_bm
                // (Cloudflare block): steer the user to paste the full header. Pattern #5: the server is
                // authoritative; we do not guess validity client-side.
                _ => ManualSignInResult.AuthFailed(suggestFullHeader: parsed.CookieHeader is null),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Only the caller's own cancel propagates. ClaudeApi's internal 30s timeout also surfaces
            // as an OperationCanceledException (TaskCanceledException) with this token NOT cancelled;
            // that is a network failure and falls through to the connection-error result below.
            throw;
        }
        catch (Exception ex)
        {
            // A transport failure, a timeout, or a non-2xx non-auth answer (GetOrganizationsAsync
            // throws HttpRequestException for those rather than returning an empty list, so a server
            // error is never mistaken for "no organizations").
            AuthManager.EmitOrgDiscoveryStatus("manual", ex);
            return ManualSignInResult.ConnectionError;
        }

        // An API organization has no usage to show, so it is never offered or gone to. A stored one
        // still gets the new session below, like every other entry of this person.
        var plans = orgs.Where(o => !o.IsApiOnly).ToList();
        if (plans.Count == 0)
        {
            return ManualSignInResult.NoOrganizations;
        }

        // Who the pasted session belongs to, for the label and to tell two people in one organization
        // apart, and which stored entries it may be written on.
        EntryOwnerCheck check;
        try
        {
            check = await EntryOwnerCheck.RunAsync(
                _api, _accountStore, orgs, parsed.SessionKey, parsed.CookieHeader, userAgent, cancellationToken)
                .ConfigureAwait(true);
        }
        catch (AccountPersistenceException)
        {
            DebugLog("Manual sign-in could not save whose entry an account is");
            return ManualSignInResult.SaveFailed;
        }

        // ONE org-selection rule, shared with the WebView path (AuthManager.SelectOrg); never blindly
        // orgs[0].
        var selection = AuthManager.SelectOrg(plans, _accountStore.Accounts, check.Person);

        if (selection.Kind == OrgSelectionKind.AllAlreadyAdded)
        {
            // Nothing new to add: this paste is a repair of everything it can reach (R16).
            return RepairAllStoredOrganizations(
                check, orgs, plans: selection.Orgs!, parsed.SessionKey, parsed.CookieHeader);
        }

        if (selection.Kind == OrgSelectionKind.NeedsChoice)
        {
            // Stash the pasted credential for the pick. The active account polls on while the user
            // chooses, and CompleteWithChosenOrg stores the choice.
            if (paste == _latestPaste)
            {
                _pending = (parsed.SessionKey, parsed.CookieHeader, orgs, check);
            }
            return ManualSignInResult.NeedsOrgChoice(
                selection.Orgs!, AccountOwner.OrganizationsStoredFor(_accountStore.Accounts, check.Person));
        }

        return AddOrReactivate(check, selection.Org!, parsed.SessionKey, parsed.CookieHeader, orgs);
    }

    /// <summary>
    /// Finish a manual sign-in after the user picks an org (the multi-org, no-existing-match case).
    /// Mirrors the Mac <c>completeManualSignIn</c>. Returns <see cref="ManualSignInResult.InvalidInput"/>
    /// when there is no pending context (e.g. completing twice).
    /// </summary>
    public ManualSignInResult CompleteWithChosenOrg(Organization org)
    {
        if (_pending is not { } ctx)
        {
            return ManualSignInResult.InvalidInput;
        }

        _pending = null;
        return AddOrReactivate(ctx.Check, org, ctx.SessionKey, ctx.CookieHeader, ctx.Orgs);
    }

    /// <summary>
    /// Repairs every stored organization of this person the paste can reach, when it offered nothing new
    /// to add.
    ///
    /// The active account is deliberately left where it is. A paste is a repair, not a request to
    /// move: the user is looking at one account and must not find themselves on another because they
    /// fixed a different one (R24). The exception is an API organization of this person. It never has
    /// usage to show, so staying there would leave the user looking at the same refusal.
    ///
    /// Which of two things happens next depends on whether the account being viewed was one of the
    /// repaired ones. If it was, the shared jar already holds its fresh credentials from the last
    /// write, and that write's activation bump restarts its polling on them. If it was not, the jar
    /// still holds its own cookies and nothing re-activates it, since its credentials did not change;
    /// polling picks up again through the resume in <see cref="SignInAsync"/>'s finally.
    /// </summary>
    private ManualSignInResult RepairAllStoredOrganizations(
        EntryOwnerCheck check, IReadOnlyList<Organization> orgs, IReadOnlyList<Organization> plans,
        string sessionKey, string? cookieHeader)
    {
        var toRefresh = check.EntriesToRepair();
        var withPlan = EntryOwnerCheck.EntriesIn(plans, toRefresh);
        if (withPlan.Count == 0)
        {
            // Nobody can say whose any of them is.
            return ManualSignInResult.ConnectionError;
        }

        var refreshedIds = new List<Guid>();
        try
        {
            foreach (var account in toRefresh)
            {
                // No UA (userAgent: null): a pasted header comes from the user's own browser, whose UA
                // this app never sees, and a new pasted account stores none either. Null keeps the
                // stored UA rather than wiping it.
                _accountStore.RepairFromSignIn(account, orgs, sessionKey, cookieHeader, userAgent: null, check.Person);
                refreshedIds.Add(account.Id);
            }
        }
        catch (AccountPersistenceException)
        {
            DebugLog("Manual sign-in could not save a repaired account");
            return ManualSignInResult.SaveFailed;
        }

        var activeRefreshed = _accountStore.ActiveAccountId is { } activeId && refreshedIds.Contains(activeId);
        if (activeRefreshed && withPlan.All(a => a.Id != _accountStore.ActiveAccountId))
        {
            _accountStore.SwitchTo(withPlan[0].Id);
        }

        DebugLog($"Manual sign-in repaired {refreshedIds.Count} stored organizations");
        return ManualSignInResult.AlreadySignedInAllOrgs(refreshedIds.Count, activeRefreshed);
    }

    private ManualSignInResult AddOrReactivate(
        EntryOwnerCheck check, Organization org, string sessionKey, string? cookieHeader,
        IReadOnlyList<Organization> orgs)
    {
        // UpsertAccount adds a new account OR updates this person's entry in place (the corrected Mac
        // re-auth path); it primes the jar + bumps the generation when the account becomes/stays
        // active. An AccountPersistenceException means the secret blob could not be written (nothing
        // changed).
        var account = new Account
        {
            // Only the person's own address: the store tells people apart by it. The organization's is the
            // same for everybody in it.
            Email = check.Person ?? $"Account {_accountStore.Accounts.Count + 1}",
            SessionKey = sessionKey,
            OrganizationId = org.Uuid,
            OrganizationName = org.DisplayName,
            AllCookieHeader = cookieHeader,
            // A brand-new account takes its plan from the organization just fetched; an account that
            // already existed is refreshed through UpdatePlan below (R9).
            RateLimitTier = org.RateLimitTier,
            Capabilities = org.Capabilities,
            BillingType = org.BillingType,
            PlanUpdatedAt = DateTimeOffset.UtcNow,
        };

        Account resolved;
        var repaired = 0;
        try
        {
            var saved = check.Save(account);
            if (saved.Outcome is UpsertOutcome.LimitReached or UpsertOutcome.CannotChoose)
            {
                return saved.Outcome == UpsertOutcome.LimitReached
                    ? ManualSignInResult.AccountLimitReached
                    : ManualSignInResult.ConnectionError;
            }

            // Make the just-upserted account active so its session is the one polled, but only when it is
            // not already active. UpsertAccount already activates+bumps the first-ever account and an
            // in-place re-auth of the active one; an unconditional SwitchTo would double-bump the request
            // generation (the issue #18 pattern, applied here for parity). SwitchTo still covers the
            // add-a-non-first-account and pick-a-different-org cases.
            resolved = _accountStore.Accounts.First(a => a.Id == saved.EntryId);

            // Refresh the stored plan from this paste's organizations response, the same way the
            // sign-in window does (R9, R56).
            _accountStore.UpdatePlan(resolved.Id, org.RateLimitTier, org.Capabilities, org.BillingType);

            // The same credentials revive every other stored organization of this person they can reach,
            // before the switch below, so the switch stays the last thing to touch the jar (R16).
            foreach (var sibling in check.EntriesToRepair().Where(a => a.Id != resolved.Id))
            {
                // No UA for a paste, as in RepairAllStoredOrganizations: the stored one is kept.
                _accountStore.RepairFromSignIn(sibling, orgs, sessionKey, cookieHeader, userAgent: null, check.Person);
                repaired++;
            }

            if (resolved.Id != _accountStore.ActiveAccountId)
            {
                _accountStore.SwitchTo(resolved.Id);
            }
        }
        catch (AccountPersistenceException)
        {
            // A distinct outcome (not "Connection error"), so Settings can say what actually went wrong.
            DebugLog("Manual sign-in could not save the account");
            return ManualSignInResult.SaveFailed;
        }

        DebugLog("Manual sign-in added/reactivated an account");
        return ManualSignInResult.Success(resolved.DisplayName, repaired);
    }

    [Conditional("DEBUG")]
    private static void DebugLog(string message) => Debug.WriteLine($"[ManualSignIn] {message}");
}

/// <summary>
/// A parsed pasted credential: the extracted <c>sessionKey</c> and, when a full multi-cookie header
/// was pasted, the whole header (carrying the HttpOnly <c>__cf_bm</c>). Both are already CRLF-stripped
/// by <see cref="ManualSignIn.ParsePastedCredentials"/>.
/// </summary>
public sealed record ParsedCredentials(string SessionKey, string? CookieHeader);

// OrgSelection + OrgSelectionKind are defined once, in AuthManager.cs, and shared by both the
// WebView (U6/U7) and manual-paste (U11) sign-in paths. Both call AuthManager.SelectOrg and read
// the NeedsChoice list off OrgSelection.Orgs; no duplicate rule and no Choices alias remain.

/// <summary>
/// Outcome of a manual paste sign-in, the C# port of the Mac <c>ManualSignInResult</c> enum
/// (Services/AuthManager.swift). Drives the Settings inline status + org picker.
/// </summary>
public sealed record ManualSignInResult
{
    public enum ResultKind
    {
        Success,
        NeedsOrgChoice,
        InvalidInput,
        AuthFailed,
        NoOrganizations,
        AccountLimitReached,
        ConnectionError,

        /// claude.ai refused the region, which says nothing about the pasted cookies.
        RegionUnavailable,

        /// Cloudflare stopped the request although the full header was pasted, so pasting it again
        /// does not help.
        ConnectionBlocked,

        /// The credential was valid and the org resolved, but the account's sign-in data could not
        /// be written to disk (<see cref="AccountPersistenceException"/>). Windows-only (the Mac
        /// Keychain path has no equivalent edge).
        SaveFailed,

        /// <summary>
        /// Every organization this paste can reach was already stored, so nothing was added and all
        /// of them were repaired instead (R16, R24).
        /// </summary>
        AlreadySignedInAllOrgs,
    }

    public ResultKind Kind { get; private init; }

    /// Display name for <see cref="ResultKind.Success"/>.
    public string? DisplayName { get; private init; }

    /// Org choices for <see cref="ResultKind.NeedsOrgChoice"/>.
    public IReadOnlyList<Organization>? Orgs { get; private init; }

    /// For <see cref="ResultKind.NeedsOrgChoice"/>: the organizations this person already has an entry for.
    public IReadOnlyList<string>? StoredOrgIds { get; private init; }

    /// For <see cref="ResultKind.AuthFailed"/>: true when only a bare sessionKey was pasted, so the
    /// likely cause is a missing HttpOnly <c>__cf_bm</c> (Cloudflare block) and the user should paste
    /// the full Cookie header. Mirrors the Mac <c>authFailed(suggestFullHeader:)</c>.
    public bool SuggestFullHeader { get; private init; }

    /// <summary>How many stored organizations this paste revived.</summary>
    public int RefreshedCount { get; private init; }

    /// <summary>
    /// Whether the account the user is currently viewing was one of the ones repaired. False means
    /// the paste fixed other organizations but left the visible one still expired, which is a
    /// different message and a different next step for the user.
    /// </summary>
    public bool ActiveAccountRefreshed { get; private init; }

    public static ManualSignInResult Success(string displayName, int refreshedCount = 0) =>
        new() { Kind = ResultKind.Success, DisplayName = displayName, RefreshedCount = refreshedCount };

    public static ManualSignInResult AlreadySignedInAllOrgs(int refreshedCount, bool activeAccountRefreshed) =>
        new()
        {
            Kind = ResultKind.AlreadySignedInAllOrgs,
            RefreshedCount = refreshedCount,
            ActiveAccountRefreshed = activeAccountRefreshed,
        };

    public static ManualSignInResult NeedsOrgChoice(
        IReadOnlyList<Organization> orgs, IReadOnlyList<string> storedOrgIds) =>
        new() { Kind = ResultKind.NeedsOrgChoice, Orgs = orgs, StoredOrgIds = storedOrgIds };

    public static readonly ManualSignInResult InvalidInput = new() { Kind = ResultKind.InvalidInput };

    public static ManualSignInResult AuthFailed(bool suggestFullHeader) =>
        new() { Kind = ResultKind.AuthFailed, SuggestFullHeader = suggestFullHeader };

    public static readonly ManualSignInResult NoOrganizations = new() { Kind = ResultKind.NoOrganizations };

    public static readonly ManualSignInResult AccountLimitReached = new() { Kind = ResultKind.AccountLimitReached };

    public static readonly ManualSignInResult ConnectionError = new() { Kind = ResultKind.ConnectionError };

    public static readonly ManualSignInResult RegionUnavailable = new() { Kind = ResultKind.RegionUnavailable };

    public static readonly ManualSignInResult ConnectionBlocked = new() { Kind = ResultKind.ConnectionBlocked };

    public static readonly ManualSignInResult SaveFailed = new() { Kind = ResultKind.SaveFailed };
}
