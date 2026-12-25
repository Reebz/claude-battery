using System.Globalization;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json;
using ClaudeBatteryWin.Models;

namespace ClaudeBatteryWin.Services;

/// <summary>
/// Background usage polling with exponential backoff, tolerant parsing, and Windows-correct
/// failure classification. Mirrors the Mac <c>UsageService</c> (Services/UsageService.swift):
/// same backoff constants, same task-chaining restart model, same
/// auth-failure semantics.
///
/// Windows-specific deltas from the Mac (the platform reasons each one is here):
/// <list type="bullet">
///   <item><b>Connectivity gate.</b> <c>HttpClient</c> has no <c>waitsForConnectivity</c> equivalent,
///   so an offline poll is detected (<see cref="INetworkAvailability"/>) and deferred before any
///   request is issued. A deferral is not a failure: it does not advance backoff and never sets
///   <see cref="AuthFailed"/>. This is the "transport throw is a soft failure" case the plan names -
///   when there is no network, the poll never escalates backoff and never false-flags auth.</item>
///   <item><b>Soft vs hard failure.</b> SOFT (no escalation, never <see cref="AuthFailed"/>): an
///   offline poll (gated out above), and the first poll after resume/autostart even if it throws
///   (the network stack may not be up yet). HARD (advances backoff): an online poll whose request
///   throws a transport error (the adapter reports up but the connection/server still failed - a
///   5xx surfaced as an exception by U3, a Cloudflare block, a reset), or a decode/resolution
///   failure on a returned body. Mirrors the Mac catch arm, minus the offline/just-woke cases that
///   <c>waitsForConnectivity</c> absorbed on the Mac.</item>
///   <item><b>Resume re-poll.</b> Re-poll on <c>SystemEvents.PowerModeChanged</c> Resume; the first
///   post-resume or post-autostart poll tolerates no-network without penalty (the network stack may
///   not be up yet).</item>
/// </list>
///
/// This service consumes <see cref="IClaudeApi"/> (U3) for transport; it never builds a second HTTP
/// client. It uses an injected <see cref="ISchedulerClock"/> so the backoff cadence is testable
/// without real timers, and an injected <see cref="INetworkAvailability"/> so the connectivity gate
/// is testable without a real adapter.
/// </summary>
public sealed class UsageService : IDisposable
{
    private static class Constants
    {
        // Verbatim from the Mac Services/UsageService.swift Constants enum.
        public const double BaseInterval = 120;
        public const double BackoffInterval1 = 300;
        public const double BackoffInterval2 = 600;
        public const double MaxBackoffInterval = 1800;
        public const int StaleFailureThreshold = 3;
        public const int BackoffThreshold2 = 6;
        public const int ErrorFailureThreshold = 10;
        public const double DefaultNotificationThreshold = 20.0;
    }

    private readonly IClaudeApi _api;
    private readonly INetworkAvailability _network;
    private readonly ISchedulerClock _clock;

    /// Reads the AccountStore's current request-generation token (U2). Captured at poll dispatch and
    /// re-checked INSIDE the state-write lock, so a poll superseded by an account switch/re-auth can
    /// never write its result (usage OR authFailed) onto the now-active account - even in the window
    /// after the AccountStore bumped its generation but before this poll's own CTS was cancelled
    /// (OnActiveAccountChanged restarts the poller via Dispatcher.BeginInvoke, so that window is
    /// real). Null in unit tests that do not exercise the guard; when null the guard is inert and
    /// only the cancellation token gates writes.
    private readonly Func<int>? _currentGeneration;

    private readonly object _gate = new();
    private bool _isPolling;
    private bool _disposed;

    /// Set true at construction and again after each resume, so the next poll tolerates a missing
    /// network without counting it as a deferral cancelling escalation. Mirrors "first post-resume
    /// /autostart poll tolerates no-network without penalty". The construction default is true so the
    /// first poll after autostart (a restored account that polls before any resume event) gets the
    /// same one-shot grace the comment promises - the network stack may not be up yet at launch.
    private bool _firstPollAfterResume = true;

    /// Polls in a row that were skipped because there was no network. Guarded by _gate.
    private int _skippedPolls;

    /// When the timer will start the next poll, by <see cref="ISchedulerClock.Uptime"/>. Null while it is
    /// not set: a poll is running, a sign-in holds polling, the session has ended or there is no account.
    /// Guarded by _gate.
    private TimeSpan? _nextPollAt;

    /// Goes up whenever the timer is set or stopped. A real timer calls from another thread, so its call can
    /// still come after that. It brings the number the timer was set under, and does nothing when that is an
    /// old one. Guarded by _gate.
    private int _timerNumber;

    /// When the last usage request went out, by <see cref="ISchedulerClock.Uptime"/>. Null before the first.
    /// Guarded by _gate.
    private TimeSpan? _lastRequestAt;

    /// What claude.ai last answered about the prepaid balance of the account being polled. Guarded by _gate.
    private Credits? _balance;

    /// Drives the chained restart: the in-flight poll task whose completion the next poll awaits,
    /// preventing the race where a new poll is silently dropped (Mac <c>restartPolling</c>).
    private Task _currentPoll = Task.CompletedTask;

    /// Bumped by every sign-in suspend. A poll dispatched before the bump is discarded when it
    /// returns, exactly like one superseded by an account switch (KTD3).
    private int _suspendEpoch;

    /// How many sign-ins currently hold polling paused (R22, KTD3). A count, not a flag: a manual
    /// paste and a browser sign-in can overlap, and both write the shared jar, so polling restarts
    /// only when the LAST of them resumes. A resume with nothing held is a no-op, so the count can
    /// never go negative. Guarded by _gate.
    private int _suspendCount;

    /// Completes when the poll currently running finishes. Null when none is. Tracked here rather
    /// than relying on the scheduler's chain, so a suspend waits for the real request whatever
    /// started it.
    private TaskCompletionSource? _inFlightPoll;
    private CancellationTokenSource? _pollCts;

    /// The task that decides whether to re-arm after a timer fire (U3). Held so a test can await the
    /// re-arm decision deterministically; never read in production.
    private Task _rearmAfterFire = Task.CompletedTask;

    /// The active organization id to poll. Set by the account-activation boundary (U5) before
    /// polling starts; a null id means "no active account", and a poll is skipped.
    private string? _organizationId;

    /// Reads the account currently being polled, for its stored plan. Null in tests that do not
    /// wire it, which leaves every reading unconverted. Called ONLY from the methods that set the
    /// organization (<see cref="SetOrganization"/>, <see cref="StartPolling"/>,
    /// <see cref="SwitchAccount"/>), which the app calls on the UI thread. The poll itself never
    /// calls it: the poll runs on a thread-pool thread, and the AccountStore behind this callback
    /// is UI-thread-only, its live account list shared with the flyout and Settings.
    private readonly Func<Account?>? _activeAccount;

    /// The account the current organization belongs to, captured with it under _gate (see
    /// <see cref="SetAccount"/>). Kept as a pair so a poll can never combine one account's plan and
    /// measurement with another account's organization, which an account switch otherwise allows:
    /// the AccountStore changes its active account at once, while <see cref="SwitchAccount"/> runs
    /// later through the dispatcher. Null when nothing is wired or the org has no matching account.
    /// Guarded by _gate.
    private Account? _account;

    /// The request generation that was current when the organization above was set. A poll goes out only
    /// while it still is: the AccountStore changes its account and the cookies in the jar at once, so
    /// until <see cref="SwitchAccount"/> follows, a poll would ask about the old organization with the
    /// new person's cookies. Guarded by _gate.
    private int _accountGeneration;

    /// Stores an account's updated ratio measurement. Null in tests that do not wire it, which
    /// leaves the measurement in memory for that poll only. Invoked from a thread-pool thread.
    private readonly Action<Guid, RatioMeasurement>? _persistMeasurement;

    /// The diagnostics sink for the record each poll leaves. Null means the app-wide logger, resolved
    /// at emit time rather than at construction: the composition root builds the poller before the
    /// logger exists, so capturing it here would pin the inert placeholder.
    private readonly IDiagnosticsLogger? _diagnostics;

