using System.IO;
using System.Net;
using ClaudeBatteryWin.Models;
using ClaudeBatteryWin.Services;
using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// An earlier beta could leave one person's session on an entry with another person's address (issue
/// #64). Once per launch claude.ai is asked whose session each entry holds, and the address is
/// corrected. Until then the wrong person's usage shows under that address, and the person it names
/// cannot get an entry of their own.
/// </summary>
[Collection(DiagnosticsSharedLogger.Name)]
public sealed class LaunchOwnerCheckTests : IDisposable
{
    private readonly string _root;
    private readonly CookieContainer _jar = new();

    public LaunchOwnerCheckTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "cbw-launchcheck-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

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

    private SecretStore Secrets() => new(Path.Combine(_root, "secrets"));

    /// The app starting again on what earlier runs left behind.
    private SignInRig Launch(params Account[] stored)
    {
        var before = new AccountStore(new CookieContainer(), Secrets(), Path.Combine(_root, "accounts.json"));
        foreach (var account in stored)
        {
            before.UpsertAccount(account);
        }
        return new SignInRig(new AccountStore(_jar, Secrets(), Path.Combine(_root, "accounts.json")), _jar);
    }

    private string[] StoredEntriesAfterARestart() => Launch().StoredEntries();

    // --- The address is corrected ----------------------------------------------------------------

    [Theory]
    [InlineData("window", true)]
    [InlineData("window", false)]
    [InlineData("paste", true)]
    [InlineData("paste", false)]
    public async Task AnEntryWithTheWrongAddress_GetsTheRightOne_AndThatPersonCanThenBeAdded(string route, bool isActive)
    {
        var mislabelled = SignInRig.Stored("alice@example.com", "sk-BOB", "org-1");
        var cats = SignInRig.Stored("cat@example.com", "sk-CAT", "org-2");
        var rig = isActive ? Launch(mislabelled, cats) : Launch(cats, mislabelled);
        rig.Server.Knows("sk-ALICE", "alice@example.com", "org-1");
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.Knows("sk-CAT", "cat@example.com", "org-2");

        await rig.PollAsync();

        var corrected = new[] { "org-1: bob@example.com with sk-BOB", "org-2: cat@example.com with sk-CAT" };
        Assert.Equal(corrected, rig.StoredEntries());
        Assert.Equal(corrected, StoredEntriesAfterARestart());
        Assert.Equal(1, rig.Corrections); // so an open panel or Settings window shows it

        await rig.SignInAsync(route, "sk-ALICE");

        Assert.True(rig.SignedIn);
        Assert.Equal(corrected.Prepend("org-1: alice@example.com with sk-ALICE"), rig.StoredEntries());
    }

    [Theory]
    [InlineData("window")]
    [InlineData("paste")]
    public async Task WhenThatPersonHasSignedInAlready_OneEntryRemainsForThem(string route)
    {
        var rig = Launch(SignInRig.Stored("alice@example.com", "sk-BOB", "org-1"));
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.Knows("sk-BOB-2", "bob@example.com", "org-1");
        await rig.SignInAsync(route, "sk-BOB-2");
        Assert.Equal(
            new[] { "org-1: alice@example.com with sk-BOB", "org-1: bob@example.com with sk-BOB-2" }, rig.StoredEntries());
        var bobs = rig.Store.ActiveAccountId;

        await rig.PollAsync();

        Assert.Equal(new[] { "org-1: bob@example.com with sk-BOB" }, rig.StoredEntries());
        Assert.Equal(new[] { "org-1: bob@example.com with sk-BOB" }, StoredEntriesAfterARestart());
        Assert.Equal(bobs, rig.Store.ActiveAccountId);
        Assert.Equal("sk-BOB", SignInRig.SessionKeyIn(_jar)); // the poll goes on with the session just checked
    }

