using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using ClaudeBatteryWin.Models;
using ClaudeBatteryWin.Services;
using ClaudeBatteryWin.ViewModels;
using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// Behavioral tests for U4 <see cref="UsageService"/>: backoff progression and reset, the
/// connectivity gate (offline deferral), soft-vs-hard failure classification, the 401/403
/// auth-failure path, credits degradation, and resume re-poll tolerance. Mirrors the Mac
/// <c>UsageService</c> backoff constants and failure semantics (Services/UsageService.swift).
/// Uses fakes for transport, connectivity, and the scheduler so the cadence is asserted without
/// wall-clock waits, and drives <see cref="UsageService.PollUsageAsync"/> directly.
/// </summary>
[Collection(DiagnosticsSharedLogger.Name)]
public sealed class UsageServiceTests : IDisposable
{
    private const string Org = "org-123";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cbw-usage-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    // MARK: - Backoff progression

    [Fact]
    public async Task Backoff_Advances_120_300_600_1800_AtDocumentedCounts_ResetsOnSuccess()
    {
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        // Online hard failures (claude.ai answers, and with an error).
        var api = new FakeApi
        {
            UsageBehavior = _ => throw new HttpRequestException(null, null, HttpStatusCode.InternalServerError),
        };

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);

        // 0 failures -> base 120.
        Assert.Equal(120, service.PollIntervalSeconds);

        // Consume the first-post-construction no-network grace (U1) with one tolerated throw so the
        // backoff progression below counts from a clean slate. The construction default of
        // _firstPollAfterResume is true (honoring the field's own comment), so the very first poll
        // after autostart is penalty-free.
        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(0, service.ConsecutiveFailures);

        // Failures 1, 2 stay at 120 (threshold is "< 3").
        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(1, service.ConsecutiveFailures);
        Assert.Equal(120, service.PollIntervalSeconds);

        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(2, service.ConsecutiveFailures);
        Assert.Equal(120, service.PollIntervalSeconds);

        // Failure 3 -> 300.
        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(3, service.ConsecutiveFailures);
        Assert.Equal(300, service.PollIntervalSeconds);

        // Failures 4, 5 stay at 300; failure 6 -> 600.
        await service.PollUsageAsync(CancellationToken.None);
        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(5, service.ConsecutiveFailures);
        Assert.Equal(300, service.PollIntervalSeconds);

        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(6, service.ConsecutiveFailures);
        Assert.Equal(600, service.PollIntervalSeconds);

        // Failures 7..9 stay at 600; failure 10 -> 1800, capped thereafter.
        for (var i = 0; i < 3; i++) await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(9, service.ConsecutiveFailures);
        Assert.Equal(600, service.PollIntervalSeconds);

        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(10, service.ConsecutiveFailures);
        Assert.Equal(1800, service.PollIntervalSeconds);

        // Beyond the cap stays at 1800.
        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(11, service.ConsecutiveFailures);
        Assert.Equal(1800, service.PollIntervalSeconds);

