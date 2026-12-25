using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using ClaudeBatteryWin.Icons;
using ClaudeBatteryWin.Models;
using ClaudeBatteryWin.Services;

namespace ClaudeBatteryWin.ViewModels;

/// <summary>
/// The popover content states, in the selection order of the Mac
/// <c>UsagePopoverView.body</c> (Views/UsagePopoverView.swift). The view-model resolves one of
/// these from its inputs every time a source changes; the XAML shows the matching panel. The
/// FlyoutStateTests assert this resolution (a state-machine table test), never the rendered pixels.
///
/// Order is load-bearing, mirroring the Mac if/else cascade:
/// <list type="number">
///   <item><see cref="SigningIn"/> -- login state is signing-in.</item>
///   <item><see cref="LoginError"/> -- login state is an error (carries <see cref="FlyoutViewModel.LoginErrorMessage"/>).</item>
///   <item><see cref="Unauthenticated"/> -- no active account.</item>
///   <item><see cref="ReauthRequired"/> -- no active account AND a saved account's security data
///   (DPAPI blob) could not be read (profile copy / SID change); distinct from a plain signed-out
///   user so the flyout can say WHY (U6/R4). A Windows-only addition with no Mac analog.</item>
///   <item><see cref="Authenticated"/> -- a usable usage snapshot exists.</item>
///   <item><see cref="Failed"/> -- polling failed and there is no snapshot: the
///   <see cref="FailureCard"/> on its own. The Mac has a branch for each reason here.</item>
///   <item><see cref="Loading"/> -- a poll is in flight, no prior snapshot.</item>
/// </list>
/// </summary>
public enum FlyoutContentState
{
    SigningIn,
    LoginError,
    Unauthenticated,
    ReauthRequired,
    Authenticated,
    Failed,
    Loading
}

/// <summary>
/// Why there is no fresh usage, and what the user can do about it. It stands above the numbers while the
/// last ones are kept, and alone when there are none.
/// </summary>
/// <param name="Icon">One character that Segoe Fluent Icons and Segoe MDL2 Assets both have. The card is
/// drawn with these fonts only, and any other character comes out as an empty box.</param>
/// <param name="CanRetry">Whether asking again now can help.</param>
/// <param name="CanSignIn">Whether signing in again can help.</param>
public sealed record FailureCard(string Icon, string Title, string Message, bool CanRetry, bool CanSignIn)
{
    /// <summary>
    /// False while a request is out already. Pressing the button again would then do nothing, and look as
    /// if the app had not noticed.
    /// </summary>
    public bool IsRetryEnabled { get; init; } = true;

    /// <summary>
    /// The card for what the last poll came to, or null when there is nothing the user can do: an ordinary
    /// failure passes by itself, so while there are numbers they are enough.
    /// </summary>
    /// <param name="refusal">Why claude.ai refuses, or null when it does not.</param>
    /// <param name="hasReading">Whether there are numbers to show.</param>
    /// <param name="noAnswerCame">Whether the user's own connection can be the reason.</param>
    public static FailureCard? For(AuthFailureKind? refusal, bool hasReading, bool noAnswerCame) => refusal switch
    {
        AuthFailureKind.RegionUnavailable => new(
            "\uF384", // NetworkOffline
            "Claude isn't available in your region",
            "Check your VPN. Retrying automatically.",
            CanRetry: true, CanSignIn: false),
        AuthFailureKind.CloudflareBlock => new(
            "\uE7BA", // Warning
            "Claude is blocking this connection",
            "This can happen on a VPN or shared network.",
            CanRetry: true, CanSignIn: true),
        AuthFailureKind.NoPlanUsage => new(
            "\uE8D7", // Permissions, a key
            "This organization has no plan usage",
            "It is an API organization. Sign in with your Pro or Max account, or remove this one in Settings.",
            CanRetry: false, CanSignIn: true),
        AuthFailureKind.OrganizationNotVisible => new(
            "\uE8D7", // Permissions, a key
            "This sign-in can no longer see this organization",
            "Sign in again if you still belong to it, or remove this account in Settings.",
            CanRetry: false, CanSignIn: true),
        AuthFailureKind.Session => new(
            "\uE8D7", // Permissions, a key
            "Session expired",
            "Please sign in again to continue.",
            CanRetry: false, CanSignIn: true),
        _ => hasReading ? null : new(
            "\uE7BA", // Warning
            "Unable to reach Claude",
            noAnswerCame
                ? "Check your connection. Retrying automatically."
                : "Claude did not answer as expected. Retrying automatically.",
            CanRetry: true, CanSignIn: false),
    };
}

/// <summary>
/// The remaining-percent color bucket, ported from the Mac <c>batteryColor(remainingPercent:)</c>
/// thresholds: clamp 0-100, then <c>&lt;20</c> red, <c>&lt;45</c> orange, else green. Returned as a
/// bucket (not a WPF brush) so the gauge/bar/model color choice is unit-testable without pumping
/// the UI; the XAML maps each bucket to a <c>DynamicResource</c> brush at the binding boundary.
/// The tray no longer shares these cutoffs: it has one base tint and a red floor at twenty percent
/// (<see cref="Icons.TrayPalette"/>, KD9), because at sixteen pixels a three-colour scale is a
/// coloured dot rather than a reading. The two surfaces are meant to differ between 20 and 45.
/// </summary>
public enum UsageColor
{
    Red,
    Orange,
    Green,

    /// <summary>Secondary grey. The pace word uses it when there is no pace to grade.</summary>
    Muted
}

/// <summary>
/// The spend color bucket, ported verbatim from the Mac <c>spendColor(for:)</c> (the credits row):
/// <c>&gt;=80</c> red, <c>&gt;=50</c> orange, else cyan. Distinct from <see cref="UsageColor"/>
/// because spend carries the opposite semantics (high = closer to the limit = red), so a near-limit
/// credits bar reads red rather than the remaining-scale green.
/// </summary>
public enum SpendColor
{
    Cyan,
    Orange,
    Red
}

/// <summary>
/// One dial's display data (R26, R27, R51, R52).
///
/// Two rings: how much quota is left on the outside, how much of the window is left on the inside.
/// The gap between them is the pace, which is what the word underneath names. Under that, a run-out
/// estimate when there is one worth showing, and the reset countdown, which is always there.
/// </summary>
public sealed record GaugeCard
{
    public required string Title { get; init; }

    /// <summary>Quota remaining, which is what the outer ring draws and the centre label prints.</summary>
    public required double RemainingPercent { get; init; }

    /// <summary>Colour of the outer ring: the pace, with a red floor under twenty percent.</summary>
    public required UsageColor Color { get; init; }

    /// <summary>Five for the session dial, seven for the weekly one. Four and six notches are drawn:
    /// the ends of the arc are not notches.</summary>
    public required int TickCount { get; init; }

    /// <summary>How much of the window is left. Null hides the inner ring, because there is no
    /// honest way to draw an unknown one.</summary>
    public double? TimeRemainingPercent { get; init; }