    [Fact]
    public async Task AnEntryIsNotTakenOver_BeforeItsOwnSessionWasAskedAbout()
    {
        // The entry with Alice's address holds Bob's session. Hers is asked about first, and putting it on
        // that entry right away would lose his. As long as nobody knows whose that one is, both stay.
        var before = new AccountStore(new CookieContainer(), Secrets(), Path.Combine(_root, "accounts.json"));
        SignInRig.StoreTogether(before, "org-1", ("Account 1", "sk-ALICE"), ("alice@example.com", "sk-BOB"));
        var rig = Launch();
        rig.Server.Knows("sk-ALICE", "alice@example.com", "org-1");
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.AnswersInstead = (path, sessionKey) =>
            path == "/api/account" && sessionKey == "sk-BOB" ? FakeClaudeServer.Answer("timeout") : null;

        await rig.PollAsync();
        Assert.Equal(
            new[] { "org-1: Account 1 with sk-ALICE", "org-1: alice@example.com with sk-BOB" }, rig.StoredEntries());

        rig.Server.AnswersInstead = null;
        await rig.PollAsync();

        Assert.Equal(
            new[] { "org-1: alice@example.com with sk-ALICE", "org-1: bob@example.com with sk-BOB" }, rig.StoredEntries());
    }

    // --- When it runs, and how often -------------------------------------------------------------

    [Theory]
    [InlineData("no network")]
    [InlineData("no connection")]
    public async Task WhenTheFirstPollsFail_TheAddressIsCorrectedAfterTheNextGoodOne(string failure)
    {
        var rig = Launch(SignInRig.Stored("alice@example.com", "sk-BOB", "org-1"));
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Network.IsAvailable = failure != "no network";
        rig.Server.AnswersInstead = (_, _) => FakeClaudeServer.Answer("no connection");

        await rig.PollAsync();
        await rig.PollAsync(); // the first failure after a start is passed over in silence

        Assert.Empty(rig.SessionsAskedAbout());

        rig.Network.IsAvailable = true;
        rig.Server.AnswersInstead = null;
        await rig.PollAsync();

        Assert.Equal(new[] { "org-1: bob@example.com with sk-BOB" }, rig.StoredEntries());
    }

    [Fact]
    public async Task EachStoredSessionIsAskedAboutOnce_AndOneAfterAnother()
    {
        // Two organizations of one sign-in hold the same session.
        var rig = Launch(
            SignInRig.Stored("alice@example.com", "sk-BOB", "org-1"),
            SignInRig.Stored("alice@example.com", "sk-BOB", "org-2"),
            SignInRig.Stored("cat@example.com", "sk-CAT", "org-3"));
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1", "org-2");
        rig.Server.Knows("sk-CAT", "cat@example.com", "org-3");
        var answer = new TaskCompletionSource();
        rig.Server.Holds = ("/api/account", answer.Task);

        var check = await rig.StartPollAsync();
        await rig.StartPollAsync(); // the next poll does not start a second round beside the first

        Assert.Equal(new[] { "sk-BOB" }, rig.SessionsAskedAbout());
        answer.SetResult();
        await check;
        await rig.PollAsync();

        Assert.Equal(new[] { "sk-BOB", "sk-CAT" }, rig.SessionsAskedAbout());
        Assert.Equal(
            new[]
            {
                "org-1: bob@example.com with sk-BOB", "org-2: bob@example.com with sk-BOB",
                "org-3: cat@example.com with sk-CAT",
            },
            rig.StoredEntries());
        Assert.Equal(1, rig.Corrections);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("500")]
    [InlineData("Cloudflare check")]
    public async Task ASessionThatWasNotReached_IsAskedAboutAgainAfterTheNextGoodPoll(string answer)
    {
        var rig = Launch(
            SignInRig.Stored("alice@example.com", "sk-BOB", "org-1"),
            SignInRig.Stored("cat@example.com", "sk-CAT", "org-2") with { AllCookieHeader = null });
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.Knows("sk-CAT", "cat@example.com", "org-2");
        rig.Server.AnswersInstead = (path, sessionKey) =>
            path == "/api/account" && sessionKey == "sk-BOB" ? FakeClaudeServer.Answer(answer) : null;

        await rig.PollAsync();
        Assert.Equal("alice@example.com", rig.Store.Accounts[0].Email);

        rig.Server.AnswersInstead = (_, _) => FakeClaudeServer.Answer("500");
        await rig.PollAsync(); // a failed poll says nothing about the connection being back
        Assert.Equal(new[] { "sk-BOB", "sk-CAT" }, rig.SessionsAskedAbout());

        rig.Server.AnswersInstead = null;
        await rig.PollAsync();
        await rig.PollAsync();

        Assert.Equal(new[] { "sk-BOB", "sk-CAT", "sk-BOB" }, rig.SessionsAskedAbout());
        Assert.Equal(
            new[] { "org-1: bob@example.com with sk-BOB", "org-2: cat@example.com with sk-CAT" }, rig.StoredEntries());
    }