        // A success resets the count and interval back to base.
        api.UsageBehavior = null; // default OK response
        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(0, service.ConsecutiveFailures);
        Assert.Equal(120, service.PollIntervalSeconds);
        Assert.NotNull(service.LatestUsage);
        Assert.NotNull(service.LastSuccessfulFetch);
    }

    [Fact]
    public async Task OnlineFetchFailure_IsHardFailure_NotAuth()
    {
        // A non-auth fetch failure while online advances backoff (the server answered with an
        // error, or the body was unusable) and must never set authFailed. Mirrors the Mac
        // non-2xx / decode-throws catch arm.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi { ThrowResolverFailure = true };

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);

        // Consume the first-post-construction grace (U1) before asserting escalation.
        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(0, service.ConsecutiveFailures);

        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(1, service.ConsecutiveFailures);
        Assert.False(service.AuthFailed);
    }

    // MARK: - Success path

    [Fact]
    public async Task SuccessfulPoll_PublishesSnapshot_ClearsFailuresAndAuthFailed()
    {
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi();

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);

        await service.PollUsageAsync(CancellationToken.None);

        Assert.NotNull(service.LatestUsage);
        Assert.Equal(90, service.LatestUsage!.SessionRemaining);
        Assert.Equal(80, service.LatestUsage.WeeklyRemaining);
        Assert.Equal(0, service.ConsecutiveFailures);
        Assert.False(service.AuthFailed);
        Assert.Equal(clock.Now, service.LastSuccessfulFetch);
    }

    // MARK: - Connectivity gate

    [Fact]
    public async Task OfflinePoll_IsDeferred_NotHardFailure_NoBackoffJump_NoAuthFailed_NoCall()
    {
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = false };
        var api = new FakeApi();

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);

        // Several offline polls in a row: none touches the failure count, the interval stays at
        // base, authFailed stays false, and the transport is never even called.
        for (var i = 0; i < 5; i++) await service.PollUsageAsync(CancellationToken.None);

        Assert.Equal(0, service.ConsecutiveFailures);
        Assert.Equal(120, service.PollIntervalSeconds); // never jumps to 1800 on an outage
        Assert.False(service.AuthFailed);
        Assert.Equal(0, api.UsageCallCount);
        Assert.Null(service.LatestUsage);
    }

    [Fact]
    public async Task BriefOutage_ThenSuccess_DoesNotOverEscalate()
    {
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = false };
        var api = new FakeApi();

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);

        // Offline blip: deferred, not failed.
        await service.PollUsageAsync(CancellationToken.None);
        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(120, service.PollIntervalSeconds);
        Assert.Equal(0, service.ConsecutiveFailures);

        // Network returns; next poll succeeds normally.
        net.IsAvailable = true;
        await service.PollUsageAsync(CancellationToken.None);
        Assert.NotNull(service.LatestUsage);
        Assert.Equal(0, service.ConsecutiveFailures);
        Assert.Equal(120, service.PollIntervalSeconds);
    }

    [Fact]
    public async Task OnlineTransportThrow_IsHardFailure_ButNeverAuthFailed()
    {
        // The adapter reports up but the request throws: this advances backoff (it is not the
        // offline/just-woke case) and must never set authFailed (only 401/403 does).
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi { UsageBehavior = _ => throw new HttpRequestExceptionLike() };

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);

        // Consume the first-post-construction grace (U1) before asserting escalation.
        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(0, service.ConsecutiveFailures);

        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(1, service.ConsecutiveFailures);
        Assert.False(service.AuthFailed);
    }

    // MARK: - Auth failure (401/403)

    [Fact]
    public async Task AuthFailure_SetsAuthFailed_NullsUsage_StopsPolling()
    {
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi();

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);

        // First a success so there is a prior snapshot to null out.
        await service.PollUsageAsync(CancellationToken.None);
        Assert.NotNull(service.LatestUsage);

        var authFired = false;
        service.AuthFailureDetected += (_, _) => authFired = true;

        api.UsageBehavior = _ => throw new ClaudeAuthException(401);
        await service.PollUsageAsync(CancellationToken.None);

        Assert.True(service.AuthFailed);
        Assert.Null(service.LatestUsage);
        Assert.True(authFired);
        // Polling is stopped: the scheduler is disarmed.
        Assert.False(clock.IsArmed);
    }

    // MARK: - Cloudflare-block 403 soft-handling (U4)

    [Fact]
    public async Task FirstRestoredPoll_CloudflareBlock403_IsPenaltyFree_NoAuthFailed()
    {
        // The first poll after autostart hits a Cloudflare block (stale/absent __cf_bm). It must be
        // penalty-free: no backoff bump, no authFailed, no re-login prompt - the jar self-heals on
        // the next exchange (U3/U5).
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi { UsageBehavior = _ => throw new ClaudeAuthException(403, AuthFailureKind.CloudflareBlock) };

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);

        await service.PollUsageAsync(CancellationToken.None);

        Assert.Equal(0, service.ConsecutiveFailures); // penalty-free first poll
        Assert.False(service.AuthFailed);             // a CF block never prompts re-login
    }

    [Fact]
    public async Task FirstRestoredPoll_CloudflareBlock403_KeepsPollingArmed()
    {
        // "Polling continues" is the load-bearing property of the soft path: a CF block must NOT call
        // StopPolling. Drive the scheduler (not PollUsageAsync directly) so a stray StopPolling on the
        // CF path - which would null the CTS and leave the poller disarmed - is caught. Mirror of
        // AfterAuthFailed_TimerFireChain_DoesNotReArm with the OPPOSITE expectation.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi { UsageBehavior = _ => throw new ClaudeAuthException(403, AuthFailureKind.CloudflareBlock) };

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);   // arms the zero-delay first fire
        Assert.True(clock.IsArmed);

        clock.Fire();                                // OnTimerFired -> first poll -> CF block (grace)
        await service.WaitForRearmAfterFireAsync();  // let the re-arm decision run

        Assert.False(service.AuthFailed);
        Assert.True(clock.IsArmed); // a CF block re-arms the next poll - polling genuinely continues
    }

    [Fact]
    public async Task SecondCloudflareBlock403_BacksOff_ButNeverAuthFailed()
    {
        // After the one-shot grace, a persistent Cloudflare block backs off (network-like) rather
        // than prompting re-auth - it advances the failure count but NEVER sets authFailed.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi { UsageBehavior = _ => throw new ClaudeAuthException(403, AuthFailureKind.CloudflareBlock) };

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);

        await service.PollUsageAsync(CancellationToken.None); // first: penalty-free grace
        Assert.Equal(0, service.ConsecutiveFailures);

        await service.PollUsageAsync(CancellationToken.None); // second: hard failure (backoff), not auth
        Assert.Equal(1, service.ConsecutiveFailures);
        Assert.False(service.AuthFailed);
    }

    [Fact]
    public async Task FirstRestoredPoll_Genuine401_HardStopsImmediately_DespiteResumeGrace()
    {
        // The resume/autostart grace covers a Cloudflare block ONLY. A genuine 401 hard-stops on the
        // very first poll (the safety residual: a real expired session still surfaces re-auth).
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi { UsageBehavior = _ => throw new ClaudeAuthException(401) };

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);

        await service.PollUsageAsync(CancellationToken.None);

        Assert.True(service.AuthFailed);
    }

    [Fact]
    public async Task FirstRestoredPoll_403WithoutCloudflareTell_HardStops()
    {
        // The key safety test: status 403 ALONE is not grace-eligible. A 403 lacking the Cloudflare
        // tell is a genuine auth 403 and hard-stops even on the first poll.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi { UsageBehavior = _ => throw new ClaudeAuthException(403, AuthFailureKind.Session) };

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);

        await service.PollUsageAsync(CancellationToken.None);

        Assert.True(service.AuthFailed);
    }

    [Fact]
    public async Task SupersededGeneration_CloudflareBlock403_IsDiscarded_NeverFlagsNewAccount()
    {
        // A CF block whose generation is superseded mid-flight (an account switch to B). The CF path
        // never sets authFailed, and the generation guard on RecordFailure discards even the
        // backoff bump, so B is untouched.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var generation = 1;
        var api = new FakeApi();

        using var service = new UsageService(api, net, clock, () => generation);
        service.StartPolling(Org);

        var authFired = false;
        service.AuthFailureDetected += (_, _) => authFired = true;

        // Poll 1: a normal success consumes the first-poll grace so poll 2 reaches RecordFailure
        // (where the generation guard lives).
        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(0, service.ConsecutiveFailures);

        // Poll 2: the CF block, with a switch to B landing mid-flight.
        api.UsageBehavior = _ =>
        {
            generation = 2; // the switch supersedes this poll's dispatch generation (1)
            throw new ClaudeAuthException(403, AuthFailureKind.CloudflareBlock);
        };
        await service.PollUsageAsync(CancellationToken.None);

        Assert.False(service.AuthFailed);
        Assert.False(authFired);
        Assert.Equal(0, service.ConsecutiveFailures); // superseded backoff bump discarded
    }

    // MARK: - Invariant pins (review testing gaps)

    [Fact]
    public async Task CfBlock_SoftPath_PreservesLatestUsage_UnlikeAuthFailure()
    {
        // The CF soft path must keep showing the stale snapshot during a block - only a genuine
        // auth failure nulls LatestUsage. Pins the distinction from MarkAuthFailed.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi();

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);

        await service.PollUsageAsync(CancellationToken.None); // success: snapshot published
        Assert.NotNull(service.LatestUsage);

        api.UsageBehavior = _ => throw new ClaudeAuthException(403, AuthFailureKind.CloudflareBlock);
        await service.PollUsageAsync(CancellationToken.None); // CF block: soft

        Assert.NotNull(service.LatestUsage); // stale snapshot retained
        Assert.False(service.AuthFailed);
    }

    [Fact]
    public async Task RegionUnavailable_BacksOff_NeverSignsOut()
    {
        // A dropped VPN answers 403 region_unavailable: back off and keep the stale snapshot, never
        // the auth-failed surface, and recover on the next success.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi();

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);
        var authFired = false;
        service.AuthFailureDetected += (_, _) => authFired = true;

        await service.PollUsageAsync(CancellationToken.None); // success: snapshot published
        api.UsageBehavior = _ => throw new ClaudeAuthException(403, AuthFailureKind.RegionUnavailable);
        for (var i = 0; i < 4; i++)
        {
            await service.PollUsageAsync(CancellationToken.None);
        }

        Assert.False(service.AuthFailed);
        Assert.False(authFired);          // no "Sign In Again" prompt either
        Assert.NotNull(service.LatestUsage);
        Assert.True(service.ConsecutiveFailures > 0);

        api.UsageBehavior = null; // VPN back
        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(0, service.ConsecutiveFailures);
    }

    [Fact]
    public async Task FirstPollAfterResume_ToleratesRegionUnavailable_WithoutPenalty()
    {
        // A VPN still reconnecting after wake answers region_unavailable on the first poll; that
        // poll gets the same one-shot grace as a transient online throw, and never signs out.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi { UsageBehavior = _ => throw new ClaudeAuthException(403, AuthFailureKind.RegionUnavailable) };

        using var service = new UsageService(api, net, clock);
        var authFired = false;
        service.AuthFailureDetected += (_, _) => authFired = true;
        service.SetOrganization(Org); // prime org without an immediate poll

        // A new service starts with the grace armed, so spend it first; otherwise the resume
        // below would not be what grants the grace.
        await service.PollUsageAsync(CancellationToken.None);
        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(1, service.ConsecutiveFailures);

        service.HandleResume(); // marks the next poll as first-after-resume

        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(1, service.ConsecutiveFailures); // first post-resume poll is penalty-free
        Assert.False(service.AuthFailed);

        // The next poll (no longer first-after-resume) backs off on the same refusal.
        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(2, service.ConsecutiveFailures);
        Assert.False(service.AuthFailed);
        Assert.False(authFired); // no "Sign In Again" prompt
    }

    [Fact]
    public async Task AuthFailure_On403_SameAs401()
    {
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi { UsageBehavior = _ => throw new ClaudeAuthException(403) };

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);
        await service.PollUsageAsync(CancellationToken.None);

        Assert.True(service.AuthFailed);
        Assert.Null(service.LatestUsage);
    }

    [Fact]
    public async Task AfterAuthFailed_Resume_DoesNotRestartPolling()
    {
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi { UsageBehavior = _ => throw new ClaudeAuthException(401) };

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);
        await service.PollUsageAsync(CancellationToken.None);
        Assert.True(service.AuthFailed);

        clock.Disarm();
        service.HandleResume(); // mirrors Mac handleWake: skips when authFailed
        Assert.False(clock.IsArmed);
    }

    [Fact]
    public async Task AfterAuthFailed_TimerFireChain_DoesNotReArm_PollingGenuinelyStops()
    {
        // The zombie-timer bug (U3): OnTimerFired's ContinueWith re-armed unconditionally, so a
        // 401 -> MarkAuthFailed -> StopPolling was immediately undone by the re-arm. Drive a real
        // timer fire and assert the re-arm is skipped because the generation's token was cancelled.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi { UsageBehavior = _ => throw new ClaudeAuthException(401) };

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);   // arms the zero-delay first fire
        Assert.True(clock.IsArmed);

        clock.Fire();                                  // OnTimerFired -> poll -> 401 -> StopPolling
        await service.WaitForRearmAfterFireAsync();    // let the re-arm decision run (it must skip)

        Assert.True(service.AuthFailed);
        Assert.False(clock.IsArmed); // the stopped poller was NOT resurrected by the continuation
    }

    [Fact]
    public async Task TimerFireChain_OnSuccess_DoesReArm_ForNextPoll()
    {
        // The guard must not over-fire: a normal successful poll re-arms the next one as before.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi();

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);

        clock.Fire();                               // OnTimerFired -> successful poll
        await service.WaitForRearmAfterFireAsync(); // re-arm runs

        Assert.NotNull(service.LatestUsage);
        Assert.True(clock.IsArmed); // the next poll is scheduled
    }

    // MARK: - What a failed answer means

    private static readonly string[] Plan = { "claude_pro", "chat" };
    private static readonly string[] ApiOnly = { "api", "api_individual" };

    /// <summary>
    /// The app starting with these entries stored, the first one active, against a claude.ai that knows
    /// them all. Its polls go out through the real transport.
    /// </summary>
    private SignInRig Launch(params Account[] stored)
    {
        Directory.CreateDirectory(_root);
        var secrets = new SecretStore(Path.Combine(_root, "secrets"));
        var before = new AccountStore(new CookieContainer(), secrets, Path.Combine(_root, "accounts.json"));
        foreach (var account in stored)
        {
            before.UpsertAccount(account);
        }

        var jar = new CookieContainer();
        var rig = new SignInRig(new AccountStore(jar, secrets, Path.Combine(_root, "accounts.json")), jar);
        foreach (var account in stored)
        {
            rig.Server.Knows(account.SessionKey, account.Email, account.OrganizationId);
        }
        return rig;
    }

    private static Account Alice(string[]? capabilities) =>
        SignInRig.Stored("alice@example.com", "sk-ALICE", "org-a") with { Capabilities = capabilities };

    private static Account Bob() =>
        SignInRig.Stored("bob@example.com", "sk-BOB", "org-b") with { Capabilities = Plan };

    /// Every usage request gets this answer from now on. Null brings the usual one back.
    private static void AnswerUsageWith(SignInRig rig, string? answer) =>
        rig.Server.AnswersInstead = (path, _) =>
            answer is not null && path.EndsWith("/usage", StringComparison.Ordinal) ? FakeClaudeServer.Answer(answer) : null;

    private static int Lookups(SignInRig rig) => rig.Server.Requests.Count(r => r.Path == "/api/organizations");

    [Theory]
    // answer, what the organization is, reason, last reading kept, polling goes on
    [InlineData("region block", "plan", AuthFailureKind.RegionUnavailable, true, true)]
    [InlineData("region block", "API", AuthFailureKind.RegionUnavailable, true, true)]
    [InlineData("region block with Cloudflare's header", "plan", AuthFailureKind.RegionUnavailable, true, true)]
    [InlineData("403 cut off", "plan", null, true, true)]
    [InlineData("Cloudflare check", "plan", AuthFailureKind.CloudflareBlock, true, true)]
    [InlineData("Cloudflare check", "API", AuthFailureKind.CloudflareBlock, true, true)]
    [InlineData("Cloudflare's plain-text page", "plan", AuthFailureKind.CloudflareBlock, true, true)]
    [InlineData("403", "API", AuthFailureKind.NoPlanUsage, true, true)]
    [InlineData("401", "API", AuthFailureKind.Session, false, false)]
    [InlineData("401 with Cloudflare's header", "plan", AuthFailureKind.Session, false, false)]
    [InlineData("403", "plan", AuthFailureKind.Session, false, false)]
    [InlineData("404 not_found_error", "plan", AuthFailureKind.OrganizationNotVisible, false, true)]
    [InlineData("404", "plan", null, true, true)]
    [InlineData("429", "plan", null, true, true)]
    [InlineData("500", "plan", null, true, true)]
    [InlineData("200 web page", "plan", null, true, true)]
    [InlineData("timeout", "plan", null, true, true)]
    [InlineData("no connection", "plan", null, true, true)]
    public async Task EachFailedAnswer_HasItsReasonAndWhatBecomesOfTheReadingAndThePolling(
        string answer, string organization, AuthFailureKind? reason, bool readingKept, bool pollingGoesOn)
    {
        var rig = Launch(Alice(organization == "API" ? ApiOnly : Plan));
        await rig.RunScheduledPollAsync();
        Assert.NotNull(rig.Usage.LatestReading);

        AnswerUsageWith(rig, answer);
        await rig.RunScheduledPollAsync();

        Assert.Equal(reason, rig.Usage.Refusal);
        Assert.True(rig.Usage.IsFailing);
        Assert.Equal(readingKept, rig.Usage.LatestReading is not null);
        Assert.Equal(pollingGoesOn, rig.IsPollScheduled);
        Assert.Equal(0, Lookups(rig)); // what the organization is was known

        if (pollingGoesOn)
        {
            Assert.Equal(120, rig.Usage.PollIntervalSeconds);
            await rig.RunScheduledPollAsync();
            await rig.RunScheduledPollAsync();
            Assert.Equal(300, rig.Usage.PollIntervalSeconds);
            Assert.Equal(reason, rig.Usage.Refusal);

            AnswerUsageWith(rig, null);
            await rig.RunScheduledPollAsync();
            Assert.Equal((null, false), (rig.Usage.Refusal, rig.Usage.IsFailing));
            Assert.NotNull(rig.Usage.LatestReading);
            Assert.Equal(120, rig.Usage.PollIntervalSeconds);
        }
    }

    [Theory]
    // answer, what the organization is, a reading from before, the card, whether it offers to try again
    // and to sign in, icon
    [InlineData("region block", "plan", true, Region, true, false, "battery")]
    [InlineData("region block", "plan", false, Region, true, false, "!")]
    [InlineData("Cloudflare check", "plan", true, Blocked, true, true, "battery")]
    [InlineData("Cloudflare check", "plan", false, Blocked, true, true, "!")]
    [InlineData("403", "API", true, NoPlan, false, true, "!")]
    [InlineData("403", "API", false, NoPlan, false, true, "!")]
    [InlineData("403", "plan", true, Expired, false, true, "!")]
    [InlineData("401", "plan", false, Expired, false, true, "!")]
    [InlineData("404 not_found_error", "plan", true, NotVisible, false, true, "!")]
    [InlineData("404 not_found_error", "plan", false, NotVisible, false, true, "!")]
    [InlineData("500", "plan", true, null, false, false, "battery")]
    [InlineData("500", "plan", false, Unusable, true, false, "!")]
    [InlineData("200 web page", "plan", false, Unusable, true, false, "!")]
    [InlineData("no connection", "plan", true, null, false, false, "battery")]
    [InlineData("no connection", "plan", false, NoAnswer, true, false, "!")]
    [InlineData("timeout", "plan", false, NoAnswer, true, false, "!")]
    [InlineData("403 cut off", "plan", false, NoAnswer, true, false, "!")]
    public async Task EachFailedAnswer_ShowsItsCardAndItsIcon(
        string answer, string organization, bool afterAReading, string? card, bool offersRetry, bool offersSignIn, string icon)
    {
        var rig = Launch(Alice(organization == "API" ? ApiOnly : Plan));
        if (afterAReading)
        {
            await rig.RunScheduledPollAsync();
        }

        AnswerUsageWith(rig, answer);
        await rig.RunScheduledPollAsync();

        var panel = rig.Panel();
        Assert.Equal(card, CardOn(panel));
        Assert.Equal(card is not null, panel.HasFailureCard);
        Assert.Equal((offersRetry, offersSignIn), (panel.FailureCard?.CanRetry == true, panel.FailureCard?.CanSignIn == true));
        // The card stands above the numbers while there are any, and alone when there are none.
        Assert.Equal(
            rig.Usage.LatestReading is null ? FlyoutContentState.Failed : FlyoutContentState.Authenticated, panel.State);
        Assert.Equal(icon, rig.Icon());
    }

    private const string Region = "Claude isn't available in your region / Check your VPN. Retrying automatically.";
    private const string Blocked = "Claude is blocking this connection / This can happen on a VPN or shared network.";
    private const string NoPlan = "This organization has no plan usage / "
        + "It is an API organization. Sign in with your Pro or Max account, or remove this one in Settings.";
    private const string Expired = "Session expired / Please sign in again to continue.";
    private const string NotVisible = "This sign-in can no longer see this organization / "
        + "Sign in again if you still belong to it, or remove this account in Settings.";
    /// claude.ai answered with an error or something unreadable, so the user's connection works.
    private const string Unusable = "Unable to reach Claude / Claude did not answer as expected. Retrying automatically.";
    private const string NoAnswer = "Unable to reach Claude / Check your connection. Retrying automatically.";

    private static string? CardOn(FlyoutViewModel panel) =>
        panel.FailureCard is { } card ? $"{card.Title} / {card.Message}" : null;

    [Theory]
    [InlineData("API", null, AuthFailureKind.NoPlanUsage)]
    [InlineData("plan", null, AuthFailureKind.Session)]
    [InlineData("API", "403", AuthFailureKind.Session)]
    [InlineData("API", "no connection", AuthFailureKind.Session)]
    [InlineData("not listed", null, AuthFailureKind.Session)]
    public async Task A403ForAnOrganizationNobodyKnowsTheKindOf_IsSettledByAskingOnce(
        string organization, string? answerToTheLookup, AuthFailureKind reason)
    {
        // An entry from an earlier version, which stored no kind. Its own Cloudflare cookie is too old by
        // now, as after any restart, so a request that carried it would be stopped.
        var rig = Launch(Alice(capabilities: null) with
        {
            AllCookieHeader = "sessionKey=sk-ALICE; cf_clearance=cl-sk-ALICE; __cf_bm=old",
        });
        rig.Server.OnlyClearance = "cl-sk-ALICE";
        if (organization == "not listed")
        {
            rig.Server.Knows("sk-ALICE", "alice@example.com", "org-other");
        }
        rig.Server.Capabilities["org-a"] = organization == "API" ? ApiOnly : Plan;
        rig.Server.AnswersInstead = (path, _) =>
            path.EndsWith("/usage", StringComparison.Ordinal) ? FakeClaudeServer.Answer("403")
            : path == "/api/organizations" && answerToTheLookup is not null ? FakeClaudeServer.Answer(answerToTheLookup)
            : null;

        for (var i = 0; i < 4; i++)
        {
            await rig.RunScheduledPollAsync();
        }

        Assert.Equal(reason, rig.Usage.Refusal);
        Assert.Equal(1, Lookups(rig));
        Assert.All(rig.Server.Requests, r => Assert.Equal("sk-ALICE", r.SessionKey));
    }

    [Fact]
    public async Task A401_NeverAsksWhatTheOrganizationIs()
    {
        var rig = Launch(Alice(capabilities: null));
        AnswerUsageWith(rig, "401");

        await rig.RunScheduledPollAsync();

        Assert.True(rig.Usage.AuthFailed);
        Assert.Equal(0, Lookups(rig));
    }

    [Theory]
    [InlineData("a switch")]
    [InlineData("a sign-in")]
    public async Task WhatTheUserDoesWhileThatIsAsked_LeavesNothingOfTheOldAnswerBehind(string change)
    {
        using var log = new RecordingLog();
        var rig = Launch(Alice(capabilities: null), Bob());
        rig.Server.Capabilities["org-a"] = ApiOnly;
        AnswerUsageWith(rig, "403");
        Task? signIn = null;
        rig.Server.WhileAnswering = path =>
        {
            if (path != "/api/organizations")
            {
                return;
            }

            rig.Server.WhileAnswering = null;
            if (change == "a switch")
            {
                rig.Store.SwitchTo(rig.Store.Accounts[1].Id);
            }
            else
            {
                signIn = rig.Usage.SuspendPollingAsync();
            }
        };
        var published = 0;
        rig.Usage.StateChanged += (_, _) => published++;

        await rig.RunScheduledPollAsync();
        await (signIn ?? Task.CompletedTask);

        Assert.Equal(1, Lookups(rig));
        Assert.Equal((null, false, 0), (rig.Usage.Refusal, rig.Usage.IsFailing, rig.Usage.ConsecutiveFailures));
        Assert.Equal(0, published);
        Assert.Empty(log.Records("poll-failed"));
    }

    [Theory]
    [InlineData("no connection", AuthFailureKind.RegionUnavailable)]
    [InlineData("timeout", AuthFailureKind.RegionUnavailable)]
    [InlineData("no network", AuthFailureKind.RegionUnavailable)]
    [InlineData("500", null)]
    [InlineData("404", null)]
    [InlineData("200 web page", null)]
    [InlineData("Cloudflare check", AuthFailureKind.CloudflareBlock)]
    [InlineData("a switch", null)]
    public async Task ARegionBlock_LastsUntilClaudeAnswersSomethingElseOrAnotherAccountIsOpened(
        string next, AuthFailureKind? reason)
    {
        var rig = Launch(Alice(Plan), Bob());
        await rig.RunScheduledPollAsync();
        AnswerUsageWith(rig, "region block");
        await rig.RunScheduledPollAsync();
        Assert.Equal(AuthFailureKind.RegionUnavailable, rig.Usage.Refusal);

        if (next == "a switch")
        {
            rig.Store.SwitchTo(rig.Store.Accounts[1].Id);
        }
        else if (next == "no network")
        {
            rig.Network.IsAvailable = false;
            await rig.RunScheduledPollAsync();
            await rig.RunScheduledPollAsync();
        }
        else
        {
            AnswerUsageWith(rig, next);
            await rig.RunScheduledPollAsync();
        }

        Assert.Equal(reason, rig.Usage.Refusal);
        // Above the numbers, which stay unless another account was opened.
        Assert.Equal(
            reason switch
            {
                AuthFailureKind.RegionUnavailable => Region,
                AuthFailureKind.CloudflareBlock => Blocked,
                _ => null,
            },
            CardOn(rig.Panel()));
        Assert.Equal(next == "a switch", rig.Usage.LatestReading is null);
    }

    [Theory]
    [InlineData("region block", AuthFailureKind.RegionUnavailable)]
    [InlineData("Cloudflare check", AuthFailureKind.CloudflareBlock)]
    [InlineData("500", null)]
    [InlineData("no connection", null)]
    public async Task AFirstFailureIsPublishedAtOnce_AlthoughItIsNotCounted(string answer, AuthFailureKind? reason)
    {
        var rig = Launch(Alice(Plan));
        AnswerUsageWith(rig, answer);
        var published = 0;
        rig.Usage.StateChanged += (_, _) => published++;

        await rig.RunScheduledPollAsync();

        Assert.Equal((reason, true, 0), (rig.Usage.Refusal, rig.Usage.IsFailing, rig.Usage.ConsecutiveFailures));
        Assert.Equal(1, published);
        Assert.Equal((FlyoutContentState.Failed, "!"), (rig.Panel().State, rig.Icon()));

        AnswerUsageWith(rig, null);
        await rig.RunScheduledPollAsync();
        Assert.Equal((FlyoutContentState.Authenticated, "battery"), (rig.Panel().State, rig.Icon()));
        Assert.False(rig.Panel().HasFailureCard);
    }

    [Theory]
    [InlineData("region block")]
    [InlineData("Cloudflare check")]
    [InlineData("404 not_found_error")]
    [InlineData("500")]
    [InlineData("no connection")]
    public async Task AnExpiredSession_StaysExpiredWhenItsAccountIsOpenedAgain(string answer)
    {
        // claude.ai refuses a region, and Cloudflare a connection, before anybody looks at the session.
        // So none of these says that it works again.
        var rig = Launch(Alice(Plan), Bob());
        AnswerUsageWith(rig, "401");
        await rig.RunScheduledPollAsync();
        Assert.True(rig.Usage.AuthFailed);

        AnswerUsageWith(rig, answer);
        rig.ClickRow("alice@example.com");
        Assert.Equal(Expired, CardOn(rig.Panel())); // while it is asked about, too
        var asked = rig.Server.Requests.Count;
        await rig.RunScheduledPollAsync();

        Assert.Equal(asked + 1, rig.Server.Requests.Count);
        Assert.True(rig.Usage.AuthFailed);
        Assert.Equal((Expired, "!"), (CardOn(rig.Panel()), rig.Icon()));
        Assert.True(rig.Panel().FailureCard!.CanSignIn);
        Assert.False(rig.IsPollScheduled);
    }

    [Theory]
    [InlineData("a good answer")]
    [InlineData("a sign-in through the window")]
    [InlineData("a paste of the same session with its other cookies")]
    [InlineData("a paste of a new key, for an entry that has no other cookies")]
    [InlineData("a switch")]
    [InlineData("a switch to the same person's other organization")]
    public async Task AnExpiredSession_IsOverAfter(string change)
    {
        var alice = change.StartsWith("a paste of a new key", StringComparison.Ordinal)
            ? Alice(Plan) with { AllCookieHeader = null }
            : Alice(Plan);
        var other = change.EndsWith("other organization", StringComparison.Ordinal)
            ? SignInRig.Stored("alice@example.com", "sk-ALICE", "org-a2") // one sign-in, so one session
            : Bob();
        var rig = Launch(alice, other);
        rig.Server.Capabilities["org-a"] = Plan;
        AnswerUsageWith(rig, "401");
        await rig.RunScheduledPollAsync();
        Assert.True(rig.Usage.AuthFailed);

        AnswerUsageWith(rig, null);
        switch (change)
        {
            case "a good answer":
                rig.ClickRow("alice@example.com");
                await rig.RunScheduledPollAsync();
                Assert.NotNull(rig.Usage.LatestReading);
                break;
            case "a sign-in through the window":
                rig.Server.Knows("sk-ALICE2", "alice@example.com", "org-a");
                await rig.SignInThroughTheWindowAsync("sk-ALICE2");
                break;
            case "a paste of a new key, for an entry that has no other cookies":
                rig.Server.Knows("sk-ALICE2", "alice@example.com", "org-a");
                await rig.Paste.SignInAsync("sk-ALICE2");
                break;
            case "a switch":
            case "a switch to the same person's other organization":
                rig.Store.SwitchTo(rig.Store.Accounts[1].Id);
                break;
            default:
                await rig.Paste.SignInAsync("sessionKey=sk-ALICE; cf_clearance=cl-fresh; __cf_bm=fresh");
                break;
        }

        Assert.Equal((null, false), (rig.Usage.Refusal, rig.Usage.IsFailing));
        Assert.True(rig.IsPollScheduled);
    }

    [Theory]
    [InlineData("the start of the app")]
    [InlineData("a sign-in")]
    [InlineData("a switch")]
    public async Task WhileTheFirstRequestRuns_NothingHasFailedYet(string after)
    {
        var rig = Launch(Alice(Plan), Bob());
        if (after != "the start of the app")
        {
            AnswerUsageWith(rig, after == "a sign-in" ? "401" : "500");
            await rig.RunScheduledPollAsync();
            Assert.True(rig.Usage.IsFailing);
        }
        if (after == "a sign-in")
        {
            rig.Server.Knows("sk-ALICE2", "alice@example.com", "org-a");
            await rig.SignInThroughTheWindowAsync("sk-ALICE2");
        }
        else if (after == "a switch")
        {
            rig.Store.SwitchTo(rig.Store.Accounts[1].Id);
        }
        var asked = rig.Server.Requests.Count;
        var answer = new TaskCompletionSource();
        rig.Server.Holds = ($"/api/organizations/{(after == "a switch" ? "org-b" : "org-a")}/usage", answer.Task);
        AnswerUsageWith(rig, "500");

        var poll = await UntilItAsksAsync(rig, rig.RunScheduledPollAsync);

        Assert.Equal(asked + 1, rig.Server.Requests.Count); // it is on its way
        Assert.False(poll.IsCompleted);
        Assert.Equal((null, false), (rig.Usage.Refusal, rig.Usage.IsFailing));
        Assert.Equal((FlyoutContentState.Loading, "..."), (rig.Panel().State, rig.Icon()));

        answer.SetResult();
        await poll;
        Assert.Equal((FlyoutContentState.Failed, "!"), (rig.Panel().State, rig.Icon()));
    }

    [Fact]
    public async Task WithNoNetwork_TheSecondSkippedPollIsAFailure_AndTheFirstIsNot()
    {
        // Right after Windows starts the adapter is often a few seconds late.
        using var log = new RecordingLog();
        var rig = Launch(Alice(Plan));
        var published = 0;
        rig.Usage.StateChanged += (_, _) => published++;
        rig.Network.IsAvailable = false;

        await rig.RunScheduledPollAsync();
        Assert.Equal((FlyoutContentState.Loading, "...", 0), (rig.Panel().State, rig.Icon(), published));
        Assert.Empty(FailedPolls(log));

        await rig.RunScheduledPollAsync();
        await rig.RunScheduledPollAsync();
        Assert.Equal((NoAnswer, "!", 1), (CardOn(rig.Panel()), rig.Icon(), published));
        Assert.Equal(
            Enumerable.Repeat("reason: null, status: null, error: NoNetwork, consecutive_failures: 0", 2), FailedPolls(log));
        Assert.Equal(0, rig.Usage.ConsecutiveFailures); // the wait does not grow for this
        Assert.Empty(rig.Server.Requests);

        rig.Network.IsAvailable = true;
        await rig.RunScheduledPollAsync();
        Assert.Equal((FlyoutContentState.Authenticated, "battery"), (rig.Panel().State, rig.Icon()));
    }

    [Fact]
    public async Task TheCardAsksToCheckTheConnection_OnlyWhileThatCanBeTheReason()
    {
        var rig = Launch(Alice(Plan));
        AnswerUsageWith(rig, "500");
        await rig.RunScheduledPollAsync();
        Assert.Equal(Unusable, CardOn(rig.Panel()));

        rig.Network.IsAvailable = false;
        await rig.RunScheduledPollAsync();
        Assert.Equal(Unusable, CardOn(rig.Panel()));
        var published = 0;
        rig.Usage.StateChanged += (_, _) => published++;
        await rig.RunScheduledPollAsync();
        Assert.Equal((NoAnswer, 1), (CardOn(rig.Panel()), published));

        rig.Network.IsAvailable = true;
        await rig.RunScheduledPollAsync();
        Assert.Equal(Unusable, CardOn(rig.Panel()));
    }

    [Fact]
    public async Task SkippedPollsAreCountedInARow_AndAReadingStaysOnScreenThroughThem()
    {
        var rig = Launch(Alice(Plan), Bob());
        rig.Network.IsAvailable = false;
        await rig.RunScheduledPollAsync();
        rig.Network.IsAvailable = true;
        await rig.RunScheduledPollAsync();
        rig.Network.IsAvailable = false;

        await rig.RunScheduledPollAsync();
        Assert.False(rig.Usage.IsFailing); // the first since a poll got through

        await rig.RunScheduledPollAsync();
        Assert.True(rig.Usage.IsFailing);
        Assert.Equal((FlyoutContentState.Authenticated, "battery"), (rig.Panel().State, rig.Icon()));
        Assert.False(rig.Panel().HasFailureCard);

        rig.Store.SwitchTo(rig.Store.Accounts[1].Id);
        await rig.RunScheduledPollAsync();
        Assert.False(rig.Usage.IsFailing); // the first for this account
    }

    // MARK: - Asking again before the wait is over

    private static int UsageRequests(SignInRig rig) =>
        rig.Server.Requests.Count(r => r.Path.EndsWith("/usage", StringComparison.Ordinal));

    /// Runs a poll until its request for the usage has left, and hands back the rest of it.
    private static async Task<Task> UntilItAsksAsync(SignInRig rig, Func<Task> run)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Server.WhileAnswering = _ => asked.TrySetResult();
        var poll = run();
        await asked.Task;
        rig.Server.WhileAnswering = null;
        return poll;
    }

    /// Lets time pass, with the network up throughout, until this many failures have been counted.
    private static async Task FailAsync(SignInRig rig, string answer, int failures)
    {
        AnswerUsageWith(rig, answer);
        while (rig.Usage.ConsecutiveFailures < failures)
        {
            await rig.LetPassAsync(rig.NextPollIn);
        }
    }

    /// What a user or Windows does that can bring the next poll forward.
    private static void Ask(SignInRig rig, string how)
    {
        switch (how)
        {
            case "opening the panel": rig.Usage.RetryIfFailing(); break;
            case "Retry Now": rig.Usage.RetryNow(); break;
            case "an address change": rig.Network.RaiseAddressChanged(); break;
            default: throw new ArgumentOutOfRangeException(nameof(how), how, null);
        }
    }

    [Theory]
    [InlineData("no connection", 300)]
    [InlineData("region block", 1800)]
    [InlineData("500", 1800)]
    public async Task OpeningThePanelAfterTenFailures_AsksAtOnce(string answer, int wait)
    {
        var rig = Launch(Alice(Plan));
        await rig.LetPassAsync(TimeSpan.Zero);
        await FailAsync(rig, answer, failures: 10);
        Assert.Equal(TimeSpan.FromSeconds(wait), rig.NextPollIn);
        await rig.LetPassAsync(TimeSpan.FromMinutes(1));
        var asked = UsageRequests(rig);

        AnswerUsageWith(rig, null); // the VPN is back
        rig.Usage.RetryIfFailing();
        await rig.LetPassAsync(TimeSpan.Zero);

        Assert.Equal(asked + 1, UsageRequests(rig));
        Assert.False(rig.Usage.IsFailing);
        Assert.Equal(TimeSpan.FromMinutes(2), rig.NextPollIn);
    }

    [Theory]
    // what happens, how many seconds after the last request, and how many seconds later the next one goes
    // out, which without it is 300 seconds after the last one
    [InlineData("opening the panel", 3, 12)]
    [InlineData("opening the panel", 15, 0)]
    [InlineData("Retry Now", 3, 0)]
    [InlineData("an address change", 3, 57)]
    [InlineData("an address change", 58, 5)]
    [InlineData("an address change", 200, 5)]
    [InlineData("an address change", 298, 2)]
    public async Task TheNextPollComesSooner_ButNotRightAfterTheLastRequest(string how, int after, int next)
    {
        var rig = Launch(Alice(Plan));
        await FailAsync(rig, "500", failures: 3);
        await rig.LetPassAsync(TimeSpan.FromSeconds(after));

        Ask(rig, how);

        Assert.Equal(TimeSpan.FromSeconds(next), rig.NextPollIn);
    }

    [Fact]
    public async Task ABurstOfAddressChanges_SendsOneRequest_FiveSecondsAfterTheFirst()
    {
        var rig = Launch(Alice(Plan));
        await FailAsync(rig, "no connection", failures: 3);
        await rig.LetPassAsync(TimeSpan.FromSeconds(70));
        var asked = UsageRequests(rig);

        for (var second = 0; second < 5; second++)
        {
            rig.Network.RaiseAddressChanged();
            Assert.Equal(asked, UsageRequests(rig));
            await rig.LetPassAsync(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(asked + 1, UsageRequests(rig));
        await rig.LetPassAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(asked + 1, UsageRequests(rig));
    }

    [Theory]
    [InlineData("an address change", 9, 11)]
    [InlineData("opening the panel", 38, 41)]
    public async Task TenMinutesOfFailureWithOneOfTheseEverySecond_StaysAtAFewRequests(string how, int least, int most)
    {
        var rig = Launch(Alice(Plan));
        await FailAsync(rig, "no connection", failures: 10);
        var asked = UsageRequests(rig);

        for (var second = 0; second < 600; second++)
        {
            Ask(rig, how);
            await rig.LetPassAsync(TimeSpan.FromSeconds(1));
        }

        Assert.InRange(UsageRequests(rig) - asked, least, most);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("no connection")]
    public async Task ANetworkThatComesAndGoes_IsAskedAtOnceAndThenOnlyAFewTimes(string? answer)
    {
        // A bad cable or a weak Wi-Fi can do this for as long as it is in use.
        var rig = Launch(Alice(Plan));
        AnswerUsageWith(rig, answer);
        await rig.LetPassAsync(TimeSpan.FromMinutes(1));
        var asked = UsageRequests(rig);

        rig.Network.IsAvailable = false;
        rig.Network.IsAvailable = true;
        await rig.LetPassAsync(TimeSpan.Zero);
        Assert.Equal(asked + 1, UsageRequests(rig));

        for (var second = 0; second < 600; second++)
        {
            rig.Network.IsAvailable = !rig.Network.IsAvailable;
            await rig.LetPassAsync(TimeSpan.FromSeconds(1));
        }

        Assert.InRange(UsageRequests(rig) - asked, 30, 41);
    }

    [Fact]
    public async Task WithoutANetwork_NothingIsTriedSooner_SoThatTheLogDoesNotFill()
    {
        using var log = new RecordingLog();
        var rig = Launch(Alice(Plan));
        rig.Network.IsAvailable = false;
        await rig.LetPassAsync(TimeSpan.FromMinutes(2));
        Assert.Single(FailedPolls(log));

        for (var second = 0; second < 600; second++)
        {
            Ask(rig, "opening the panel");
            Ask(rig, "Retry Now");
            Ask(rig, "an address change");
            await rig.LetPassAsync(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(6, FailedPolls(log).Length); // one every 2 minutes
    }

    [Theory]
    [InlineData("opening the panel", -5, 0)]
    [InlineData("opening the panel", 5, 0)]
    [InlineData("Retry Now", -5, 0)]
    [InlineData("Retry Now", 5, 0)]
    [InlineData("an address change", -5, 5)]
    [InlineData("an address change", 5, 5)]
    public async Task AskingSooner_IsNotPutOffByAClockThatWasSet(string how, int hours, int next)
    {
        // Windows sets a wrong clock right as soon as it has a connection, so just when these happen.
        var rig = Launch(Alice(Plan));
        await FailAsync(rig, "500", failures: 3);
        await rig.LetPassAsync(TimeSpan.FromSeconds(100));

        rig.SetPcClock(TimeSpan.FromHours(hours));
        Ask(rig, how);

        Assert.Equal(TimeSpan.FromSeconds(next), rig.NextPollIn);
    }

    [Theory]
    [InlineData("opening the panel", 0)]
    [InlineData("Retry Now", 0)]
    [InlineData("an address change", 5)]
    public async Task AfterASleepThatWindowsDidNotReport_AskingSoonerStillSendsOneRequest(string how, int next)
    {
        var rig = Launch(Alice(Plan));
        await FailAsync(rig, "500", failures: 10);
        await rig.LetPassAsync(TimeSpan.FromMinutes(1));
        var asked = UsageRequests(rig);
        rig.Sleep(TimeSpan.FromHours(8));
        Assert.Equal(TimeSpan.FromMinutes(29), rig.NextPollIn);

        Ask(rig, how);
        await rig.LetPassAsync(TimeSpan.FromSeconds(next));

        Assert.Equal(asked + 1, UsageRequests(rig));
    }

    [Fact]
    public async Task AnAddressChange_NeverPutsOffAPollThatIsJustDue()
    {
        // A PC that wakes up reports that and gets its addresses at the same moment, and a real timer calls a
        // few milliseconds late.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi { UsageBehavior = _ => throw new HttpRequestExceptionLike() };
        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);
        clock.Fire();
        await service.WaitForRearmAfterFireAsync();
        clock.Advance(TimeSpan.FromSeconds(20));
        service.HandleResume();
        var due = clock.Due;

        clock.Advance(TimeSpan.FromMilliseconds(15));
        net.RaiseAddressChanged();

        Assert.Equal(due, clock.Due);
    }

    [Theory]
    [InlineData("the timer was set again", 1)]
    [InlineData("polling has stopped", 0)]
    public async Task ATimerCallThatComesAfter_SendsNothing(string after, int requests)
    {
        // A real timer calls from another thread, and that call can be on its way by then.
        var clock = new FakeClock();
        var api = new FakeApi();
        using var service = new UsageService(api, new FakeNetwork { IsAvailable = true }, clock);
        service.StartPolling(Org);
        var late = clock.Callback;

        if (after == "the timer was set again")
        {
            service.HandleResume();
        }
        else
        {
            service.StopPolling();
        }
        late();
        clock.Fire();
        await service.WaitForRearmAfterFireAsync();

        Assert.Equal(requests, api.UsageCallCount);
    }

    [Theory]
    [InlineData("opening the panel")]
    [InlineData("Retry Now")]
    [InlineData("an address change")]
    public async Task AskingSooner_NeverForgivesTheNextFailure(string how)
    {
        // Otherwise a user who keeps opening the panel would keep the waits from growing.
        var rig = Launch(Alice(Plan));
        AnswerUsageWith(rig, "500");
        await rig.LetPassAsync(TimeSpan.Zero);
        Assert.Equal((true, 0), (rig.Usage.IsFailing, rig.Usage.ConsecutiveFailures)); // the first is not counted

        for (var failures = 1; failures <= 10; failures++)
        {
            await rig.LetPassAsync(TimeSpan.FromSeconds(60));
            Ask(rig, how);
            Assert.InRange(rig.NextPollIn, TimeSpan.Zero, TimeSpan.FromSeconds(5));
            await rig.LetPassAsync(rig.NextPollIn);
            Assert.Equal(failures, rig.Usage.ConsecutiveFailures);
        }

        Assert.Equal(TimeSpan.FromMinutes(30), rig.NextPollIn);
    }

    [Theory]
    [InlineData("the last request worked")]
    [InlineData("the session has ended")]
    [InlineData("a sign-in is running")]
    [InlineData("no account is left")]
    public async Task NothingIsAskedSooner_When(string reason)
    {
        var rig = Launch(Alice(Plan));
        await rig.LetPassAsync(TimeSpan.Zero);
        switch (reason)
        {
            case "the session has ended":
                AnswerUsageWith(rig, "401");
                await rig.LetPassAsync(TimeSpan.FromMinutes(2));
                break;
            case "a sign-in is running":
                await FailAsync(rig, "500", failures: 3);
                await rig.Usage.SuspendPollingAsync();
                break;
            case "no account is left":
                await FailAsync(rig, "500", failures: 3);
                rig.Usage.ClearAccount();
                break;
        }
        var asked = rig.Server.Requests.Count;

        for (var i = 0; i < 50; i++)
        {
            rig.Usage.RetryIfFailing();
            rig.Usage.RetryNow();
            rig.Network.RaiseAddressChanged();
            await rig.LetPassAsync(TimeSpan.FromSeconds(2));
        }

        Assert.Equal(asked, rig.Server.Requests.Count);
        Assert.Equal(reason == "the last request worked", rig.IsPollScheduled); // 20 seconds from now
    }

    [Fact]
    public async Task WhileARequestRuns_NothingIsAskedBesideItOrRightAfterIt()
    {
        var rig = Launch(Alice(Plan));
        await FailAsync(rig, "500", failures: 3);
        var answer = new TaskCompletionSource();
        rig.Server.Holds = ("/api/organizations/org-a/usage", answer.Task);
        var asked = UsageRequests(rig);
        var poll = await UntilItAsksAsync(rig, rig.RunScheduledPollAsync);

        rig.Usage.RetryIfFailing();
        rig.Usage.RetryNow();
        rig.Network.RaiseAddressChanged();

        Assert.False(rig.IsPollScheduled);
        answer.SetResult();
        await poll;
        Assert.Equal(asked + 1, UsageRequests(rig));
        Assert.Equal(TimeSpan.FromMinutes(5), rig.NextPollIn);
    }

    [Fact]
    public async Task WhileARequestRuns_RetryNowIsOff_AndItIsOnAgainWhenThatFails()
    {
        // Pressed again it would do nothing, and that would look as if the app had not noticed.
        var rig = Launch(Alice(Plan));
        AnswerUsageWith(rig, "500");
        await rig.LetPassAsync(TimeSpan.Zero);
        Assert.True(rig.Panel().FailureCard!.IsRetryEnabled);
        var answer = new TaskCompletionSource();
        rig.Server.Holds = ("/api/organizations/org-a/usage", answer.Task);
        var published = 0;
        rig.Usage.StateChanged += (_, _) => published++;

        rig.Usage.RetryNow();
        var poll = await UntilItAsksAsync(rig, () => rig.LetPassAsync(TimeSpan.Zero));

        var card = rig.Panel().FailureCard;
        Assert.NotNull(card); // the reason stays up meanwhile
        Assert.Equal((true, false), (card.CanRetry, card.IsRetryEnabled));
        Assert.Equal(1, published); // so a panel that is open shows it

        answer.SetResult();
        await poll;
        Assert.True(rig.Panel().FailureCard!.IsRetryEnabled);
        Assert.Equal(2, published);
    }

    [Theory]
    [InlineData("opening the panel")]
    [InlineData("opening another account")]
    [InlineData("removing every account")]
    [InlineData("starting a sign-in")]
    public async Task WhileWindowsLooksForAProxy_TheAppDoesNotHangOn(string what)
    {
        // The request starts with that search, which can take seconds and does not let anything else run.
        var rig = Launch(Alice(Plan), Bob());
        await FailAsync(rig, "500", failures: 3);
        var searching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var found = new ManualResetEventSlim();
        rig.Server.WhileConnecting = _ =>
        {
            searching.TrySetResult();
            found.Wait();
        };
        var poll = Task.Run(rig.RunScheduledPollAsync);
        await searching.Task;

        try
        {
            await Task.Run(() =>
            {
                switch (what)
                {
                    case "opening the panel": rig.Usage.RetryIfFailing(); break;
                    case "opening another account": rig.Store.SwitchTo(rig.Store.Accounts[1].Id); break;
                    case "removing every account":
                        rig.Store.RemoveAccount(rig.Store.Accounts[1].Id);
                        rig.Store.RemoveAccount(rig.Store.Accounts[0].Id);
                        break;
                    case "starting a sign-in": _ = rig.Usage.SuspendPollingAsync(); break;
                }
            }).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            found.Set();
        }
        await poll;
    }

    [Fact]
    public async Task APollThatTakesItsTimeBeforeItsRequest_DoesNotHoldUpTheApp()
    {
        // The request itself starts on another thread. Everything the poll does before that is meant here, such
        // as asking Windows for the network, or a transport that has something to do first.
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var ready = new ManualResetEventSlim();
        var api = new FakeApi
        {
            BeforeTheRequest = () =>
            {
                preparing.TrySetResult();
                ready.Wait();
            },
        };
        var clock = new FakeClock();
        using var service = new UsageService(api, new FakeNetwork { IsAvailable = true }, clock);
        service.StartPolling(Org);
        var poll = Task.Run(clock.Fire);
        await preparing.Task;

        try
        {
            await Task.Run(() => service.SwitchAccount("org-2")).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            ready.Set();
        }
        await poll;
    }

    [Theory]
    [InlineData("window")]
    [InlineData("paste")]
    public void WhileWindowsLooksForAProxy_TheAppDoesNotHangOnTheRequestsOfASignIn(string route)
    {
        // Each of them starts with that search. Here it lasts until the UI thread has taken another turn. In
        // Bob's organization there is an entry nobody is named on, so claude.ai is asked about that one too.
        var rig = Launch(Alice(Plan), SignInRig.Stored("Account 2", "sk-OLD", "org-b"));
        rig.Server.Knows("sk-OLD", "bob@example.com", "org-b");
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-b");
        var ui = new DispatcherTurns();
        var searches = new ConcurrentQueue<(string Path, bool AppAnswered)>();
        rig.Server.WhileConnecting = path => searches.Enqueue((path, ui.TakesAnotherTurn(TimeSpan.FromSeconds(5))));

        var signIn = Task.CompletedTask;
        ui.Run(() => signIn = rig.SignInAsync(route, "sk-BOB"));
        ui.RunUntil(signIn);

        Assert.True(rig.SignedIn);
        Assert.Equal(
            new[] { ("/api/organizations", true), ("/api/account", true), ("/api/account", true) }, searches);
    }

    [Fact]
    public async Task ARetryThatIsCutOffWithoutAnAnswer_LeavesRetryNowOn()
    {
        // The computer wakes up and drops the request that was out, and the network is not back yet.
        var rig = Launch(Alice(Plan));
        AnswerUsageWith(rig, "500");
        await rig.LetPassAsync(TimeSpan.Zero);
        var answer = new TaskCompletionSource();
        rig.Server.Holds = ("/api/organizations/org-a/usage", answer.Task);
        rig.Usage.RetryNow();
        var poll = await UntilItAsksAsync(rig, () => rig.LetPassAsync(TimeSpan.Zero));
        var enabledWhenPublished = new List<bool>();
        rig.Usage.StateChanged += (_, _) => enabledWhenPublished.Add(rig.Panel().FailureCard!.IsRetryEnabled);

        rig.Network.IsAvailable = false;
        rig.Usage.HandleResume();
        answer.SetResult();
        await poll;

        Assert.True(enabledWhenPublished.LastOrDefault());
    }

    [Theory]
    // what 12 polls in a row came to, what the 13th comes to, the wait after that
    [InlineData("no connection", "no connection", 300)]
    [InlineData("timeout", "timeout", 300)]
    [InlineData("500", "500", 1800)]
    [InlineData("500", "timeout", 300)]
    [InlineData("no connection", "500", 1800)]
    [InlineData("no connection", "region block", 1800)]
    public async Task TheWaitGrowsPastFiveMinutes_OnlyWhileClaudeAnswers(string before, string last, int wait)
    {
        var rig = Launch(Alice(Plan));
        await FailAsync(rig, before, failures: 12);

        await FailAsync(rig, last, failures: 13);

        Assert.Equal(TimeSpan.FromSeconds(wait), rig.NextPollIn);
    }

    [Fact]
    public async Task AFinishedPollOfTheAccountBefore_LeavesTheFirstPollOfTheNewOneAlone()
    {
        var rig = Launch(Alice(Plan), Bob());
        var answer = new TaskCompletionSource();
        rig.Server.Holds = ("/api/organizations/org-a/usage", answer.Task);
        var poll = await UntilItAsksAsync(rig, rig.RunScheduledPollAsync);
        rig.Store.SwitchTo(rig.Store.Accounts[1].Id);

        answer.SetResult();
        await poll;

        Assert.True(rig.IsPollScheduled);
        Assert.Equal(TimeSpan.Zero, rig.NextPollIn); // not after one wait of the other's
    }

    // MARK: - Clicking an account's row on the panel

    [Theory]
    // what became of the request for Alice's usage, the card
    [InlineData("a good answer", null)]
    [InlineData("still running", null)]
    [InlineData("no connection", NoAnswer)]
    [InlineData("500", Unusable)]
    [InlineData("region block", Region)]
    [InlineData("Cloudflare check", Blocked)]
    [InlineData("403", NoPlan)]
    [InlineData("404 not_found_error", NotVisible)]
    [InlineData("401", Expired)]
    public async Task WhateverIsWrongWithTheOpenAccount_AnotherOneCanBeOpened(string answer, string? card)
    {
        var rig = Launch(
            Alice(answer == "403" ? ApiOnly : Plan), Bob(), SignInRig.Stored("cat@example.com", "sk-CAT", "org-c"));
        rig.Server.UsageOf["org-b"] = UsageAnswers.Json(UsageAnswers.NoFiveHourLimit);
        var release = new TaskCompletionSource();
        rig.Server.Holds = ("/api/organizations/org-a/usage", release.Task);
        if (answer != "still running")
        {
            release.SetResult();
        }
        AnswerUsageWith(rig, answer is "a good answer" or "still running" ? null : answer);
        var poll = await UntilItAsksAsync(rig, rig.RunScheduledPollAsync);
        if (answer != "still running")
        {
            await poll;
        }

        var panel = rig.Panel();
        Assert.Equal(card, CardOn(panel));
        Assert.Equal(
            new[] { "alice@example.com", "bob@example.com", "cat@example.com" }, panel.AccountRows.Select(r => r.DisplayName));
        Assert.Equal((true, true), (panel.ShowAddAccountRow, panel.ShowFooter));

        AnswerUsageWith(rig, null);
        rig.ClickRow("bob@example.com");
        release.TrySetResult(); // Alice's answer comes too late
        await poll;
        await rig.RunScheduledPollAsync();

        Assert.Equal("bob@example.com", rig.Store.ActiveAccount!.Email);
        Assert.Equal((null, WeeklyDial, "battery"), Shown(rig));
    }

    [Theory]
    [InlineData("region block", Region)]
    [InlineData("Cloudflare check", Blocked)]
    [InlineData("403", NoPlan)]
    [InlineData("500", null)]
    [InlineData("no connection", null)]
    public async Task WhileTheOpenAccountFails_ItsRowAsksAgain_AndKeepsTheNumbersAndTheFailureCount(string answer, string? card)
    {
        var rig = Launch(Alice(answer == "403" ? ApiOnly : Plan), Bob());
        await rig.LetPassAsync(TimeSpan.Zero);
        await FailAsync(rig, answer, failures: 4);
        await rig.LetPassAsync(TimeSpan.FromMinutes(1));
        var asked = UsageRequests(rig);

        rig.ClickRow("alice@example.com");

        Assert.Equal((card, BothDials), (CardOn(rig.Panel()), Shown(rig).Dials));
        Assert.Equal(4, rig.Usage.ConsecutiveFailures);
        await rig.LetPassAsync(TimeSpan.Zero);
        Assert.Equal(asked + 1, UsageRequests(rig));
        Assert.Equal(5, rig.Usage.ConsecutiveFailures); // this one is not forgiven either
        Assert.Equal((card, BothDials), (CardOn(rig.Panel()), Shown(rig).Dials));
    }

    [Fact]
    public async Task WhileTheOpenAccountWorks_ItsRowDoesNothing()
    {
        var rig = Launch(Alice(Plan), Bob());
        await rig.LetPassAsync(TimeSpan.FromSeconds(30));
        var asked = rig.Server.Requests.Count;

        rig.ClickRow("alice@example.com");

        Assert.Equal((null, BothDials, "battery"), Shown(rig));
        Assert.Equal(TimeSpan.FromSeconds(90), rig.NextPollIn);
        Assert.Equal(asked, rig.Server.Requests.Count);
    }

    [Fact]
    public async Task ASecondClickOnTheRowOfAnAccountThatIsLoading_LeavesItsRequestAlone()
    {
        var rig = Launch(Alice(Plan), Bob());
        await rig.LetPassAsync(TimeSpan.Zero);
        var release = new TaskCompletionSource();
        rig.Server.Holds = ("/api/organizations/org-b/usage", release.Task);
        rig.ClickRow("bob@example.com");
        var poll = await UntilItAsksAsync(rig, () => rig.LetPassAsync(TimeSpan.Zero));
        Assert.Equal(FlyoutContentState.Loading, rig.Panel().State);
        var asked = UsageRequests(rig);

        rig.ClickRow("bob@example.com");
        release.SetResult();
        await poll;

        Assert.Equal((null, BothDials, "battery"), Shown(rig));
        Assert.Equal(asked, UsageRequests(rig));
    }

    // MARK: - A failed answer on an account without a 5-hour limit, or without any

    private const string BothDials = "Session 90%, Weekly 80%"; // what the server says when a test does not
    private const string WeeklyDial = "Weekly 5%";
    private const string NoLimits = "Claude is not reporting usage limits for this account.";

    /// What the user sees: the failure card, the dials or the card in place of them, and the icon.
    private static (string? Card, string Dials, string Icon) Shown(SignInRig rig)
    {
        var panel = rig.Panel();
        var dials = new List<string>();
        if (panel.ShowBothDials)
        {
            dials.Add($"Session {panel.SessionCard!.PercentLabel}, Weekly {panel.WeeklyCard!.PercentLabel}");
        }
        if (panel.ShowWeeklyOnly) dials.Add($"Weekly {panel.WeeklyCard!.PercentLabel}");
        if (panel.ShowNoPlanLimits) dials.Add(FlyoutViewModel.NoPlanLimitsText);
        return (CardOn(panel), string.Join(" and ", dials), rig.Icon());
    }

    [Theory]
    // the last good answer, the one after it, the card, what stays below it, icon, tooltip
    [InlineData(UsageAnswers.NoFiveHourLimit, "region block", Region, WeeklyDial, "battery", "Claude Battery - Weekly 5%")]
    [InlineData(UsageAnswers.NoFiveHourLimit, "Cloudflare check", Blocked, WeeklyDial, "battery", "Claude Battery - Weekly 5%")]
    [InlineData(UsageAnswers.NoFiveHourLimit, "404 not_found_error", NotVisible, "", "!", "Claude Battery")]
    [InlineData(UsageAnswers.Enterprise, "region block", Region, NoLimits, "-", "Claude Battery - No usage limits reported")]
    [InlineData(UsageAnswers.Enterprise, "Cloudflare check", Blocked, NoLimits, "-", "Claude Battery - No usage limits reported")]
    [InlineData(UsageAnswers.Enterprise, "500", null, NoLimits, "-", "Claude Battery - No usage limits reported")]
    // The user has to act on these two, so the icon is "!" whatever is kept below.
    [InlineData(UsageAnswers.Enterprise, "403", NoPlan, NoLimits, "!", "Claude Battery - No usage limits reported")]
    [InlineData(UsageAnswers.Enterprise, "401", Expired, "", "!", "Claude Battery")]
    public async Task AReadingKeptThroughAFailure_StillShowsOnlyTheLimitsItHas(
        string lastGood, string answer, string? card, string below, string icon, string tooltip)
    {
        var rig = Launch(Alice(answer == "403" ? ApiOnly : Plan));
        rig.Server.UsageOf["org-a"] = UsageAnswers.Json(lastGood);
        await rig.RunScheduledPollAsync();

        AnswerUsageWith(rig, answer);
        await rig.RunScheduledPollAsync();

        Assert.Equal((card, below, icon), Shown(rig));
        Assert.Equal(tooltip, App.BuildTooltip(rig.Usage.LatestReading, countdown: ""));
    }

    [Theory]
    [InlineData("its account is opened again")]
    [InlineData("a sign-in")]
    public async Task AnAnswerWithoutLimits_IsAGoodAnswer_AndEndsAnExpiredSession(string after)
    {
        var rig = Launch(Alice(Plan));
        rig.Server.Capabilities["org-a"] = Plan;
        await rig.RunScheduledPollAsync();
        Assert.Equal((null, BothDials, "battery"), Shown(rig));
        AnswerUsageWith(rig, "401");
        await rig.RunScheduledPollAsync();
        Assert.Equal((Expired, "", "!"), Shown(rig));

        AnswerUsageWith(rig, null);
        rig.Server.UsageOf["org-a"] = UsageAnswers.Json(UsageAnswers.Enterprise);
        if (after == "a sign-in")
        {
            rig.Server.Knows("sk-ALICE2", "alice@example.com", "org-a");
            await rig.SignInThroughTheWindowAsync("sk-ALICE2");
        }
        else
        {
            rig.Store.SwitchTo(rig.Store.ActiveAccountId!.Value);
        }
        await rig.RunScheduledPollAsync();

        Assert.Equal((null, NoLimits, "-"), Shown(rig));
        Assert.Equal((null, false), (rig.Usage.Refusal, rig.Usage.IsFailing));
        Assert.True(rig.IsPollScheduled);
    }

    [Theory]
    [InlineData("region block", Region, true)]
    [InlineData("region block", Region, false)]
    [InlineData("Cloudflare check", Blocked, true)]
    [InlineData("Cloudflare check", Blocked, false)]
    public async Task OpeningAnAccountWithOtherLimitsDuringABlock_LeavesNothingOfTheFirstOneOnScreen(
        string block, string card, bool fromOneWithAFiveHourLimit)
    {
        var rig = Launch(Alice(Plan), Bob());
        rig.Server.UsageOf[fromOneWithAFiveHourLimit ? "org-b" : "org-a"] = UsageAnswers.Json(UsageAnswers.NoFiveHourLimit);
        var (first, second) = fromOneWithAFiveHourLimit ? (BothDials, WeeklyDial) : (WeeklyDial, BothDials);
        await rig.RunScheduledPollAsync();
        AnswerUsageWith(rig, block);
        await rig.RunScheduledPollAsync();
        Assert.Equal((card, first, "battery"), Shown(rig));

        rig.Store.SwitchTo(rig.Store.Accounts[1].Id);
        Assert.Equal((null, "", "..."), Shown(rig)); // nobody has asked about this one yet

        await rig.RunScheduledPollAsync();
        Assert.Equal((card, "", "!"), Shown(rig));

        AnswerUsageWith(rig, null);
        await rig.RunScheduledPollAsync();
        Assert.Equal((null, second, "battery"), Shown(rig));
    }

    // MARK: - Credits, which are asked for after the usage

    [Fact]
    public async Task CreditsFetch_ReturnsNull_DegradesToNull_WithoutFailingPoll()
    {
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        // GetCreditsAsync returns null (the U3 contract swallows non-2xx/decode internally).
        var api = new FakeApi { CreditsBehavior = _ => null };

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);
        await service.PollUsageAsync(CancellationToken.None);

        Assert.NotNull(service.LatestUsage);            // poll still succeeds
        Assert.Null(service.LatestUsage!.Credits);      // credits absent
        Assert.Equal(0, service.ConsecutiveFailures);   // not a failure
    }

    [Fact]
    public async Task CreditsFetch_Throws_DoesNotSinkThePoll()
    {
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi { CreditsBehavior = _ => throw new HttpRequestExceptionLike() };

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);
        await service.PollUsageAsync(CancellationToken.None);

        Assert.NotNull(service.LatestUsage);
        Assert.Equal(0, service.ConsecutiveFailures);
    }

    private const string Balance = "/api/organizations/org-a/prepaid/credits";

    [Theory]
    [InlineData("nothing")]
    [InlineData("a switch")]
    [InlineData("a sign-in")]
    public async Task ASlowBalance_DoesNotHoldBackTheReading_AndWhatComesAfterAChangeIsDropped(string meanwhile)
    {
        var rig = Launch(Alice(Plan), Bob());
        var answer = new TaskCompletionSource();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Server.Holds = (Balance, answer.Task);
        rig.Server.WhileAnswering = path =>
        {
            if (path == Balance) asked.TrySetResult();
        };
        rig.Server.AnswersInstead = (path, _) => path == Balance ? FakeClaudeServer.Answer("a balance of $5") : null;

        var poll = rig.RunScheduledPollAsync();
        await asked.Task;

        Assert.False(poll.IsCompleted);
        Assert.Equal((null, BothDials, "battery"), Shown(rig));
        Assert.NotNull(rig.Usage.LastSuccessfulFetch);
        Assert.Null(rig.Usage.LatestUsage!.Credits);

        Task? signIn = null;
        if (meanwhile == "a switch")
        {
            rig.Store.SwitchTo(rig.Store.Accounts[1].Id);
        }
        else if (meanwhile == "a sign-in")
        {
            signIn = rig.Usage.SuspendPollingAsync();
            Assert.False(signIn.IsCompleted); // that request reads the cookies too
        }
        var published = 0;
        rig.Usage.StateChanged += (_, _) => published++;
        answer.SetResult();
        await poll;
        await (signIn ?? Task.CompletedTask);

        Assert.Equal(meanwhile == "nothing" ? 5 : null, rig.Usage.LatestUsage?.Credits?.BalanceMajor);
        Assert.Equal(meanwhile == "nothing" ? 1 : 0, published);
        Assert.Equal(meanwhile == "a switch", rig.Usage.LatestReading is null);
    }

    [Theory]
    [InlineData("500")]
    [InlineData("403")]
    [InlineData("no connection")]
    [InlineData("timeout")]
    [InlineData("200 web page")]
    public async Task ABalanceThatCannotBeRead_LeavesTheLastOne_ForThisAccountOnly(string answer)
    {
        var rig = Launch(Alice(Plan), Bob());
        var balance = "a balance of $5";
        rig.Server.AnswersInstead = (path, _) =>
            path.EndsWith("/prepaid/credits", StringComparison.Ordinal) ? FakeClaudeServer.Answer(balance) : null;
        await rig.RunScheduledPollAsync();
        Assert.Equal(5, rig.Usage.LatestUsage!.Credits!.BalanceMajor);

        balance = answer;
        rig.Server.UsageOf["org-a"] = """{ "five_hour": { "utilization": 30 }, "seven_day": { "utilization": 40 } }""";
        var balances = new List<double?>();
        rig.Usage.StateChanged += (_, _) => balances.Add(rig.Usage.LatestUsage?.Credits?.BalanceMajor);
        await rig.RunScheduledPollAsync();
        Assert.Equal(70, rig.Usage.LatestUsage!.SessionRemaining); // a new reading
        Assert.Equal(new double?[] { 5 }, balances); // and the balance was there all the time

        rig.Store.SwitchTo(rig.Store.Accounts[1].Id);
        await rig.RunScheduledPollAsync();
        Assert.NotNull(rig.Usage.LatestUsage);
        Assert.Null(rig.Usage.LatestUsage.Credits);
    }

    [Fact]
    public async Task ABalanceThatWasUsedUp_Goes()
    {
        var rig = Launch(Alice(Plan));
        var balance = "a balance of $5";
        rig.Server.AnswersInstead = (path, _) => path == Balance ? FakeClaudeServer.Answer(balance) : null;
        await rig.RunScheduledPollAsync();

        balance = "a balance of $0";
        await rig.RunScheduledPollAsync();

        Assert.Null(rig.Usage.LatestUsage!.Credits);
    }

    // MARK: - Switch / cancellation concurrency

    [Fact]
    public async Task SwitchAccount_ClearsPriorState()
    {
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi();

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);
        await service.PollUsageAsync(CancellationToken.None);
        Assert.NotNull(service.LatestUsage);

        service.SwitchAccount("org-other");
        Assert.Null(service.LatestUsage);
        Assert.Null(service.LastSuccessfulFetch);
        Assert.Equal(0, service.ConsecutiveFailures);
        Assert.False(service.AuthFailed);
    }

    [Fact]
    public async Task SupersededGeneration_LateAuthResponse_IsDiscarded_DoesNotSetAuthFailed()
    {
        // A poll whose token is cancelled mid-flight (the account-switch token bump) must discard
        // its late response - even a 401 - so it can never set authFailed on the new account.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        using var cts = new CancellationTokenSource();
        var api = new FakeApi
        {
            UsageBehavior = _ =>
            {
                cts.Cancel();                       // the switch supersedes this generation
                throw new ClaudeAuthException(401); // the late, now-irrelevant response
            },
        };

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);

        await service.PollUsageAsync(cts.Token);

        Assert.False(service.AuthFailed); // a cancelled generation never mutates state
        Assert.Null(service.LatestUsage);
    }

    // MARK: - Generation guard (U2): a superseded poll never writes onto the new account

    [Fact]
    public async Task SupersededByGenerationBump_SuccessWrite_IsDiscarded_NotWrittenOntoNewAccount()
    {
        // A generation-N poll passes its cancellation check, then a switch to account B bumps the
        // generation mid-flight; the success continuation must NOT publish A's snapshot onto B.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var generation = 5;
        var api = new FakeApi
        {
            UsageBehavior = _ =>
            {
                generation = 6; // the switch to B lands while this poll is in flight
                return new UsageApiResponse
                {
                    Limits = new[]
                    {
                        new UsageLimit { Kind = "session", Percent = 10 },
                        new UsageLimit { Kind = "weekly_all", Percent = 20 },
                    },
                };
            },
        };

        using var service = new UsageService(api, net, clock, () => generation);
        service.StartPolling(Org);

        await service.PollUsageAsync(CancellationToken.None);

        Assert.Null(service.LatestUsage);              // superseded success write discarded
        Assert.Null(service.LastSuccessfulFetch);
        Assert.Equal(0, service.ConsecutiveFailures);
    }

    [Fact]
    public async Task SupersededByGenerationBump_AuthFailure_DoesNotSetAuthFailedOnNewAccount()
    {
        // The token is NOT cancelled here - only the AccountStore generation advanced. A token-only
        // guard would miss this and flag the new account; the generation guard discards the 401.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var generation = 1;
        var api = new FakeApi
        {
            UsageBehavior = _ =>
            {
                generation = 2;                      // switch to B supersedes this poll
                throw new ClaudeAuthException(401);  // the late, now-irrelevant 401 from A
            },
        };

        using var service = new UsageService(api, net, clock, () => generation);
        service.StartPolling(Org);

        var authFired = false;
        service.AuthFailureDetected += (_, _) => authFired = true;

        await service.PollUsageAsync(CancellationToken.None);

        Assert.False(service.AuthFailed); // a superseded generation never flags the new account
        Assert.False(authFired);
    }

    [Fact]
    public async Task SameGeneration_SuccessWrite_StillPublishes()
    {
        // Sanity: with the generation source present but unchanged, the normal success write lands.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var generation = 3;
        var api = new FakeApi();

        using var service = new UsageService(api, net, clock, () => generation);
        service.StartPolling(Org);

        await service.PollUsageAsync(CancellationToken.None);

        Assert.NotNull(service.LatestUsage);
        Assert.Equal(0, service.ConsecutiveFailures);
    }

    // MARK: - Resume tolerance

    [Fact]
    public async Task FirstPollAfterConstruction_ToleratesOnlineThrow_WithoutPenalty()
    {
        // U1 regression guard: the _firstPollAfterResume field initializer must be true at
        // construction (matching its own comment), so the FIRST poll after autostart - with NO
        // HandleResume call - tolerates a transient online throw without advancing backoff. A flip
        // back to a false default would fail this, not just a review. Before the fix the first
        // post-autostart poll lost its documented no-network grace.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi { UsageBehavior = _ => throw new HttpRequestExceptionLike() };

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org); // autostart path: no HandleResume

        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(0, service.ConsecutiveFailures); // first post-autostart poll is penalty-free
        Assert.False(service.AuthFailed);

        // The grace is one-shot: the second poll on the same online throw does escalate.
        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(1, service.ConsecutiveFailures);
    }

    [Fact]
    public async Task FirstPollAfterResume_ToleratesOnlineThrow_WithoutPenalty()
    {
        // Right after resume the network may report up but still throw transiently; the first poll
        // tolerates it without advancing backoff.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi { UsageBehavior = _ => throw new HttpRequestExceptionLike() };

        using var service = new UsageService(api, net, clock);
        service.SetOrganization(Org); // prime org without an immediate poll
        service.HandleResume();       // marks the next poll as first-after-resume

        await service.PollUsageAsync(CancellationToken.None);

        Assert.Equal(0, service.ConsecutiveFailures); // first post-resume poll is penalty-free
        Assert.False(service.AuthFailed);

        // The SECOND poll (no longer first-after-resume) does escalate on the same online throw.
        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(1, service.ConsecutiveFailures);
    }

    [Fact]
    public async Task FirstPollAfterResume_Offline_IsDeferred_WithoutPenalty()
    {
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = false }; // network not up yet post-resume
        var api = new FakeApi();

        using var service = new UsageService(api, net, clock);
        service.SetOrganization(Org);
        service.HandleResume();

        await service.PollUsageAsync(CancellationToken.None);

        Assert.Equal(0, service.ConsecutiveFailures);
        Assert.False(service.AuthFailed);
        Assert.Equal(0, api.UsageCallCount);
    }

    // MARK: - Dispose / reconnect (U12 coverage)

    [Fact]
    public void Dispose_DisarmsScheduler_AndAPostDisposeFireIsNoOp()
    {
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi();

        var service = new UsageService(api, net, clock);
        service.StartPolling(Org);
        Assert.True(clock.IsArmed); // the immediate first fire is armed

        service.Dispose();
        Assert.False(clock.IsArmed); // Dispose disarms the scheduler

        // A stray fire after dispose drives nothing (the pending callback was cleared; OnTimerFired
        // also guards on _disposed): no poll runs, no state changes.
        clock.Fire();
        Assert.Equal(0, api.UsageCallCount);
        Assert.Null(service.LatestUsage);
    }

    [Fact]
    public void NetworkReconnect_ReArmsPolling_ForAnImmediatePoll()
    {
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = false };
        var api = new FakeApi();

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org); // arms a first fire even while offline

        clock.Disarm(); // simulate that fire having run; nothing is scheduled now
        Assert.False(clock.IsArmed);

        // Coming back online re-arms an immediate poll rather than waiting out a long backoff window.
        net.IsAvailable = true;
        Assert.True(clock.IsArmed);
    }

    // MARK: - What a failed poll leaves for an export

    /// The records of failed polls, without the tag that says which account it was.
    private static string[] FailedPolls(RecordingLog log) => log.Records("poll-failed")
        .Select(record => record[(record.IndexOf(", ", StringComparison.Ordinal) + 2)..]).ToArray();

    [Theory]
    // answer, what the organization is, what the record says
    [InlineData("region block", "plan", "reason: RegionUnavailable, status: 403, error: null")]
    [InlineData("Cloudflare check", "plan", "reason: CloudflareBlock, status: 403, error: null")]
    [InlineData("403", "API", "reason: NoPlanUsage, status: 403, error: null")]
    [InlineData("403", "plan", "reason: Session, status: 403, error: null")]
    [InlineData("401", "plan", "reason: Session, status: 401, error: null")]
    [InlineData("404 not_found_error", "plan", "reason: OrganizationNotVisible, status: 404, error: null")]
    [InlineData("429", "plan", "reason: null, status: 429, error: HttpRequestException")]
    [InlineData("500", "plan", "reason: null, status: 500, error: HttpRequestException")]
    [InlineData("200 web page", "plan", "reason: null, status: 200, error: HttpRequestException")]
    [InlineData("no such host", "plan", "reason: null, status: null, error: NameResolutionError")]
    [InlineData("no connection", "plan", "reason: null, status: null, error: HttpRequestException")]
    [InlineData("timeout", "plan", "reason: null, status: null, error: TaskCanceledException")]
    public async Task EachFailedPoll_WritesOneRecordThatSaysWhy(string answer, string organization, string why)
    {
        using var log = new RecordingLog();
        var rig = Launch(Alice(organization == "API" ? ApiOnly : Plan));
        await rig.RunScheduledPollAsync();
        Assert.Empty(log.Records("poll-failed"));

        AnswerUsageWith(rig, answer);
        await rig.RunScheduledPollAsync();

        // The whole record: whatever else it said could be about a person or a company.
        var account = SecretRedactor.Sha256Prefix(rig.Store.ActiveAccountId!.Value.ToString());
        Assert.Equal(new[] { $"account: {account}, {why}, consecutive_failures: 1" }, log.Records("poll-failed"));
    }

    [Fact]
    public async Task TheRecordCountsTheFailuresTheWaitGoesBy()
    {
        // The first after a start or a wake is not one of them.
        using var log = new RecordingLog();
        var rig = Launch(Alice(Plan));
        AnswerUsageWith(rig, "500");

        await rig.RunScheduledPollAsync();
        await rig.RunScheduledPollAsync();
        await rig.RunScheduledPollAsync();

        Assert.Equal(
            Enumerable.Range(0, 3).Select(n => $"reason: null, status: 500, error: HttpRequestException, consecutive_failures: {n}"),
            FailedPolls(log));
    }

    [Fact]
    public async Task AnAnswerNoReadingCanBeMadeFrom_WritesARecordToo()
    {
        using var log = new RecordingLog();
        var api = new FakeApi { UsageBehavior = _ => new UsageApiResponse { Limits = new UsageLimit[] { null! } } };
        using var service = new UsageService(api, new FakeNetwork { IsAvailable = true }, new FakeClock());
        service.StartPolling(Org);

        await service.PollUsageAsync(CancellationToken.None);

        Assert.True(service.IsFailing);
        Assert.Equal(
            new[] { "account: null, reason: null, status: 200, error: NullReferenceException, consecutive_failures: 1" },
            log.Records("poll-failed"));
    }

    [Theory]
    [InlineData("polling stops")]
    [InlineData("a switch")]
    [InlineData("a sign-in")]
    public async Task APollThatWasCancelled_WritesNoRecord(string by)
    {
        using var log = new RecordingLog();
        var rig = Launch(Alice(Plan), Bob());
        AnswerUsageWith(rig, "401");
        rig.Server.WhileAnswering = path =>
        {
            rig.Server.WhileAnswering = null;
            if (by == "polling stops")
            {
                rig.Usage.StopPolling();
            }
            else if (by == "a switch")
            {
                rig.Store.SwitchTo(rig.Store.Accounts[1].Id);
            }
            else
            {
                _ = rig.Usage.SuspendPollingAsync();
            }
        };

        await rig.RunScheduledPollAsync();

        Assert.Single(rig.Server.Requests); // it did go out
        Assert.Empty(log.Records("poll-failed"));
    }

    // MARK: - No active account

    [Fact]
    public async Task NoActiveAccount_PollIsSkipped()
    {
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi();

        using var service = new UsageService(api, net, clock);
        // No org primed.
        await service.PollUsageAsync(CancellationToken.None);

        Assert.Equal(0, api.UsageCallCount);
        Assert.Null(service.LatestUsage);
        Assert.Equal(0, service.ConsecutiveFailures);
    }

    // MARK: - Account pairing and measurement persistence (A1)

    private static readonly DateTimeOffset SessionReset = new(2026, 6, 19, 15, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset WeeklyReset = new(2026, 6, 23, 9, 0, 0, TimeSpan.Zero);

    /// A response whose percentages were really read and carry reset times, so each poll folds a
    /// real sample into the ratio measurement.
    private static UsageApiResponse ReadingWithResets(double sessionUsed, double weeklyUsed) => new()
    {
        Limits = new[]
        {
            new UsageLimit { Kind = "session", Percent = sessionUsed, ResetsAt = SessionReset },
            new UsageLimit { Kind = "weekly_all", Percent = weeklyUsed, ResetsAt = WeeklyReset },
        },
    };

    /// A private, disabled logger: a poll with an account emits a plan sample, and it must not land
    /// in the app-wide logger another test class may have installed.
    private static readonly IDiagnosticsLogger Quiet = new DiagnosticsLogger(settings: null, enabledOverride: false);

    private static Account AccountFor(string organizationId, string? tier = null) => new()
    {
        Email = "someone@example.com",
        SessionKey = "sk-test",
        OrganizationId = organizationId,
        RateLimitTier = tier,
    };

    [Fact]
    public async Task Poll_NeverCallsTheActiveAccountSource_ItUsesTheAccountCapturedWithTheOrg()
    {
        // The source behind activeAccount is the UI-thread-only AccountStore, and the poll runs on a
        // thread-pool thread. It may only be read where the org is set (on the UI thread in the app).
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi();
        var account = AccountFor(Org);
        var reads = 0;

        using var service = new UsageService(api, net, clock,
            activeAccount: () => { reads++; return account; }, diagnostics: Quiet);
        service.StartPolling(Org);
        Assert.Equal(1, reads);

        await service.PollUsageAsync(CancellationToken.None);
        await service.PollUsageAsync(CancellationToken.None);

        Assert.Equal(1, reads);
        Assert.Equal(2, api.UsageCallCount);
    }

    [Fact]
    public async Task AnAccountFromAnotherOrg_IsNeverPairedWithThePolledOrg()
    {
        // The store switched its active account ahead of the poller (SwitchTo is immediate, the
        // poller's SwitchAccount arrives later through the dispatcher). The org being polled must
        // not be paired with that other account's plan, and its readings must not be stored on it.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi();
        var other = AccountFor("org-other", tier: "default_claude_pro");
        var persisted = new List<(Guid Id, RatioMeasurement Measurement)>();

        using var service = new UsageService(api, net, clock,
            activeAccount: () => other,
            persistMeasurement: (id, m) => persisted.Add((id, m)), diagnostics: Quiet);
        service.StartPolling(Org);

        await service.PollUsageAsync(CancellationToken.None);

        Assert.NotNull(service.LatestReading);
        Assert.Null(service.LatestReading!.PlanRatio); // the other account's plan was not applied
        Assert.Empty(persisted);
    }

    [Theory]
    [InlineData("org-456")]
    [InlineData(Org)] // two people can be stored in one organization, and its id is the same for both
    public async Task SwitchAccount_PairsTheNewOrgWithTheNewAccount(string newOrg)
    {
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi();
        var first = AccountFor(Org);
        var second = AccountFor(newOrg);
        var active = first;
        var persisted = new List<(Guid Id, RatioMeasurement Measurement)>();

        using var service = new UsageService(api, net, clock,
            activeAccount: () => active,
            persistMeasurement: (id, m) => persisted.Add((id, m)), diagnostics: Quiet);
        service.StartPolling(Org);
        await service.PollUsageAsync(CancellationToken.None);

        active = second;
        service.SwitchAccount(second.OrganizationId);
        await service.PollUsageAsync(CancellationToken.None);

        Assert.Equal(new[] { first.Id, second.Id }, persisted.Select(p => p.Id).ToArray());
    }

    [Fact]
    public async Task BetweenAnAccountChangeAndTheSwitch_NothingIsPolled()
    {
        // The store moves to the new account at once, cookies included, and the app passes that on
        // through the dispatcher a moment later. A finished sign-in resumes polling in between.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var generation = 1;
        var asked = new List<string>();
        var api = new FakeApi
        {
            UsageBehavior = org =>
            {
                asked.Add(org);
                return new UsageApiResponse();
            },
        };
        using var service = new UsageService(api, net, clock, () => generation);
        service.StartPolling("org-before");
        await service.SuspendPollingAsync();
        generation = 2;

        service.ResumePolling();
        clock.Fire();
        await service.WaitForRearmAfterFireAsync();
        Assert.Empty(asked); // the old organization would be asked about with the new person's cookies

        service.SwitchAccount("org-after");
        clock.Fire();
        await service.WaitForRearmAfterFireAsync();
        Assert.Equal(new[] { "org-after" }, asked);
    }

    [Fact]
    public async Task APollSupersededByAnAccountSwitch_NeverPersistsItsMeasurement()
    {
        // The measurement used to be stored before the generation re-check, so a poll overtaken by a
        // switch still folded the old org's reading into the stored measurement.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var generation = 1;
        var api = new FakeApi
        {
            UsageBehavior = _ =>
            {
                generation = 2; // a switch lands while the request is in flight
                return ReadingWithResets(10, 20);
            },
        };
        var persisted = new List<(Guid Id, RatioMeasurement Measurement)>();

        using var service = new UsageService(api, net, clock, () => generation,
            activeAccount: () => AccountFor(Org),
            persistMeasurement: (id, m) => persisted.Add((id, m)), diagnostics: Quiet);
        service.StartPolling(Org);

        await service.PollUsageAsync(CancellationToken.None);

        Assert.Null(service.LatestReading);
        Assert.Empty(persisted);
    }

    [Fact]
    public async Task APollOvertakenByASignIn_NeverPersistsItsMeasurement()
    {
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        UsageService? service = null;
        Task? suspend = null;
        var api = new FakeApi
        {
            UsageBehavior = _ =>
            {
                suspend = service!.SuspendPollingAsync(); // a sign-in starts mid-request
                return ReadingWithResets(10, 20);
            },
        };
        var persisted = new List<(Guid Id, RatioMeasurement Measurement)>();

        service = new UsageService(api, net, clock,
            activeAccount: () => AccountFor(Org),
            persistMeasurement: (id, m) => persisted.Add((id, m)), diagnostics: Quiet);
        using (service)
        {
            service.StartPolling(Org);

            await service.PollUsageAsync(CancellationToken.None);
            await suspend!;

            Assert.Null(service.LatestReading);
            Assert.Empty(persisted);
        }
    }

    [Fact]
    public async Task ACurrentPoll_Persists_AndTheNextPollFoldsOntoIt_WithoutTheStoreWriteLanding()
    {
        // The app marshals the persist onto the UI thread, so the store may not have the new
        // measurement when the next poll runs. The poller carries it forward itself, so the second
        // interval is still measured against the first reading, not against nothing.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi { UsageBehavior = _ => ReadingWithResets(10, 20) };
        var account = AccountFor(Org); // the "store" never changes
        var persisted = new List<(Guid Id, RatioMeasurement Measurement)>();

        using var service = new UsageService(api, net, clock,
            activeAccount: () => account,
            persistMeasurement: (id, m) => persisted.Add((id, m)), diagnostics: Quiet);
        service.StartPolling(Org);

        await service.PollUsageAsync(CancellationToken.None);
        api.UsageBehavior = _ => ReadingWithResets(15, 22);
        await service.PollUsageAsync(CancellationToken.None);

        Assert.Equal(2, persisted.Count);
        Assert.All(persisted, p => Assert.Equal(account.Id, p.Id));
        Assert.Equal(5, persisted[1].Measurement.SessionPointsConsumed, 6);
        Assert.Equal(2, persisted[1].Measurement.WeeklyPointsConsumed, 6);
    }

    // MARK: - Last account removed (A2)

    [Fact]
    public async Task ClearAccount_ForgetsTheRemovedAccountsReading_AndNotifies()
    {
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi();

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);
        await service.PollUsageAsync(CancellationToken.None);
        Assert.NotNull(service.LatestReading);

        var notified = false;
        service.StateChanged += (_, _) => notified = true;
        service.ClearAccount();

        Assert.True(notified); // the app re-renders the tooltip from the cleared state
        Assert.Null(service.LatestReading);
        Assert.Null(service.LastSuccessfulFetch);
        Assert.Equal(0, service.ConsecutiveFailures);
        Assert.False(service.AuthFailed);
        Assert.False(clock.IsArmed);
    }

    [Fact]
    public async Task AfterClearAccount_ResumeReconnectAndSignInResume_NeverPollTheRemovedOrg()
    {
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi();

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);
        await service.PollUsageAsync(CancellationToken.None);
        service.ClearAccount();

        service.HandleResume();
        Assert.False(clock.IsArmed);

        net.IsAvailable = false;
        net.IsAvailable = true;
        Assert.False(clock.IsArmed);

        await service.SuspendPollingAsync();
        service.ResumePolling();
        Assert.False(clock.IsArmed);

        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(1, api.UsageCallCount); // only the poll from before the removal
        Assert.Null(service.LatestReading);
    }

    [Fact]
    public async Task StopPolling_StillKeepsState_ForShutdownAndAuthFailure()
    {
        // StopPolling's own contract is unchanged: only ClearAccount forgets the account.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi();

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);
        await service.PollUsageAsync(CancellationToken.None);
        service.StopPolling();

        Assert.NotNull(service.LatestReading);
        service.HandleResume();
        Assert.True(clock.IsArmed); // the org is still known, so a wake re-polls it
    }

    // MARK: - Nested sign-in suspends (A3)

    [Fact]
    public async Task OverlappingSignIns_PollingResumesOnlyWhenTheLastOneFinishes()
    {
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi();

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);

        await service.SuspendPollingAsync(); // browser sign-in
        await service.SuspendPollingAsync(); // manual paste, overlapping it

        service.ResumePolling(); // the first to finish
        Assert.False(clock.IsArmed);
        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(0, api.UsageCallCount); // the other is still writing the jar

        service.ResumePolling(); // the last to finish
        Assert.True(clock.IsArmed);
        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(1, api.UsageCallCount);
    }

    [Fact]
    public async Task AnUnbalancedResume_CannotCancelOutTheNextSuspend()
    {
        // Extra resumes are clamped at zero, so a later sign-in's suspend still holds polling off.
        var clock = new FakeClock();
        var net = new FakeNetwork { IsAvailable = true };
        var api = new FakeApi();

        using var service = new UsageService(api, net, clock);
        service.StartPolling(Org);

        service.ResumePolling();
        service.ResumePolling();
        await service.SuspendPollingAsync();

        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(0, api.UsageCallCount);
    }
}