    public bool HasTimeRing => TimeRemainingPercent is not null;

    /// <summary>"&lt;n&gt;%" beside the small clock in the middle. Empty when there is no time ring.</summary>
    public string TimeRemainingLabel =>
        TimeRemainingPercent is { } value ? $"{(int)Math.Round(value)}%" : string.Empty;

    /// <summary>How usage is running against the clock.</summary>
    public required PaceStatus Pace { get; init; }

    /// <summary>The pace word. Empty hides the line.</summary>
    public string PaceCaption { get; init; } = string.Empty;

    public bool HasPaceCaption => PaceCaption.Length > 0;

    /// <summary>Colour of the pace word, which shares the ring's red floor so the two agree.</summary>
    public UsageColor PaceCaptionColor { get; init; } = UsageColor.Muted;

    /// <summary>"Out in ~2h 15m", or empty when there is nothing sound to project.</summary>
    public string RunOutLine { get; init; } = string.Empty;

    public bool HasRunOutLine => RunOutLine.Length > 0;

    /// <summary>"Resets in 2h 14m", or "Reset time unavailable".</summary>
    public string Countdown { get; init; } = string.Empty;

    /// <summary>
    /// True when this dial is showing a value capped by the weekly quota rather than its own window.
    /// </summary>
    public bool IsWeeklyLimited { get; init; }

    /// <summary>True when the card has the whole row, which puts its lines beside the dial.</summary>
    public bool IsWide { get; init; }

    /// <summary>
    /// The whole dial as one spoken sentence (R37). A screen reader announces each dial once instead
    /// of reading four disconnected fragments, which is why the lines themselves are hidden from it.
    /// </summary>
    public string AccessibilityLabel { get; init; } = string.Empty;

    /// "<n>%" centre label for the outer ring.
    public string PercentLabel => $"{(int)Math.Round(RemainingPercent)}%";
}

/// <summary>
/// One "All Models" bar row. Mirrors the Mac <c>ModelBar</c> + <c>modelBars(for:)</c>: the first
/// row is the synthetic "All Models" bar from the real weekly aggregate (never fabricated, KTD6),
/// followed by the per-model bars in API order. <see cref="Id"/> keeps two scoped limits that share
/// a display name (and any model literally named "All Models") as distinct keys.
/// </summary>
public sealed record ModelBarRow
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required double RemainingPercent { get; init; }
    public required UsageColor Color { get; init; }

    public string PercentLabel => $"{(int)Math.Round(RemainingPercent)}%";

    /// Windows names a row of a list by this for a screen reader.
    public override string ToString() => $"{Name} {PercentLabel}";
}

/// <summary>
/// The Credits row display data, mirroring the Mac <c>usageCreditsSection</c> (KTD5/KTD7). The bar
/// fill carries SPEND semantics (colored by <see cref="SpendColor"/>) and is present only in the
/// enabled state; the status segment flexes/truncates while the balance is right-pinned and never
/// truncates. Detail lines (monthly limit, resets) follow only in the enabled state.
/// </summary>
public sealed record CreditsRow
{
    /// True when a credits/spend line should render at all (the snapshot carried a credits model).
    public bool HasCredits { get; init; }

    public CreditsStateKind StateKind { get; init; } = CreditsStateKind.None;

    /// Bar fill percent (spend), clamped 0-100; null leaves an empty track. Enabled state only.
    public double? BarPercent { get; init; }
    public SpendColor? BarColor { get; init; }

    /// The flexing status text ("$12.00 spent · 60% used" enabled, or the disabled reason).
    public string StatusText { get; init; } = string.Empty;
    public SpendColor StatusColor { get; init; } = SpendColor.Cyan;

    /// The right-pinned prepaid balance, already currency-formatted; null hides the balance segment.
    public string? BalanceText { get; init; }

    // Enabled-state detail lines (the Mac shows these below the combined row).
    public string? MonthlySpendLimitText { get; init; }
    public string ResetsText { get; init; } = string.Empty;
    public bool HasMonthlySpendLimit => MonthlySpendLimitText is not null;

    /// <summary>True when there is a reset date to show. Independent of whether a cap is set: credits
    /// reset on the same day either way (R33).</summary>
    public bool HasResetsText => ResetsText.Length > 0;

    public static readonly CreditsRow None = new() { HasCredits = false };
}

/// <summary>
/// One row in the account list. Mirrors the Mac <c>AccountListSection.accountRow</c>: a display
/// name, the active dot, and the underlying id so a click can switch.
/// </summary>
public sealed record AccountRow
{
    public required Guid Id { get; init; }
    public required string DisplayName { get; init; }
    public required bool IsActive { get; init; }

    /// <summary>True while this row is being renamed, which swaps its label for an edit field (R36).</summary>
    public bool IsEditing { get; init; }

    public bool IsNotEditing => !IsEditing;

    /// Windows names a row of a list by this for a screen reader.
    public override string ToString() => DisplayName;
}

/// <summary>
/// Observable view-model for the flyout popover (U10). It is the single state machine the borderless
/// <c>FlyoutWindow</c> binds against: it observes <see cref="UsageService"/>, <see cref="AccountStore"/>,
/// the login state, and <see cref="UpdateService"/>, and exposes a resolved <see cref="State"/> plus
/// the per-section display models the XAML renders. Mirrors the Mac <c>UsagePopoverView</c> content
/// states, color scales, gauge/bar geometry, and countdown/reset formats.
///
/// <para>
/// <b>Why a view-model and not bindings straight off the services.</b> The Mac view derived its
/// branch inline in <c>body</c>. On Windows the same derivation lives here so it is unit-testable
/// (FlyoutStateTests drives the inputs and asserts <see cref="State"/> and the section models) and
/// so the XAML stays declarative. The view-model never owns transport, polling, or auth logic; it
/// reads the already-resolved <see cref="UsageSnapshot"/> and account state and shapes them for
/// display.
/// </para>
///
/// <para>
/// <b>signing-in dismissal suppression.</b> <see cref="SuppressDismissOnDeactivate"/> is true while
/// the login state is signing-in / capturing / org-discovery, so the flyout window does not close
/// itself when focus moves to the login window (the Mac kept the popover open behind the login
/// sheet). The window code-behind reads this on Deactivated.
/// </para>
///
/// <para>
/// <b>Threading.</b> Constructed and mutated on the UI thread, like the Mac <c>@MainActor</c> view.
/// The service callbacks (<see cref="UsageService.StateChanged"/>, <see cref="AccountStore.ActiveAccountChanged"/>)
/// may arrive on a background thread; the integration layer marshals <see cref="Refresh"/> onto the
/// dispatcher. The pure resolution functions are static and side-effect-free so the tests need no
/// dispatcher.
/// </para>
/// </summary>
public sealed class FlyoutViewModel : INotifyPropertyChanged
{
    /// Session window length: 5h, consistent with the 5-tick session gauge. Verbatim Mac value.
    public const double SessionWindowSeconds = 5 * 3600;

