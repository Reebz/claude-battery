using System.IO;
using System.Net;
using ClaudeBatteryWin.Models;
using ClaudeBatteryWin.Services;
using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// Nothing polls while a sign-in is checked and stored.
///
/// What this closes: the cookies that come with the answer to a poll go into the same jar as those of
/// the account just signed in to, so a late answer could put the previous account's session over the new
/// one. The answer can also be about the very session the sign-in replaces, and a 401 would then mark an
/// account expired just as it is repaired.
///
/// Cancelling the poll is not enough on its own. The suspend waits for the in-flight poll to finish,
/// and what that poll found out is discarded the same way as from a superseded account switch.
/// </summary>
public class PollingSuspendTests
{
    private static UsageApiResponse Response() => new()
    {
        FiveHour = new UsageTier { Utilization = 20 },
        SevenDay = new UsageTier { Utilization = 30 },
    };

    // --- The race ------------------------------------------------------------------------------

    [Fact]
    public async Task AnAuthFailureFromAPollThatASignInOvertook_NeverMarksTheAccountExpired()
    {
        var gate = new TaskCompletionSource<UsageApiResponse>();
        var api = new FakeApi { UsageGate = gate };
        var clock = new TestSchedulerClock();
        var service = new UsageService(api, new AlwaysOnline(), clock);
        service.StartPolling("org-1");

        // A poll is in flight and about to come back with a 401.
        var poll = service.PollUsageAsync(CancellationToken.None);
        var suspend = service.SuspendPollingAsync();
        gate.SetException(new ClaudeAuthException(401));
        await poll;
        await suspend;

        Assert.False(service.AuthFailed);
        Assert.Equal(0, service.ConsecutiveFailures);
    }

    [Fact]
    public async Task ASuccessFromAPollThatASignInOvertook_NeverLands()
    {
        var gate = new TaskCompletionSource<UsageApiResponse>();
        var api = new FakeApi { UsageGate = gate };
        var service = new UsageService(api, new AlwaysOnline(), new TestSchedulerClock());
        service.StartPolling("org-1");

        var poll = service.PollUsageAsync(CancellationToken.None);
        var suspend = service.SuspendPollingAsync();
        gate.SetResult(Response());
        await poll;
        await suspend;

        Assert.Null(service.LatestReading);
    }

    [Fact]
    public async Task SuspendWaitsForTheInFlightPollToFinish()
    {
        var gate = new TaskCompletionSource<UsageApiResponse>();
        var api = new FakeApi { UsageGate = gate };
        var service = new UsageService(api, new AlwaysOnline(), new TestSchedulerClock());
        service.StartPolling("org-1");

        var poll = service.PollUsageAsync(CancellationToken.None);
        var suspend = service.SuspendPollingAsync();

        // Nothing may be stored while a request can still write its cookies.
        Assert.False(suspend.IsCompleted);

        gate.SetResult(Response());
        await poll;
        await suspend;
        Assert.True(suspend.IsCompleted);
    }

    [Fact]
    public async Task WhileSuspended_APollDoesNothingAtAll()
    {
        var api = new FakeApi();
        var service = new UsageService(api, new AlwaysOnline(), new TestSchedulerClock());
        service.StartPolling("org-1");

        await service.SuspendPollingAsync();
        await service.PollUsageAsync(CancellationToken.None);

        Assert.Equal(0, api.UsageCalls);
        Assert.Null(service.LatestReading);
    }

    // --- Resume --------------------------------------------------------------------------------

    [Fact]
    public async Task AfterResume_PollingWorksAgain()
    {
        var api = new FakeApi();
        var service = new UsageService(api, new AlwaysOnline(), new TestSchedulerClock());
        service.StartPolling("org-1");

        await service.SuspendPollingAsync();
        service.ResumePolling();
        await service.PollUsageAsync(CancellationToken.None);

        Assert.Equal(1, api.UsageCalls);
        Assert.NotNull(service.LatestReading);
    }

    [Fact]
    public void ResumeWithoutASuspend_DoesNothing()
    {
        var service = new UsageService(new FakeApi(), new AlwaysOnline(), new TestSchedulerClock());
        service.ResumePolling(); // must not throw, and must not start a chain with no account
        Assert.Null(service.LatestReading);
    }

    [Fact]
    public async Task ResumeIsSafeToCallTwice()
    {
        var api = new FakeApi();
        var service = new UsageService(api, new AlwaysOnline(), new TestSchedulerClock());
        service.StartPolling("org-1");

        await service.SuspendPollingAsync();
        service.ResumePolling();
        service.ResumePolling();

        await service.PollUsageAsync(CancellationToken.None);
        Assert.Equal(1, api.UsageCalls);
    }

