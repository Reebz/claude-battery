using ClaudeBatteryWin.Models;

namespace ClaudeBatteryWin.Services;

/// <summary>
/// Corrects entries that carry somebody else's address. An earlier beta could leave one person's session
/// on another person's entry (issue #64), so once per launch claude.ai is asked whose session each entry
/// holds. Only an address it gives changes anything.
///
/// It waits for a good poll, because right after Windows starts the network is often not up yet, and a
/// tray app may not start again for weeks. A session that was not reached is asked about again after the
/// next good poll, a few times.
///
/// UI thread only, like the <see cref="AccountStore"/> it reads and writes.
/// </summary>
internal sealed class LaunchOwnerCheck
{
    private readonly IClaudeApi _api;
    private readonly AccountStore _store;
    private readonly UsageService _usage;
    private readonly AuthManager _signInWindow;

    /// Cloudflare can refuse an entry's old cookies every time, and requests it refuses can make it
    /// stricter with this user. So after this many, a session is left for the next start of the app.
    private const int MaxTries = 5;

    /// The sessions stored when the first good poll came in, without those claude.ai has answered about, and
    /// how often each was asked about. One that is given up stays in here, because nobody knows whose it is.
    /// Null before that poll.
    private Dictionary<string, int>? _unanswered;

    /// The good poll last seen. A failed poll leaves the time of the one before it in place.
    private DateTimeOffset? _lastGoodPoll;

    private bool _isAsking;

    /// <summary>Runs when an entry was changed, so a list that is on screen can show it.</summary>
    public Action? OnCorrected { get; init; }

    public LaunchOwnerCheck(IClaudeApi api, AccountStore store, UsageService usage, AuthManager signInWindow)
    {
        _api = api;
        _store = store;
        _usage = usage;
        _signInWindow = signInWindow;
    }

    /// <summary>
    /// A sign-in asks whose the stored entries are too, and writes them. A correction in the middle of it
    /// could rename an entry, or join it with another, behind the organizations it is asking the user
    /// about. A paste keeps polling paused for as long as it is checked. The window lets polling go on while
    /// it asks which organization to use.
    /// </summary>
    private bool IsSignInRunning => _signInWindow.LoginState.IsLoginInProgress || _usage.IsSuspended;

    /// <summary>
    /// Call after every change in the poll's state. Asks about one session after another, and only when
    /// that change was a good poll and no sign-in is running.
    /// </summary>
    public async Task RunAsync()
    {
        if (_usage.LastSuccessfulFetch is not { } poll || poll == _lastGoodPoll)
        {
            return;
        }

        _lastGoodPoll = poll;
        if (_isAsking || IsSignInRunning)
        {
            return;
        }

        _isAsking = true;
        try
        {
            _unanswered ??= _store.Accounts.Select(a => a.SessionKey).Distinct().ToDictionary(key => key, _ => 0);
            var waiting = new List<(string SessionKey, string Email)>();
            foreach (var (sessionKey, tries) in _unanswered.ToList())
            {
                if (tries == MaxTries)
                {
                    continue;
                }

                // Looked up now, because the user can remove or repair an entry while another is asked about.
                if (_store.Accounts.FirstOrDefault(a => a.SessionKey == sessionKey) is not { } entry)
                {
                    continue;
                }

                _unanswered[sessionKey] = tries + 1;
                var owner = await _api.GetSessionOwnerAsync(
                    sessionKey, CookiesToAskWith(entry), App.ResolveSeedUserAgent(entry), CancellationToken.None)
                    .ConfigureAwait(true);
                if (IsSignInRunning)
                {
                    return;
                }

                if (owner.Kind == SessionOwnerKind.CannotTell)
                {
                    continue;
                }

                if (owner.Email is { } email && TakesOverAnUncheckedEntry(sessionKey, email))
                {
                    waiting.Add((sessionKey, email));
                    continue;
                }

                Settle(sessionKey, owner.Email);
            }

            foreach (var (sessionKey, email) in waiting)
            {
                if (!TakesOverAnUncheckedEntry(sessionKey, email))
                {
                    Settle(sessionKey, email);
                }
            }
        }
        finally
        {
            _isAsking = false;
        }
    }

    /// <summary>
    /// Whether writing this address would put the session on an entry whose own session nobody was asked
    /// about yet. That one can be another person's too, and would be lost.
    /// </summary>
    private bool TakesOverAnUncheckedEntry(string sessionKey, string email) => _store.Accounts.Any(own =>
        own.SessionKey != sessionKey
        && _unanswered!.ContainsKey(own.SessionKey)
        && AccountOwner.Compare(own, email) == OwnerMatch.Same
        && _store.Accounts.Any(a => a.SessionKey == sessionKey && a.OrganizationId == own.OrganizationId));

    /// Writes what claude.ai answered about a session, which is then done. Null when it named nobody.
    private void Settle(string sessionKey, string? email)
    {
        try
        {
            if (email is not null && _store.NameSessionOwner(sessionKey, email))
            {
                OnCorrected?.Invoke();
            }
            _unanswered!.Remove(sessionKey);
        }
        catch (AccountPersistenceException)
        {
            // The entry is as it was, and its session stays on the list for the next good poll.
        }
    }

    /// The entry's own cookies, as a restart sends them: without __cf_bm, which lives for about half an
    /// hour and which Cloudflare replaces.
    internal static string? CookiesToAskWith(Account entry) =>
        entry.AllCookieHeader is { } header
            ? string.Join(";", header.Split(';').Where(
                pair => !pair.TrimStart().StartsWith("__cf_bm=", StringComparison.Ordinal)))
            : null;
}