    /// Weekly window length: 7 days. Verbatim Mac value.
    public const double WeeklyWindowSeconds = 7 * 24 * 3600;

    /// <summary>Quota notches on the Session dial. Shared with the Mac through
    /// <c>parity-constants.json</c>.</summary>
    public const int SessionTickCount = 5;

    /// <inheritdoc cref="SessionTickCount"/>
    public const int WeeklyTickCount = 7;

    private readonly Func<DateTimeOffset> _now;

    // When true, input setters skip their per-setter Refresh so a batch of inputs (App's
    // SyncViewModelFromServices sets ~10 at once) collapses to ONE Refresh on EndUpdate, instead of
    // N full PropertyChanged(null) re-evaluations (U16/#26).
    private bool _refreshSuspended;

    // The current inputs, set by the integration layer through the setters / Refresh. Defaults
    // describe a freshly launched, signed-out, never-polled app.
    private LoginState _loginState = LoginState.Idle;
    private bool _isAuthenticated;
    private bool _securityDataUnreadable;
    private UsageReading? _latestReading;
    private string _signInConfirmation = string.Empty;
    private AuthFailureKind? _refusal;
    private bool _isFailing;
    private bool _noAnswerCame;
    private bool _isRequestRunning;
    private DateTimeOffset? _lastSuccessfulFetch;
    private IReadOnlyList<Account> _accounts = Array.Empty<Account>();
    private Guid? _activeAccountId;
    private bool _canAddAccount = true;
    private string? _availableUpdateVersion;

    public FlyoutViewModel(Func<DateTimeOffset>? now = null)
    {
        _now = now ?? (() => DateTimeOffset.UtcNow);
        SwitchAccountCommand = new RelayCommand(p =>
        {
            if (p is Guid id)
            {
                // The account that is open already. A switch would take its numbers away and drop a request
                // that is out, so its row asks again when something failed and does nothing otherwise. Only
                // an ended session is opened again: its polling has stopped, so there is nothing to retry.
                if (id == _activeAccountId && _refusal != AuthFailureKind.Session)
                {
                    if (_isFailing)
                    {
                        RetryRequested?.Invoke();
                    }
                    return;
                }

                // A switch from the panel is the user moving on from the sign-in the confirmation
                // described. Cleared here, not in the ActiveAccountId setter: the sign-in's own switch
                // reaches that setter on a later dispatcher turn than the confirmation, and would wipe
                // it before it was ever read.
                SignInConfirmation = string.Empty;
                SwitchAccountRequested?.Invoke(id);
            }
        });

        BeginRenameCommand = new RelayCommand(p =>
        {
            if (p is Guid id)
            {
                BeginRename(id);
            }
        });

        RetryCommand = new RelayCommand(_ => RetryRequested?.Invoke());
        SignInCommand = new RelayCommand(_ => SignInRequested?.Invoke());
    }

    // MARK: - The failure card's buttons

    /// <summary>Raised by Retry Now, and by a click on the open account's row while it is failing. The panel
    /// owns neither the poller nor the sign-in.</summary>
    public event Action? RetryRequested;

    /// <summary>Raised by Sign In Again.</summary>
    public event Action? SignInRequested;

    public ICommand RetryCommand { get; }

    public ICommand SignInCommand { get; }

    // MARK: - Renaming from the panel (R36)

    private Guid? _editingAccountId;

    // The typed text lives here, not in the row's TextBox: the rows are rebuilt on every poll and on
    // the minute tick, and a row whose contents change gets a fresh TextBox. Keeping the text on the
    // view-model means a rebuild can never throw away what the user has typed (R36).
    private string _renameText = string.Empty;

    // What the edit field started with, so closing the panel can tell a real change from an
    // untouched field (committing an untouched email would pin it as a nickname).
    private string _renameOriginal = string.Empty;

    /// <summary>
    /// Raised when a rename is committed from the panel. The integration layer calls
    /// <c>AccountStore.UpdateNickname</c>; the panel never owns the store.
    /// </summary>
    public event Action<Guid, string>? RenameAccountRequested;

    /// <summary>The command the rename affordance on a row binds to; its parameter is the row id.</summary>
    public ICommand BeginRenameCommand { get; }

    /// <summary>The account whose row is in edit mode, or null when none is.</summary>
    public Guid? EditingAccountId => _editingAccountId;

    /// <summary>
    /// The in-progress name in the edit field. The row's TextBox binds two-way to this, so the text
    /// survives the row being rebuilt underneath it. Setting it does not re-resolve the panel.
    /// </summary>
    public string RenameText
    {
        get => _renameText;
        set
        {
            var text = value ?? string.Empty;
            if (_renameText != text)
            {
                _renameText = text;
                RaiseChanged();
            }
        }
    }

    /// <summary>Puts one row into edit mode. Renaming from Settings alone meant leaving the panel to
    /// fix a label the panel is where you read it (R36).</summary>
    public void BeginRename(Guid id)
    {
        _editingAccountId = id;
        // Seed the field the way the Mac editRow does: the nickname, else the email. Not the row's
        // disambiguated label: "me@x.com (Org)" is a display aid, and an Enter on it unchanged would
        // save the organization suffix as a nickname.
        var account = _accounts.FirstOrDefault(a => a.Id == id);
        _renameOriginal = account?.DisplayName ?? string.Empty;
        _renameText = _renameOriginal;
        MaybeRefresh();
    }

    /// <summary>
    /// Applies a rename and leaves edit mode. Ignored unless <paramref name="id"/> is the row being
    /// edited: the field's LostFocus can fire again as its row is torn down after an Enter or a
    /// panel-close commit, and a second commit must not write the field's text a second time.
    /// </summary>
    public void CommitRename(Guid id, string name)
    {
        if (_editingAccountId != id)
        {
            return;
        }

        EndRename();
        RenameAccountRequested?.Invoke(id, name);
        MaybeRefresh();
    }

    /// <summary>Leaves edit mode without changing anything.</summary>
    public void CancelRename()
    {
        EndRename();
        MaybeRefresh();
    }

    private void EndRename()
    {
        _editingAccountId = null;
        _renameText = string.Empty;
        _renameOriginal = string.Empty;
    }

    /// <summary>
    /// What closing the panel does to an open rename. Hiding the window does not move logical focus,
    /// so the field's LostFocus never runs and the typed name would be dropped silently. Settled by
    /// the same rule as clicking away (<see cref="SettleRename"/>).
    /// </summary>
    private void CommitOrCancelRenameOnClose()
    {
        if (_editingAccountId is { } id)
        {
            SettleRename(id);
        }
    }