    // --- The sign-in's side of it ---------------------------------------------------------------

    [Theory]
    [InlineData("window")]
    [InlineData("paste")]
    public async Task ALateAnswerToAPoll_NeverPutsItsSessionOverTheOneJustSignedInTo(string route)
    {
        // This is why a sign-in waits for the running poll. The cookies of its answer go into the shared jar,
        // a new session key too. Coming in after Bob's cookies, Alice's would replace his, and his entry
        // would show her usage.
        using var files = new TempFolder();
        var jar = new CookieContainer();
        var store = files.NewStore(jar);
        // Both from the same browser: an account from another one replaces the transport the poll is on.
        store.UpsertAccount(SignInRig.Stored(
            "alice@example.com", "sk-ALICE", "org-a", userAgent: route == "window" ? SignInRig.WindowUserAgent : null));
        var rig = new SignInRig(store, jar);
        rig.Server.Knows("sk-ALICE", "alice@example.com", "org-a");
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-b");
        rig.Server.AnswersInstead = (path, _) =>
        {
            if (path != "/api/organizations/org-a/usage")
            {
                return null;
            }
            var answer = FakeClaudeServer.Answer("200 without an address");
            answer.Headers.Add("Set-Cookie", "sessionKey=sk-ALICE-2; Domain=.claude.ai; Path=/; Secure");
            return answer;
        };
        var arrives = new TaskCompletionSource();
        rig.Server.Holds = ("/api/organizations/org-a/usage", arrives.Task);
        var poll = rig.StartPollAsync();

        var signIn = rig.SignInAsync(route, "sk-BOB");
        await Task.WhenAny(signIn, Task.Delay(300)); // long enough for a sign-in that does not wait
        arrives.SetResult();
        await poll;
        await signIn;

        Assert.Equal("bob@example.com", store.ActiveAccount!.Email);
        Assert.Equal("sk-BOB", SignInRig.SessionKeyIn(jar));
    }

    [Fact]
    public async Task ClosingTheWindowWhileTheLastPollFinishes_LeavesTheActiveAccountsCookiesInTheJar()
    {
        using var files = new TempFolder();
        var jar = new CookieContainer();
        var store = files.NewStore(jar);
        store.UpsertAccount(SignInRig.Stored("alice@example.com", "sk-ALICE", "org-a", userAgent: "UA/Alice"));
        var rig = new SignInRig(store, jar);
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-b");
        rig.Manager.OnSuspendPolling = () =>
        {
            rig.Window.RaiseClosed();
            return Task.CompletedTask;
        };

        await rig.SignInThroughTheWindowAsync("sk-BOB");

        Assert.Empty(rig.Server.Requests); // the closed sign-in asked claude.ai nothing
        Assert.Equal(("sk-ALICE", "UA/Alice"), Assert.Single(rig.Resumes));
    }

    private sealed class TempFolder : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "cbw-suspend-tests", Guid.NewGuid().ToString("N"));

        public AccountStore NewStore(CookieContainer jar) =>
            new(jar, new SecretStore(Path.Combine(_root, "secrets")), Path.Combine(_root, "accounts.json"));

        public void Dispose()
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    // --- Fakes ---------------------------------------------------------------------------------

    private sealed class FakeApi : IClaudeApi
    {
        public TaskCompletionSource<UsageApiResponse>? UsageGate;
        public int UsageCalls;

        public Task<UsageApiResponse> GetUsageAsync(string organizationId, CancellationToken cancellationToken)
        {
            UsageCalls++;
            return UsageGate?.Task ?? Task.FromResult(Response());
        }

        public Task<Credits?> GetCreditsAsync(string organizationId, CancellationToken cancellationToken)
            => Task.FromResult<Credits?>(null);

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

    private sealed class AlwaysOnline : INetworkAvailability
    {
        public bool IsAvailable => true;
        public event EventHandler? AvailabilityChanged { add { } remove { } }
        public event EventHandler? AddressChanged { add { } remove { } }
    }

    /// <summary>A scheduler that stores the callback instead of firing it, so a test drives polls
    /// explicitly and nothing runs behind its back.</summary>
    private sealed class TestSchedulerClock : ISchedulerClock
    {
        public DateTimeOffset Now { get; set; } = new(2026, 9, 14, 12, 0, 0, TimeSpan.Zero);

        public TimeSpan Uptime => TimeSpan.Zero;

        public void Arm(TimeSpan delay, Action callback) { }

        public void Disarm() { }
    }
}