    /// <param name="currentGeneration">
    /// Reads the AccountStore's current request-generation token. The integration root wires
    /// <c>() =&gt; accountStore.CurrentGeneration</c>; tests omit it (the guard is then inert).
    /// </param>
    /// <param name="activeAccount">
    /// Reads the account being polled, so a reading can be paired with that account's plan. The
    /// integration root wires <c>() =&gt; accountStore.ActiveAccount</c>; tests omit it, and the
    /// reading then carries no conversion. It is read on the thread that calls
    /// <see cref="SetOrganization"/>, <see cref="StartPolling"/> or <see cref="SwitchAccount"/> (the
    /// UI thread in the app), never from the poll, and is kept only when its organization id
    /// matches the one being polled.
    /// </param>
    /// <param name="persistMeasurement">
    /// Stores an account's updated ratio measurement. The integration root wires
    /// <c>accountStore.UpdateRatioMeasurement</c>. Invoked from a THREAD-POOL thread (the poll's
    /// continuation), and only once the poll is confirmed current: same account generation, no
    /// sign-in since dispatch, not cancelled. A callback that touches UI-thread-only state must
    /// marshal itself (for example with <c>Dispatcher.BeginInvoke</c>); the poller does not rely on
    /// the write having landed when the callback returns, because it carries the new measurement
    /// forward in its own account snapshot.
    /// </param>
    /// <param name="diagnostics">The diagnostics sink; defaults to the app-wide logger.</param>
    public UsageService(IClaudeApi api, INetworkAvailability network, ISchedulerClock clock,
        Func<int>? currentGeneration = null, Func<Account?>? activeAccount = null,
        Action<Guid, RatioMeasurement>? persistMeasurement = null, IDiagnosticsLogger? diagnostics = null)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _network = network ?? throw new ArgumentNullException(nameof(network));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _currentGeneration = currentGeneration;
        _activeAccount = activeAccount;
        _persistMeasurement = persistMeasurement;
        _diagnostics = diagnostics;
        _network.AvailabilityChanged += OnNetworkAvailabilityChanged;
        _network.AddressChanged += OnNetworkAddressChanged;
    }

    // MARK: - Observable state (mirrors the Mac @Published properties)

    /// <summary>
    /// The latest reading: the resolved snapshot paired with the conversion factor that applies to
    /// it. Null when none is usable (no poll yet, or auth failed). Every surface that shows a session
    /// number reads it from here, so they cannot disagree (KTD9).
    /// </summary>
    public UsageReading? LatestReading { get; private set; }

    /// The latest resolved snapshot, or null when none is usable (no poll yet, or auth failed).
    public UsageSnapshot? LatestUsage => LatestReading?.Snapshot;

    /// Timestamp of the last successful fetch, or null if there has never been one.
    public DateTimeOffset? LastSuccessfulFetch { get; private set; }

    /// Consecutive HARD failures. Soft failures (offline/transport) never increment this.
    public int ConsecutiveFailures { get; private set; }

    /// <summary>
    /// Why claude.ai refuses this account's usage, or null when it does not. Another answer replaces it,
    /// and a dropped connection leaves it alone, because it says nothing. An ended session lasts longer:
    /// until a poll works, the user signs in again or another account is opened.
    /// </summary>
    public AuthFailureKind? Refusal { get; private set; }

    /// True once claude.ai has refused the session itself. Polling stops and usage is nulled.
    public bool AuthFailed => Refusal == AuthFailureKind.Session;

    /// <summary>
    /// True from the end of a request that failed, or from the second poll in a row that found no network,
    /// until a poll works or another account is opened. The panel and the icon show a failure by this. The
    /// failure count is about how long to wait, and leaves out the first failure after a start or a wake.
    /// </summary>
    public bool IsFailing { get; private set; }

    /// <summary>
    /// Whether the last failure came without any HTTP answer, or because there was no network. Only then can
    /// the user's own connection be the reason.
    /// </summary>
    public bool NoAnswerCame { get; private set; }

    /// <summary>
    /// True while a usage request is out. Asking again would do nothing until it ends, so Retry Now is off.
    /// </summary>
    public bool IsRequestRunning { get; private set; }

    /// Raised when a state-bearing field changes, so the icon/flyout can re-render. Mirrors the
    /// Mac <c>@Published</c> notifications collapsed into one event.
    public event EventHandler? StateChanged;

    /// Raised when a poll surfaces a 401/403, mirroring the Mac <c>onAuthFailure</c> callback so
    /// the auth layer can offer re-login.
    public event EventHandler? AuthFailureDetected;

    /// Current poll interval in seconds, stepped by the consecutive-failure count. Mirrors the
    /// Mac <c>pollInterval</c> exactly: &lt;3 → 120, &lt;6 → 300, &lt;10 → 600, else 1800. It stops at 300
    /// while nothing answers: a connection can come back at any moment without Windows saying so, and
    /// nobody is spared by asking less often.
    public double PollIntervalSeconds
    {
        get
        {
            if (ConsecutiveFailures < Constants.StaleFailureThreshold) return Constants.BaseInterval;
            if (ConsecutiveFailures < Constants.BackoffThreshold2 || NoAnswerCame) return Constants.BackoffInterval1;
            if (ConsecutiveFailures < Constants.ErrorFailureThreshold) return Constants.BackoffInterval2;
            return Constants.MaxBackoffInterval;
        }
    }

    // MARK: - Polling lifecycle

    /// Prime the active organization without arming the scheduler or running a poll. Used at the
    /// account-activation boundary (U5) when the caller wants to drive the first poll explicitly,
    /// and by tests for deterministic single-poll exercise. <see cref="StartPolling"/> primes and
    /// arms in one call.
    public void SetOrganization(string organizationId)
    {
        var account = _activeAccount?.Invoke();
        lock (_gate) { SetAccount(organizationId, account); }
    }

    /// Begin polling the given organization: prime it, run the first poll immediately (a zero-delay
    /// scheduler fire), and re-arm at the backoff interval thereafter. Mirrors the Mac
    /// <c>startPolling</c> (immediate poll + scheduled next).
    public void StartPolling(string organizationId)
    {
        var account = _activeAccount?.Invoke();
        lock (_gate) { SetAccount(organizationId, account); }
        RestartPolling();
    }

    /// <summary>
    /// Store the organization and the account it belongs to as one pair (A1). The account is read
    /// by the caller on its own thread (the UI thread in the app) and kept only when it really is
    /// that organization's account, so a poll never folds one account's readings into another's
    /// measurement. Two people can be stored in one organization, and the id cannot tell those
    /// apart, so the app must publish the active account before every start or switch of polling.
    /// MUST be called inside the <c>_gate</c> lock.
    /// </summary>
    private void SetAccount(string organizationId, Account? account)
    {
        _organizationId = organizationId;
        _account = account is not null && account.OrganizationId == organizationId ? account : null;
        _accountGeneration = _currentGeneration?.Invoke() ?? 0;
    }

    /// Stop polling: cancel any in-flight poll, NULL the CTS so a stopped state is detectable, and
    /// disarm the scheduler. Does not clear state. Nulling the CTS lets <see cref="ArmNext"/> tell a
    /// genuinely-stopped poller from a live one (RestartPolling mints a fresh CTS), so the chained
    /// re-arm cannot resurrect polling after a 401/403 (U3 zombie-timer fix).
    /// <summary>
    /// Stop polling for the duration of a sign-in, and wait until nothing is in flight (R22, KTD3).
    ///
    /// A sign-in rewrites the shared cookie jar. A poll that is already running reads that jar, so
    /// without this it can answer with credentials that are half-written or belong to a different
    /// account, get a 401 back, and mark a perfectly healthy account expired - with polling stopped
    /// and nothing left to restart it. That is the bug this closes.
    ///
    /// Awaiting the in-flight poll is the part that matters. Cancelling it alone would still leave a
    /// request mid-flight, reading the jar while it is being rewritten. The suspend epoch covers the
    /// other half: a response that arrives after this returns is discarded exactly like one from a
    /// superseded account switch.
    ///
    /// Suspends nest: every call must be paired with one <see cref="ResumePolling"/>, and polling
    /// stays paused until the last pair closes, so an overlapping manual paste and browser sign-in
    /// cannot resume polling while the other is still writing the jar.
    /// </summary>
    public async Task SuspendPollingAsync()
    {
        Task chained;
        Task? inFlight;
        lock (_gate)
        {
            _suspendEpoch++;
            _suspendCount++;
            _pollCts?.Cancel();
            ClearTimer();
            chained = _currentPoll;
            inFlight = _inFlightPoll?.Task;
        }

        try
        {
            await chained.ConfigureAwait(false);
            if (inFlight is not null)
            {
                await inFlight.ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // A poll that failed on its way out is still finished, which is all this waits for.
        }
    }

    /// True while a sign-in holds polling paused.
    public bool IsSuspended
    {
        get { lock (_gate) { return _suspendCount > 0; } }
    }

    /// <summary>
    /// Resume polling after a sign-in. Fires on every exit of a sign-in route, including failures
    /// and cancellation: a missed resume leaves polling dead until the app restarts, which is worse
    /// than the race it guards against.
    ///
    /// A no-op when nothing is suspended (an unbalanced extra resume is clamped rather than driving
    /// the count negative), while another sign-in still holds its own suspend, and when there is no
    /// account to poll.
    /// </summary>
    public void ResumePolling()
    {
        lock (_gate)
        {
            if (_suspendCount == 0)
            {
                return;
            }
            _suspendCount--;
            if (_suspendCount > 0)
            {
                return; // another sign-in is still writing the jar; the last resume restarts
            }
            if (_disposed || _organizationId is null)
            {
                return;
            }
        }

        RestartPolling();
    }

    public void StopPolling()
    {
        lock (_gate)
        {
            _pollCts?.Cancel();
            _pollCts = null;
            ClearTimer();
        }
    }

    /// <summary>
    /// Stop polling because no account is left (the last one was removed), and forget everything
    /// about the account that was being polled (A2). <see cref="StopPolling"/> alone keeps the org
    /// id and the last reading, which is right for shutdown and an auth failure but wrong here: the
    /// tray tooltip would keep showing the removed account's numbers, and a resume, a reconnect or
    /// a sign-in's resume would restart polling the deleted organization. With the org cleared all
    /// three stay idle until <see cref="StartPolling"/> or <see cref="SwitchAccount"/> names a new
    /// one. A sign-in suspend in progress is left alone; its resume still pairs off, and then finds
    /// nothing to poll. Raises <see cref="StateChanged"/> when anything visible was cleared.
    /// </summary>
    public void ClearAccount()
    {
        StopPolling();

        bool changed;
        lock (_gate)
        {
            changed = LatestReading is not null || LastSuccessfulFetch is not null
                      || ConsecutiveFailures != 0 || IsFailing;
            _organizationId = null;
            _account = null;
            LatestReading = null;
            _balance = null;
            LastSuccessfulFetch = null;
            ConsecutiveFailures = 0;
            Refusal = null;
            IsFailing = false;
            _skippedPolls = 0;
            _firstPollAfterResume = true;
        }
        if (changed) RaiseStateChanged();
    }

    /// Switch to a different account: clear all prior state and restart polling for the new org.
    /// Mirrors the Mac <c>switchAccount</c>. The cookie jar priming and request-generation token
    /// bump happen in the AccountStore (U5) at the activation boundary, before this is called.
    /// Opening the account that is already open does not make its ended session work again, so that
    /// one refusal stays while the poll asks once more.
    public void SwitchAccount(string organizationId)
    {
        var account = _activeAccount?.Invoke();
        bool changed;
        lock (_gate)
        {
            var before = _account;
            SetAccount(organizationId, account);
            changed = LatestReading is not null || LastSuccessfulFetch is not null
                      || ConsecutiveFailures != 0 || IsFailing;
            LatestReading = null;
            _balance = null;
            LastSuccessfulFetch = null;
            ConsecutiveFailures = 0;
            if (!AuthFailed || !IsSameSession(before, _account))
            {
                Refusal = null;
                IsFailing = false;
            }
            _skippedPolls = 0;
            _firstPollAfterResume = true;
        }
        if (changed) RaiseStateChanged();
        RestartPolling();
    }

    /// Whether this is one entry that nobody has signed in to in between. A paste can bring the same
    /// session key with the cookies that were missing, so those count too.
    private static bool IsSameSession(Account? before, Account? now) =>
        before is not null && now is not null
        && before.Id == now.Id
        && before.SessionKey == now.SessionKey
        && before.AllCookieHeader == now.AllCookieHeader;

    /// <summary>
    /// Cancel any in-flight poll, bump the cancellation generation, and arm an immediate first
    /// fire. Mirrors the Mac <c>restartPolling</c>: the cancellation token bump is the request
    /// generation - a late response from the prior generation is discarded and cannot mutate state
    /// (the account-switch correctness model). The poll itself runs only through the scheduler
    /// (<see cref="OnTimerFired"/>), so there is no inline background poll racing an explicit one.
    /// </summary>
    /// <param name="sinceLastRequest">How long after the last request this one may go out at the earliest.</param>
    private void RestartPolling(TimeSpan sinceLastRequest = default)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _pollCts?.Cancel();
            _pollCts = new CancellationTokenSource();
            ClearTimer();
        }
        // Immediate first poll = a zero-delay scheduler fire (real timer fires near-instantly; the
        // test scheduler stores the callback for deterministic, explicit firing).
        ArmFirst(sinceLastRequest);
    }

    private async Task ChainAsync(Task previous, CancellationToken token)
    {
        try { await previous.ConfigureAwait(false); }
        catch { /* a prior poll's failure must not block the next; it is already classified */ }
        if (token.IsCancellationRequested) return;
        await PollUsageAsync(token).ConfigureAwait(false);
    }

    private void ArmFirst(TimeSpan sinceLastRequest)
    {
        lock (_gate)
        {
            if (_disposed) return;
            SetTimer(WaitAfterLastRequest(sinceLastRequest));
        }
    }

    /// What is left until this much time has passed since the last request. MUST be called inside the _gate
    /// lock.
    private TimeSpan WaitAfterLastRequest(TimeSpan least)
    {
        var left = _lastRequestAt + least - _clock.Uptime;
        return left > TimeSpan.Zero ? left.Value : TimeSpan.Zero;
    }

    /// Set the one timer, in place of whatever it was set for. MUST be called inside the _gate lock, like
    /// <see cref="ClearTimer"/>.
    private void SetTimer(TimeSpan delay)
    {
        var number = ++_timerNumber;
        _nextPollAt = _clock.Uptime + delay;
        _clock.Arm(delay, () => OnTimerFired(number));
    }

    private void ClearTimer()
    {
        _timerNumber++;
        _nextPollAt = null;
        _clock.Disarm();
    }

    /// Arm the scheduler to fire the next poll after <see cref="PollIntervalSeconds"/>. The
    /// callback chains a fresh poll onto the running one, then re-arms - the Mac
    /// <c>scheduleNextPoll</c> recursion. Guards against re-arming a stopped poller: a 401/403 sets
    /// <see cref="AuthFailed"/> and <see cref="StopPolling"/> nulls the CTS, so this is a no-op after
    /// an auth failure (U3) - "stops polling" stays true instead of leaking a no-op timer cycle.
    ///
    /// Only the polling that <paramref name="fired"/> may set the next poll. A restart in the meantime has
    /// set its own immediate one, and this would put it off by a whole interval.
    private void ArmNext(CancellationToken fired)
    {
        lock (_gate)
        {
            if (_disposed || AuthFailed) return;
            if (fired.IsCancellationRequested || _pollCts is null || _pollCts.Token != fired) return;
            SetTimer(TimeSpan.FromSeconds(PollIntervalSeconds));
        }
    }

    private void OnTimerFired(int number)
    {
        Task previous;
        CancellationToken token;
        lock (_gate)
        {
            if (_disposed || number != _timerNumber) return;
            _nextPollAt = null;
            previous = _currentPoll;
            token = _pollCts?.Token ?? CancellationToken.None;
            _currentPoll = ChainAsync(previous, token);
        }
        // Re-arm after the chained poll completes, matching the Mac sequencing. Awaiting the
        // previous task before the next poll prevents the dropped-poll race the Mac documents. The
        // re-arm is skipped when THIS generation's token was cancelled mid-poll (a 401/403 stop, an
        // account switch, or shutdown) - otherwise the continuation would resurrect a stopped poller.
        // ArmNext checks that inside the lock, so nothing can change in between.
        _rearmAfterFire = _currentPoll.ContinueWith(_ => ArmNext(token), TaskScheduler.Default);
    }

    /// <summary>
    /// Test-only: the re-arm decision task from the most recent timer fire. Awaiting it lets a test
    /// assert deterministically whether polling re-armed after a 401/403 stop. Never used in
    /// production (the scheduler drives the loop without this).
    /// </summary>
    internal Task WaitForRearmAfterFireAsync()
    {
        lock (_gate) { return _rearmAfterFire; }
    }

    // MARK: - The poll

    /// <summary>
    /// One poll. Public for testing the cadence/parse/failure-classification without timers; the
    /// scheduler drives it in production. Honors the <c>_isPolling</c> re-entrancy guard.
    /// </summary>
    public async Task PollUsageAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_isPolling) return;
            _isPolling = true;
            _inFlightPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        try
        {
            string? org;
            Account? account;
            Credits? balance;
            int dispatchGeneration;
            int dispatchSuspendEpoch;
            lock (_gate)
            {
                // Read the org and its account together, once, here, so the ratio applied below
                // belongs to the same account that produced this response even if the user switches
                // accounts while the request is in flight. Both come from this service's own pair
                // (A1), never from the AccountStore: this runs on a thread-pool thread.
                org = _organizationId;
                account = _account;
                balance = _balance;
                // Stamp this poll with the generation current at dispatch; every state write below
                // re-reads the live generation under the lock and discards if it has advanced (U2).
                dispatchGeneration = _currentGeneration?.Invoke() ?? 0;
                dispatchSuspendEpoch = _suspendEpoch;
                if (_suspendCount > 0)
                {
                    return; // a sign-in is rewriting the jar; this poll must not read it
                }
                if (dispatchGeneration != _accountGeneration)
                {
                    return; // the account has changed, and the switch that is on its way polls the new one
                }
            }
            if (org is null) return; // no active account; mirror the Mac "Poll skipped" guard

            // Connectivity gate: offline polls are DEFERRED, not failed. They do not advance
            // backoff and never set authFailed. HttpClient has no waitsForConnectivity, so this
            // is the explicit Windows analog. An offline deferral does NOT consume the
            // first-post-resume tolerance below - that tolerance is for the first poll that
            // actually issues a request, so a "woke up offline" sequence still gets one
            // penalty-free attempt once the network is back.
            if (!_network.IsAvailable)
            {
                RecordSkippedPoll(account, dispatchGeneration, dispatchSuspendEpoch, cancellationToken);
                return;
            }

            // Past the gate: a request is about to be issued. Consume the first-post-resume flag
            // here so exactly one real attempt after resume/autostart is penalty-free.
            bool tolerateNoNetwork;
            bool retryIsOffered;
            lock (_gate)
            {
                tolerateNoNetwork = _firstPollAfterResume;
                _firstPollAfterResume = false;
                _skippedPolls = 0;
                _lastRequestAt = _clock.Uptime;
                IsRequestRunning = true;
                retryIsOffered = IsFailing;
            }
            if (retryIsOffered) RaiseStateChanged();

            UsageApiResponse response;
            try
            {
                response = await _api.GetUsageAsync(org, cancellationToken).ConfigureAwait(false);
            }
            catch (ClaudeAuthException ex)
            {
                if (cancellationToken.IsCancellationRequested) return;

                // Only an ended session is a genuine auth failure: stop polling and offer a sign-in, even
                // on the first poll. Every other refusal can end without one. A dropped VPN comes back,
                // and after a Cloudflare block the shared jar absorbs a fresh __cf_bm via Set-Cookie. So
                // those back off like a network failure, with the same grace for the first poll after
                // resume/autostart. The generation guard inside both methods discards a refusal from a
                // superseded generation so it can never flag the now-active account.
                var reason = await ReasonForAsync(ex, account, cancellationToken).ConfigureAwait(false);
                if (reason == AuthFailureKind.Session)
                {
                    MarkAuthFailed(account, ex.StatusCode, dispatchGeneration, dispatchSuspendEpoch, cancellationToken);
                }
                else
                {
                    RecordFailure(account, reason, ex.StatusCode, error: null, counted: !tolerateNoNetwork,
                        dispatchGeneration, dispatchSuspendEpoch, cancellationToken);
                }
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return; // superseded by a switch/restart; discard silently (never touch state)
            }
            catch (Exception ex)
            {
                // The adapter reported the network up, but the request still threw (a 5xx, a connection
                // reset/timeout). This is a HARD failure that advances backoff - UNLESS this is the first
                // poll after resume/autostart, which tolerates a flaky-just-woke network without penalty.
                // Never sets authFailed (only the refusal arm does). An offline poll never reaches here:
                // it is gated out above before any request is issued.
                if (cancellationToken.IsCancellationRequested) return;
                RecordFailure(account, reason: null, (int?)(ex as HttpRequestException)?.StatusCode, ex,
                    counted: !tolerateNoNetwork, dispatchGeneration, dispatchSuspendEpoch, cancellationToken);
                return;
            }

            if (cancellationToken.IsCancellationRequested) return;

            UsageSnapshot snapshot;
            try
            {
                // The last balance stands in until there is a new one below.
                snapshot = UsageSnapshotResolver.Resolve(response, balance);
            }
            catch (Exception ex)
            {
                // A decode/resolution failure on a real 2xx body is a HARD failure (the server
                // answered but the shape was unusable): advance backoff like the Mac catch arm.
                if (cancellationToken.IsCancellationRequested) return;
                RecordFailure(account, reason: null, status: 200, ex, counted: true,
                    dispatchGeneration, dispatchSuspendEpoch, cancellationToken);
                return;
            }

            if (cancellationToken.IsCancellationRequested) return;

            // Success: publish, reset failure count and authFailed. Mirror the Mac success arm.
            // The generation re-check is INSIDE the lock so it is atomic with the write: a poll
            // superseded by an account switch never lands its snapshot on the new account (U2).
            // Fold this reading into what the account has measured about its own conversion. A
            // percentage the response did not actually carry has its reset time dropped first, so a
            // fabricated "nothing used yet" can never look like a real interval.
            var measurement = RatioMeasurement.Updated(
                account?.RatioMeasurement,
                snapshot.SessionRemaining,
                snapshot.SessionPercentWasRead ? snapshot.SessionResetDate : null,
                snapshot.WeeklyRemaining,
                snapshot.WeeklyPercentWasRead ? snapshot.WeeklyResetDate : null);

            var measurementChanged = account is not null && measurement != account.RatioMeasurement;

            var appliedRatio = PlanRatio.Resolve(measured: measurement.Ratio, tier: account?.RateLimitTier);
            var reading = new UsageReading(snapshot, appliedRatio);

            lock (_gate)
            {
                if (cancellationToken.IsCancellationRequested
                    || IsSupersededGeneration(dispatchGeneration)
                    || IsSupersededBySignIn(dispatchSuspendEpoch))
                {
                    return;
                }
                LatestReading = reading;
                LastSuccessfulFetch = _clock.Now;
                ConsecutiveFailures = 0;
                Refusal = null;
                IsFailing = false;
                IsRequestRunning = false;

                // Carry the new measurement forward in this service's own snapshot, so the next poll
                // folds onto it without reading the store back. Only when the pair is still the one
                // this poll started with: a switch that landed since then brought its own account.
                if (measurementChanged && ReferenceEquals(_account, account))
                {
                    _account = account! with { RatioMeasurement = measurement };
                }
            }

            // Persist only now that the poll is confirmed current (A1): same generation, no sign-in
            // since dispatch, not cancelled. Persisting earlier let a superseded poll fold the old
            // organization's readings into the stored measurement. Outside the lock, because the
            // callback is the app's code and this lock must never wait on it. Keyed by the
            // account's own id, so even a switch landing in between writes this account's
            // measurement onto this account.
            if (measurementChanged)
            {
                _persistMeasurement?.Invoke(account!.Id, measurement);
            }

            // Record what this plan reports, so plans nobody here can see can still be validated
            // (R7). Emitted from the poll rather than from sign-in, because the poll is the only
            // thing guaranteed to run while a reporter has logging on, and after the ratio is
            // applied so the sample carries the number the dial actually used. Nothing is built at
            // all when logging is off.
            if (account is not null)
            {
                (_diagnostics ?? DiagnosticsLogger.Shared).EmitMilestone(
                    PlanSampleKind,
                    () => PlanSamplePayload(account, reading, measurement));
            }

            RaiseStateChanged(); // snapshot itself changed; always notify

            // Credits is a separate, optional endpoint: it never fails the poll, and a slow answer does
            // not hold back the reading above. IClaudeApi.GetCreditsAsync answers null for every failure,
            // which says nothing about the balance and so leaves the last one on screen.
            Credits? newBalance;
            try
            {
                newBalance = await _api.GetCreditsAsync(org, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                return; // cancelled, or belt-and-suspenders: never let credits sink the poll
            }
            if (newBalance is null) return;

            var credits = UsageSnapshotResolver.Resolve(response, newBalance).Credits;
            lock (_gate)
            {
                if (cancellationToken.IsCancellationRequested
                    || IsSupersededGeneration(dispatchGeneration)
                    || IsSupersededBySignIn(dispatchSuspendEpoch))
                {
                    return;
                }
                _balance = newBalance;
                if (credits == snapshot.Credits) return;
                LatestReading = reading with { Snapshot = snapshot with { Credits = credits } };
            }
            RaiseStateChanged();
        }
        finally
        {
            TaskCompletionSource? finished;
            bool retryIsOfferedAgain;
            lock (_gate)
            {
                _isPolling = false;
                finished = _inFlightPoll;
                _inFlightPoll = null;
                // Still set only when the request was dropped before anything came of it.
                retryIsOfferedAgain = IsRequestRunning && IsFailing;
                IsRequestRunning = false;
            }
            finished?.TrySetResult();
            if (retryIsOfferedAgain) RaiseStateChanged();
        }
    }

    /// <summary>The diagnostics milestone kind for a poll that failed.</summary>
    public const string PollFailedKind = "poll-failed";

    /// <summary>
    /// Write down why a poll failed, so that somebody whose usage never shows has something to export.
    /// Like the plan sample it names nobody, and it holds no URL and no exception message.
    /// </summary>
    /// <param name="reason">Why claude.ai refused, or null when it did not.</param>
    /// <param name="status">The HTTP status, or null when no answer came.</param>
    /// <param name="error">What went wrong besides that, or null after a refusal.</param>
    /// <param name="failures">The count the next wait goes by.</param>
    private void LogFailedPoll(Account? account, AuthFailureKind? reason, int? status, string? error, int failures) =>
        (_diagnostics ?? DiagnosticsLogger.Shared).EmitMilestone(PollFailedKind, () => new Dictionary<string, object?>
        {
            ["account"] = account is null ? null : SecretRedactor.Sha256Prefix(account.Id.ToString()),
            ["reason"] = reason?.ToString(),
            ["status"] = status,
            ["error"] = error,
            ["consecutive_failures"] = failures,
        });

    /// <summary>The diagnostics milestone kind for one poll's plan reading.</summary>
    public const string PlanSampleKind = "plan-sample";

    /// <summary>
    /// What one poll's plan reading looks like in the diagnostics file (R7).
    ///
    /// Three plans publish a capacity anyone can divide out; the rest do not, and a reporter on one
    /// of those is the whole reason this record exists. It carries the tier, which limits Claude
    /// reported, both remainders, both reset times, the running totals, and both ratios - the measured
    /// one and the one the dial actually used - so a reading can be checked without anyone having that
    /// account.
    ///
    /// What it deliberately does not carry: the organization name, the organization id, and the
    /// email. Organization names are commonly shaped like "someone@gmail.com's Organization", so not
    /// emitting one at all is the guarantee; the redactor is only the net behind it. The account is
    /// identified by a one-way tag instead, which is enough to tell one account's readings from
    /// another's inside one export and useless outside it.
    ///
    /// Every absent value is written as an explicit null rather than left out, because a reader has
    /// to be able to tell "no value yet" from "this build does not emit that field".
    /// </summary>
    internal static IDictionary<string, object?> PlanSamplePayload(
        Account account, UsageReading reading, RatioMeasurement measurement) => new Dictionary<string, object?>
        {
            ["account"] = SecretRedactor.Sha256Prefix(account.Id.ToString()),
            ["rate_limit_tier"] = account.RateLimitTier,
            ["capabilities"] = account.Capabilities,
            ["billing_type"] = account.BillingType,
            ["session_limit_present"] = reading.Snapshot.HasSessionLimit,
            ["plan_limits_present"] = reading.Snapshot.HasPlanLimits,
            ["session_remaining"] = reading.Snapshot.SessionRemaining,
            ["session_resets_at"] = InternetDateTime(reading.Snapshot.SessionResetDate),
            ["weekly_remaining"] = reading.Snapshot.WeeklyRemaining,
            ["weekly_resets_at"] = InternetDateTime(reading.Snapshot.WeeklyResetDate),
            ["session_points_consumed"] = measurement.SessionPointsConsumed,
            ["weekly_points_consumed"] = measurement.WeeklyPointsConsumed,
            ["measured_ratio"] = measurement.Ratio,
            ["applied_ratio"] = reading.PlanRatio,
        };

    /// <summary>
    /// ISO-8601 in UTC with no fractional seconds, matching the Mac's reset-time format exactly so a
    /// reader can compare an export from either platform. Note this is a different shape from the
    /// logger's own timestamp, which does carry fractional seconds.
    /// </summary>
    private static string? InternetDateTime(DateTimeOffset? value) =>
        value?.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Why a usage request was refused. claude.ai answers an ended session and an API organization with the
    /// same 403, so for that one what the organization can do decides.
    /// </summary>
    private async Task<AuthFailureKind> ReasonForAsync(
        ClaudeAuthException refusal, Account? account, CancellationToken cancellationToken)
    {
        if (refusal is not { StatusCode: 403, Kind: AuthFailureKind.Session })
        {
            return refusal.Kind;
        }

        var capabilities = await CapabilitiesOfAsync(account, cancellationToken).ConfigureAwait(false);
        return RefusedAnswer.ReasonFor(refusal.StatusCode, capabilities: capabilities) ?? refusal.Kind;
    }

    /// <summary>
    /// What the polled organization can do. A sign-in stores it. An entry from an earlier version has none,
    /// so the organizations are listed once and the answer is kept with the account being polled. Null when
    /// that did not say.
    /// </summary>
    private async Task<IReadOnlyList<string>?> CapabilitiesOfAsync(Account? account, CancellationToken cancellationToken)
    {
        if (account is null || account.Capabilities is not null)
        {
            return account?.Capabilities;
        }

        try
        {
            // No User-Agent to give: the transport already sends this account's own.
            var organizations = await _api.GetOrganizationsAsync(
                account.SessionKey, LaunchOwnerCheck.CookiesToAskWith(account), userAgent: null, cancellationToken)
                .ConfigureAwait(false);
            var capabilities = organizations.FirstOrDefault(o => o.Uuid == account.OrganizationId)?.Capabilities;
            lock (_gate)
            {
                // Only while this is still the account being polled, as for a measurement.
                if (capabilities is not null && ReferenceEquals(_account, account))
                {
                    _account = account with { Capabilities = capabilities };
                }
            }
            return capabilities;
        }
        catch (Exception)
        {
            return null; // the caller's own guard discards the poll when this was a cancellation
        }
    }

    private void MarkAuthFailed(Account? account, int status,
        int dispatchGeneration, int dispatchSuspendEpoch, CancellationToken cancellationToken)
    {
        int failures;
        lock (_gate)
        {
            // Discard a 401/403 from a superseded poll: it must never flag the now-active account,
            // and a 401 caused by a sign-in rewriting the jar mid-poll must never flag anything.
            if (cancellationToken.IsCancellationRequested
                || IsSupersededGeneration(dispatchGeneration)
                || IsSupersededBySignIn(dispatchSuspendEpoch))
            {
                return;
            }
            failures = ++ConsecutiveFailures;
            Refusal = AuthFailureKind.Session;
            IsFailing = true;
            IsRequestRunning = false;
            LatestReading = null;

            // In the same lock: an account opened right after it would otherwise have its polling stopped.
            StopPolling();
        }
        LogFailedPoll(account, AuthFailureKind.Session, status, error: null, failures);
        RaiseStateChanged();
        AuthFailureDetected?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Record a poll that failed for any reason but an ended session. Always published, because the panel
    /// and the icon show a failure that is not counted too.
    /// </summary>
    /// <param name="reason">Why claude.ai refused, or null when it did not refuse.</param>
    /// <param name="status">The HTTP status, or null when no answer arrived at all. Without one nothing is
    /// known about the last refusal, so it stays.</param>
    /// <param name="error">What was thrown when claude.ai did not refuse.</param>
    /// <param name="counted">Whether this makes the next wait longer.</param>
    private void RecordFailure(Account? account, AuthFailureKind? reason, int? status, Exception? error, bool counted,
        int dispatchGeneration, int dispatchSuspendEpoch, CancellationToken cancellationToken)
    {
        int failures;
        lock (_gate)
        {
            if (cancellationToken.IsCancellationRequested
                || IsSupersededGeneration(dispatchGeneration)
                || IsSupersededBySignIn(dispatchSuspendEpoch))
            {
                return;
            }
            if (counted) ConsecutiveFailures++;
            failures = ConsecutiveFailures;
            IsFailing = true;
            NoAnswerCame = status is null;
            IsRequestRunning = false;

            // A region or Cloudflare block comes before anybody looks at the session, and a server error
            // says nothing about it either, so an ended session stays ended.
            if (status is not null && !AuthFailed) Refusal = reason;

            // The person may have left that organization, so its last numbers are not theirs to see.
            if (Refusal == AuthFailureKind.OrganizationNotVisible) LatestReading = null;
        }
        LogFailedPoll(account, reason, status, error is null ? null : DiagnosticsLogger.NameOf(error), failures);
        RaiseStateChanged();
    }

    /// <summary>
    /// Record a poll that was skipped because there is no network. The second in a row is a failure. The
    /// first is not, because right after Windows starts the adapter is often a few seconds late. Neither
    /// makes the next wait longer.
    /// </summary>
    private void RecordSkippedPoll(Account? account,
        int dispatchGeneration, int dispatchSuspendEpoch, CancellationToken cancellationToken)
    {
        int failures;
        bool wasShown;
        lock (_gate)
        {
            if (cancellationToken.IsCancellationRequested
                || IsSupersededGeneration(dispatchGeneration)
                || IsSupersededBySignIn(dispatchSuspendEpoch)
                || ++_skippedPolls < 2)
            {
                return;
            }
            failures = ConsecutiveFailures;
            wasShown = IsFailing && NoAnswerCame;
            IsFailing = true;
            NoAnswerCame = true;
        }
        LogFailedPoll(account, reason: null, status: null, error: "NoNetwork", failures);
        if (!wasShown) RaiseStateChanged();
    }

    /// <summary>
    /// True when the poll's dispatch-time generation is no longer the active one (an account switch
    /// or re-auth landed). MUST be called inside the <c>_gate</c> lock so the check is atomic with
    /// the state write it guards. Inert (always false) when no generation source was injected.
    /// </summary>
    private bool IsSupersededGeneration(int dispatchGeneration)
        => _currentGeneration is not null && _currentGeneration() != dispatchGeneration;

    /// <summary>
    /// True when a sign-in began after this poll was dispatched. Treated exactly like a superseded
    /// generation: the response belongs to credentials that are no longer the ones in the jar, so it
    /// must not land - least of all a 401 that would mark a healthy account expired (R22).
    /// MUST be called inside the <c>_gate</c> lock.
    /// </summary>
    private bool IsSupersededBySignIn(int dispatchSuspendEpoch)
        => _suspendCount > 0 || _suspendEpoch != dispatchSuspendEpoch;

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    // MARK: - Resume / connectivity

    /// Call on <c>SystemEvents.PowerModeChanged</c> Resume (wired by the app shell). Mirrors the
    /// Mac <c>handleWake</c>: skip when there is no active account or auth has failed; otherwise
    /// re-poll. The first poll after resume tolerates no-network without penalty.
    public void HandleResume()
    {
        lock (_gate)
        {
            if (_organizationId is null || AuthFailed) return;
            _firstPollAfterResume = true;
        }
        RestartPolling();
    }

    /// <summary>
    /// The panel was opened, so the user is looking now. After a failure the next poll can be half an hour
    /// away, and goes out at once instead, but not right behind the last request.
    /// </summary>
    public void RetryIfFailing() => BringNextPollForward(TimeSpan.Zero, sinceLastRequest: TimeSpan.FromSeconds(15));

    /// <summary>The user pressed Retry Now.</summary>
    public void RetryNow() => BringNextPollForward(TimeSpan.Zero, sinceLastRequest: TimeSpan.Zero);

    /// An adapter got or lost an address. That is all there is to see of a VPN that connects over a Wi-Fi
    /// that stayed up: Windows calls the network available the whole time. These come in bursts, so a few
    /// seconds are left for them to settle.
    private void OnNetworkAddressChanged(object? sender, EventArgs e)
        => BringNextPollForward(TimeSpan.FromSeconds(5), sinceLastRequest: TimeSpan.FromSeconds(60));

    /// <summary>
    /// Move the next poll forward when the last one failed. The timer is only ever set for an earlier time,
    /// so a burst of calls sends one request, and a stream of them can neither put it off nor send many.
    /// Polling is not restarted for this: that also answers a wake, where the next failure is not counted,
    /// and the waits would never grow for a user who keeps opening the panel.
    /// </summary>
    private void BringNextPollForward(TimeSpan delay, TimeSpan sinceLastRequest)
    {
        // Asked before the lock is taken: a poll starts its request inside it, and that can take seconds
        // where Windows first looks for a proxy. The panel has to open meanwhile.
        if (IsRequestRunning || !IsFailing) return;

        // Without a network nothing would be sent, and each try would write the same line to the log again.
        if (!_network.IsAvailable) return;

        lock (_gate)
        {
            if (!IsFailing || _nextPollAt is not { } planned) return;

            var wait = WaitAfterLastRequest(sinceLastRequest);
            if (wait < delay) wait = delay;
            if (_clock.Uptime + wait < planned) SetTimer(wait);
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, EventArgs e)
    {
        // Coming back online: re-poll immediately rather than waiting out a long backoff window
        // accrued from (now-resolved) hard failures. Skip when idle or auth-failed. A connection that keeps
        // dropping must not send a request each time it is back, so not right behind the last one.
        bool available = _network.IsAvailable;
        lock (_gate)
        {
            if (!available || _organizationId is null || AuthFailed) return;
        }
        RestartPolling(sinceLastRequest: TimeSpan.FromSeconds(15));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _pollCts?.Cancel();
            ClearTimer();
        }
        _network.AvailabilityChanged -= OnNetworkAvailabilityChanged;
        _network.AddressChanged -= OnNetworkAddressChanged;
    }
}