// MARK: - Test doubles

/// A non-auth, non-cancellation transport throw standing in for an HttpRequestException, so the
/// online-failure path is exercised without referencing System.Net.Http in the test.
internal sealed class HttpRequestExceptionLike : Exception { }

/// Marker the FakeApi throws to model a decode/resolution failure on a returned body.
internal sealed class ResolverFailureSignal : Exception { }

internal sealed class FakeApi : IClaudeApi
{
    public int UsageCallCount { get; private set; }

    /// When set, called instead of returning the default OK response (to throw or customize).
    public Func<string, UsageApiResponse>? UsageBehavior { get; set; }

    /// When set, controls the credits result/throw.
    public Func<string, Credits?>? CreditsBehavior { get; set; }

    /// When true, throws so the service classifies a returned-body resolution failure as hard.
    public bool ThrowResolverFailure { get; set; }

    /// What the transport does on the caller's thread, before it gives back a task.
    public Action? BeforeTheRequest { get; set; }

    public async Task<UsageApiResponse> GetUsageAsync(string organizationId, CancellationToken cancellationToken)
    {
        UsageCallCount++;
        BeforeTheRequest?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Yield(); // the caller has gone on by the time a real answer arrives
        if (ThrowResolverFailure) throw new ResolverFailureSignal();
        if (UsageBehavior is not null) return UsageBehavior(organizationId);
        return new UsageApiResponse
        {
            Limits = new[]
            {
                new UsageLimit { Kind = "session", Percent = 10 },
                new UsageLimit { Kind = "weekly_all", Percent = 20 },
            },
        };
    }

