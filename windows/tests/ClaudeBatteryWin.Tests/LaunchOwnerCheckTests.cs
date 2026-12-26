using System.Diagnostics;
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
    [InlineData("window", false)]
    [InlineData("window", true)]
    [InlineData("paste", false)]
    [InlineData("paste", true)]
    public async Task WhenThatPersonHasSignedInAlready_OneEntryRemainsForThem(string route, bool afterAFirstTry)
    {
        var rig = Launch(SignInRig.Stored("alice@example.com", "sk-BOB", "org-1"));
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.Knows("sk-BOB-2", "bob@example.com", "org-1");
        if (afterAFirstTry)
        {
            rig.Server.AnswersInstead = (path, _) => path == "/api/account" ? FakeClaudeServer.Answer("timeout") : null;
            await rig.PollAsync();
            rig.Server.AnswersInstead = null;
        }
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

    [Fact]
    public async Task AnEntryWhoseSessionNobodyIsNamedFor_IsNotTakenOver_AndOnlyTheEntryBesideItWaits()
    {
        // Alice's address is on somebody's session in one organization, and claude.ai does not say whose.
        // Asking again would bring the same answer.
        var before = new AccountStore(new CookieContainer(), Secrets(), Path.Combine(_root, "accounts.json"));
        SignInRig.StoreTogether(before, "org-1", ("alice@example.com", "sk-WHO"), ("Account 2", "sk-ALICE"));
        SignInRig.StoreTogether(before, "org-2", ("Account 3", "sk-ALICE"));
        var rig = Launch();
        rig.Server.Knows("sk-ALICE", "alice@example.com", "org-1", "org-2");
        rig.Server.Knows("sk-WHO", "bob@example.com", "org-1");
        rig.Server.AnswersInstead = (path, sessionKey) =>
            path == "/api/account" && sessionKey == "sk-WHO" ? FakeClaudeServer.Answer("200 without an address") : null;

        await rig.PollAsync();
        await rig.PollAsync();

        Assert.Equal(
            new[]
            {
                "org-1: Account 2 with sk-ALICE", "org-1: alice@example.com with sk-WHO",
                "org-2: alice@example.com with sk-ALICE",
            },
            rig.StoredEntries());
        Assert.Equal(1, rig.SessionsAskedAbout().Count(s => s == "sk-WHO"));
        Assert.Equal(1, rig.Corrections);
    }

    [Fact]
    public async Task WhenOneWrongAddressIsInTheWayOfAnother_OnePollCorrectsThemAll()
    {
        var before = new AccountStore(new CookieContainer(), Secrets(), Path.Combine(_root, "accounts.json"));
        SignInRig.StoreTogether(
            before, "org-1", ("Account 1", "sk-BOB"), ("bob@example.com", "sk-CAT"), ("cat@example.com", "sk-EVE"));
        var rig = Launch();
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.Knows("sk-CAT", "cat@example.com", "org-1");
        rig.Server.Knows("sk-EVE", "eve@example.com", "org-1");

        await rig.PollAsync();

        Assert.Equal(
            new[]
            {
                "org-1: bob@example.com with sk-BOB", "org-1: cat@example.com with sk-CAT",
                "org-1: eve@example.com with sk-EVE",
            },
            rig.StoredEntries());
    }

    [Fact]
    public async Task AnAddressThatCouldNotBeWritten_IsAskedForAgain_BecauseThatSessionCanHaveEndedSince()
    {
        // Alice's entry holds Bob's old session, and he has signed in since. Only his old one is answered about
        // at first, so nothing is written yet. By the next good poll it has ended, and it must not take the place
        // of the one he signed in with.
        var rig = Launch(SignInRig.Stored("alice@example.com", "sk-BOB", "org-1"));
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.Knows("sk-BOB-2", "bob@example.com", "org-1");
        await rig.SignInAsync("window", "sk-BOB-2");
        rig.Server.AnswersInstead = (path, sessionKey) =>
            path == "/api/account" && sessionKey == "sk-BOB-2" ? FakeClaudeServer.Answer("timeout") : null;
        await rig.PollAsync();
        var both = new[] { "org-1: alice@example.com with sk-BOB", "org-1: bob@example.com with sk-BOB-2" };
        Assert.Equal(both, rig.StoredEntries());

        rig.Server.AnswersInstead = (_, sessionKey) => sessionKey == "sk-BOB" ? FakeClaudeServer.Answer("401") : null;
        await rig.PollAsync();

        Assert.Equal(both, rig.StoredEntries());
    }

    [Theory]
    [InlineData("list", "the check")]
    [InlineData("list", "a third person's sign-in through the window")]
    [InlineData("list", "a third person's paste")]
    [InlineData("secret", "the check")]
    [InlineData("secret", "a third person's sign-in through the window")]
    [InlineData("secret", "a third person's paste")]
    public async Task SomebodysSessionOnAnEntryThatWasLocked_IsKept_AndGetsItsOwnAddressAfterTheNextStart(
        string locked, string namedBy)
    {
        // Cat's session is on Bob's entry, and another program has the list or that entry's secret open as the
        // app starts. Bob signs in while claude.ai names nobody. Then it names him, on his new entry. That says
        // nothing about the session on the locked one.
        var before = new AccountStore(new CookieContainer(), Secrets(), Path.Combine(_root, "accounts.json"));
        var lockedId = before.UpsertAccount(SignInRig.Stored("bob@example.com", "sk-CAT", "org-1")).EntryId;
        SignInRig rig;
        using (new FileStream(
            locked == "list" ? Path.Combine(_root, "accounts.json") : Secrets().BlobPath(lockedId),
            FileMode.Open, FileAccess.Read, FileShare.None))
        {
            rig = Launch();
        }
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.Knows("sk-DAN", "dan@example.com", "org-1");
        rig.Server.AnswersInstead = (path, _) => path == "/api/account" ? FakeClaudeServer.Answer("500") : null;
        await rig.SignInAsync("window", "sk-BOB");
        Assert.Equal(new[] { "org-1: Account 1 with sk-BOB" }, rig.StoredEntries());

        rig.Server.AnswersInstead = null;
        await (namedBy == "the check" ? rig.PollAsync()
            : rig.SignInAsync(namedBy.EndsWith("window", StringComparison.Ordinal) ? "window" : "paste", "sk-DAN"));
        Assert.Contains("org-1: bob@example.com with sk-BOB", rig.StoredEntries());

        var next = Launch();
        next.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        next.Server.Knows("sk-CAT", "cat@example.com", "org-1");
        next.Server.Knows("sk-DAN", "dan@example.com", "org-1");
        await next.PollAsync();

        Assert.Equal(
            new[] { "org-1: bob@example.com with sk-BOB", "org-1: cat@example.com with sk-CAT" }
                .Concat(namedBy == "the check" ? Array.Empty<string>() : new[] { "org-1: dan@example.com with sk-DAN" }),
            next.StoredEntries());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AListThatStaysLockedPastTheSignIn_IsReadBeforeAnAddressIsWritten(bool pastTheCheckToo)
    {
        // The same two sessions. An entry in the list is dropped when somebody of that address has signed in
        // since the start. Here nobody was named, so Bob's address must not be on his new entry by the time the
        // list can be read.
        new AccountStore(new CookieContainer(), Secrets(), Path.Combine(_root, "accounts.json"))
            .UpsertAccount(SignInRig.Stored("bob@example.com", "sk-CAT", "org-1"));
        using var list = new FileStream(
            Path.Combine(_root, "accounts.json"), FileMode.Open, FileAccess.Read, FileShare.None);
        var rig = Launch();
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.AnswersInstead = (path, _) => path == "/api/account" ? FakeClaudeServer.Answer("500") : null;
        await rig.SignInAsync("window", "sk-BOB");
        rig.Server.AnswersInstead = null;
        if (pastTheCheckToo)
        {
            await rig.PollAsync();
            Assert.Equal(new[] { "org-1: Account 1 with sk-BOB" }, rig.StoredEntries());
        }

        list.Dispose();
        await rig.PollAsync();

        Assert.Equal(new[] { "org-1: bob@example.com with sk-BOB" }, rig.StoredEntries());
        Assert.Equal(
            new[] { "org-1: bob@example.com with sk-BOB", "org-1: bob@example.com with sk-CAT" },
            StoredEntriesAfterARestart());
    }

    [Theory]
    [InlineData("window")]
    [InlineData("paste")]
    public async Task WhileTheListStaysLocked_APersonWithoutAnAddressCanSignInAgain(string route)
    {
        new AccountStore(new CookieContainer(), Secrets(), Path.Combine(_root, "accounts.json"))
            .UpsertAccount(SignInRig.Stored("cat@example.com", "sk-CAT", "org-9"));
        using var list = new FileStream(
            Path.Combine(_root, "accounts.json"), FileMode.Open, FileAccess.Read, FileShare.None);
        var rig = Launch();
        rig.Server.Knows("sk-ALICE", "alice@example.com", "org-1");
        rig.Server.Knows("sk-ALICE-2", "alice@example.com", "org-1");
        rig.Server.AnswersInstead = (path, _) => path == "/api/account" ? FakeClaudeServer.Answer("500") : null;
        await rig.SignInAsync("window", "sk-ALICE");
        Assert.Equal(new[] { "org-1: Account 1 with sk-ALICE" }, rig.StoredEntries());

        rig.Server.AnswersInstead = null;
        await rig.SignInAsync(route, "sk-ALICE-2");

        Assert.True(rig.SignedIn);
        Assert.Equal(new[] { "org-1: alice@example.com with sk-ALICE-2" }, rig.StoredEntries());
    }

    [Fact]
    public async Task WhileTheListStaysLocked_AGoodPollDoesNotWaitForItWhenEveryAddressIsRight()
    {
        // One try to read a locked file takes 0.2 seconds, on the thread of the windows.
        new AccountStore(new CookieContainer(), Secrets(), Path.Combine(_root, "accounts.json"))
            .UpsertAccount(SignInRig.Stored("cat@example.com", "sk-CAT", "org-9"));
        using var list = new FileStream(
            Path.Combine(_root, "accounts.json"), FileMode.Open, FileAccess.Read, FileShare.None);
        var rig = Launch();
        for (var i = 0; i < 8; i++)
        {
            rig.Server.Knows($"sk-{i}", $"person{i}@example.com", "org-1");
            await rig.SignInAsync("window", $"sk-{i}");
        }

        var watch = Stopwatch.StartNew();
        await rig.PollAsync();

        Assert.Equal(8, rig.SessionsAskedAbout().Distinct().Count());
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(1));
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
    [InlineData("Cloudflare's plain-text page")]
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
        // else's session, so hers cannot go on it, although she is named.
        var before = new AccountStore(new CookieContainer(), Secrets(), Path.Combine(_root, "accounts.json"));
        SignInRig.StoreTogether(before, "org-1", ("alice@example.com", "sk-BOB"), ("Account 2", "sk-ALICE"));
        var rig = Launch();
        rig.Server.Knows("sk-ALICE", "alice@example.com", "org-1");
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.AnswersInstead = (path, sessionKey) =>
            path == "/api/account" && sessionKey == "sk-BOB" ? FakeClaudeServer.Answer("Cloudflare check") : null;

        for (var i = 0; i < 12; i++)
        {
            await rig.PollAsync();
        }

        Assert.Equal(5, rig.SessionsAskedAbout().Count(s => s == "sk-BOB"));
        Assert.Equal(5, rig.SessionsAskedAbout().Count(s => s == "sk-ALICE")); // hers has not been written either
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
        // The sign-in asks whose the entries are too, and writes them. A correction in between would join
        // these two behind its back.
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
        Assert.Equal("sk-BOB", SignInRig.SessionKeyIn(_jar)); // the open account's, not the sign-in's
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
                ("/api/account", "sk-CAT", ClaudeApi.ResolveSeedUserAgent(null)), // what its own poll goes out with
            },
            rig.Server.Requests.Where(r => r.Path == "/api/account").ToArray());
        Assert.Equal("sk-ALICE", SignInRig.SessionKeyIn(_jar)); // the active account's, as before
    }

    [Fact]
    public async Task NothingAboutTheAnswersReachesTheDiagnosticsLog()
    {
        using var log = new RecordingLog();
        var rig = Launch(
            SignInRig.Stored("bob@example.com", "sk-BOB-2", "org-1"), // joins the next one
            SignInRig.Stored("alice@example.com", "sk-BOB", "org-1"),
            SignInRig.Stored("Account 3", "sk-CAT", "org-2"),
            SignInRig.Stored("dan@example.com", "sk-ENDED", "org-3"));
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.Knows("sk-BOB-2", "bob@example.com", "org-1");
        rig.Server.Knows("sk-CAT", "cat@example.com", "org-2");

        await rig.PollAsync();

        Assert.Equal(new[] { "sk-BOB-2", "sk-BOB", "sk-CAT", "sk-ENDED" }, rig.SessionsAskedAbout());
        Assert.Equal(new[] { UsageService.PlanSampleKind }, log.Kinds); // the poll's own record, and no more
    }
}
