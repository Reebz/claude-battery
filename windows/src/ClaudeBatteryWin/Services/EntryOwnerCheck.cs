using ClaudeBatteryWin.Models;

namespace ClaudeBatteryWin.Services;

/// <summary>
/// Which stored entries one sign-in may write. Each organization it lists is decided on its own: add an
/// entry, repair the one that is there, or leave it as it is because nobody can say whose it is. The
/// sign-in window and the manual paste both go through here, so neither can put one person's session on
/// another person's entry (issue #64).
///
/// UI thread only, like the <see cref="AccountStore"/> it reads and writes.
/// </summary>
internal sealed class EntryOwnerCheck
{
    private readonly AccountStore _store;
    private readonly IReadOnlyList<Organization> _organizations;

    /// The stored sessions claude.ai refused when it was asked whose they are.
    private readonly HashSet<string> _endedSessions;

    /// The address of the person signing in, or null when claude.ai named nobody.
    public string? Person { get; }

    private EntryOwnerCheck(
        AccountStore store, IReadOnlyList<Organization> organizations, string? person, HashSet<string> endedSessions)
    {
        _store = store;
        _organizations = organizations;
        Person = person;
        _endedSessions = endedSessions;
    }

    /// <summary>
    /// Asks claude.ai who is signing in, then whose session each entry holds that may or may not be
    /// theirs. An address it gives for one of those is written on that entry before anything is decided.
    /// </summary>
    /// <param name="orgs">The organizations this sign-in listed.</param>
    /// <param name="cookieHeader">The sign-in's own cookies, or null when only a session key is known.</param>
    /// <param name="userAgent">The browser the sign-in's own requests name, or null when it is not known.</param>
    /// <exception cref="OperationCanceledException">The sign-in was abandoned. Nothing was written.</exception>
    /// <exception cref="AccountPersistenceException">An entry could not be saved under its real address.</exception>
    public static async Task<EntryOwnerCheck> RunAsync(
        IClaudeApi api, AccountStore store, IReadOnlyList<Organization> orgs,
        string sessionKey, string? cookieHeader, string? userAgent, CancellationToken cancellationToken)
    {
        var signedIn = await api.GetSessionOwnerAsync(
            sessionKey, cookieHeader, userAgent, cancellationToken).ConfigureAwait(true);

        // When claude.ai could not be reached about the person signing in, nothing it says about an entry
        // can show that the entry is theirs, so it is not asked.
        var asked = signedIn.Kind == SessionOwnerKind.CannotTell
            ? new List<Account>()
            : orgs.SelectMany(org => EntriesOfUnknownOwner(store.Accounts, org.Uuid, signedIn.Email))
                .DistinctBy(entry => entry.SessionKey)
                .ToList();

        // All at once, so a slow connection costs one wait however many entries there are.
        var owners = await Task.WhenAll(asked.Select(entry => api.GetStoredSessionOwnerAsync(
            entry.SessionKey, CookiesToAskWith(entry, cookieHeader), userAgent,
            accountEndpointRefusesEveryone: signedIn.Kind == SessionOwnerKind.Refused,
            cancellationToken))).ConfigureAwait(true);

        // The window can close after the last answer arrived and before this runs.
        cancellationToken.ThrowIfCancellationRequested();

        var ended = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (entry, owner) in asked.Zip(owners))
        {
            if (owner.Kind == SessionOwnerKind.Refused)
            {
                ended.Add(entry.SessionKey);
            }
            else if (owner.Email is { } email && signedIn.Email is not null)
            {
                store.NameSessionOwner(entry.SessionKey, email);
            }
        }

        return new EntryOwnerCheck(store, orgs, signedIn.Email, ended);
    }

    /// <summary>
    /// The entries claude.ai has to be asked about before this person can sign in to an organization:
    /// none when they have an entry of their own there, or when several people are stored and nobody was
    /// named, because then no answer could help.
    /// </summary>
    private static IEnumerable<Account> EntriesOfUnknownOwner(
        IReadOnlyList<Account> entries, string organizationId, string? person) =>
        AccountOwner.FindEntry(entries, organizationId, person, out _) is { } found
            && AccountOwner.Compare(found, person) == OwnerMatch.Unknown
            ? entries.Where(a => a.OrganizationId == organizationId && AccountOwner.Compare(a, person) == OwnerMatch.Unknown)
            : Enumerable.Empty<Account>();

    /// <summary>
    /// A stored session's cookies, with the sign-in's Cloudflare cookies in place of its own. Cloudflare
    /// has just let those through. It can refuse the stored ones every time, and the entry could then
    /// never be repaired.
    /// </summary>
    private static string CookiesToAskWith(Account entry, string? signInCookies)
    {
        var stored = entry.AllCookieHeader is { Length: > 0 } header ? header : $"sessionKey={entry.SessionKey}";
        return string.Join("; ",
            stored.Split(';').Where(pair => !IsCloudflareCookie(pair))
                .Concat((signInCookies ?? string.Empty).Split(';').Where(IsCloudflareCookie))
                .Select(pair => pair.Trim()));
    }

    private static bool IsCloudflareCookie(string pair)
    {
        var name = pair.Split('=', 2)[0].Trim();
        return name is "cf_clearance" or "__cf_bm";
    }

    /// <summary>
    /// Whether it is known what this sign-in may do in one organization: write
    /// <paramref name="entry"/>, or add an entry when that is null. False means that nothing there may be
    /// written.
    /// </summary>
    private bool TryDecide(string organizationId, out Account? entry)
    {
        entry = AccountOwner.FindEntry(_store.Accounts, organizationId, Person, out var cannotChoose);

        // An entry that may be somebody else's can be written once its session has ended, because nobody
        // loses a working one. One that got another session since claude.ai was asked is left alone: the
        // answer was about the old one.
        return !cannotChoose
            && (entry is null
                || AccountOwner.Compare(entry, Person) == OwnerMatch.Same
                || _endedSessions.Contains(entry.SessionKey));
    }

    /// <summary>
    /// The stored entries this sign-in's session may go on, in stored order. One sign-in repairs every
    /// organization of the same person, and leaves an entry it cannot decide about as it is.
    /// </summary>
    public IReadOnlyList<Account> EntriesToRepair() =>
        _store.Accounts
            .Where(a => _organizations.Any(o => o.Uuid == a.OrganizationId)
                && TryDecide(a.OrganizationId, out var entry) && entry?.Id == a.Id)
            .ToList();

    /// The entries that are stored in one of these organizations.
    public static IReadOnlyList<Account> EntriesIn(
        IReadOnlyList<Organization> organizations, IReadOnlyList<Account> entries) =>
        entries.Where(a => organizations.Any(o => o.Uuid == a.OrganizationId)).ToList();

    /// <summary>
    /// Saves the sign-in in the organization it ended up in. Answers
    /// <see cref="UpsertOutcome.CannotChoose"/> and writes nothing when it is not known whose entry that
    /// would change.
    /// </summary>
    public UpsertResult Save(Account account) =>
        TryDecide(account.OrganizationId, out _)
            ? _store.UpsertAccount(account)
            : new UpsertResult(UpsertOutcome.CannotChoose);
}
