using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.Json;
using ClaudeBatteryWin.Models;

namespace ClaudeBatteryWin.Services;

/// <summary>What <see cref="AccountStore.UpsertAccount"/> did with a sign-in.</summary>
/// <param name="EntryId">The entry that holds the session now. Empty when nothing was written.</param>
public readonly record struct UpsertResult(UpsertOutcome Outcome, Guid EntryId = default);

/// <summary>See <see cref="UpsertResult"/>.</summary>
public enum UpsertOutcome
{
    /// This person had no entry for the organization and has one now.
    Added,

    /// The entry this person already had holds the new session.
    Updated,

    /// A new entry would exceed <see cref="AccountStore.MaxAccounts"/>. Nothing was written.
    LimitReached,

    /// It is not known whose entry this would change: nobody was named and several people are stored in
    /// the organization, or claude.ai did not say whose the entry there is
    /// (<see cref="EntryOwnerCheck"/>). Nothing was written, because it could end somebody else's
    /// session here.
    CannotChoose,
}

/// <summary>
/// Multi-account state, the Windows port of the Mac <c>AccountStore</c>
/// (Services/AccountStore.swift) plus the cookie-jar priming the Mac kept in
/// <c>ClaudeAPI.activateCookies</c> (Services/ClaudeAPI.swift).
///
/// Responsibilities:
/// <list type="bullet">
/// <item>Hold up to <see cref="MaxAccounts"/> accounts, one for each person in each organization
/// (<see cref="AccountOwner"/>).</item>
/// <item>Encrypt each account's secrets through <see cref="SecretStore"/> (DPAPI); persist the
/// non-secret metadata as plaintext JSON.</item>
/// <item>Own the account-activation boundary: clear the prior account's <c>.claude.ai</c> cookies
/// from the shared <see cref="CookieContainer"/> and prime the new account's, exactly as the Mac
/// did against its shared cookie jar.</item>
/// <item>Drive switch concurrency with a monotonically increasing request-generation token so a
/// late response from a superseded poll can never set <c>authFailed</c> on the newly active
/// account.</item>
/// </list>
///
/// <para>
/// <b>Re-auth updates in place.</b> Adding an account a person already has in an organization is NOT
/// a rejection: it updates that account's session (sessionKey + cookie header) in place. The Mac's
/// <c>addAccount</c> rejected a duplicate org id outright, which permanently locked a user out of
/// re-login for an org they already had. <see cref="UpsertAccount"/> is the corrected path. A
/// different person in the same organization gets an account of their own (issue #64).
/// </para>
///
/// <para>
/// <b>Threading.</b> Intended to be driven from the UI thread (like the Mac <c>@MainActor</c>
/// store). The generation token is read by the polling layer on its own task; it is an
/// <c>int</c> mutated only here and read via <see cref="CurrentGeneration"/> /
/// <see cref="IsCurrentGeneration"/>, so a stale generation is always safely &lt; the current one.
/// </para>
/// </summary>
public sealed class AccountStore
{
    public const int MaxAccounts = 10;

    /// <summary>
    /// Per-domain cookie cap applied to the shared jar. <see cref="InjectCookies"/> files EVERY
    /// captured cookie under the single <c>.claude.ai</c> domain key, and .NET's default cap for one
    /// domain is 20: the 21st add silently evicts the oldest entries (no exception) - a real
    /// claude.ai capture is already 17 cookies, with <c>cf_clearance</c> and <c>sessionKey</c> among
    /// the earliest. 100 is far above any realistic capture and below the container's default
    /// total Capacity of 300, so the setter never throws.
    /// </summary>
    public const int CookieJarPerDomainCapacity = 100;

    private readonly CookieContainer _cookieJar;
    private readonly SecretStore _secretStore;
    private readonly string _metadataPath;

    private readonly List<Account> _accounts = new();

    /// <summary>
    /// Metadata entries whose secret blob was <see cref="SecretLoadResult.Unreadable"/> at
    /// <see cref="Load"/> time (locked by another process, access denied). They are NOT accounts this
    /// session - no session key, so nothing to poll - but <see cref="PersistMetadata"/> writes them
    /// back on every save so a later launch can read the blob and restore the account. Without this
    /// list any mutation this session would rewrite accounts.json without them and lose the account
    /// for good. Cleared at the top of every <see cref="Load"/>.
    /// </summary>
    private readonly List<Account> _deferredMetadata = new();

    /// <summary>
    /// Set by <see cref="ReadMetadata"/> when accounts.json exists but could not be read even after
    /// retries (locked by another process, access denied). The session starts empty, but the list on
    /// disk is intact and must never be replaced from memory: <see cref="PersistMetadata"/> checks
    /// this flag before every write and first re-reads and merges the on-disk entries
    /// (<see cref="TryAdoptOnDiskMetadata"/>), or skips the write while the file is still unreadable.
    /// Without this, a transient read error at launch followed by one sign-in rewrote accounts.json
    /// with only the new account and lost every other one for good - the metadata twin of the
    /// Unreadable-blob case above. Reset at the top of every <see cref="Load"/>.
    /// </summary>
    private bool _metadataUnreadable;

    private Guid? _activeAccountId;
    private int _generation;

    /// <summary>
    /// Raised whenever the active account's session/cookies change in a way the poller must react
    /// to: an account switch, a removal that changes the active account, an in-place re-auth of the
    /// active account, or the last account being removed. The poller subscribes to cancel its
    /// in-flight request, re-read <see cref="CurrentGeneration"/>, and restart (or stop, when
    /// <see cref="ActiveAccount"/> is null). This is the Windows analog of the Mac calling
    /// <c>ClaudeAPI.activateCookies</c> then letting the next poll pick up the new jar.
    ///
    /// The jar still holds the cookies from before (<see cref="ChangeSession"/>). So a handler stops the poll
    /// at once and starts the next one later, as the app does through its dispatcher.
    /// </summary>
    public event Action? ActiveAccountChanged;