// MARK: - Connectivity abstraction

/// <summary>
/// Connectivity probe for the poll gate. The production implementation wraps
/// <see cref="NetworkInterface.GetIsNetworkAvailable"/> and the two <c>NetworkChange</c> events;
/// tests provide a fake so the offline-deferral path is exercised without a real adapter.
/// </summary>
public interface INetworkAvailability
{
    bool IsAvailable { get; }
    event EventHandler? AvailabilityChanged;

    /// An adapter got or lost an address, whether or not that changed <see cref="IsAvailable"/>.
    event EventHandler? AddressChanged;
}

/// <summary>
/// Default <see cref="INetworkAvailability"/> over the .NET network stack. WPF/desktop only; not
/// referenced by tests, which use a fake.
/// </summary>
public sealed class SystemNetworkAvailability : INetworkAvailability, IDisposable
{
    public SystemNetworkAvailability()
    {
        NetworkChange.NetworkAvailabilityChanged += OnChanged;
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
    }

    public bool IsAvailable => NetworkInterface.GetIsNetworkAvailable();

    public event EventHandler? AvailabilityChanged;

    public event EventHandler? AddressChanged;

    private void OnChanged(object? sender, NetworkAvailabilityEventArgs e)
        => AvailabilityChanged?.Invoke(this, EventArgs.Empty);