    [Fact]
    public async Task ASessionThatIsNeverReached_IsAskedAboutFiveTimes_AndItsEntryIsStillNotTakenOver()
    {
        // Cloudflare refuses that entry's old cookies every time. The entry has Alice's address and somebody
        // else's session, so hers cannot go on it, however often she is named.
        var before = new AccountStore(new CookieContainer(), Secrets(), Path.Combine(_root, "accounts.json"));
        SignInRig.StoreTogether(before, "org-1", ("alice@example.com", "sk-BOB"), ("Account 2", "sk-ALICE"));
        var rig = Launch();
        rig.Server.Knows("sk-ALICE", "alice@example.com", "org-1");
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.AnswersInstead = (path, sessionKey) =>
            path == "/api/account" && sessionKey == "sk-BOB" ? FakeClaudeServer.Answer("Cloudflare check") : null;

        // A sign-in begins while the first one is asked about, so hers is asked about for the last time
        // when that one has been given up already.
        Task? signIn = null;
        rig.Server.WhileAnswering = path =>
        {
            if (path == "/api/account") signIn ??= rig.Usage.SuspendPollingAsync();
        };
        await rig.PollAsync();
        await signIn!;
        rig.Usage.ResumePolling();
        Assert.Equal(new[] { "sk-BOB" }, rig.SessionsAskedAbout());

        for (var i = 0; i < 12; i++)
        {
            await rig.PollAsync();
        }

        Assert.Equal(5, rig.SessionsAskedAbout().Count(s => s == "sk-BOB"));
        Assert.Equal(5, rig.SessionsAskedAbout().Count(s => s == "sk-ALICE"));
        Assert.Equal(
            new[] { "org-1: Account 2 with sk-ALICE", "org-1: alice@example.com with sk-BOB" }, rig.StoredEntries());
    }

    [Theory]
    [InlineData("200 without an address")]
    [InlineData("404")]
    [InlineData("401")]
    [InlineData("403")]
    public async Task AnAnswerThatNamesNobody_ChangesNothingAndIsNotAskedForAgain(string answer)
    {
        var rig = Launch(SignInRig.Stored("alice@example.com", "sk-BOB", "org-1"));
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.AnswersInstead = (path, _) => path == "/api/account" ? FakeClaudeServer.Answer(answer) : null;

        await rig.PollAsync();
        await rig.PollAsync();

        Assert.Equal(new[] { "sk-BOB" }, rig.SessionsAskedAbout());
        Assert.Equal(new[] { "org-1: alice@example.com with sk-BOB" }, rig.StoredEntries());
        Assert.Equal(0, rig.Corrections);
    }

    // --- What the user does meanwhile ------------------------------------------------------------

    [Theory]
    [InlineData("window")]
    [InlineData("paste")]
    public async Task AnEntryRepairedWhileItsCheckIsOut_KeepsTheNewAddress(string route)
    {
        var rig = Launch(SignInRig.Stored("alice@example.com", "sk-BOB", "org-1"));
        rig.Server.Knows("sk-ALICE", "alice@example.com", "org-1");
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        var answer = new TaskCompletionSource();
        rig.Server.Holds = ("/api/account", answer.Task);
        var check = await rig.StartPollAsync();

        rig.Server.Holds = null;
        await rig.SignInAsync(route, "sk-ALICE");
        Assert.Equal(new[] { "org-1: alice@example.com with sk-ALICE" }, rig.StoredEntries());
        answer.SetResult();
        await check;

        Assert.Equal(new[] { "sk-BOB", "sk-ALICE" }, rig.SessionsAskedAbout());
        Assert.Equal(new[] { "org-1: alice@example.com with sk-ALICE" }, rig.StoredEntries());
    }