    /// <summary>
    /// Ends an edit the user left without Enter or Escape: the field lost focus, or the panel closed.
    /// The Mac has no rule for this (its edit row only commits on the checkmark or Enter), so: a
    /// non-empty name that differs from what the field started with is saved, anything else is
    /// abandoned. Either way the row leaves edit mode, so the panel never reopens on a half-finished
    /// edit. An untouched field is abandoned so the seeded email is never saved as a nickname, and an
    /// empty one because clearing a nickname should be a deliberate Enter, not a side effect of
    /// clicking away (review F6). Ignored unless <paramref name="id"/> is the row being edited, for the
    /// same reason as <see cref="CommitRename"/>.
    /// </summary>
    public void SettleRename(Guid id)
    {
        if (_editingAccountId != id)
        {
            return;
        }

        var trimmed = _renameText.Trim();
        if (trimmed.Length > 0 && !string.Equals(trimmed, _renameOriginal.Trim(), StringComparison.Ordinal))
        {
            CommitRename(id, _renameText);
        }
        else
        {
            CancelRename();
        }
    }

    // MARK: - Panel visibility

    private bool _panelVisible;

    // True once the confirmation has actually been on screen: the panel visible and showing the
    // Authenticated state, which is the only one that renders it.
    private bool _signInConfirmationSeen;

    /// <summary>
    /// The window reports every show and hide here. A hide clears a sign-in confirmation that has
    /// been read (the Mac shows it once, as a modal alert the user dismisses, so it must not sit at
    /// the top of the panel until restart) and settles any rename still open.
    /// </summary>
    public void OnPanelVisibilityChanged(bool isVisible)
    {
        _panelVisible = isVisible;
        if (isVisible)
        {
            NoteConfirmationSeen();
            return;
        }

        CommitOrCancelRenameOnClose();

        if (_signInConfirmationSeen)
        {
            SignInConfirmation = string.Empty;
        }
    }

    private void NoteConfirmationSeen()
    {
        if (_panelVisible && State == FlyoutContentState.Authenticated && _signInConfirmation.Length > 0)
        {
            _signInConfirmationSeen = true;
        }
    }

    // MARK: - Account switching (U15)

    /// <summary>
    /// Raised when an account row is to be opened from the flyout, carrying the row's account id. The
    /// integration layer subscribes and calls <c>AccountStore.SwitchTo</c> (the flyout VM never owns
    /// the store). Mirrors the Mac account list switching on tap (issue #15).
    /// </summary>
    public event Action<Guid>? SwitchAccountRequested;

    /// <summary>The command an account row binds to; its parameter is the row's <c>Id</c> (a Guid).</summary>
    public ICommand SwitchAccountCommand { get; }

    /// <summary>
    /// Run a batch of input mutations with per-setter Refresh suspended, then Refresh once. Returns an
    /// IDisposable that resumes and refreshes on Dispose, so a using-block collapses ~10 setters to a
    /// single re-evaluation (U16/#26).
    /// </summary>
    public IDisposable SuspendRefresh()
    {
        _refreshSuspended = true;
        return new RefreshScope(this);
    }

    private void MaybeRefresh()
    {
        if (!_refreshSuspended)
        {
            Refresh();
        }
    }

    private void EndSuspendAndRefresh()
    {
        _refreshSuspended = false;
        Refresh();
    }

    private sealed class RefreshScope : IDisposable
    {
        private readonly FlyoutViewModel _vm;
        private bool _done;

        public RefreshScope(FlyoutViewModel vm) => _vm = vm;

        public void Dispose()
        {
            if (_done)
            {
                return;
            }
            _done = true;
            _vm.EndSuspendAndRefresh();
        }
    }

    // MARK: - Inputs (set by the integration layer; each recomputes the derived state)

    public LoginState LoginState
    {
        get => _loginState;
        set { if (!Equals(_loginState, value)) { _loginState = value; MaybeRefresh(); } }
    }

    public bool IsAuthenticated
    {
        get => _isAuthenticated;
        set { if (_isAuthenticated != value) { _isAuthenticated = value; MaybeRefresh(); } }
    }

    /// <summary>
    /// True when at least one account was dropped at load because its DPAPI blob would not decrypt
    /// (profile copy, SID change). Latched once at startup by the integration layer, since
    /// <c>AccountStore.DroppedAccountIds</c> is cleared on each load. When set and there is no active
    /// account, the flyout shows the distinct <see cref="FlyoutContentState.ReauthRequired"/> surface
    /// instead of the plain <see cref="FlyoutContentState.Unauthenticated"/> one (U6/R4).
    /// </summary>
    public bool SecurityDataUnreadable
    {
        get => _securityDataUnreadable;
        set { if (_securityDataUnreadable != value) { _securityDataUnreadable = value; MaybeRefresh(); } }
    }

    /// <summary>
    /// The latest reading: the poll's numbers plus the conversion that applies to them. The Session
    /// dial reads its display value from here so it cannot disagree with the tray (KTD9).
    /// </summary>
    public UsageReading? LatestReading
    {
        get => _latestReading;
        set { _latestReading = value; MaybeRefresh(); }
    }

    /// <summary>The raw numbers from the latest reading, for the surfaces that need them unconverted.</summary>
    public UsageSnapshot? LatestUsage => _latestReading?.Snapshot;

    /// <inheritdoc cref="UsageService.Refusal"/>
    public AuthFailureKind? Refusal
    {
        get => _refusal;
        set { if (_refusal != value) { _refusal = value; MaybeRefresh(); } }
    }

    /// <inheritdoc cref="UsageService.IsFailing"/>
    public bool IsFailing
    {
        get => _isFailing;
        set { if (_isFailing != value) { _isFailing = value; MaybeRefresh(); } }
    }

    /// <inheritdoc cref="UsageService.NoAnswerCame"/>
    public bool NoAnswerCame
    {
        get => _noAnswerCame;
        set { if (_noAnswerCame != value) { _noAnswerCame = value; MaybeRefresh(); } }
    }

    /// <inheritdoc cref="UsageService.IsRequestRunning"/>
    public bool IsRequestRunning
    {
        get => _isRequestRunning;
        set { if (_isRequestRunning != value) { _isRequestRunning = value; MaybeRefresh(); } }
    }

    public DateTimeOffset? LastSuccessfulFetch
    {
        get => _lastSuccessfulFetch;
        set
        {
            _lastSuccessfulFetch = value;
            if (!_refreshSuspended)
            {
                RaiseChanged(nameof(LastUpdatedText));
                RaiseChanged(nameof(FooterText));
            }
        }
    }

    public IReadOnlyList<Account> Accounts
    {
        get => _accounts;
        set { _accounts = value ?? Array.Empty<Account>(); MaybeRefresh(); }
    }

    public Guid? ActiveAccountId
    {
        get => _activeAccountId;
        set { _activeAccountId = value; MaybeRefresh(); }
    }

    public bool CanAddAccount
    {
        get => _canAddAccount;
        set { if (_canAddAccount != value) { _canAddAccount = value; MaybeRefresh(); } }
    }