    private void OnAddressChanged(object? sender, EventArgs e) => AddressChanged?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        NetworkChange.NetworkAvailabilityChanged -= OnChanged;
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
    }
}

// MARK: - Scheduler abstraction

/// <summary>
/// The clock + one-shot timer the poll loop arms. Mirrors the Mac single non-repeating
/// <c>Timer.scheduledTimer</c> that re-arms itself. The production implementation uses a
/// <see cref="System.Threading.Timer"/>; tests use a manual fake that fires on demand, so the
/// backoff cadence is asserted without wall-clock waits.
/// </summary>
public interface ISchedulerClock
{
    /// What the PC's clock says. It jumps when Windows or the user sets it.
    DateTimeOffset Now { get; }

    /// How long the PC has been on. Waits go by this, because it only ever moves on.
    TimeSpan Uptime { get; }

    /// Arm a single fire after <paramref name="delay"/>. Replaces any prior pending fire.
    void Arm(TimeSpan delay, Action onFire);

    /// Cancel any pending fire.
    void Disarm();
}

/// <summary>
/// Default <see cref="ISchedulerClock"/> over the system clock and a re-armable timer. WPF/desktop
/// only; tests use a manual fake.
/// </summary>
public sealed class SystemSchedulerClock : ISchedulerClock, IDisposable
{
    private readonly object _lock = new();
    private System.Threading.Timer? _timer;