    [Theory]
    [InlineData("window")]
    [InlineData("paste")]
    public async Task AnAnswerThatArrivesDuringASignIn_WaitsForTheNextGoodPoll(string route)
    {
        // Giving the session to the entry its person has already puts that entry's cookies in the shared
        // jar, which is the sign-in's until it ends.
        var rig = Launch(
            SignInRig.Stored("alice@example.com", "sk-BOB", "org-1"),
            SignInRig.Stored("bob@example.com", "sk-BOB-2", "org-1"));
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.Knows("sk-DAN", "dan@example.com", "org-2");
        var answer = new TaskCompletionSource();
        rig.Server.Holds = ("/api/account", answer.Task);
        var check = await rig.StartPollAsync();
        var before = rig.StoredEntries();

        var organizations = new TaskCompletionSource();
        rig.Server.Holds = ("/api/organizations", organizations.Task);
        var signIn = rig.SignInAsync(route, "sk-DAN");
        answer.SetResult();
        await check;

        Assert.Equal(before, rig.StoredEntries());
        Assert.Equal("sk-DAN", SignInRig.SessionKeyIn(_jar));
        Assert.Equal(new[] { "sk-BOB" }, rig.SessionsAskedAbout()); // and the other one was left for later

        organizations.SetResult();
        await signIn;
        await rig.PollAsync();

        Assert.Equal(
            new[] { "org-1: bob@example.com with sk-BOB", "org-2: dan@example.com with sk-DAN" }, rig.StoredEntries());
    }

    [Fact]
    public async Task WhileTheSignInWindowAsksWhichOrganization_NothingIsAsked()
    {
        // Polling goes on behind that question, because the user can take minutes to answer it.
        var rig = Launch(SignInRig.Stored("alice@example.com", "sk-BOB", "org-1"));
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.Knows("sk-DAN", "dan@example.com", "org-2", "org-3");
        rig.Picker.Gate = new TaskCompletionSource<Organization?>();
        var signIn = rig.SignInThroughTheWindowAsync("sk-DAN");
        await rig.Picker.Asked;
        Assert.Equal(LoginStateKind.Picker, rig.Manager.LoginState.Kind);

        await rig.PollAsync();

        Assert.NotNull(rig.Usage.LastSuccessfulFetch); // it was a good poll
        Assert.Equal(new[] { "sk-DAN" }, rig.SessionsAskedAbout());

        rig.Picker.Gate.SetResult(new Organization { Uuid = "org-2" });
        await signIn;
        await rig.PollAsync();

        Assert.Equal(
            new[] { "org-1: bob@example.com with sk-BOB", "org-2: dan@example.com with sk-DAN" }, rig.StoredEntries());
    }

    [Fact]
    public async Task ASessionTheUserRemovedMeanwhile_IsNotAskedAbout()
    {
        var rig = Launch(
            SignInRig.Stored("alice@example.com", "sk-ALICE", "org-1"),
            SignInRig.Stored("bob@example.com", "sk-BOB", "org-1"));
        rig.Server.Knows("sk-ALICE", "alice@example.com", "org-1");
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.WhileAnswering = path =>
        {
            if (path == "/api/account")
            {
                rig.Store.RemoveAccount(rig.Store.Accounts[^1].Id);
            }
        };

        await rig.PollAsync();

        Assert.Equal(new[] { "sk-ALICE" }, rig.SessionsAskedAbout());
    }

    [Fact]
    public async Task ACorrectionThatCannotBeSaved_IsTriedAgainAfterTheNextGoodPoll()
    {
        var rig = Launch(
            SignInRig.Stored("bob@example.com", "sk-ENDED", "org-1"),
            SignInRig.Stored("alice@example.com", "sk-BOB", "org-1"),
            SignInRig.Stored("Account 3", "sk-CAT", "org-2"));
        rig.Store.SwitchTo(rig.Store.Accounts[1].Id);
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.Knows("sk-CAT", "cat@example.com", "org-2");

        // A folder where the new secret file has to be written first.
        var inTheWay = Secrets().BlobPath(rig.Store.Accounts[0].Id) + ".tmp";
        Directory.CreateDirectory(inTheWay);
        await rig.PollAsync();
        Assert.Equal(
            new[]
            {
                "org-1: alice@example.com with sk-BOB", "org-1: bob@example.com with sk-ENDED",
                "org-2: cat@example.com with sk-CAT",
            },
            rig.StoredEntries());

        Directory.Delete(inTheWay);
        await rig.PollAsync();

        Assert.Equal(
            new[] { "org-1: bob@example.com with sk-BOB", "org-2: cat@example.com with sk-CAT" }, rig.StoredEntries());
    }