    /// The available update version (from <see cref="UpdateService.AvailableUpdate"/>), or null when
    /// up to date / not checked. Non-null swaps the version row into the "vX available" link.
    public string? AvailableUpdateVersion
    {
        get => _availableUpdateVersion;
        set { if (_availableUpdateVersion != value) { _availableUpdateVersion = value; MaybeRefresh(); } }
    }

    // MARK: - Resolved state

    /// The resolved content state, recomputed on every input change. The window swaps panels off it.
    public FlyoutContentState State { get; private set; } = FlyoutContentState.Unauthenticated;

    /// The login-error message, non-empty only in <see cref="FlyoutContentState.LoginError"/>.
    public string LoginErrorMessage { get; private set; } = string.Empty;

    /// <summary>
    /// What the last sign-in repaired, when it repaired more than the account it signed in to (R16).
    /// Empty the rest of the time, which hides the line. It stays until the panel is hidden after
    /// showing it, or until an account is switched from the panel (see
    /// <see cref="OnPanelVisibilityChanged"/>).
    /// </summary>
    public string SignInConfirmation
    {
        get => _signInConfirmation;
        set
        {
            var text = value ?? string.Empty;
            if (_signInConfirmation != text)
            {
                _signInConfirmation = text;
                // A new message has not been read yet, even if an older one had been.
                _signInConfirmationSeen = false;
                MaybeRefresh();
            }
        }
    }

    public bool HasSignInConfirmation => _signInConfirmation.Length > 0;

    /// <summary>
    /// True while a login is in progress (signing-in / capturing / org-discovery), so the window
    /// suppresses its Deactivated dismissal -- otherwise the signing-in spinner is lost the moment
    /// focus moves to the login window. Mirrors the Mac flag set before opening the login window and
    /// cleared on capture/cancel.
    /// </summary>
    public bool SuppressDismissOnDeactivate => _loginState.IsLoginInProgress;

    /// <summary>What went wrong with the last poll. Null hides the card.</summary>
    public FailureCard? FailureCard { get; private set; }

    /// <summary>The card also has to be hidden when it is null: WPF draws a template for empty content too.</summary>
    public bool HasFailureCard => FailureCard is not null;

    // MARK: - Authenticated-section models (null/empty outside the authenticated state)

    /// A card is null when Claude did not report its limit.
    public GaugeCard? SessionCard { get; private set; }
    public GaugeCard? WeeklyCard { get; private set; }

    // Which of the three layouts of the dials shows. The window hides the others through these, because
    // WPF draws a card for a null one too.
    public bool ShowBothDials => SessionCard is not null;
    public bool ShowWeeklyOnly => SessionCard is null && WeeklyCard is not null;
    public bool ShowNoPlanLimits => State == FlyoutContentState.Authenticated && WeeklyCard is null;

    /// <summary>What the panel says in place of the dials when Claude reported no limits at all.</summary>
    public const string NoPlanLimitsText = "Claude is not reporting usage limits for this account.";

    public CreditsRow Credits { get; private set; } = CreditsRow.None;

    /// True when there are per-model bars, which is what decides whether the Models card appears at
    /// all. The separate Resets card is gone: each dial carries its own countdown now (R52).
    public bool HasModelBars { get; private set; }

    public ObservableCollection<ModelBarRow> ModelBars { get; } = new();

    // MARK: - The accounts and the footer (in every signed-in state)

    /// True when the multi-account list section shows (more than one account). Mac parity.
    public bool ShowAccountList { get; private set; }

    /// True when the "Add Account" row shows under the list (more than one account, slot free).
    public bool ShowAddAccountRow { get; private set; }

    /// True when the subtle "Add another account" link shows (exactly one account, slot free).
    public bool ShowAddAccountLink { get; private set; }

    /// True when the last line shows: how old the numbers are, the version, and the way to Settings.
    public bool ShowFooter { get; private set; }

    public ObservableCollection<AccountRow> AccountRows { get; } = new();

    // MARK: - Version / update row

    /// True when an update is available -- the version row becomes a download link rather than the
    /// "last updated" text. Mirrors the Mac update-row branch.
    public bool HasUpdate => _availableUpdateVersion is not null;

    /// "v1.51 available - Download" link text. Empty when no update. Mac parity (the link copy).
    public string UpdateLinkText =>
        _availableUpdateVersion is { } v ? $"v{v} available - Download" : string.Empty;

    /// <summary>
    /// The footer line: how fresh the reading is, then the running version (R54). The other way round it
    /// read as news about an app update (#48). The version is read from the one place the whole app reads
    /// it, so the panel, the tray menu and the About row can never disagree.
    /// </summary>
    public string FooterText
    {
        get
        {
            var version = Services.AppVersionInfo.Version;
            return version == "unknown" ? LastUpdatedText : $"{LastUpdatedText} \u00b7 v{version}";
        }
    }

    /// "Usage updated just now" / "Usage updated N minutes ago" / "Usage not yet updated". Verbatim Mac
    /// copy and thresholds (Views/UsagePopoverView.swift <c>lastUpdatedText</c>).
    public string LastUpdatedText
    {
        get
        {
            if (_lastSuccessfulFetch is not { } last)
            {
                return "Usage not yet updated";
            }
            var seconds = (int)(_now() - last).TotalSeconds;
            if (seconds < 60)
            {
                return "Usage updated just now";
            }
            var minutes = seconds / 60;
            return minutes == 1 ? "Usage updated 1 minute ago" : $"Usage updated {minutes} minutes ago";
        }
    }

    /// <summary>
    /// The distinct re-auth detail copy shown when a saved account's security data could not be read
    /// on this PC (a DPAPI drop: profile copy / SID change), so it is not mistaken for the
    /// session-restore bug (U6/R4). The flyout's ReauthRequired panel binds this via <c>x:Static</c>,
    /// so the rendered copy and the tested copy are one string.
    /// </summary>
    public const string ReauthRequiredHint =
        "Your saved security data could not be read on this PC. Please sign in again.";

    // MARK: - Re-resolution

    /// <summary>
    /// Recompute <see cref="State"/> and every section model from the current inputs and raise
    /// change notifications. The integration layer calls this when a service event arrives (already
    /// marshaled onto the UI thread); the setters call it on each input change.
    /// </summary>
    public void Refresh()
    {
        State = ResolveState(_loginState, _isAuthenticated, _latestReading?.Snapshot, _isFailing, _securityDataUnreadable);
        LoginErrorMessage = _loginState.Kind == LoginStateKind.Error ? _loginState.Message ?? string.Empty : string.Empty;
        var card = State is FlyoutContentState.Authenticated or FlyoutContentState.Failed
            ? FailureCard.For(_refusal, hasReading: State == FlyoutContentState.Authenticated, _noAnswerCame)
            : null;
        FailureCard = card is null ? null : card with { IsRetryEnabled = !_isRequestRunning };

        // An edit whose account has gone (removed, or signed out) has nothing left to rename.
        if (_editingAccountId is { } editing && !_accounts.Any(a => a.Id == editing))
        {
            EndRename();
        }

        if (State == FlyoutContentState.Authenticated && _latestReading is { } reading)
        {
            BuildAuthenticatedSections(reading);
        }
        else
        {
            ClearAuthenticatedSections();
        }
        BuildAccountSection();

        NoteConfirmationSeen();

        RaiseChanged(null); // null property name => "all properties changed", per WPF convention.
    }