    public DateTimeOffset Now => DateTimeOffset.UtcNow;

    public TimeSpan Uptime => TimeSpan.FromMilliseconds(Environment.TickCount64);

    public void Arm(TimeSpan delay, Action onFire)
    {
        lock (_lock)
        {
            _timer?.Dispose();
            _timer = new System.Threading.Timer(_ => onFire(), null, delay, Timeout.InfiniteTimeSpan);
        }
    }

    public void Disarm()
    {
        lock (_lock)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    public void Dispose() => Disarm();
}

// MARK: - Tolerant resets_at parsing (KTD2, mirrors the Mac ResetDate enum)

/// <summary>
/// Tolerant <c>resets_at</c> parsing shared by every limit/tier. Mirrors the Mac <c>ResetDate</c>
/// (Services/UsageService.swift, issue #23, KTD2).
///
/// <c>resets_at</c> arrives in shapes a single date strategy cannot all cover: ISO8601 with or
/// without fractional seconds, AND a UNIX epoch as a JSON number or a numeric string. A value that
/// is present but unmappable yields null ("reset times unavailable"), never a throw. Absent or
/// explicit null is normal - a tier/limit may simply have no reset window.
/// </summary>
public static class ResetDateParser
{
    private const double EpochMilliCutoff = 1e11;       // values >= this are milliseconds
    private const double EpochLowerBoundSeconds = 978_307_200;   // ~2001-01-01
    private const double EpochUpperBoundSeconds = 4_102_444_800; // ~2100-01-01