    // --- How a session is asked about ------------------------------------------------------------

    [Fact]
    public async Task AStoredSessionIsAskedAboutWithItsOwnCookiesAndBrowser()
    {
        // __cf_bm lives for about half an hour, and Cloudflare refuses an old one. A restart leaves it out
        // of the poll's cookies for the same reason.
        const string cloudflare = "; cf_clearance=cl; __cf_bm=bm-old";
        var rig = Launch(
            SignInRig.Stored("alice@example.com", "sk-ALICE", "org-1", userAgent: "UA/Alice") with
            {
                AllCookieHeader = "sessionKey=sk-ALICE" + cloudflare,
            },
            SignInRig.Stored("alice@example.com", "sk-BOB", "org-2", userAgent: "UA/Bob") with
            {
                AllCookieHeader = "sessionKey=sk-BOB" + cloudflare,
            },
            SignInRig.Stored("Account 3", "sk-CAT", "org-3") with { AllCookieHeader = "sessionKey=sk-CAT" + cloudflare });
        rig.Server.Knows("sk-ALICE", "alice@example.com", "org-1");
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-2");
        rig.Server.Knows("sk-CAT", "cat@example.com", "org-3");
        rig.Server.OnlyClearance = "cl";

        await rig.PollAsync();

        Assert.Equal(
            new[]
            {
                "org-1: alice@example.com with sk-ALICE", "org-2: bob@example.com with sk-BOB",
                "org-3: cat@example.com with sk-CAT",
            },
            rig.StoredEntries());
        Assert.Equal(
            new (string, string?, string)[]
            {
                ("/api/account", "sk-ALICE", "UA/Alice"),
                ("/api/account", "sk-BOB", "UA/Bob"),
                ("/api/account", "sk-CAT", App.ResolveSeedUserAgent(null)), // what its own poll goes out with
            },
            rig.Server.Requests.Where(r => r.Path == "/api/account").ToArray());
        Assert.Equal("sk-ALICE", SignInRig.SessionKeyIn(_jar)); // the active account's, as before
    }

    [Fact]
    public async Task NothingAboutTheAnswersReachesTheDiagnosticsLog()
    {
        var log = new RecordingLog();
        var rig = Launch(
            SignInRig.Stored("bob@example.com", "sk-BOB-2", "org-1"), // joins the next one
            SignInRig.Stored("alice@example.com", "sk-BOB", "org-1"),
            SignInRig.Stored("Account 3", "sk-CAT", "org-2"),
            SignInRig.Stored("dan@example.com", "sk-ENDED", "org-3"));
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.Knows("sk-BOB-2", "bob@example.com", "org-1");
        rig.Server.Knows("sk-CAT", "cat@example.com", "org-2");

        DiagnosticsLogger.SetShared(log);
        try
        {
            await rig.PollAsync();
        }
        finally
        {
            DiagnosticsLogger.SetShared(null);
        }

        Assert.Equal(new[] { "sk-BOB-2", "sk-BOB", "sk-CAT", "sk-ENDED" }, rig.SessionsAskedAbout());
        Assert.Equal(new[] { UsageService.PlanSampleKind }, log.Kinds); // the poll's own record, and no more
    }

    /// <summary>
    /// Notes what this test's own calls write. Other tests run at the same time and write to the same
    /// app-wide log.
    /// </summary>
    private sealed class RecordingLog : IDiagnosticsLogger
    {
        private readonly AsyncLocal<bool> _isThisTest = new() { Value = true };

        public List<string> Kinds { get; } = new();

        public void EmitMilestone(string kind, Func<IDictionary<string, object?>> payload)
        {
            if (_isThisTest.Value)
            {
                Kinds.Add(kind);
            }
        }

        public void Flush()
        {
        }

        public string? CurrentSessionFilePath => null;
    }
}
