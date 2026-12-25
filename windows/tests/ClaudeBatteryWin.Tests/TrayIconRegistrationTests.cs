using ClaudeBatteryWin.Services;
using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// The taskbar can refuse a new icon for a while at sign-in, so the app keeps trying before it says
/// that it could not add one. The taskbar's answers and the timer are both supplied by the test.
/// </summary>
public class TrayIconRegistrationTests
{
    /// <summary>A one-shot timer the test fires by hand, which remembers every wait it was given.</summary>
    private sealed class FakeTimer : IDelayedAction
    {
        public readonly List<TimeSpan> Waits = new();
        private Action? _due;

        public bool IsArmed => _due is not null;

        public void Arm(TimeSpan delay, Action action)
        {
            Waits.Add(delay);
            _due = action;
        }

        public void Cancel() => _due = null;

        public void Fire()
        {
            var due = _due;
            _due = null;
            due?.Invoke();
        }
    }

    private readonly FakeTimer _timer = new();
    private readonly List<Exception> _errors = new();
    private int _tries;
    private int _shown;

    /// <summary>A taskbar that refuses the icon <paramref name="refusals"/> times, then takes it.</summary>
    private TrayIconRegistration Registration(int refusals) => new(
        tryRegister: () => ++_tries <= refusals ? new InvalidOperationException($"refusal {_tries}") : null,
        onRegistered: () => _shown++,
        onGaveUp: _errors.Add,
        _timer);

    [Fact]
    public void ATaskbarThatTakesTheIcon_ShowsItAtOnceAndWaitsForNothing()
    {
        var registration = Registration(refusals: 0);

        registration.Start();

        Assert.Equal(1, _shown);
        Assert.True(registration.IsRegistered);
        Assert.Empty(_errors);
        Assert.Empty(_timer.Waits);
    }

    [Fact]
    public void ARefusalFollowedByASuccess_ShowsTheIconOnceAndGivesNoError()
    {
        var registration = Registration(refusals: 1);

        registration.Start();
        Assert.Equal(0, _shown);
        Assert.False(registration.IsRegistered);
        Assert.Equal(new[] { TimeSpan.FromSeconds(5) }, _timer.Waits);

        _timer.Fire();

        Assert.Equal(1, _shown);
        Assert.True(registration.IsRegistered);
        Assert.Empty(_errors);
        Assert.False(_timer.IsArmed);
    }

    [Fact]
    public void TwentyFiveRefusals_GiveTheErrorOnceAfterTwoMinutesOfWaits()
    {
        var registration = Registration(refusals: int.MaxValue);

        registration.Start();
        while (_timer.IsArmed && _tries < 100)
        {
            Assert.Empty(_errors); // nothing is said while there is still a try to come
            _timer.Fire();
        }

        Assert.Equal(25, _tries);
        Assert.Equal(TimeSpan.FromSeconds(120), _timer.Waits.Aggregate(TimeSpan.Zero, (sum, wait) => sum + wait));
        Assert.Equal("refusal 25", Assert.Single(_errors).Message);
        Assert.Equal(0, _shown);
        Assert.False(registration.IsRegistered);
    }

    [Fact]
    public void QuittingBetweenTries_StopsThem()
    {
        var registration = Registration(refusals: 1);
        registration.Start();

        registration.Dispose();
        _timer.Fire();

        Assert.Equal(1, _tries);
        Assert.Equal(0, _shown);
    }
}