    /// Parse a <see cref="JsonElement"/> that may be a number (epoch s/ms), a numeric string,
    /// an ISO8601 string, or null/absent. Returns null for absent/null/unparseable.
    public static DateTimeOffset? Parse(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return null;

            case JsonValueKind.Number:
                return element.TryGetDouble(out var epoch) ? FromEpoch(epoch) : null;

            case JsonValueKind.String:
                return ParseString(element.GetString());

            default:
                return null;
        }
    }

    /// Parse a raw string value: epoch-as-string, or ISO8601 with/without fractional seconds.
    public static DateTimeOffset? ParseString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var epoch))
        {
            return FromEpoch(epoch);
        }

        // Round-trip / ISO8601 covers both fractional and plain forms in one parse on .NET.
        if (DateTimeOffset.TryParse(
                trimmed,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            return parsed;
        }

        return null;
    }

    /// <summary>
    /// Parse a UNIX epoch, returning null for non-finite or implausibly out-of-range values so a
    /// malformed numeric <c>resets_at</c> degrades to "unavailable" rather than a date that traps
    /// the downstream countdown conversion. Values at or above 1e11 are milliseconds; the result
    /// is bounded to roughly years 2001-2100. Verbatim bounds from the Mac <c>dateFromEpoch</c>.
    /// </summary>
    public static DateTimeOffset? FromEpoch(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return null;
        var seconds = value >= EpochMilliCutoff ? value / 1000 : value;
        if (seconds <= EpochLowerBoundSeconds || seconds >= EpochUpperBoundSeconds) return null;
        return DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000));
    }
}