    private void BuildAuthenticatedSections(UsageReading reading)
    {
        var usage = reading.Snapshot;
        var now = _now();

        // The dial shows the display value: when the week converts to less session than the session
        // window itself has left, the week is what is actually stopping the user (R10, R11). Pace and
        // the run-out still read the raw session value, which is the true five-hour window (KTD9).
        var sessionPace = DialForecast.SessionPace(reading, now);
        SessionCard = !usage.HasPlanLimits || !usage.HasSessionLimit ? null : MakeGaugeCard(
            title: "Session",
            remaining: reading.SessionDisplayRemaining,
            rawRemaining: usage.SessionRemaining,
            resetsAt: usage.SessionResetDate,
            windowSeconds: SessionWindowSeconds,
            tickCount: SessionTickCount,
            pace: sessionPace,
            isWeeklyLimited: reading.IsSessionWeeklyLimited,
            now: now);

        WeeklyCard = !usage.HasPlanLimits ? null : MakeGaugeCard(
            title: "Weekly",
            remaining: usage.WeeklyRemaining,
            rawRemaining: usage.WeeklyRemaining,
            resetsAt: usage.WeeklyResetDate,
            windowSeconds: WeeklyWindowSeconds,
            tickCount: WeeklyTickCount,
            pace: DialForecast.Pace(usage.WeeklyRemaining, usage.WeeklyResetDate, WeeklyWindowSeconds, now),
            isWeeklyLimited: false,
            now: now) with { IsWide = SessionCard is null };

        Credits = MakeCreditsRow(usage.Credits, now);

        // Model bars: the synthetic "All Models" row (real weekly aggregate, never fabricated)
        // followed by the per-model bars in order. The Models card is omitted entirely and Resets
        // spans full width when there are no per-model limits (KTD3) -- so HasModelBars gates on the
        // raw per-model list, NOT on the always-present "All Models" row. Without any limit there is no
        // weekly aggregate for that row.
        HasModelBars = usage.HasPlanLimits && usage.ModelUsages.Count > 0;
        ModelBars.Clear();
        if (HasModelBars)
        {
            foreach (var bar in ModelBarRows(usage))
            {
                ModelBars.Add(bar);
            }
        }
    }

    /// <summary>
    /// The account list, the way to add an account, and the footer. They do not depend on the numbers: the
    /// rows are the only place to open another account, and that is needed most when the open one has
    /// expired or cannot be loaded. During a sign-in and on its error they are gone: the panel is about the
    /// sign-in then, and one that works opens its own account, whatever was opened meanwhile.
    /// </summary>
    private void BuildAccountSection()
    {
        var signedIn = State is FlyoutContentState.Authenticated or FlyoutContentState.Failed or FlyoutContentState.Loading;
        ShowFooter = signedIn;
        ShowAccountList = signedIn && _accounts.Count > 1;
        ShowAddAccountRow = ShowAccountList && _canAddAccount;
        ShowAddAccountLink = signedIn && _accounts.Count == 1 && _canAddAccount;
        var rows = new List<AccountRow>(ShowAccountList ? _accounts.Count : 0);
        if (ShowAccountList)
        {
            foreach (var account in _accounts)
            {
                rows.Add(new AccountRow
                {
                    Id = account.Id,
                    // Two organizations of one login share an address, so the rows would otherwise
                    // be two identical lines (R20).
                    DisplayName = Services.AccountStore.DisambiguatedName(account, _accounts),
                    IsActive = account.Id == _activeAccountId,
                    IsEditing = account.Id == _editingAccountId,
                });
            }
        }
        SyncAccountRows(rows);
    }

    /// <summary>
    /// Brings <see cref="AccountRows"/> in line with <paramref name="rows"/> while leaving every row
    /// whose contents did not change as the same instance. Refresh runs on every poll and on the
    /// minute tick; clearing and re-adding each time gave every row, the one being renamed included,
    /// a new container and a new edit field, which dropped focus and the caret mid-word (R36). The
    /// rows are records, so an unchanged row compares equal and is not touched. A change to the set
    /// or order of accounts rebuilds the list, which is rare and never happens mid-keystroke.
    /// </summary>
    private void SyncAccountRows(IReadOnlyList<AccountRow> rows)
    {
        var sameShape = AccountRows.Count == rows.Count;
        for (var i = 0; sameShape && i < rows.Count; i++)
        {
            sameShape = AccountRows[i].Id == rows[i].Id;
        }

        if (!sameShape)
        {
            AccountRows.Clear();
            foreach (var row in rows)
            {
                AccountRows.Add(row);
            }
            return;
        }

        for (var i = 0; i < rows.Count; i++)
        {
            if (!AccountRows[i].Equals(rows[i]))
            {
                AccountRows[i] = rows[i];
            }
        }
    }

    private void ClearAuthenticatedSections()
    {
        SessionCard = null;
        WeeklyCard = null;
        Credits = CreditsRow.None;
        HasModelBars = false;
        ModelBars.Clear();
    }

    // MARK: - Pure resolution (static, side-effect-free -- the FlyoutStateTests target these)

    /// <summary>
    /// Resolve the content state from the inputs, in the Mac if/else cascade order
    /// (Views/UsagePopoverView.swift body). Pure and static so the state table is testable without
    /// constructing the view-model or pumping the UI.
    /// </summary>
    public static FlyoutContentState ResolveState(
        LoginState loginState,
        bool isAuthenticated,
        UsageSnapshot? latestUsage,
        bool isFailing,
        bool securityDataUnreadable = false)
    {
        // 1. login in progress (signing-in / capturing / org-discovery / picker) wins over everything,
        // like the Mac. Keys on the SAME predicate as SuppressDismissOnDeactivate so the flyout cannot
        // suppress its dismissal while showing a non-signing-in panel during org-discovery/picker.
        if (loginState.IsLoginInProgress)
        {
            return FlyoutContentState.SigningIn;
        }
        // 2. login error.
        if (loginState.Kind == LoginStateKind.Error)
        {
            return FlyoutContentState.LoginError;
        }
        // 2b. security data unreadable + no active account: a DPAPI drop (profile copy / SID change),
        // distinct from a plain signed-out user so the flyout can say WHY re-auth is needed (U6/R4).
        // Ordered BEFORE the Unauthenticated arm; an authenticated survivor (a second account that
        // loaded fine) is isAuthenticated and never reaches here.
        if (securityDataUnreadable && !isAuthenticated)
        {
            return FlyoutContentState.ReauthRequired;
        }
        // 3. unauthenticated.
        if (!isAuthenticated)
        {
            return FlyoutContentState.Unauthenticated;
        }
        // 4. authenticated (a usable snapshot exists).
        if (latestUsage is not null)
        {
            return FlyoutContentState.Authenticated;
        }
        // 5. failed, for whatever reason, with no snapshot.
        if (isFailing)
        {
            return FlyoutContentState.Failed;
        }
        // 6. loading (a poll is in flight, nothing yet).
        return FlyoutContentState.Loading;
    }