    public Task<Credits?> GetCreditsAsync(string organizationId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (CreditsBehavior is not null) return Task.FromResult(CreditsBehavior(organizationId));
        return Task.FromResult<Credits?>(null);
    }

    public Task<SessionOwner> GetSessionOwnerAsync(
        string sessionKey, string? cookieHeader, string? userAgent, CancellationToken cancellationToken)
        => Task.FromResult(new SessionOwner(SessionOwnerKind.Refused));

    public Task<SessionOwner> GetStoredSessionOwnerAsync(
        string sessionKey, string? cookieHeader, string? userAgent, bool accountEndpointRefusesEveryone,
        CancellationToken cancellationToken)
        => Task.FromResult(new SessionOwner(SessionOwnerKind.Refused));

    public Task<IReadOnlyList<Organization>> GetOrganizationsAsync(
        string sessionKey, string? cookieHeader, string? userAgent, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<Organization>>(Array.Empty<Organization>());
}

internal sealed class FakeNetwork : INetworkAvailability
{
    private bool _isAvailable;

    public bool IsAvailable
    {
        get => _isAvailable;
        set
        {
            var changed = _isAvailable != value;
            _isAvailable = value;
            if (changed) AvailabilityChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public event EventHandler? AvailabilityChanged;

    public event EventHandler? AddressChanged;

    /// An adapter got or lost an address, as when a VPN connects over a Wi-Fi that stayed up.
    public void RaiseAddressChanged() => AddressChanged?.Invoke(this, EventArgs.Empty);
}

internal sealed class FakeClock : ISchedulerClock
{
    private DateTimeOffset _started = new(2026, 6, 19, 12, 0, 0, TimeSpan.Zero);
    private Action? _pending;

    public DateTimeOffset Now => _started + Uptime;
    public TimeSpan Uptime { get; private set; } = TimeSpan.FromHours(1);
    public bool IsArmed => _pending is not null;

    /// What the timer will call.
    public Action Callback => _pending ?? throw new InvalidOperationException("The timer is not set.");

    /// When the timer will call, by <see cref="Uptime"/>. A real timer does not go by the PC's clock.
    public TimeSpan Due { get; private set; }

    public void Advance(TimeSpan by) => Uptime += by;

    /// The PC sleeps. That counts for <see cref="Uptime"/>, and a real timer still has as long to go as before.
    public void Sleep(TimeSpan by)
    {
        Uptime += by;
        Due += by;
    }

    /// Windows, or the user, sets the PC's clock. No time passes.
    public void SetPcClock(TimeSpan by) => _started += by;

    public void Arm(TimeSpan delay, Action onFire)
    {
        _pending = onFire;
        Due = Uptime + delay;
    }

    public void Disarm() => _pending = null;

    /// Invoke the pending scheduler callback (drives <c>OnTimerFired</c>) exactly as the real timer
    /// would, so the timer-fire -> re-arm chain can be exercised deterministically. Like the real one it
    /// fires once: it is set for another poll only when the service sets it again.
    public void Fire()
    {
        var due = _pending;
        _pending = null;
        due?.Invoke();
    }
}