// MARK: - Tolerant /usage decode (mirrors the Mac UsageResponse lenient init(from:))

/// <summary>
/// Decodes raw <c>/usage</c> JSON bytes into a <see cref="UsageApiResponse"/>, tolerating both the
/// legacy per-tier shape and the newer <c>limits[]</c>/<c>spend</c> shape, and handling the
/// polymorphic <c>resets_at</c> field via <see cref="ResetDateParser"/>. Every field is optional;
/// a missing or malformed field yields null rather than throwing the whole decode (KTD1). U3's
/// transport delegates its <c>/usage</c> decode here so the tolerant logic and its tests live in
/// one place (U4).
/// </summary>
public static class UsageResponseParser
{
    public static UsageApiResponse Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Parse(doc.RootElement);
    }

    public static UsageApiResponse Parse(ReadOnlySpan<byte> utf8Json)
    {
        var reader = new Utf8JsonReader(utf8Json);
        using var doc = JsonDocument.ParseValue(ref reader);
        return Parse(doc.RootElement);
    }

    public static UsageApiResponse Parse(JsonElement root)
    {
        // Not a usage answer at all. Read as an empty one, it would say that the account has no limits.
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("The usage answer is not an object.");

        return new UsageApiResponse
        {
            FiveHour = ParseTier(root, "five_hour"),
            SevenDay = ParseTier(root, "seven_day"),
            SevenDayOpus = ParseTier(root, "seven_day_opus"),
            SevenDaySonnet = ParseTier(root, "seven_day_sonnet"),
            ExtraUsage = ParseExtraUsage(root, "extra_usage"),
            Limits = ParseLimits(root),
            Spend = ParseSpend(root, "spend"),
        };
    }

    private static UsageTier? ParseTier(JsonElement root, string key)
    {
        if (!TryGetObject(root, key, out var el)) return null;
        return new UsageTier
        {
            Utilization = GetDouble(el, "utilization"),
            ResetsAt = el.TryGetProperty("resets_at", out var r) ? ResetDateParser.Parse(r) : null,
        };
    }

    private static ExtraUsageTier? ParseExtraUsage(JsonElement root, string key)
    {
        if (!TryGetObject(root, key, out var el)) return null;
        return new ExtraUsageTier
        {
            IsEnabled = GetBool(el, "is_enabled"),
            MonthlyLimit = GetDouble(el, "monthly_limit"),
            UsedCredits = GetDouble(el, "used_credits"),
            Utilization = GetDouble(el, "utilization"),
        };
    }

    private static IReadOnlyList<UsageLimit>? ParseLimits(JsonElement root)
    {
        if (!root.TryGetProperty("limits", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new List<UsageLimit>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            list.Add(new UsageLimit
            {
                Kind = GetString(el, "kind"),
                Group = GetString(el, "group"),
                Percent = GetDouble(el, "percent"),
                Severity = GetString(el, "severity"),
                ResetsAt = el.TryGetProperty("resets_at", out var r) ? ResetDateParser.Parse(r) : null,
                Scope = ParseScope(el, "scope"),
                IsActive = GetBool(el, "is_active"),
            });
        }
        return list;
    }

    private static LimitScope? ParseScope(JsonElement parent, string key)
    {
        if (!TryGetObject(parent, key, out var el)) return null;
        return new LimitScope
        {
            Model = ParseModelScope(el, "model"),
            Surface = GetString(el, "surface"),
        };
    }

    private static ModelScope? ParseModelScope(JsonElement parent, string key)
    {
        if (!TryGetObject(parent, key, out var el)) return null;
        return new ModelScope
        {
            Id = GetString(el, "id"),
            DisplayName = GetString(el, "display_name"),
        };
    }

    private static SpendInfo? ParseSpend(JsonElement root, string key)
    {
        if (!TryGetObject(root, key, out var el)) return null;
        return new SpendInfo
        {
            Used = ParseMoney(el, "used"),
            Limit = ParseMoney(el, "limit"),
            Percent = GetDouble(el, "percent"),
            Severity = GetString(el, "severity"),
            Enabled = GetBool(el, "enabled"),
            DisabledReason = GetString(el, "disabled_reason"),
        };
    }

    private static Money? ParseMoney(JsonElement parent, string key)
    {
        if (!TryGetObject(parent, key, out var el)) return null;
        return new Money
        {
            AmountMinor = GetDouble(el, "amount_minor"),
            Currency = GetString(el, "currency"),
            Exponent = GetInt(el, "exponent"),
        };
    }

    // --- lenient field readers: a wrong kind or absent field yields null, never a throw ---

    private static bool TryGetObject(JsonElement parent, string key, out JsonElement value)
    {
        if (parent.TryGetProperty(key, out value) && value.ValueKind == JsonValueKind.Object)
        {
            return true;
        }
        value = default;
        return false;
    }

    private static string? GetString(JsonElement parent, string key)
        => parent.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static double? GetDouble(JsonElement parent, string key)
    {
        if (!parent.TryGetProperty(key, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d)) return d;
        if (el.ValueKind == JsonValueKind.String
            && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
        {
            return s;
        }
        return null;
    }

    private static int? GetInt(JsonElement parent, string key)
    {
        if (!parent.TryGetProperty(key, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var i)) return i;
        if (el.ValueKind == JsonValueKind.String
            && int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s))
        {
            return s;
        }
        return null;
    }

    private static bool? GetBool(JsonElement parent, string key)
    {
        if (!parent.TryGetProperty(key, out var el)) return null;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }
}

