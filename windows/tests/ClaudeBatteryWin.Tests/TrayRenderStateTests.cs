using ClaudeBatteryWin.Icons;
using ClaudeBatteryWin.Models;
using ClaudeBatteryWin.Services;
using ClaudeBatteryWin.ViewModels;
using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// Tests for the pure tray-state mapping <see cref="TrayRenderState.Resolve"/> (issue #9). The
/// load-bearing case: a reading that failed polls have left old must render the battery, not "!", so the
/// tray and the open flyout never disagree on a known reading.
/// </summary>
public class TrayRenderStateTests
{
    private static UsageSnapshot Snapshot(double session = 50, double weekly = 50)
        => new() { SessionRemaining = session, WeeklyRemaining = weekly };

    /// A reading with no plan conversion, which is what these branch tests are about.
    private static UsageReading Reading(double session = 50, double weekly = 50) =>
        new(Snapshot(session, weekly), null);

    [Fact]
    public void NotAuthenticated_RendersUnauthenticated()
    {
        var state = TrayRenderState.Resolve(
            isAuthenticated: false, serviceReady: true, refusal: null, latestUsage: null, isFailing: false);

        Assert.IsType<TrayRenderState.Unauthenticated>(state);
    }

    [Fact]
    public void ServiceNotReady_RendersLoading()
    {
        var state = TrayRenderState.Resolve(
            isAuthenticated: true, serviceReady: false, refusal: null, latestUsage: null, isFailing: false);

        Assert.IsType<TrayRenderState.StatusLoading>(state);
    }

    [Fact]
    public void NothingFailedYet_RendersLoading()
    {
        var state = TrayRenderState.Resolve(
            isAuthenticated: true, serviceReady: true, refusal: null, latestUsage: null, isFailing: false);

        Assert.IsType<TrayRenderState.StatusLoading>(state);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(AuthFailureKind.RegionUnavailable)]
    [InlineData(AuthFailureKind.CloudflareBlock)]
    public void AFailureThatCanPassByItself_KeepsTheBattery_AndIsAnErrorOnlyWithoutAReading(AuthFailureKind? refusal)
    {
        var withReading = TrayRenderState.Resolve(
            isAuthenticated: true, serviceReady: true, refusal, latestUsage: Reading(), isFailing: true);
        var without = TrayRenderState.Resolve(
            isAuthenticated: true, serviceReady: true, refusal, latestUsage: null, isFailing: true);

        // A known number stays, however old it is: the open panel shows it too.
        Assert.Equal(50, Assert.IsType<TrayRenderState.Battery>(withReading).Usage.SessionRemaining);
        Assert.IsType<TrayRenderState.StatusError>(without);
    }

    [Theory]
    [InlineData(AuthFailureKind.Session)]
    [InlineData(AuthFailureKind.NoPlanUsage)]
    [InlineData(AuthFailureKind.OrganizationNotVisible)]
    public void ARefusalTheUserHasToActOn_IsShownWithAndWithoutAReading(AuthFailureKind refusal)
    {
        foreach (var reading in new[] { Reading(), null })
        {
            Assert.IsType<TrayRenderState.AuthFailed>(TrayRenderState.Resolve(
                isAuthenticated: true, serviceReady: true, refusal, latestUsage: reading, isFailing: true));
        }
    }

    [Fact]
    public void TheIconAndTheCard_AgreeOnWhetherARefusalNeedsTheUser()
    {
        foreach (var refusal in Enum.GetValues<AuthFailureKind>())
        {
            var icon = TrayRenderState.Resolve(
                isAuthenticated: true, serviceReady: true, refusal, latestUsage: Reading(), isFailing: true);
            var card = FailureCard.For(refusal, hasReading: true, noAnswerCame: false);

            Assert.NotNull(card); // every refusal has one
            Assert.Equal((refusal, icon is TrayRenderState.AuthFailed), (refusal, !card.CanRetry));
        }
    }

    [Fact]
    public void AGoodPoll_RendersTheBattery()
    {
        Assert.IsType<TrayRenderState.Battery>(TrayRenderState.Resolve(
            isAuthenticated: true, serviceReady: true, refusal: null, latestUsage: Reading(), isFailing: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnAnswerWithoutLimits_RendersNoBattery(bool isFailing)
    {
        var state = TrayRenderState.Resolve(
            isAuthenticated: true, serviceReady: true, refusal: null,
            latestUsage: new UsageReading(UsageAnswers.Read(UsageAnswers.Enterprise), null), isFailing);

        Assert.IsType<TrayRenderState.NoPlanLimits>(state);
    }

    [Fact]
    public void LosingTheFiveHourLimit_ChangesTheRedrawKey_EvenWithEqualNumbers()
    {
        // An upgrade from Pro to Ultra. The icon is redrawn only when this key changes, so without the
        // limit in it the session bar would stay in the tray.
        var pro = Snapshot(session: 100, weekly: 60);
        var ultra = pro with { HasSessionLimit = false };

        Assert.NotEqual(Key(pro), Key(ultra));
        Assert.Equal(Key(ultra), Key(ultra with { SessionRemaining = 40 })); // nothing drawn changed
    }

    private static RenderSignature Key(UsageSnapshot usage) =>
        RenderSignature.For(new TrayRenderState.Battery(usage), ThemeBucket.Dark, size: 16);
}