    /// <summary>
    /// Remaining-percent color bucket. Ports the Mac <c>batteryColor</c> thresholds exactly (clamp
    /// 0-100; <c>&lt;20</c> red, <c>&lt;45</c> orange, else green). Deliberately not the tray's rule
    /// (<see cref="Icons.TrayPalette.Fill"/>), which has one tint and a red floor at the same twenty
    /// percent; kept as an enum so the bucket is testable without WPF brushes.
    /// </summary>
    public static UsageColor RemainingColor(double remainingPercent)
    {
        var clamped = Math.Max(0, Math.Min(100, remainingPercent));
        if (clamped < 20)
        {
            return UsageColor.Red;
        }
        if (clamped < 45)
        {
            return UsageColor.Orange;
        }
        return UsageColor.Green;
    }

    /// <summary>
    /// Spend color bucket, ported verbatim from the Mac <c>spendColor(for:)</c>: <c>&gt;=80</c> red,
    /// <c>&gt;=50</c> orange, else cyan. Note this is NOT clamped (spend percent is uncapped, KTD7):
    /// an over-limit 120% still maps to red, matching the Mac.
    /// </summary>
    public static SpendColor SpendColorFor(double percent)
    {
        if (percent >= 80)
        {
            return SpendColor.Red;
        }
        if (percent >= 50)
        {
            return SpendColor.Orange;
        }
        return SpendColor.Cyan;
    }

    /// <summary>
    /// Time remaining in the window as a percent (counts down 100 -> 0), clamped 0-100. The API
    /// supplies only <c>resetsAt</c> (the window end); the start is derived as
    /// <c>resetsAt - window</c> (KTD10). Returns null when <c>resetsAt</c> is null or there is no
    /// positive, finite, in-range countdown, so callers omit the bar (KTD4). Verbatim port of the
    /// Mac <c>timeRemainingPercent</c>.
    /// </summary>
    public static double? TimeRemainingPercent(DateTimeOffset? resetsAt, double windowSeconds, DateTimeOffset now)
    {
        if (resetsAt is not { } reset)
        {
            return null;
        }
        var remaining = CountdownFormat.RemainingSeconds(reset, now);
        if (remaining is null)
        {
            return null;
        }
        var percent = remaining.Value / windowSeconds * 100;
        return Math.Max(0, Math.Min(100, percent));
    }


    /// <summary>
    /// Assembles one dial: the two ring values, the pace word and its colour, the run-out line, the
    /// countdown, and the sentence a screen reader says. Pure and static so every dial's contents can
    /// be checked without a window.
    /// </summary>
    public static GaugeCard MakeGaugeCard(
        string title,
        double remaining,
        double rawRemaining,
        DateTimeOffset? resetsAt,
        double windowSeconds,
        int tickCount,
        PaceStatus pace,
        bool isWeeklyLimited,
        DateTimeOffset now)
    {
        var timeRemaining = DialForecast.TimeRemainingPercent(resetsAt, windowSeconds, now);
        var lines = DialForecast.DialLines(pace, rawRemaining, resetsAt, windowSeconds, now);

        return new GaugeCard
        {
            Title = title,
            RemainingPercent = remaining,
            Color = DialForecast.RingColor(remaining, pace),
            TickCount = tickCount,
            TimeRemainingPercent = timeRemaining,
            Pace = pace,
            PaceCaption = lines.Caption ?? string.Empty,
            PaceCaptionColor = DialForecast.PaceCaptionColor(remaining, pace),
            RunOutLine = lines.RunOut ?? string.Empty,
            Countdown = lines.Countdown,
            IsWeeklyLimited = isWeeklyLimited,
            AccessibilityLabel = DialForecast.GaugeAccessibilityLabel(title, remaining, timeRemaining, pace, lines),
        };
    }

    /// <summary>
    /// The "All Models" bar (real weekly aggregate, never fabricated, KTD6) followed by the
    /// per-model bars in order. Mirrors the Mac <c>modelBars(for:)</c>; the synthetic row's id is the
    /// reserved <c>__all_models__</c> so a real model named "All Models" cannot collide with it.
    /// </summary>
    public static IReadOnlyList<ModelBarRow> ModelBarRows(UsageSnapshot usage)
    {
        var rows = new List<ModelBarRow>(usage.ModelUsages.Count + 1)
        {
            new()
            {
                Id = "__all_models__",
                Name = "All Models",
                RemainingPercent = usage.WeeklyRemaining,
                Color = RemainingColor(usage.WeeklyRemaining),
            },
        };
        foreach (var model in usage.ModelUsages)
        {
            rows.Add(new ModelBarRow
            {
                Id = model.Id,
                Name = model.DisplayName,
                RemainingPercent = model.RemainingPercent,
                Color = RemainingColor(model.RemainingPercent),
            });
        }
        return rows;
    }