// MARK: - Snapshot resolution (mirrors the Mac UsageData.init(from:))

/// <summary>
/// Maps a decoded <see cref="UsageApiResponse"/> plus an optional <see cref="Credits"/> into the
/// shared <see cref="UsageSnapshot"/>. Mirrors the Mac <c>UsageData.init(from:prepaidCredits:)</c>
/// exactly: prefer the newer <c>limits[]</c>/<c>spend</c> shape, fall back to the legacy per-tier
/// fields; remaining = clamp(100 - utilization/percent); per-model bars come from
/// <c>weekly_scoped</c> limits (or legacy <c>seven_day_*</c>), gated on non-null so an absent model
/// hides its bar rather than faking 100% (KTD3).
/// </summary>
public static class UsageSnapshotResolver
{
    public static UsageSnapshot Resolve(UsageApiResponse response, Credits? credits)
    {
        var limits = response.Limits;

        // Session / weekly: prefer limits[] (newer shape), else legacy per-field tiers.
        double sessionRemaining;
        DateTimeOffset? sessionResetDate;
        var sessionLimit = FirstWithPercent(limits, "session");
        var sessionWasRead = sessionLimit is not null || response.FiveHour?.Utilization is not null;
        if (sessionLimit is not null)
        {
            sessionRemaining = Clamp(100 - sessionLimit.Percent!.Value);
            sessionResetDate = sessionLimit.ResetsAt;
        }
        else
        {
            sessionRemaining = Clamp(100 - (response.FiveHour?.Utilization ?? 0));
            sessionResetDate = response.FiveHour?.ResetsAt;
        }

        double weeklyRemaining;
        DateTimeOffset? weeklyResetDate;
        var weeklyLimit = FirstWithPercent(limits, "weekly_all");
        var weeklyWasRead = weeklyLimit is not null || response.SevenDay?.Utilization is not null;
        if (weeklyLimit is not null)
        {
            weeklyRemaining = Clamp(100 - weeklyLimit.Percent!.Value);
            weeklyResetDate = weeklyLimit.ResetsAt;
        }
        else
        {
            weeklyRemaining = Clamp(100 - (response.SevenDay?.Utilization ?? 0));
            weeklyResetDate = response.SevenDay?.ResetsAt;
        }

        // Per-model: from weekly_scoped when limits[] present, else legacy seven_day_* gated on
        // non-null so an absent model hides its bar rather than faking 100% (KTD3).
        IReadOnlyList<ModelUsage> modelUsages;
        if (limits is not null)
        {
            modelUsages = limits
                .Where(l => l.Kind == "weekly_scoped")
                .Select(l => (limit: l, name: l.Scope?.Model?.DisplayName, percent: l.Percent))
                .Where(t => t.name is not null && t.percent is not null)
                .Select(t => new ModelUsage
                {
                    DisplayName = t.name!,
                    RemainingPercent = Clamp(100 - t.percent!.Value),
                    ResetDate = t.limit.ResetsAt,
                    ModelId = t.limit.Scope?.Model?.Id,
                })
                .ToList();
        }
        else
        {
            modelUsages = LegacyModelUsages(response);
        }

        return new UsageSnapshot
        {
            SessionRemaining = sessionRemaining,
            SessionResetDate = sessionResetDate,
            WeeklyRemaining = weeklyRemaining,
            WeeklyResetDate = weeklyResetDate,
            ModelUsages = modelUsages,
            Credits = DeriveCredits(response.Spend, credits),
            SessionPercentWasRead = sessionWasRead,
            WeeklyPercentWasRead = weeklyWasRead,
            HasSessionLimit = response.FiveHour is not null
                || limits?.Any(l => l.Kind == "session") == true // even without a percentage
                || !weeklyWasRead, // a half-read answer must not change the layout
            HasPlanLimits = response.FiveHour is not null || response.SevenDay is not null || limits is { Count: > 0 },
        };
    }

    private static UsageLimit? FirstWithPercent(IReadOnlyList<UsageLimit>? limits, string kind)
        => limits?.FirstOrDefault(l => l.Kind == kind && l.Percent is not null);

    private static List<ModelUsage> LegacyModelUsages(UsageApiResponse response)
    {
        var models = new List<ModelUsage>();
        if (response.SevenDayOpus is { Utilization: { } opusUtil } opus)
        {
            models.Add(new ModelUsage
            {
                DisplayName = "Opus",
                RemainingPercent = Clamp(100 - opusUtil),
                ResetDate = opus.ResetsAt,
                ModelId = null,
            });
        }
        if (response.SevenDaySonnet is { Utilization: { } sonnetUtil } sonnet)
        {
            models.Add(new ModelUsage
            {
                DisplayName = "Sonnet",
                RemainingPercent = Clamp(100 - sonnetUtil),
                ResetDate = sonnet.ResetsAt,
                ModelId = null,
            });
        }
        return models;
    }

    /// Derive the unified credits display model. Mirrors the Mac
    /// <c>UsageCreditsData.derive(spend:prepaidCredits:)</c> (KTD4/KTD5/KTD7). Returns null when
    /// neither a spend object nor a positive prepaid balance exists.
    private static UsageCredits? DeriveCredits(SpendInfo? spend, Credits? prepaidCredits)
    {
        double? balanceMajor = null;
        string balanceCurrency = "USD";
        if (prepaidCredits?.Amount is { } cents && cents > 0)
        {
            balanceMajor = cents / 100.0; // minor units -> major; Mac divides by 100 (KTD6)
            balanceCurrency = prepaidCredits.Currency ?? "USD";
        }

        UsageCredits? withState = null;
        if (spend is not null)
        {
            if (spend.Enabled == true)
            {
                var currency = spend.Used?.Currency ?? "USD";
                var spent = spend.Used?.ToMajor() ?? 0;       // minor -> major once (KTD4)
                var limit = spend.Limit?.ToMajor();
                withState = new UsageCredits
                {
                    StateKind = CreditsStateKind.Enabled,
                    Spent = spent,
                    SpendLimit = limit,
                    SpendPercent = spend.Percent ?? 0,         // uncapped (KTD7)
                    SpendCurrency = currency,
                    StateResetDate = null,                     // captured shape carries none (A3)
                };
            }
            else
            {
                withState = new UsageCredits
                {
                    StateKind = CreditsStateKind.Disabled,
                    DisabledReason = spend.DisabledReason ?? "disabled",
                    StateResetDate = null,
                };
            }
        }

        // Nothing to show: no spend state and no positive balance.
        if (withState is null && balanceMajor is null) return null;

        var result = withState ?? new UsageCredits { StateKind = CreditsStateKind.None };
        return result with { BalanceMajor = balanceMajor, BalanceCurrency = balanceCurrency };
    }

    private static double Clamp(double value) => Math.Max(0, Math.Min(100, value));
}
