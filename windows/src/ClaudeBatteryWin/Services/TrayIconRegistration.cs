namespace ClaudeBatteryWin.Services;

/// <summary>
/// Gets the tray icon onto the taskbar, and keeps trying when the taskbar cannot take it yet.
///
/// Explorer refuses a new icon while it is still starting, busy or restarting, which is ordinary at
/// sign-in, and the app used to show an error and quit there for the rest of the session. The first
/// try is made at once and each later one <see cref="Interval"/> after the last. The caller is told
/// to give up only when <see cref="MaxTries"/> have failed. The timer is injected, so the schedule is
/// tested without a dispatcher or a taskbar.
/// </summary>
internal sealed class TrayIconRegistration : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private const int MaxTries = 25; // the first try, then two minutes of them

    private readonly Func<Exception?> _tryRegister;
    private readonly Action _onRegistered;
    private readonly Action<Exception> _onGaveUp;
    private readonly IDelayedAction _timer;
    private int _tries;

    /// <param name="tryRegister">One try: why it failed, or null when the icon is on the taskbar.</param>
    /// <param name="onRegistered">Runs once, when a try succeeds.</param>
    /// <param name="onGaveUp">Runs once, with the last failure, when every try has failed.</param>
    /// <param name="timer">Waits between tries.</param>
    public TrayIconRegistration(
        Func<Exception?> tryRegister, Action onRegistered, Action<Exception> onGaveUp, IDelayedAction timer)
    {
        _tryRegister = tryRegister;
        _onRegistered = onRegistered;
        _onGaveUp = onGaveUp;
        _timer = timer;
    }

    /// <summary>True once the taskbar has taken the icon. It stays true when the icon is lost later,
    /// which is how the app knows that adding it again is no longer this schedule's job.</summary>
    public bool IsRegistered { get; private set; }

    /// <summary>Try now, then on the schedule above until a try succeeds or they run out.</summary>
    public void Start()
    {
        _tries++;
        if (_tryRegister() is not { } failure)
        {
            IsRegistered = true;
            _onRegistered();
        }
        else if (_tries < MaxTries)
        {
            _timer.Arm(Interval, Start);
        }
        else
        {
            _onGaveUp(failure);
        }
    }

    /// <summary>Stop trying.</summary>
    public void Dispose() => _timer.Cancel();
}
