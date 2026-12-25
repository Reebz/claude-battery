using ClaudeBatteryWin.Models;

namespace ClaudeBatteryWin.Services;

/// <summary>
/// Corrects entries that carry somebody else's address. An earlier beta could leave one person's session
/// on another person's entry (issue #64), so once per launch claude.ai is asked whose session each entry
/// holds. Only an address it gives changes anything.
///
/// It waits for a good poll, because right after Windows starts the network is often not up yet, and a
/// tray app may not start again for weeks. A session that was not reached is asked about again after the
/// next good poll, a few times. So is one whose address could not be written yet, because it can have ended
/// since. Any other that was reached is not, whatever the answer.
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

    /// The sessions stored when the first good poll came in, and how often each was asked about. Null before
    /// that poll.
    private Dictionary<string, int>? _tries;

    /// What claude.ai answered about them. One that is missing here was not reached yet, or is given up.
    private readonly Dictionary<string, SessionOwner> _answers = new();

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
    /// Call after every change in the poll's state. Asks about one session after another and then writes
    /// the addresses, and only when that change was a good poll and no sign-in is running.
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
            _tries ??= _store.Accounts.Select(a => a.SessionKey).Distinct().ToDictionary(key => key, _ => 0);
            foreach (var entry in _store.Accounts)
            {
                if (_answers.GetValueOrDefault(entry.SessionKey)?.Email is { } email
                    && AccountOwner.Compare(entry, email) != OwnerMatch.Same)
                {
                    _answers.Remove(entry.SessionKey);
                }
            }

            foreach (var (sessionKey, tries) in _tries.ToList())
            {
                if (tries == MaxTries || _answers.ContainsKey(sessionKey))
                {
                    continue;
                }

                // Looked up now, because the user can remove or repair an entry while another is asked about.
                if (_store.Accounts.FirstOrDefault(a => a.SessionKey == sessionKey) is not { } entry)
                {
                    continue;
                }

                _tries[sessionKey] = tries + 1;
                var owner = await _api.GetSessionOwnerAsync(
                    sessionKey, AccountStore.CookiesAsARestartSendsThem(entry), ClaudeApi.ResolveSeedUserAgent(entry),
                    CancellationToken.None).ConfigureAwait(true);
                if (owner.Kind != SessionOwnerKind.CannotTell)
                {
                    _answers[sessionKey] = owner;
                }

                if (IsSignInRunning)
                {
                    return; // what is not written now is asked about again after the next good poll
                }
            }

            WriteAddresses();
        }
        finally
        {
            _isAsking = false;
        }
    }

    /// <summary>
    /// Writes the addresses claude.ai gave, wherever that loses nobody's session
    /// (<see cref="AccountStore.NameSessionOwner"/>). What cannot be written yet, or cannot be saved, has its
    /// next chance after the next good poll.
    /// </summary>
    private void WriteAddresses()
    {
        var corrected = false;
        bool changed;
        do
        {
            changed = false;
            foreach (var (sessionKey, owner) in _answers)
            {
                changed |= owner.Email is { } email && TryName(sessionKey, email);
            }
            corrected |= changed;
        }
        while (changed); // an address can be on an entry that gets another one here itself

        if (corrected)
        {
            OnCorrected?.Invoke();
        }
    }

    private bool TryName(string sessionKey, string email)
    {
        // A session that is not on the list came with a sign-in since then. That has asked whose it is.
        bool MayReplace(string stored) =>
            !_tries!.ContainsKey(stored) || AccountOwner.MayReplace(_answers.GetValueOrDefault(stored), email);

        try
        {
            return _store.NameSessionOwner(sessionKey, email, MayReplace);
        }
        catch (AccountPersistenceException)
        {
            return false; // both entries are as they were
        }
    }
}