    /// <param name="cookieJar">
    /// The shared <see cref="CookieContainer"/> the HTTP transport (U3) reads from. The integration
    /// layer wires the real shared instance; tests pass a fresh container and assert on its
    /// contents.
    /// </param>
    /// <param name="secretStore">DPAPI-backed secret persistence.</param>
    /// <param name="metadataPath">
    /// File that holds the non-secret account metadata as JSON. Defaults to
    /// <c>%APPDATA%\ClaudeBatteryWin\accounts.json</c>. Tests inject a temp path.
    /// </param>
    public AccountStore(CookieContainer cookieJar, SecretStore secretStore, string? metadataPath = null)
    {
        _cookieJar = cookieJar;
        // Raise the per-domain cap on whatever jar we are handed (the app's shared instance or a
        // test's fresh container), so the fix applies on the injection path itself and not only
        // where the production jar happens to be constructed. See CookieJarPerDomainCapacity.
        if (cookieJar.PerDomainCapacity < CookieJarPerDomainCapacity)
        {
            cookieJar.PerDomainCapacity = CookieJarPerDomainCapacity;
        }

        _secretStore = secretStore;
        _metadataPath = metadataPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ClaudeBatteryWin",
            "accounts.json");

        Load();
    }

    /// <summary>
    /// Build a cookie jar already configured for the claude.ai capture (see
    /// <see cref="CookieJarPerDomainCapacity"/>). The app's object graph and tests use this so the
    /// shared jar never runs on the .NET default of 20 cookies per domain.
    /// </summary>
    public static CookieContainer CreateCookieJar() => new() { PerDomainCapacity = CookieJarPerDomainCapacity };

    /// <summary>
    /// A jar that holds one session and nothing else, for a question about that session alone. Filled
    /// the way <see cref="ActivateCookies"/> fills the shared one.
    /// </summary>
    public static CookieContainer CreateCookieJar(string sessionKey, string? cookieHeader)
    {
        var jar = CreateCookieJar();
        InjectCookies(jar, CookieHeaderFor(sessionKey, cookieHeader));
        return jar;
    }

    /// <summary>What a session sends: every cookie captured with it, or its key alone when none was.</summary>
    internal static string CookieHeaderFor(string sessionKey, string? cookieHeader) =>
        string.IsNullOrEmpty(cookieHeader) ? $"sessionKey={sessionKey}" : cookieHeader;

    // MARK: - Observable state

    public IReadOnlyList<Account> Accounts => _accounts;

    public Guid? ActiveAccountId => _activeAccountId;

    public Account? ActiveAccount =>
        _activeAccountId is { } id ? _accounts.FirstOrDefault(a => a.Id == id) : null;

    public bool IsAuthenticated => ActiveAccount is not null;

    public bool CanAddAccount => _accounts.Count < MaxAccounts;

    /// <summary>
    /// The current request-generation token. Bumped on every activation boundary (add of the first
    /// account, switch, in-place re-auth of the active account, and a removal that changes the
    /// active account). The poller stamps each request with the value read at dispatch and discards
    /// any response whose stamp is no longer current.
    /// </summary>
    public int CurrentGeneration => _generation;

    /// <summary>
    /// True when <paramref name="generation"/> is still the active generation. The poller calls
    /// this before applying a result (in particular before setting <c>authFailed</c>); a superseded
    /// generation returns false, so a late prior-account response is discarded and can never flag
    /// the newly active account.
    /// </summary>
    public bool IsCurrentGeneration(int generation) => generation == _generation;

    // MARK: - Mutations

    /// <summary>
    /// Add a new account or, when this person already has one in the organization, update that
    /// account's session in place (<see cref="AccountOwner.FindEntry"/>). Only a genuinely new account
    /// can exceed <see cref="MaxAccounts"/>; an in-place update does not consume a slot. This is the
    /// corrected Mac <c>addAccount</c> + re-auth path: the Mac rejected a duplicate org, locking out
    /// re-login.
    /// </summary>
    /// <param name="account">
    /// The account as it was just signed in to. Its <see cref="Account.Email"/> says who signed in: the
    /// address <c>GET /api/account</c> gave, or an "Account N" label when nobody was named. Never the
    /// organization's own address, which would read as one more person.
    /// </param>
    /// <exception cref="AccountPersistenceException">
    /// The secret blob could not be written. The secret is saved BEFORE the in-memory list is
    /// touched, so on this exception nothing changed: no phantom account, no activation, no jar
    /// re-prime, no generation bump. Callers surface a "could not save sign-in data" message; the
    /// outcomes that write nothing are separate, so they cannot be confused with it.
    /// </exception>
    public UpsertResult UpsertAccount(Account account)
    {
        var existing = AccountOwner.FindEntry(
            _accounts, account.OrganizationId, AccountOwner.PersonOn(account), out var cannotChoose);
        if (cannotChoose)
        {
            DebugLog("Cannot save the sign-in - nobody was named and the organization has several accounts");
            return new UpsertResult(UpsertOutcome.CannotChoose);
        }

        if (existing is not null)
        {
            // Re-auth to an account we already track: update the session in place, preserving the
            // existing id, nickname, threshold, and added date. Only the credentials are refreshed.
            var existingIndex = _accounts.IndexOf(existing);
            var updated = existing with
            {
                // A later sign-in never renames a row that already has a real address (R21): it is
                // either the same address, or nobody was named this time. Only the app's own
                // "Account N" placeholders get replaced.
                Email = AuthManager.IsPlaceholderEmail(existing.Email) && !AuthManager.IsPlaceholderEmail(account.Email)
                    ? account.Email
                    : existing.Email,
                SessionKey = account.SessionKey,
                // A paste that carried only a session key must not wipe the stored header: the
                // header holds the Cloudflare and CSRF cookies the poll needs, and losing them
                // shows up as the account dying on the next restart (R18). Swap the key into the
                // stored header instead.
                AllCookieHeader = account.AllCookieHeader is { Length: > 0 } fresh
                    ? fresh
                    : existing.AllCookieHeader is { Length: > 0 } stored
                        ? HeaderReplacingSessionKey(stored, account.SessionKey)
                        : account.AllCookieHeader,
                // Refresh the captured UA in place too: re-auth captures a fresh session UA, and
                // omitting it here would leave the re-authed account carrying the STALE UA - the
                // exact wrong-UA-then-403 failure this fix targets (U1). Coalesce to the existing UA
                // if a re-auth somehow carried none, so a known-good UA is never clobbered to null
                // (mirrors UpdateSession, which preserves it).
                UserAgent = account.UserAgent ?? existing.UserAgent,
                // Refresh the organization's name too, the same as a sibling repaired by the same
                // sign-in gets through UpdateOrganizationName (R20). Leaving it out meant the account
                // signed in to was the one row whose name never updated. Coalesced like the UA, so a
                // caller that carried no name never blanks a stored one.
                OrganizationName = account.OrganizationName ?? existing.OrganizationName,
            };
            // Write-then-commit: persist the secret first so a save failure leaves the existing
            // account (and its still-valid jar) exactly as it was.
            SaveSecret(updated);
            _accounts[existingIndex] = updated;
            if (AccountOwner.PersonOn(account) is not null)
            {
                SupersedeLockedEntries(existingIndex);
            }
            PersistMetadata();

            // If the re-authed account is the active one, re-prime the jar with the fresh cookies
            // and bump the generation so any in-flight poll on stale cookies is discarded.
            if (_activeAccountId == updated.Id)
            {
                ChangeSession(updated);
            }

            DebugLog($"Updated existing account in place: {updated.Id:N}");
            return new UpsertResult(UpsertOutcome.Updated, updated.Id);
        }

        if (_accounts.Count >= MaxAccounts)
        {
            DebugLog($"Cannot add account - limit of {MaxAccounts} reached");
            return new UpsertResult(UpsertOutcome.LimitReached);
        }

        // Write-then-commit: persist the secret first so a save failure never leaves a phantom
        // account in the list (grey row in Settings, no active id, every retry taking the
        // re-auth branch and failing the same way).
        SaveSecret(account);
        _accounts.Add(account);
        SupersedeLockedEntries(_accounts.Count - 1);
        PersistMetadata();

        // First account becomes active (mirrors the Mac: accounts.count == 1 → switchTo).
        if (_accounts.Count == 1)
        {
            SwitchTo(account.Id);
        }

        DebugLog($"Added account: {account.Id:N}");
        return new UpsertResult(UpsertOutcome.Added, account.Id);
    }

    /// <summary>
    /// Remove an account by id. When the removed account was active, the first remaining account
    /// becomes active and its cookies are primed; when none remain, the cookie jar is cleared of
    /// claude.ai cookies and <see cref="ActiveAccount"/> becomes null (the poller stops). The secret
    /// blob for the removed account is deleted from disk.
    /// </summary>
    public void RemoveAccount(Guid id)
    {
        var wasActive = _activeAccountId == id;
        var removed = _accounts.RemoveAll(a => a.Id == id) > 0;
        if (!removed)
        {
            return;
        }

        _secretStore.Delete(id);

        if (wasActive)
        {
            _activeAccountId = _accounts.Count > 0 ? _accounts[0].Id : (Guid?)null;
            ChangeSession(ActiveAccount);
        }

        PersistMetadata();
        DebugLog($"Removed account {id:N}. Remaining: {_accounts.Count}");
    }

    /// <summary>
    /// Make the given account active: prime its cookies into the shared jar, bump the generation to
    /// supersede any in-flight poll on the prior account, and notify the poller to cancel-and-restart
    /// against the new account. No-op when the id is unknown.
    /// </summary>
    public void SwitchTo(Guid id)
    {
        var account = _accounts.FirstOrDefault(a => a.Id == id);
        if (account is null)
        {
            return;
        }

        _activeAccountId = id;
        PersistMetadata();
        ChangeSession(account);
        DebugLog($"Switched to account {id:N}");
    }

    /// <summary>
    /// Refresh one stored account's credentials in place, without making it active (R16).
    ///
    /// This is the repair write: one sign-in can revive every organization stored under the same
    /// login, and each of the others is written through here. Only the active account's write
    /// re-primes the live cookie jar; a sibling being repaired in the background must not disturb
    /// the session that is currently polling.
    ///
    /// A refresh that carries only a session key swaps it into the stored header rather than
    /// replacing the header, for the reason in <see cref="HeaderReplacingSessionKey"/>.
    ///
    /// <paramref name="userAgent"/> is the User-Agent the fresh cookies were captured under. It is
    /// stored with them, because Cloudflare binds <c>cf_clearance</c> to the UA it was issued to and
    /// the next launch (or account switch) seeds the poll with the stored UA (U1/U2). Null keeps the
    /// stored UA, so a refresh that knows no UA never wipes a known-good one.
    /// No-op when the id is unknown.
    /// </summary>
    public void UpdateSession(Guid id, string sessionKey, string? cookieHeader = null, string? userAgent = null)
    {
        var index = _accounts.FindIndex(a => a.Id == id);
        if (index < 0)
        {
            return;
        }

        var existing = _accounts[index];
        var updated = existing with
        {
            SessionKey = sessionKey,
            AllCookieHeader = cookieHeader is { Length: > 0 } fresh
                ? fresh
                : existing.AllCookieHeader is { Length: > 0 } stored
                    ? HeaderReplacingSessionKey(stored, sessionKey)
                    : existing.AllCookieHeader,
            // Same coalesce as UpsertAccount's in-place path.
            UserAgent = userAgent ?? existing.UserAgent,
        };
        // Same write-then-commit order as UpsertAccount: a failed save changes nothing in memory.
        SaveSecret(updated);
        _accounts[index] = updated;
        PersistMetadata();

        if (_activeAccountId == id)
        {
            ChangeSession(updated);
        }
    }

    /// <summary>
    /// Write everything one sign-in knows about a stored account it can reach, without making it
    /// active (R16): the fresh session and the UA it was captured under, the plan and organization
    /// name from this response's entry for it (R9, R20), and a real address in place of an "Account N"
    /// placeholder (R21). The one repair write shared by the sign-in window's repair-all and sibling
    /// paths and the manual paste's; the callers differ only in the cookie header and UA they pass.
    /// Which accounts may be written is for <see cref="EntryOwnerCheck.EntriesToRepair"/> to say.
    /// </summary>
    /// <param name="orgs">The organizations response; the account's own entry is looked up by id.</param>
    /// <param name="userAgent">
    /// The UA the fresh cookies were captured under (the WebView2 UA for the sign-in window), or null
    /// when it is not known (a manual paste), which keeps the stored UA.
    /// </param>
    /// <exception cref="AccountPersistenceException">The session could not be saved.</exception>
    public void RepairFromSignIn(
        Account account, IReadOnlyList<Organization> orgs, string sessionKey, string? cookieHeader,
        string? userAgent, string? resolvedEmail)
    {
        UpdateSession(account.Id, sessionKey, cookieHeader, userAgent);
        var org = orgs.FirstOrDefault(o => o.Uuid == account.OrganizationId);
        if (org is not null)
        {
            UpdatePlan(account.Id, org.RateLimitTier, org.Capabilities, org.BillingType);
            UpdateOrganizationName(account.Id, org.DisplayName);
        }
        AuthManager.RepairPlaceholderEmail(this, account, resolvedEmail);

        var index = _accounts.FindIndex(a => a.Id == account.Id);
        if (index >= 0 && resolvedEmail is not null)
        {
            SupersedeLockedEntries(index);
            PersistMetadata();
        }
    }

    /// <summary>
    /// Swaps a fresh session key into a stored cookie header, keeping every other cookie exactly as
    /// it was (R18).
    ///
    /// This is what makes a bare-key paste survive a restart. The stored header carries the
    /// Cloudflare and CSRF cookies as well as the key, and the poll prefers the header over the bare
    /// key; replacing the whole header with a lone key means the next launch polls without the
    /// Cloudflare cookie and gets a 403, which reads to the user as the account silently dying.
    ///
    /// Pairs are split on a bare semicolon, since a semicolon with no trailing space is valid and
    /// must not swallow the pair after it, and a value containing "=" is never re-split. A header
    /// with no session key at all gets one appended.
    ///
    /// <c>sessionKeyV2</c> and <c>sessionKeyV3</c> hold the old key too, so they are dropped. Kept,
    /// they would ask claude.ai for the old session beside the new one.
    /// </summary>
    internal static string HeaderReplacingSessionKey(string header, string sessionKey)
    {
        const string prefix = "sessionKey=";

        var pairs = header
            .Split(';')
            .Select(p => p.Trim())
            .Where(p => p.Length > 0
                && !p.StartsWith("sessionKeyV2=", StringComparison.Ordinal)
                && !p.StartsWith("sessionKeyV3=", StringComparison.Ordinal))
            .ToList();

        var replaced = false;
        for (var i = 0; i < pairs.Count; i++)
        {
            // The equals sign is part of the match, so a cookie merely named like the session key
            // (sessionKeyBackup, say) is left alone.
            if (pairs[i].StartsWith(prefix, StringComparison.Ordinal))
            {
                pairs[i] = prefix + sessionKey;
                replaced = true;
            }
        }

        if (!replaced)
        {
            pairs.Add(prefix + sessionKey);
        }

        return string.Join("; ", pairs);
    }

    /// <summary>
    /// Replace an account's label with a real address (R19). The caller decides whether it is allowed
    /// to; see the never-relabel guard in <c>AuthManager</c>. No-op when the id is unknown or the
    /// label has not changed.
    /// </summary>
    public void UpdateEmail(Guid id, string email)
    {
        var index = _accounts.FindIndex(a => a.Id == id);
        if (index < 0 || string.Equals(_accounts[index].Email, email, StringComparison.Ordinal))
        {
            return;
        }

        _accounts[index] = _accounts[index] with { Email = email };
        PersistMetadata();
    }

    /// <summary>
    /// Writes the address claude.ai gave for a session on the entries that hold it, whatever the label
    /// said before. An entry that was given another session since claude.ai was asked no longer holds
    /// this one, so a late answer cannot rename it.
    ///
    /// A person has one entry for each organization. When they have one there already, it takes over the
    /// session just checked and the duplicate is removed. An earlier beta could leave somebody else's
    /// session on that one (issue #64), and it would be lost, so while that is not ruled out both stay as
    /// they are. This is decided for each entry, and those in other organizations do not wait for it.
    ///
    /// For the same reason an entry that could not be read at launch is left alone, even when it has this
    /// address too. Nobody can say whose session it holds before the next start. When the whole list could
    /// not be read, no address is written until it can be: one that is here by then counts as a sign-in of
    /// that person, and their entry in the list is dropped for it.
    ///
    /// A nickname the user gave while the entry showed another person's address goes with that address. It
    /// was meant for that person, and a list shows the nickname instead of the address.
    /// </summary>
    /// <param name="mayReplace">Whether this stored session is known to be that person's own, or to have
    /// ended (<see cref="AccountOwner.MayReplace"/>).</param>
    /// <returns>True when an entry was changed. One that stayed as it is may then have its turn.</returns>
    /// <exception cref="AccountPersistenceException">The session could not be saved on the entry that
    /// takes it over. Both entries are as they were.</exception>
    public bool NameSessionOwner(string sessionKey, string email, Func<string, bool> mayReplace)
    {
        bool IsMisnamed(Account a) =>
            a.SessionKey == sessionKey && AccountOwner.Compare(a, email) != OwnerMatch.Same;

        // Only when there is something to write: a try to read a locked file takes 0.2 seconds, on the thread
        // of the windows.
        if (_metadataUnreadable && _accounts.Any(IsMisnamed))
        {
            PersistMetadata(); // reads the list, unless it is still locked
            if (_metadataUnreadable)
            {
                return false;
            }
        }

        var changed = false;
        var misnamed = _accounts.Where(IsMisnamed).ToList();
        foreach (var entry in misnamed)
        {
            var nickname = AccountOwner.PersonOn(entry) is null ? entry.Nickname : null;
            var own = _accounts.FirstOrDefault(a => a.OrganizationId == entry.OrganizationId
                && AccountOwner.Compare(a, email) == OwnerMatch.Same);
            if (own is null)
            {
                _accounts[_accounts.IndexOf(entry)] = entry with { Email = email, Nickname = nickname };
                PersistMetadata();
                changed = true;
                continue;
            }

            if (!mayReplace(own.SessionKey))
            {
                continue;
            }

            UpdateSession(own.Id, entry.SessionKey, entry.AllCookieHeader, entry.UserAgent);
            var index = _accounts.FindIndex(a => a.Id == own.Id);
            _accounts[index] = CarryOver(from: entry with { Nickname = nickname }, onto: _accounts[index]);
            if (_activeAccountId == entry.Id)
            {
                SwitchTo(own.Id); // the user stays on this account, not on the first one in the list
            }
            RemoveAccount(entry.Id);
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// Record an organization's own name, which is what tells two organizations of the same login
    /// apart in the account list (R20). No-op when the id is unknown or nothing changed.
    /// </summary>
    public void UpdateOrganizationName(Guid id, string? name)
    {
        var index = _accounts.FindIndex(a => a.Id == id);
        if (index < 0 || string.Equals(_accounts[index].OrganizationName, name, StringComparison.Ordinal))
        {
            return;
        }

        _accounts[index] = _accounts[index] with { OrganizationName = name };
        PersistMetadata();
    }

    /// <summary>
    /// What to show for one account in a list (R20).
    ///
    /// A nickname always wins. Otherwise, when two accounts share an address - which is exactly what
    /// two organizations of one login look like - the organization name is appended, so the rows are
    /// not two identical lines the user has to guess between. An account stored before organization
    /// names were kept has none to append, and falls back to the address.
    /// </summary>
    public string DisambiguatedName(Account account) => DisambiguatedName(account, _accounts);

    /// <inheritdoc cref="DisambiguatedName(Account)"/>
    public static string DisambiguatedName(Account account, IReadOnlyList<Account> accounts)
    {
        if (account.Nickname is { Length: > 0 } nickname)
        {
            return nickname;
        }

        var shared = accounts.Any(a => a.Id != account.Id
            && string.Equals(a.Email, account.Email, StringComparison.Ordinal));

        return shared && account.OrganizationName is { Length: > 0 } org
            ? $"{account.Email} ({org})"
            : account.DisplayName;
    }

    /// <summary>Update a nickname (trimmed, capped at 30 chars; empty becomes null). Mac parity.</summary>
    public void UpdateNickname(Guid id, string nickname)
    {
        var index = _accounts.FindIndex(a => a.Id == id);
        if (index < 0)
        {
            return;
        }

        var trimmed = nickname.Trim();
        if (trimmed.Length > 30)
        {
            trimmed = trimmed[..30];
        }

        _accounts[index] = _accounts[index] with { Nickname = trimmed.Length == 0 ? null : trimmed };
        PersistMetadata();
    }

    /// <summary>Set the low-usage notification dedup latch (U11). Mac parity.</summary>
    /// <summary>
    /// Record which plan an organization is on, from a fresh organizations response (R9). Called on
    /// every sign-in and re-authentication route, never from the poll: the poll only reads the
    /// stored tier. Credentials are untouched.
    ///
    /// One rule earns its own branch (R56). A stored tier moving from one known plan to a different
    /// known plan discards that account's measurement, because a measurement taken on the old plan
    /// says nothing about the new one. Learning the tier for the first time keeps it, and a tier that
    /// stops arriving keeps it too: a field going missing means the response changed, not that the
    /// user changed plan.
    /// </summary>
    public void UpdatePlan(Guid id, string? rateLimitTier, IReadOnlyList<string>? capabilities, string? billingType = null)
    {
        var index = _accounts.FindIndex(a => a.Id == id);
        if (index < 0)
        {
            return;
        }

        var existing = _accounts[index];
        var changedPlan = existing.RateLimitTier is not null
            && rateLimitTier is not null
            && !string.Equals(existing.RateLimitTier, rateLimitTier, StringComparison.Ordinal);

        _accounts[index] = existing with
        {
            RateLimitTier = rateLimitTier,
            Capabilities = capabilities,
            BillingType = billingType,
            PlanUpdatedAt = DateTimeOffset.UtcNow,
            RatioMeasurement = changedPlan ? null : existing.RatioMeasurement,
        };

        PersistMetadata();

        if (changedPlan)
        {
            DebugLog($"Plan changed for {id:N}; measurement discarded");
        }
    }

    /// <summary>
    /// Drops the entries that could not be read at launch and that a sign-in this session has replaced:
    /// the same person in the same organization, both named. What they held moves onto the new entry
    /// first, or a file that was locked for a moment would cost the user a nickname, an alert level and
    /// weeks of measurement for no reason they could see.
    ///
    /// Without a name on both sides the locked entry stays, with its secret file, as an account of its
    /// own. It may be somebody else's, and nothing here can ask claude.ai whose it is. The name has to come
    /// from the sign-in: when nobody was named, the address on the entry it went on is only what was there.
    /// </summary>
    private void SupersedeLockedEntries(int index)
    {
        var superseded = _deferredMetadata.Where(locked =>
            locked.OrganizationId == _accounts[index].OrganizationId
            && AccountOwner.Compare(_accounts[index], AccountOwner.PersonOn(locked)) == OwnerMatch.Same).ToList();

        foreach (var locked in superseded)
        {
            _accounts[index] = CarryOver(from: locked, onto: _accounts[index]);
            _deferredMetadata.Remove(locked);
            _secretStore.Delete(locked.Id);
            DebugLog($"Dropped superseded entry {locked.Id:N} - its account was signed into again this session");
        }
    }

    /// <summary>
    /// Moves what the user set and what the app learned off an entry that is about to be dropped, onto
    /// the record that survives it. Only fills what the survivor is missing, so a value the current
    /// session just learned is never overwritten by an older one.
    /// </summary>
    private static Account CarryOver(Account from, Account onto) => onto with
    {
        Nickname = onto.Nickname ?? from.Nickname,
        // Every new entry starts at the default, so any other value was chosen for it.
        NotificationThreshold = onto.NotificationThreshold == Account.DefaultNotificationThreshold
            ? from.NotificationThreshold
            : onto.NotificationThreshold,
        // An alert that already went out must not go out again.
        DidNotifyBelowThreshold = onto.DidNotifyBelowThreshold || from.DidNotifyBelowThreshold,
        // A paste knows no User-Agent, and the next launch polls with the stored one.
        UserAgent = onto.UserAgent ?? from.UserAgent,
        OrganizationName = onto.OrganizationName ?? from.OrganizationName,
        RateLimitTier = onto.RateLimitTier ?? from.RateLimitTier,
        Capabilities = onto.Capabilities ?? from.Capabilities,
        BillingType = onto.BillingType ?? from.BillingType,
        PlanUpdatedAt = onto.PlanUpdatedAt ?? from.PlanUpdatedAt,
        RatioMeasurement = onto.RatioMeasurement ?? from.RatioMeasurement,
    };

    /// <summary>
    /// Store what an account has measured about its own weekly-to-session conversion (R13).
    ///
    /// Skips entirely when the value has not moved. The poll folds a reading in every couple of
    /// minutes and an idle interval produces an identical measurement; writing it anyway would
    /// rewrite the whole account file and re-fire every binding for nothing.
    /// </summary>
    public void UpdateRatioMeasurement(Guid id, RatioMeasurement measurement)
    {
        var index = _accounts.FindIndex(a => a.Id == id);
        if (index < 0 || _accounts[index].RatioMeasurement == measurement)
        {
            return;
        }

        _accounts[index] = _accounts[index] with { RatioMeasurement = measurement };
        PersistMetadata();
    }

    public void UpdateDidNotify(Guid id, bool value)
    {
        var index = _accounts.FindIndex(a => a.Id == id);
        if (index < 0)
        {
            return;
        }

        _accounts[index] = _accounts[index] with { DidNotifyBelowThreshold = value };
        PersistMetadata();
    }

    /// <summary>Set the per-account notification threshold (5-50 step 5 in the UI). Mac parity.</summary>
    public void UpdateThreshold(Guid id, double threshold)
    {
        var index = _accounts.FindIndex(a => a.Id == id);
        if (index < 0)
        {
            return;
        }

        _accounts[index] = _accounts[index] with { NotificationThreshold = threshold };
        PersistMetadata();
    }

    // MARK: - Generation

    /// <summary>
    /// Opens another session, or none. The order matters. The new generation discards what a poll that is
    /// still running finds out, and the event stops that poll. Only then is the jar filled. The cookies of an
    /// answer go into it too, a new session key among them, and an answer that came after the jar was filled
    /// would put the session from before back. One whose cookies are being stored at this very moment still
    /// can, because it no longer notices that its poll was stopped.
    /// </summary>
    private void ChangeSession(Account? account)
    {
        _generation++;
        ActiveAccountChanged?.Invoke();
        if (account is not null)
        {
            ActivateCookies(account);
        }
        else
        {
            ClearClaudeCookies();
        }
    }

    // MARK: - Cookie jar management (ported from Mac ClaudeAPI)

    /// <summary>
    /// Replace any claude.ai cookies in the shared jar with the given account's captured set.
    /// Called at every account-becomes-active moment (load, switch, re-auth). Mirrors the Mac
    /// <c>ClaudeAPI.activateCookies</c>: clear first, then inject what the session sends
    /// (<see cref="CookieHeaderFor"/>).
    ///
    /// A sign-in that is still being checked never fills this jar. The active account's newest cookies are
    /// only here, so putting its stored ones back afterwards would lose them.
    /// </summary>
    private void ActivateCookies(Account account)
    {
        ClearClaudeCookies();
        InjectCookies(_cookieJar, CookieHeaderFor(account.SessionKey, account.AllCookieHeader));
    }

    /// <summary>
    /// Restore-only variant of <see cref="ActivateCookies"/>, called SOLELY by <see cref="Load"/>: it
    /// primes the active account's captured set but DROPS a stored <c>__cf_bm</c>
    /// (<see cref="CookiesAsARestartSendsThem"/>) so
    /// Cloudflare re-issues a fresh one on the first cold-start exchange (the persisted token is
    /// commonly past its ~30-min TTL). A sibling method - not a shared flag threaded through the
    /// full-set <see cref="ActivateCookies"/> callers - so a future edit cannot silently start
    /// dropping <c>__cf_bm</c> on a switch/re-auth (KTD5). <see cref="Account.AllCookieHeader"/> stays
    /// stored verbatim; the drop happens only here, at injection.
    /// </summary>
    private void ActivateCookiesForRestore(Account account)
    {
        ClearClaudeCookies();
        InjectCookies(_cookieJar, CookieHeaderFor(account.SessionKey, CookiesAsARestartSendsThem(account)));
    }

    /// <summary>
    /// An entry's own cookies as a restart sends them, also for a question about its session: without
    /// <c>__cf_bm</c>, which lives for about half an hour and which Cloudflare replaces. Null when only its
    /// session key is known.
    /// </summary>
    internal static string? CookiesAsARestartSendsThem(Account entry) =>
        entry.AllCookieHeader is { } header
            ? string.Join(";", header.Split(';').Where(pair => pair.Split('=', 2)[0].Trim() != "__cf_bm"))
            : null;

    /// <summary>
    /// Remove every claude.ai-scoped cookie from the shared jar. <see cref="CookieContainer"/> has no
    /// delete, so expire each matching cookie (set <c>Expired = true</c>); the container then drops
    /// it. Matches both <c>claude.ai</c> and <c>.claude.ai</c> domains, exactly as the Mac did
    /// (never a suffix/contains match).
    /// </summary>
    private void ClearClaudeCookies()
    {
        var baseUri = new Uri(ClaudeApi.BaseUrl);
        foreach (Cookie cookie in _cookieJar.GetCookies(baseUri))
        {
            var domain = cookie.Domain;
            if (domain == "claude.ai" || domain == ".claude.ai")
            {
                cookie.Expired = true;
            }
        }
    }

    /// <summary>
    /// Parse a <c>"name1=value1; name2=value2"</c> cookie header and add each pair to a jar
    /// scoped to <c>.claude.ai</c>. Ported verbatim from the Mac <c>injectCookies</c>:
    /// split on <c>";"</c> (not <c>"; "</c> - a bare semicolon is valid per RFC 6265 and must not
    /// drop later cookies), trim, split on the first <c>"="</c> only, and skip a pair whose name or
    /// value is empty.
    /// </summary>
    private static void InjectCookies(CookieContainer jar, string headerString)
    {
        foreach (var rawPair in headerString.Split(';'))
        {
            var trimmed = rawPair.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            var eq = trimmed.IndexOf('=');
            if (eq <= 0 || eq == trimmed.Length - 1)
            {
                // No '=', empty name (eq == 0), or empty value (eq is last char): skip.
                continue;
            }

            var name = trimmed[..eq].Trim();
            var value = trimmed[(eq + 1)..];
            if (name.Length == 0 || value.Length == 0)
            {
                continue;
            }

            try
            {
                jar.Add(new Cookie(name, value, "/", ".claude.ai")
                {
                    Secure = true,
                });
            }
            catch (CookieException)
            {
                // A malformed name/value the container rejects must not abort the rest of the set,
                // matching the Mac's per-pair tolerance.
                DebugLog("Skipped a cookie the container rejected");
            }
        }
    }

    // MARK: - Persistence

    /// <summary>
    /// Load account metadata from disk and re-hydrate each account's secrets from the SecretStore.
    /// Three outcomes per entry, keyed on <see cref="SecretStore.Load"/>:
    /// <list type="bullet">
    /// <item>Loaded: the account is added.</item>
    /// <item>Missing or Corrupt: the account is DROPPED (its blob deleted, the metadata rewritten
    /// without it) and flagged for re-auth via <see cref="DroppedAccountIds"/> - never a crash.</item>
    /// <item>Unreadable (locked / access denied right now): the account is SKIPPED for this session
    /// only. Nothing is deleted, nothing is flagged, and the metadata entry is kept in
    /// <see cref="_deferredMetadata"/> so every later write keeps it on disk for the next launch.
    /// A transient read error must never sign the user out for good.</item>
    /// </list>
    /// Then the active account is resolved (falling back to the first loaded survivor when the
    /// persisted active id was dropped or deferred) and its cookies primed, mirroring the Mac init.
    /// <para>
    /// The metadata file itself gets the same transient-read treatment as a blob: the read is
    /// retried, and when it still fails with an I/O or access error the store starts empty for this
    /// session with <see cref="_metadataUnreadable"/> set, so no later write can replace the intact
    /// list on disk (see <see cref="PersistMetadata"/>). A malformed file starts empty with no flag:
    /// there is nothing on disk worth preserving.
    /// </para>
    /// </summary>
    private void Load()
    {
        _metadataUnreadable = false;
        var metadata = ReadMetadata();
        _accounts.Clear();
        _deferredMetadata.Clear();
        DroppedAccountIds.Clear();

        var droppedActive = false;
        foreach (var meta in metadata.Accounts)
        {
            switch (_secretStore.Load(meta.Id, out var secret))
            {
                case SecretLoadResult.Loaded when secret is not null:
                    _accounts.Add(meta with
                    {
                        SessionKey = secret.SessionKey,
                        AllCookieHeader = secret.AllCookieHeader,
                    });
                    break;

                case SecretLoadResult.Unreadable:
                    // Locked or inaccessible right now, not corrupt: keep the entry for the next
                    // launch. No Delete, no DroppedAccountIds (that would raise the "security data
                    // could not be read" panel for a blob that is fine), no _accounts entry (there is
                    // no session key to poll with). The active-id fallback below covers the case
                    // where this was the persisted active account.
                    _deferredMetadata.Add(meta);
                    DebugLog($"Deferred account {meta.Id:N} - secret blob unreadable this launch (kept)");
                    break;

                default:
                    // Missing/corrupt blob: delete it, drop the account, flag re-auth. Never crash.
                    _secretStore.Delete(meta.Id);
                    DroppedAccountIds.Add(meta.Id);
                    if (metadata.ActiveAccountId == meta.Id)
                    {
                        droppedActive = true;
                    }
                    DebugLog($"Dropped account {meta.Id:N} - secret unavailable (re-auth required)");
                    break;
            }
        }

        _activeAccountId = metadata.ActiveAccountId;

        // If the persisted active account was dropped, deferred, or absent, fall back to the first
        // survivor (a deferred id is not in _accounts, so the All() clause catches it).
        if (droppedActive || _activeAccountId is null ||
            _accounts.All(a => a.Id != _activeAccountId))
        {
            _activeAccountId = _accounts.Count > 0 ? _accounts[0].Id : (Guid?)null;
        }

        // If any accounts were dropped, persist the trimmed list so the dropped entries do not
        // resurface on the next launch.
        if (DroppedAccountIds.Count > 0)
        {
            PersistMetadata();
        }

        // Prime the jar from the active account so the first poll after boot carries the captured set
        // MINUS a stale __cf_bm (U5): the restore-only variant drops it so Cloudflare issues a fresh
        // one on the first exchange. sessionKey + the persisted UA (U2) are the only load-bearing
        // carry-overs across a restart.
        if (ActiveAccount is { } active)
        {
            ActivateCookiesForRestore(active);
        }
    }

    /// <summary>
    /// Account ids dropped during <see cref="Load"/> because their DPAPI blob was missing or would
    /// not decrypt (corrupt blob, copied profile, SID change). The UI surfaces these as "re-auth
    /// required". The metadata for these is also removed from disk by <see cref="Load"/>. Cleared on
    /// each load. An entry whose blob was merely unreadable (locked) is NOT listed here - it is
    /// deferred to the next launch instead (see <see cref="_deferredMetadata"/>).
    /// </summary>
    public List<Guid> DroppedAccountIds { get; } = new();

    private void SaveSecret(Account account)
    {
        _secretStore.Save(account.Id, new AccountSecret
        {
            SessionKey = account.SessionKey,
            AllCookieHeader = account.AllCookieHeader,
        });
    }

    /// <summary>
    /// Write the non-secret account list plus the active id to accounts.json (temp file, then an
    /// atomic move). Entries deferred at <see cref="Load"/> ride along on every write. When the file
    /// could not be read at load (<see cref="_metadataUnreadable"/>), the on-disk list is re-read and
    /// merged into <see cref="_deferredMetadata"/> first; if it is STILL unreadable the write is
    /// skipped outright, so a launch that never saw the list can never overwrite it. A failed write
    /// is logged and ignored, as before.
    /// </summary>
    private void PersistMetadata()
    {
        if (_metadataUnreadable)
        {
            if (!TryAdoptOnDiskMetadata())
            {
                DebugLog("Account metadata still unreadable - write skipped so the on-disk list is not clobbered");
                return;
            }

            _metadataUnreadable = false;
        }

        var snapshot = new PersistedState
        {
            ActiveAccountId = _activeAccountId,
            // Persist only the non-secret fields; SessionKey / AllCookieHeader live in the SecretStore.
            // Entries deferred at Load (blob unreadable this launch) ride along on every write so
            // they are still there for the next launch to retry.
            Accounts = _accounts
                .Concat(_deferredMetadata)
                .Select(a => a with { SessionKey = string.Empty, AllCookieHeader = null })
                .ToList(),
        };

        try
        {
            var dir = Path.GetDirectoryName(_metadataPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.SerializeToUtf8Bytes(snapshot, MetadataJsonOptions);
            var temp = _metadataPath + ".tmp";
            File.WriteAllBytes(temp, json);
            File.Move(temp, _metadataPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugLog("Failed to persist account metadata (ignored)");
        }
    }

    /// <summary>
    /// Recovery half of the <see cref="_metadataUnreadable"/> path, run by <see cref="PersistMetadata"/>
    /// before it writes: re-run the retrying read of accounts.json and fold every on-disk entry this
    /// session does not know about into <see cref="_deferredMetadata"/>, so the write carries it and
    /// the next launch restores it. An on-disk entry is only ever deferred, never promoted to
    /// <see cref="_accounts"/>: no secret was loaded for it, the same rule <see cref="Load"/> applies
    /// to an Unreadable blob. An entry the same person signed into again this session is superseded
    /// (<see cref="SupersedeLockedEntries"/>), exactly as <see cref="UpsertAccount"/> does.
    /// </summary>
    /// <returns>
    /// <c>true</c> when the caller may write: the on-disk entries were merged, the file is gone, or
    /// it is malformed (nothing to preserve). <c>false</c> when the file is still unreadable (locked,
    /// access denied) and the write must be skipped.
    /// </returns>
    private bool TryAdoptOnDiskMetadata()
    {
        PersistedState onDisk;
        try
        {
            if (!File.Exists(_metadataPath))
            {
                return true;
            }

            var json = SecretStore.ReadAllBytesWithRetry(_metadataPath);
            onDisk = JsonSerializer.Deserialize<PersistedState>(json, MetadataJsonOptions) ?? new PersistedState();
        }
        catch (JsonException)
        {
            // Corrupt on disk: nothing worth preserving, let the write replace it.
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        foreach (var entry in onDisk.Accounts)
        {
            if (_accounts.Any(a => a.Id == entry.Id) || _deferredMetadata.Any(a => a.Id == entry.Id))
            {
                continue;
            }

            _deferredMetadata.Add(entry);
            DebugLog($"Adopted on-disk account {entry.Id:N} as deferred - metadata was unreadable at launch");
        }

        // Everything in the list was signed into this session, because the launch read nothing.
        for (var index = 0; index < _accounts.Count; index++)
        {
            SupersedeLockedEntries(index);
        }

        return true;
    }

    /// <summary>
    /// Read accounts.json. Missing file: empty state. Malformed JSON: empty state (the file is
    /// corrupt, so there is nothing to protect and the next write may replace it). An I/O or access
    /// error that survives the retries: empty state AND <see cref="_metadataUnreadable"/> set, so the
    /// intact-but-locked list on disk is merged back in or left alone by <see cref="PersistMetadata"/>
    /// rather than overwritten. Never throws.
    /// </summary>
    private PersistedState ReadMetadata()
    {
        try
        {
            if (!File.Exists(_metadataPath))
            {
                return new PersistedState();
            }

            // Same retry as a secret blob: a scanner's sharing violation usually clears in the pause.
            var json = SecretStore.ReadAllBytesWithRetry(_metadataPath);
            return JsonSerializer.Deserialize<PersistedState>(json, MetadataJsonOptions) ?? new PersistedState();
        }
        catch (JsonException)
        {
            DebugLog("Account metadata is malformed (starting empty)");
            return new PersistedState();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Locked or inaccessible right now, not corrupt. Start empty for this session but
            // remember it, so no write this session can replace the list we never got to read.
            _metadataUnreadable = true;
            DebugLog("Account metadata unreadable after retries (locked or inaccessible) - starting empty, the next write re-reads and merges");
            return new PersistedState();
        }
    }

    [Conditional("DEBUG")]
    private static void DebugLog(string message) => Debug.WriteLine($"[AccountStore] {message}");

    private static readonly JsonSerializerOptions MetadataJsonOptions = new()
    {
        IncludeFields = false,
    };

    /// <summary>
    /// On-disk shape for the non-secret account list plus the active id. Secrets are stripped before
    /// serialization (the SessionKey field carries an empty string here) and re-hydrated from the
    /// SecretStore on load.
    /// </summary>
    private sealed record PersistedState
    {
        public Guid? ActiveAccountId { get; init; }
        public List<Account> Accounts { get; init; } = new();
    }
}