    /// <summary>
    /// The long-form popover countdown, ported verbatim from the Mac <c>formatCountdown</c>: routes
    /// through the shared guarded core (so a past/non-finite/absurd date is safe) and formats as
    /// <c>"%dd %02dh"</c> when days remain, <c>"%dh %02dm"</c> when hours remain, else
    /// <c>"%dm %02ds"</c>. A null countdown yields the Mac fallback "00m 00s".
    /// </summary>
    public static string FormatCountdown(DateTimeOffset date, DateTimeOffset now)
    {
        var remaining = CountdownFormat.RemainingSeconds(date, now);
        if (remaining is null)
        {
            return "00m 00s";
        }

        var total = (long)remaining.Value;
        var d = total / 86400;
        var h = (total % 86400) / 3600;
        var m = (total % 3600) / 60;
        var s = total % 60;

        if (d > 0)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}d {1:00}h", d, h);
        }
        if (h > 0)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}h {1:00}m", h, m);
        }
        return string.Format(CultureInfo.InvariantCulture, "{0}m {1:00}s", m, s);
    }

    /// <summary>
    /// The Credits row, mirroring the Mac <c>usageCreditsSection</c> (KTD5/KTD7). The bar fill shows
    /// spend percent only in the enabled state and is colored by the spend scale; the status segment
    /// shows the spend line (enabled) or the disabled reason; the balance is currency-formatted and
    /// right-pinned. Enabled adds the monthly-limit + resets detail lines.
    /// </summary>
    public static CreditsRow MakeCreditsRow(UsageCredits? credits, DateTimeOffset now)
    {
        if (credits is null)
        {
            return CreditsRow.None;
        }

        string? balanceText = null;
        if (credits.BalanceMajor is { } balance)
        {
            balanceText = FormatCurrency(balance, credits.BalanceCurrency);
        }

        switch (credits.StateKind)
        {
            case CreditsStateKind.Enabled:
            {
                var statusText = UsageCreditsEnabledStatus(
                    FormatCurrency(credits.Spent, credits.SpendCurrency), credits.SpendPercent);
                var resetDate = credits.StateResetDate ?? FirstOfNextMonth(now);
                return new CreditsRow
                {
                    HasCredits = true,
                    StateKind = CreditsStateKind.Enabled,
                    BarPercent = Math.Max(0, Math.Min(100, credits.SpendPercent)),
                    BarColor = SpendColorFor(credits.SpendPercent),
                    StatusText = statusText,
                    StatusColor = SpendColorFor(credits.SpendPercent),
                    BalanceText = balanceText,
                    MonthlySpendLimitText = credits.SpendLimit is { } limit
                        ? FormatCurrency(limit, credits.SpendCurrency)
                        : null,
                    ResetsText = ShortDate(resetDate),
                };
            }

            case CreditsStateKind.Disabled:
                return new CreditsRow
                {
                    HasCredits = true,
                    StateKind = CreditsStateKind.Disabled,
                    BarPercent = null, // empty track in the disabled state
                    BarColor = null,
                    StatusText = UsageCreditsDisabledText(credits.DisabledReason ?? "disabled", credits.StateResetDate),
                    StatusColor = SpendColor.Cyan, // disabled status uses the muted label, not a spend color
                    BalanceText = balanceText,
                };

            default: // None: balance-only (no spend object, positive prepaid balance).
                return new CreditsRow
                {
                    HasCredits = true,
                    StateKind = CreditsStateKind.None,
                    BarPercent = null,
                    BarColor = null,
                    StatusText = string.Empty,
                    BalanceText = balanceText,
                };
        }
    }

    /// <summary>
    /// Enabled-credits status text, e.g. "$12.00 spent · 60% used". <paramref name="spentFormatted"/>
    /// is pre-formatted; <paramref name="percent"/> is uncapped (KTD7) and rounded for display.
    /// Verbatim port of the Mac <c>usageCreditsEnabledStatus</c>.
    /// </summary>
    public static string UsageCreditsEnabledStatus(string spentFormatted, double percent)
        => $"{spentFormatted} spent · {(int)Math.Round(percent)}% used";

    /// <summary>
    /// Maps a <c>spend.disabled_reason</c> to human text. <c>org_level_disabled_until</c> means the
    /// monthly spend limit was reached and credits pause until the next cycle. Verbatim port of the
    /// Mac <c>usageCreditsDisabledText</c>.
    /// </summary>
    public static string UsageCreditsDisabledText(string reason, DateTimeOffset? resetDate)
    {
        var baseText = reason == "org_level_disabled_until" ? "Paused - monthly limit reached" : "Paused";
        return resetDate is { } d ? $"{baseText}, resets {ShortDate(d)}" : baseText;
    }

    /// <summary>
    /// First day of the month following <paramref name="date"/> -- the provisional monthly-credits
    /// reset used for display until a credits-enabled capture confirms the real field (A3). Verbatim
    /// port of the Mac <c>firstOfNextMonth</c>.
    /// </summary>
    public static DateTimeOffset FirstOfNextMonth(DateTimeOffset date)
    {
        var local = date.LocalDateTime;
        var startOfMonth = new DateTime(local.Year, local.Month, 1, 0, 0, 0, DateTimeKind.Local);
        return new DateTimeOffset(startOfMonth.AddMonths(1));
    }

    /// <summary>
    /// A date in the user's own format (R34). A reader in Britain or Germany expects the day before
    /// the month; printing the US order at them is a small thing that reads as wrong every time.
    /// </summary>
    public static string ShortDate(DateTimeOffset date)
        => date.LocalDateTime.ToString("d", CultureInfo.CurrentCulture);

    /// <summary>
    /// Currency-aware formatting. Falls back to USD when the code is missing/empty, matching the Mac
    /// (KTD6); always two fraction digits. Uses the .NET currency symbol for the given ISO code under
    /// the current UI culture so a non-USD account does not render under a US locale's "$".
    /// </summary>
    public static string FormatCurrency(double value, string? code)
    {
        var resolved = string.IsNullOrEmpty(code) ? "USD" : code!;

        // The amount's own currency decides the symbol; the user's region decides everything else -
        // where the symbol sits, which separators group the digits (R34, KTD14). Formatting an
        // Australian balance with a German user's grouping is right; forcing German euros on it is
        // not.
        var format = (NumberFormatInfo)CultureInfo.CurrentCulture.NumberFormat.Clone();
        format.CurrencySymbol = CurrencySymbol(resolved);
        format.CurrencyDecimalDigits = 2;
        return value.ToString("C", format);
    }

    /// <summary>
    /// The symbol for an ISO currency code, taken from whichever region publishes it, so a code the
    /// app has never seen still prints its real symbol rather than the bare letters.
    /// </summary>
    internal static string CurrencySymbol(string isoCode)
    {
        var upper = isoCode.ToUpperInvariant();
        if (SymbolCache.TryGetValue(upper, out var cached))
        {
            return cached;
        }

        var symbol = upper switch
        {
            "USD" => "$",
            "AUD" => "A$",
            "CAD" => "C$",
            "GBP" => "£",
            "EUR" => "€",
            "JPY" => "¥",
            _ => LookUpSymbol(upper) ?? upper + " ",
        };

        SymbolCache[upper] = symbol;
        return symbol;
    }

    private static readonly Dictionary<string, string> SymbolCache = new(StringComparer.Ordinal);

    private static string? LookUpSymbol(string isoCode)
    {
        try
        {
            foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
            {
                var region = new RegionInfo(culture.Name);
                if (string.Equals(region.ISOCurrencySymbol, isoCode, StringComparison.OrdinalIgnoreCase))
                {
                    return region.CurrencySymbol;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or CultureNotFoundException)
        {
        }
        return null;
    }

    // MARK: - INotifyPropertyChanged

    public event PropertyChangedEventHandler? PropertyChanged;

    private void RaiseChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>
/// Minimal always-executable <see cref="ICommand"/> for view-model commands (the flyout's only
/// command surface so far is the account-row switch, U15). Kept here rather than a Commands/ folder
/// until a second command needs it.
/// </summary>
public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;

    public RelayCommand(Action<object?> execute) => _execute = execute ?? throw new ArgumentNullException(nameof(execute));

    public bool CanExecute(object? parameter) => true;

    public void Execute(object? parameter) => _execute(parameter);

    // No dynamic CanExecute, so the event is a no-op (satisfies the interface without WPF requery).
    public event EventHandler? CanExecuteChanged
    {
        add { }
        remove { }
    }
}
