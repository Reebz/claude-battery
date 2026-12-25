using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using ClaudeBatteryWin.Models;
using ClaudeBatteryWin.Services;
using ClaudeBatteryWin.Views;
using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// U7: one sign-in revives every organization stored under the same login (R16), a second
/// organization of that login can finally be added (R17), and a paste never moves the user off the
/// account they were looking at (R24).
///
/// The failure this closes: with three organizations expired, a user had to sign in three times,
/// once per organization, with nothing telling them that was what was needed.
/// </summary>
public sealed class RepairAllTests : IDisposable
{
    private readonly string _root;
    private readonly CookieContainer _jar = new();

    public RepairAllTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "cbw-repairall-tests", Guid.NewGuid().ToString("N"));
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

    private AccountStore NewStore() =>
        new(_jar, new SecretStore(Path.Combine(_root, "secrets")), Path.Combine(_root, "accounts.json"));

    private static Organization Org(string uuid, string? name = null) => new() { Uuid = uuid, Name = name };

    private static Account Stored(string org, string key = "sk-expired") => new()
    {
        Email = "me@example.com",
        SessionKey = key,
        OrganizationId = org,
        AllCookieHeader = $"sessionKey={key}; __cf_bm=cf-old",
    };

    private static CapturedCookie[] FreshCookies() => new[]
    {
        AuthManagerTests.Cookie("sessionKey", "sk-fresh"),
        AuthManagerTests.Cookie("__cf_bm", "cf-new"),
    };

    // --- The exact strings ---------------------------------------------------------------------

    [Theory]
    [InlineData(1, true, "Refreshed 1 organization.")]
    [InlineData(2, true, "Refreshed 2 organizations.")]
    [InlineData(3, true, "Refreshed 3 organizations.")]
    public void RepairConfirmation_NamesTheCount(int count, bool viewed, string expected) =>
        Assert.Equal(expected, AuthManager.RepairConfirmation(count, viewed));

    [Fact]
    public void RepairConfirmation_WhenTheViewedAccountWasNotOneOfThem_SaysSoAndSaysWhatToDo() =>
        Assert.Equal(
            "Refreshed 2 organizations, but not the one you're viewing - switch to a refreshed one, or paste that account's cookie header.",
            AuthManager.RepairConfirmation(2, viewedAccountRepaired: false));

    [Theory]
    [InlineData(0, "Signed in as me@x.com.")]
    [InlineData(2, "Signed in as me@x.com. Refreshed 2 organizations.")]
    public void SignInConfirmation_AddsTheRepairSentenceOnlyWhenThereWasARepair(int count, string expected) =>
        Assert.Equal(expected, AuthManager.SignInConfirmation("me@x.com", count));

    // --- One sign-in through the window repairs every stored organization ----------------------

    [Fact]
    public async Task ThreeStoredAndExpired_OneSignInRefreshesAllThree()
    {
        // Covers AE4.
        var store = NewStore();
        store.UpsertAccount(Stored("org-a"));
        store.UpsertAccount(Stored("org-b"));
        store.UpsertAccount(Stored("org-c"));

        var api = new FakeClaudeApi { Orgs = new[] { Org("org-a"), Org("org-b"), Org("org-c") } };
        var (manager, web, _, _, confirmations) = NewManagerOn(store, api);

        manager.PresentLogin();
        web.RaiseCookiesObserved(FreshCookies());
        await manager.LastDiscoveryTask!;

        Assert.Equal(3, store.Accounts.Count);
        Assert.All(store.Accounts, a => Assert.Equal("sk-fresh", a.SessionKey));
        Assert.Equal(new[] { "Refreshed 3 organizations." }, confirmations.ToArray());
        Assert.Equal(LoginStateKind.Active, manager.LoginState.Kind);
    }

    [Fact]
    public async Task AllStored_SwitchTargetIsTheActiveAccount_NotTheFirstWritten()
    {
        var store = NewStore();
        store.UpsertAccount(Stored("org-a"));
        store.UpsertAccount(Stored("org-b"));
        var second = store.Accounts.First(a => a.OrganizationId == "org-b");
        store.SwitchTo(second.Id);

        var api = new FakeClaudeApi { Orgs = new[] { Org("org-a"), Org("org-b") } };
        var (manager, web, _, _, _) = NewManagerOn(store, api);

        manager.PresentLogin();
        web.RaiseCookiesObserved(FreshCookies());
        await manager.LastDiscoveryTask!;

        // Only the active account's write re-primes the live jar, so ending anywhere else would
        // leave the session that is polling on stale cookies.
        Assert.Equal(second.Id, store.ActiveAccountId);
    }

    [Fact]
    public async Task PlainReAuthOfOneAccount_SaysNothing()
    {
        var store = NewStore();
        store.UpsertAccount(Stored("org-a"));

        var api = new FakeClaudeApi { Orgs = new[] { Org("org-a") } };
        var (manager, web, _, _, confirmations) = NewManagerOn(store, api);

        manager.PresentLogin();
        web.RaiseCookiesObserved(FreshCookies());
        await manager.LastDiscoveryTask!;

        Assert.Empty(confirmations); // one account repaired, nothing worth a sentence
    }

    [Fact]
    public async Task AllStored_Repair_PersistsTheCapturedUserAgentOnEveryRepairedAccount()
    {
        // Cloudflare binds the fresh cf_clearance to the WebView2 UA it was issued to. Every poll
        // goes out under the STORED UA, so a repair that kept the old one polled the new cookies
        // under the wrong UA and got a 403 right after a good sign-in (U1/U2).
        var store = NewStore();
        store.UpsertAccount(Stored("org-a") with { UserAgent = "UA/Old" });
        store.UpsertAccount(Stored("org-b"));

        var api = new FakeClaudeApi { Orgs = new[] { Org("org-a"), Org("org-b") } };
        var (manager, web, _, _, _) = NewManagerOn(store, api);

        manager.PresentLogin();
        web.UserAgent = "UA/WebView2";
        web.RaiseCookiesObserved(FreshCookies());
        await manager.LastDiscoveryTask!;

        Assert.All(store.Accounts, a => Assert.Equal("sk-fresh", a.SessionKey));
        Assert.All(store.Accounts, a => Assert.Equal("UA/WebView2", a.UserAgent));
        Assert.All(NewStore().Accounts, a => Assert.Equal("UA/WebView2", a.UserAgent)); // persisted
    }

    [Fact]
    public async Task AddingTheSecondOrganisation_PersistsTheCapturedUserAgentOnTheRevivedSibling()
    {
        var store = NewStore();
        store.UpsertAccount(Stored("org-personal") with { UserAgent = "UA/Old" });

        var api = new FakeClaudeApi { Orgs = new[] { Org("org-personal"), Org("org-team") } };
        var (manager, web, picker, _, _) = NewManagerOn(store, api);
        picker.Choice = Org("org-team");

        manager.PresentLogin();
        web.UserAgent = "UA/WebView2";
        web.RaiseCookiesObserved(FreshCookies());
        await manager.LastDiscoveryTask!;

        var sibling = store.Accounts.First(a => a.OrganizationId == "org-personal");
        Assert.Equal("sk-fresh", sibling.SessionKey);
        Assert.Equal("UA/WebView2", sibling.UserAgent);
    }

    private (AuthManager Manager, FakeLoginWebView WebView, FakeOrgPicker Picker, AccountStore Store, List<string> Confirmations)
        NewManagerOn(AccountStore store, FakeClaudeApi api)
    {
        var web = new FakeLoginWebView();
        var picker = new FakeOrgPicker();
        var manager = new AuthManager(api, store, new FakeLoginWebViewFactory(web), picker);
        var confirmations = new List<string>();
        manager.OnSignInConfirmation = confirmations.Add;
        return (manager, web, picker, store, confirmations);
    }

    // --- Two people in one organization (issue #64) ---------------------------------------------

    /// Every case below holds for both ways to sign in: through the window and by paste.
    private static readonly string[] Routes = { "window", "paste" };

    [Theory]
    [InlineData("window", false)]
    [InlineData("window", true)]
    [InlineData("paste", false)]
    [InlineData("paste", true)]
    public async Task ASecondPersonInAStoredOrganization_GetsTheirOwnEntryAndIsTheActiveOne(string route, bool asksWhichOne)
    {
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored("alice@example.com", "sk-ALICE", "org-1") with { RateLimitTier = "tier-of-alice" });
        store.UpsertAccount(SignInRig.Stored("alice@example.com", "sk-ALICE", "org-2"));
        var alices = store.Accounts.ToArray();
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-ALICE", "alice@example.com", "org-1", "org-2");
        rig.Server.Knows("sk-BOB", "bob@example.com", asksWhichOne ? new[] { "org-1", "org-2" } : new[] { "org-1" });

        await rig.SignInAsync(route, "sk-BOB", choice: "org-1");

        Assert.True(rig.SignedIn);
        Assert.Equal(asksWhichOne ? Array.Empty<string>() : null, rig.MarkedOrganizations);
        Assert.Equal(alices, store.Accounts.Take(2)); // her sessions, plan and all
        var bob = Assert.Single(store.Accounts.Skip(2));
        Assert.Equal(("org-1", "bob@example.com", "sk-BOB"), (bob.OrganizationId, bob.Email, bob.SessionKey));
        Assert.Equal(bob, store.ActiveAccount);
    }

    [Theory]
    [InlineData("window")]
    [InlineData("paste")]
    public async Task WhenTwoPeopleShareTwoOrganizations_SigningInAgainRepairsOnlyThatPersonsEntries(string route)
    {
        var store = NewStore();
        foreach (var org in new[] { "org-1", "org-2" })
        {
            store.UpsertAccount(SignInRig.Stored("alice@example.com", "sk-ALICE", org));
            store.UpsertAccount(SignInRig.Stored("bob@example.com", "sk-BOB", org));
        }
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-ALICE", "alice@example.com", "org-1", "org-2");
        rig.Server.Knows("sk-BOB-2", "bob@example.com", "org-1", "org-2");

        await rig.SignInAsync(route, "sk-BOB-2");

        Assert.Equal(
            new[]
            {
                "org-1: alice@example.com with sk-ALICE",
                "org-1: bob@example.com with sk-BOB-2",
                "org-2: alice@example.com with sk-ALICE",
                "org-2: bob@example.com with sk-BOB-2",
            },
            rig.StoredEntries());
        if (route == "window")
        {
            Assert.Equal(new[] { "Refreshed 2 organizations." }, rig.Confirmations.ToArray());
            Assert.Equal("bob@example.com", store.ActiveAccount!.Email); // the person who just signed in
        }
        else
        {
            // A paste never moves the user, and says that the account on screen is not one of the two.
            Assert.Equal(ManualSignInResult.AlreadySignedInAllOrgs(2, activeAccountRefreshed: false), rig.PasteResult);
            Assert.Equal("alice@example.com", store.ActiveAccount!.Email);
        }
        Assert.Equal(store.ActiveAccount.SessionKey, SignInRig.SessionKeyIn(_jar));
    }

    [Theory]
    [InlineData("window")]
    [InlineData("paste")]
    public async Task ASecondPersonWhoChoosesTheirOwnOtherOrganization_LeavesTheSharedEntryAlone(string route)
    {
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored("alice@example.com", "sk-ALICE", "org-1"));
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-ALICE", "alice@example.com", "org-1");
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1", "org-2");

        await rig.SignInAsync(route, "sk-BOB", choice: "org-2");

        Assert.True(rig.SignedIn);
        Assert.Equal(
            new[] { "org-1: alice@example.com with sk-ALICE", "org-2: bob@example.com with sk-BOB" }, rig.StoredEntries());
        Assert.Equal(0, rig.PasteResult?.RefreshedCount ?? rig.Confirmations.Count); // nothing of his to repair
    }

    [Theory]
    [InlineData("window", "org-1")]
    [InlineData("window", "org-1", "org-2")]
    [InlineData("paste", "org-1")]
    [InlineData("paste", "org-1", "org-2")]
    public async Task TwoPeopleStoredAndNobodyNamed_ChangesNothingAndAsksToTryAgain(
        string route, params string[] organizations)
    {
        var store = NewStore();
        foreach (var org in organizations)
        {
            store.UpsertAccount(SignInRig.Stored("alice@example.com", "sk-ALICE", org));
            store.UpsertAccount(SignInRig.Stored("bob@example.com", "sk-BOB", org));
        }
        var rig = new SignInRig(store, _jar);
        var before = rig.StoredEntries();
        rig.Server.Knows("sk-BOB-2", "bob@example.com", organizations);
        rig.Server.AnswersInstead = (path, _) => path == "/api/account" ? FakeClaudeServer.Answer("404") : null;

        await rig.SignInAsync(route, "sk-BOB-2");

        Assert.Equal(before, rig.StoredEntries());
        Assert.Equal("sk-ALICE", SignInRig.SessionKeyIn(_jar)); // she is active, and polling goes on as her
        Assert.True(rig.AskedToTryAgain);
    }

    [Theory]
    [InlineData("window")]
    [InlineData("paste")]
    public async Task ThePickerMarksOnlyWhatThisPersonAlreadyHas(string route)
    {
        // "org-1" and "org-4" are stored, but for somebody else: choosing them adds an entry, so they
        // are not marked. "org-3" has an entry this sign-in may take over.
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored("alice@example.com", "sk-ALICE", "org-1"));
        store.UpsertAccount(SignInRig.Stored("bob@example.com", "sk-BOB", "org-2"));
        store.UpsertAccount(SignInRig.Stored("Account 3", "sk-ENDED", "org-3"));
        store.UpsertAccount(SignInRig.Stored("Account 4", "sk-CAT", "org-4"));
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-CAT", "cat@example.com", "org-4");
        rig.Server.Knows("sk-BOB-2", "bob@example.com", "org-1", "org-2", "org-3", "org-4", "org-5");

        await rig.SignInAsync(route, "sk-BOB-2");

        Assert.Equal(new[] { "org-2", "org-3" }, rig.MarkedOrganizations);
    }

    [Theory]
    [InlineData("window")]
    [InlineData("paste")]
    public async Task ASecondPersonWithTenEntriesStored_IsToldToRemoveOneAndNothingIsWritten(string route)
    {
        var store = NewStore();
        for (var i = 1; i <= 10; i++)
        {
            store.UpsertAccount(SignInRig.Stored("alice@example.com", "sk-ALICE", $"org-{i}"));
        }
        var rig = new SignInRig(store, _jar);
        var before = rig.StoredEntries();
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");

        await rig.SignInAsync(route, "sk-BOB");

        Assert.Equal(before, rig.StoredEntries());
        Assert.Equal("sk-ALICE", SignInRig.SessionKeyIn(_jar));
        if (route == "window")
        {
            Assert.Equal(
                LoginState.ErrorWith("You can have up to 10 accounts. Remove one first in Settings, then try again."),
                rig.Manager.LoginState);
        }
        else
        {
            Assert.Equal(ManualSignInResult.AccountLimitReached, rig.PasteResult);
        }
    }

    // --- An entry nobody is named on, or a sign-in nobody is named for --------------------------

    [Theory]
    [InlineData("window")]
    [InlineData("paste")]
    public async Task AnUnnamedEntryOfSomebodyElse_GetsTheirAddressAndIsKept(string route)
    {
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored("Account 1", "sk-ALICE", "org-1") with { Nickname = "Work" });
        var alice = store.Accounts[0];
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-ALICE", "alice@example.com", "org-1");
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");

        await rig.SignInAsync(route, "sk-BOB");

        Assert.Equal(alice with { Email = "alice@example.com" }, store.Accounts.Single(a => a.Id == alice.Id));
        Assert.Equal(
            new[] { "org-1: alice@example.com with sk-ALICE", "org-1: bob@example.com with sk-BOB" }, rig.StoredEntries());
    }

    [Theory]
    [InlineData("window", false)]
    [InlineData("window", true)]
    [InlineData("paste", false)]
    [InlineData("paste", true)]
    public async Task AnUnnamedEntryOfTheSamePersonOrOfAnEndedSession_IsRepairedNotDuplicated(string route, bool stillWorks)
    {
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored("Account 3", "sk-OLD", "org-1") with { Nickname = "Work" });
        var stored = store.Accounts[0];
        var rig = new SignInRig(store, _jar);
        if (stillWorks)
        {
            rig.Server.Knows("sk-OLD", "bob@example.com", "org-1");
        }
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");

        await rig.SignInAsync(route, "sk-BOB");

        Assert.True(rig.SignedIn);
        var repaired = Assert.Single(store.Accounts);
        Assert.Equal((stored.Id, "Work"), (repaired.Id, repaired.Nickname));
        Assert.Equal(("bob@example.com", "sk-BOB"), (repaired.Email, repaired.SessionKey));
    }

    [Theory]
    [InlineData("window")]
    [InlineData("paste")]
    public async Task OfTwoUnnamedEntriesInOneOrganization_ThePersonsOwnIsRepaired(string route)
    {
        var store = NewStore();
        SignInRig.StoreTogether(store, "org-1", ("Account 1", "sk-ALICE"), ("Account 2", "sk-BOB"));
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-ALICE", "alice@example.com", "org-1");
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.Knows("sk-BOB-2", "bob@example.com", "org-1");

        await rig.SignInAsync(route, "sk-BOB-2");

        Assert.Equal(
            new[] { "org-1: alice@example.com with sk-ALICE", "org-1: bob@example.com with sk-BOB-2" }, rig.StoredEntries());
    }

    // An earlier beta could leave one person's session on the entry with another person's address. In the next
    // four, Cat's is on Bob's entry, and his own is on one without an address. Giving that one his address
    // joins the two, and Cat's session would be lost.

    [Theory]
    [InlineData("window", true)]
    [InlineData("window", false)]
    [InlineData("paste", true)]
    [InlineData("paste", false)]
    public async Task ASignInOfAThirdPerson_GivesASessionUnderTheWrongAddressItsOwnEntry(string route, bool isStoredFirst)
    {
        var store = NewStore();
        var entries = new[] { ("bob@example.com", "sk-CAT"), ("Account 2", "sk-BOB") };
        SignInRig.StoreTogether(store, "org-1", isStoredFirst ? entries : Enumerable.Reverse(entries).ToArray());
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-CAT", "cat@example.com", "org-1");
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.Knows("sk-DAN", "dan@example.com", "org-1");

        await rig.SignInAsync(route, "sk-DAN");

        Assert.True(rig.SignedIn);
        Assert.Equal(
            new[]
            {
                "org-1: bob@example.com with sk-BOB", "org-1: cat@example.com with sk-CAT",
                "org-1: dan@example.com with sk-DAN",
            },
            rig.StoredEntries());
    }

    [Theory]
    [InlineData("window", "Cloudflare check")]
    [InlineData("window", "200 without an address")]
    [InlineData("paste", "Cloudflare check")]
    [InlineData("paste", "200 without an address")]
    public async Task WhenNobodySaysWhoseASessionUnderTheWrongAddressIs_ASignInOfAThirdPersonChangesNothing(
        string route, string answer)
    {
        var store = NewStore();
        SignInRig.StoreTogether(store, "org-1", ("bob@example.com", "sk-CAT"), ("Account 2", "sk-BOB"));
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-CAT", "cat@example.com", "org-1");
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.Knows("sk-DAN", "dan@example.com", "org-1");
        rig.Server.AnswersInstead = (path, sessionKey) =>
            path == "/api/account" && sessionKey == "sk-CAT" ? FakeClaudeServer.Answer(answer) : null;
        var before = rig.StoredEntries();

        await rig.SignInAsync(route, "sk-DAN");

        Assert.True(rig.AskedToTryAgain);
        Assert.Equal(before, rig.StoredEntries());
    }

    [Theory]
    [InlineData("window")]
    [InlineData("paste")]
    public async Task ASessionUnderTheWrongAddressInAnotherOrganization_DoesNotStopASignInOfAThirdPerson(string route)
    {
        // Dan is not in that organization, so nobody asks about Cat's session there. Bob's own is stored in
        // both, and only the entry beside hers has to stay without his address.
        var store = NewStore();
        SignInRig.StoreTogether(store, "org-2", ("bob@example.com", "sk-CAT"), ("Account 2", "sk-BOB"));
        SignInRig.StoreTogether(store, "org-1", ("Account 3", "sk-BOB"));
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-CAT", "cat@example.com", "org-2");
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1", "org-2");
        rig.Server.Knows("sk-DAN", "dan@example.com", "org-1");

        await rig.SignInAsync(route, "sk-DAN");

        Assert.True(rig.SignedIn);
        Assert.Equal(
            new[]
            {
                "org-1: bob@example.com with sk-BOB", "org-1: dan@example.com with sk-DAN",
                "org-2: Account 2 with sk-BOB", "org-2: bob@example.com with sk-CAT",
            },
            rig.StoredEntries());
    }

    [Theory]
    [InlineData("window")]
    [InlineData("paste")]
    public async Task WhenOneWrongAddressIsInTheWayOfAnother_OneSignInCorrectsThemAll(string route)
    {
        // Bob's address is on Cat's session and hers on Eve's, so his can only go where it belongs once both
        // of the others have.
        var store = NewStore();
        SignInRig.StoreTogether(
            store, "org-1", ("Account 1", "sk-BOB"), ("bob@example.com", "sk-CAT"), ("cat@example.com", "sk-EVE"));
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.Knows("sk-CAT", "cat@example.com", "org-1");
        rig.Server.Knows("sk-EVE", "eve@example.com", "org-1");
        rig.Server.Knows("sk-DAN", "dan@example.com", "org-1");

        await rig.SignInAsync(route, "sk-DAN");

        Assert.True(rig.SignedIn);
        Assert.Equal(
            new[]
            {
                "org-1: bob@example.com with sk-BOB", "org-1: cat@example.com with sk-CAT",
                "org-1: dan@example.com with sk-DAN", "org-1: eve@example.com with sk-EVE",
            },
            rig.StoredEntries());
    }

    [Theory]
    [InlineData("window")]
    [InlineData("paste")]
    public async Task APersonWithAnEntryOfTheirOwn_NeedsNoAnswerAboutAnUnnamedOneBesideIt(string route)
    {
        var store = NewStore();
        SignInRig.StoreTogether(store, "org-1", ("Account 1", "sk-WHO"), ("bob@example.com", "sk-BOB"));
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-BOB-2", "bob@example.com", "org-1");

        await rig.SignInAsync(route, "sk-BOB-2");

        Assert.Equal(new[] { "org-1: Account 1 with sk-WHO", "org-1: bob@example.com with sk-BOB-2" }, rig.StoredEntries());
        Assert.All(rig.Server.Requests, request => Assert.Equal("sk-BOB-2", request.SessionKey));
    }

    [Theory]
    [InlineData("window", null)]
    [InlineData("window", "org-3")]
    [InlineData("paste", null)]
    [InlineData("paste", "org-3")]
    public async Task OneSignIn_PutsTheAddressOnEveryUnnamedEntryItRepairs(string route, string? addedToo)
    {
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored("Account 1", "sk-OLD-1", "org-1"));
        store.UpsertAccount(SignInRig.Stored("Account 2", "sk-OLD-2", "org-2"));
        var rig = new SignInRig(store, _jar);
        var organizations = addedToo is null ? new[] { "org-1", "org-2" } : new[] { "org-1", "org-2", addedToo };
        rig.Server.Knows("sk-BOB", "bob@example.com", organizations);

        await rig.SignInAsync(route, "sk-BOB", choice: addedToo);

        Assert.True(rig.SignedIn);
        Assert.Equal(organizations.Select(org => $"{org}: bob@example.com with sk-BOB"), rig.StoredEntries());
    }

    public static TheoryData<string, string, string, bool> LookupsThatReachNobody()
    {
        var cases = new TheoryData<string, string, string, bool>();
        foreach (var route in Routes)
        {
            foreach (var label in new[] { "alice@example.com", "Account 1" })
            {
                foreach (var answer in new[] { "timeout", "500", "Cloudflare check" })
                {
                    cases.Add(route, label, answer, false);
                }

                // Knowing that the stored session has ended does not say whose entry it is.
                cases.Add(route, label, "timeout", true);
            }
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(LookupsThatReachNobody))]
    public async Task WhenTheLookupReachesNobody_AStoredEntryStaysAsItIs(
        string route, string label, string answer, bool storedSessionHasEnded)
    {
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored(label, "sk-STORED", "org-1"));
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-NEW", "bob@example.com", "org-1");
        rig.Server.AnswersInstead = (path, sessionKey) =>
            sessionKey == "sk-NEW" ? path == "/api/account" ? FakeClaudeServer.Answer(answer) : null
            : storedSessionHasEnded ? null
            : FakeClaudeServer.Answer(answer);

        await rig.SignInAsync(route, "sk-NEW");

        Assert.Equal(new[] { $"org-1: {label} with sk-STORED" }, rig.StoredEntries());
        Assert.Equal("sk-STORED", SignInRig.SessionKeyIn(_jar));
        Assert.True(rig.AskedToTryAgain);
    }

    [Theory]
    [InlineData("window", "timeout")]
    [InlineData("window", "500")]
    [InlineData("window", "Cloudflare check")]
    [InlineData("window", "Cloudflare's plain-text page")]
    [InlineData("window", "404")]
    [InlineData("window", "403 cut off")]
    [InlineData("paste", "timeout")]
    [InlineData("paste", "500")]
    [InlineData("paste", "Cloudflare check")]
    [InlineData("paste", "Cloudflare's plain-text page")]
    [InlineData("paste", "404")]
    [InlineData("paste", "403 cut off")]
    public async Task AnUnnamedEntryClaudeSaysNothingAbout_StaysAsItIs(string route, string answer)
    {
        // The person signing in is known, and the entry may be somebody else's.
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored("Account 1", "sk-STORED", "org-1"));
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.AnswersInstead = (_, sessionKey) => sessionKey == "sk-STORED" ? FakeClaudeServer.Answer(answer) : null;

        await rig.SignInAsync(route, "sk-BOB");

        Assert.Equal(new[] { "org-1: Account 1 with sk-STORED" }, rig.StoredEntries());
        Assert.True(rig.AskedToTryAgain);
    }

    [Theory]
    [InlineData("window")]
    [InlineData("paste")]
    public async Task AnEntryThatCannotBeDecided_DoesNotStopTheOthersFromBeingRepaired(string route)
    {
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored("bob@example.com", "sk-BOB", "org-1"));
        store.UpsertAccount(SignInRig.Stored("Account 2", "sk-WHO", "org-2"));
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-BOB-2", "bob@example.com", "org-1", "org-2");
        rig.Server.AnswersInstead = (_, sessionKey) => sessionKey == "sk-WHO" ? FakeClaudeServer.Answer("timeout") : null;

        await rig.SignInAsync(route, "sk-BOB-2");

        Assert.True(rig.SignedIn);
        Assert.Equal(new[] { "org-1: bob@example.com with sk-BOB-2", "org-2: Account 2 with sk-WHO" }, rig.StoredEntries());
    }

    [Theory]
    [InlineData("window", "sk-WHO", "org-2: bob@example.com with sk-BOB")]
    [InlineData("window", "sk-BOB", "org-2: Account 2 with sk-BOB")]
    [InlineData("paste", "sk-WHO", "org-2: bob@example.com with sk-BOB")]
    [InlineData("paste", "sk-BOB", "org-2: Account 2 with sk-BOB")]
    public async Task AnEntryThatCannotBeDecided_OnlyStopsASignInToItsOwnOrganization(
        string route, string cannotBeAsked, string added)
    {
        // Whether claude.ai says nothing about the entry or nothing about the person signing in.
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored("Account 1", "sk-WHO", "org-1"));
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1", "org-2");
        rig.Server.AnswersInstead = (path, sessionKey) =>
            path == "/api/account" && sessionKey == cannotBeAsked ? FakeClaudeServer.Answer("timeout") : null;
        if (cannotBeAsked == "sk-WHO")
        {
            rig.Server.Knows("sk-WHO", "alice@example.com", "org-1"); // so its organizations do not refuse it
        }

        await rig.SignInAsync(route, "sk-BOB", choice: "org-1");
        Assert.True(rig.AskedToTryAgain);
        Assert.Equal(new[] { "org-1: Account 1 with sk-WHO" }, rig.StoredEntries());

        rig.Manager.RetryLogin(); // clears the error in the window
        await rig.SignInAsync(route, "sk-BOB", choice: "org-2");
        Assert.True(rig.SignedIn);
        Assert.Equal(new[] { "org-1: Account 1 with sk-WHO", added }, rig.StoredEntries());
    }

    [Theory]
    [InlineData("window", "200 without an address")]
    [InlineData("window", "404")]
    [InlineData("window", "403")]
    [InlineData("paste", "200 without an address")]
    [InlineData("paste", "404")]
    [InlineData("paste", "403")]
    public async Task WhenClaudeNamesNobody_TheOnlyEntryIsRepairedOnceItsSessionHasEnded(string route, string answer)
    {
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored("first-owner@example.com", "sk-OLD", "org-1"));
        var stored = store.Accounts[0];
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-NEW", "bob@example.com", "org-1");
        rig.Server.AnswersInstead = (path, _) => path == "/api/account" ? FakeClaudeServer.Answer(answer) : null;

        await rig.SignInAsync(route, "sk-NEW");

        Assert.True(rig.SignedIn);
        var repaired = Assert.Single(store.Accounts);
        Assert.Equal(stored.Id, repaired.Id);
        Assert.Equal("sk-NEW", repaired.SessionKey);
        Assert.Equal("first-owner@example.com", repaired.Email); // nobody was named, so nothing replaces it
    }

    [Theory]
    [InlineData("window", "404", "everybody")]
    [InlineData("window", "403", "everybody")]
    [InlineData("window", "404", "the new session")]
    [InlineData("paste", "404", "everybody")]
    [InlineData("paste", "403", "everybody")]
    [InlineData("paste", "404", "the new session")]
    public async Task WhenClaudeNamesNobody_AnEntryWhoseSessionStillWorksStaysAsItIs(
        string route, string answer, string answered)
    {
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored("Account 1", "sk-ALICE", "org-1"));
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-ALICE", "alice@example.com", "org-1");
        rig.Server.Knows("sk-NEW", "bob@example.com", "org-1");
        rig.Server.AnswersInstead = (path, sessionKey) =>
            path == "/api/account" && (answered == "everybody" || sessionKey == "sk-NEW")
                ? FakeClaudeServer.Answer(answer)
                : null;

        await rig.SignInAsync(route, "sk-NEW");

        Assert.Equal(new[] { "org-1: Account 1 with sk-ALICE" }, rig.StoredEntries());
        Assert.True(rig.AskedToTryAgain);
    }

    // --- How a stored session is asked whose it is ----------------------------------------------

    [Theory]
    [InlineData("window")]
    [InlineData("paste")]
    public async Task AStoredSessionIsAskedWithTheSignInsOwnCloudflareCookies(string route)
    {
        // Cloudflare can refuse the entry's old ones every time, and the person could then never sign in
        // again. It has just let the new ones through.
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored("Account 1", "sk-OLD", "org-1", userAgent: "UA/Old") with
        {
            AllCookieHeader = "sessionKey=sk-OLD; cf_clearance=cl-sk-OLD; __cf_bm=bm-old",
        });
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-NEW", "bob@example.com", "org-1");
        rig.Server.OnlyClearance = "cl-sk-NEW";

        await rig.SignInAsync(route, "sk-NEW");

        Assert.Equal(new[] { "org-1: bob@example.com with sk-NEW" }, rig.StoredEntries());
        var userAgent = route == "window" ? SignInRig.WindowUserAgent : "UA/Old"; // what a paste goes out with
        Assert.Equal(
            new (string, string?, string)[]
            {
                ("/api/organizations", "sk-NEW", userAgent),
                ("/api/account", "sk-NEW", userAgent),
                ("/api/account", "sk-OLD", userAgent),
            },
            rig.Server.Requests.ToArray());
    }

    [Theory]
    [InlineData("window")]
    [InlineData("paste")]
    public async Task AnEntryThatGotAnotherSessionWhileItsOldOneWasAsked_StaysAsItIs(string route)
    {
        // The answer is about a session the entry no longer has.
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored("Account 1", "sk-OLD", "org-1"));
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.AnswersInstead = (_, sessionKey) =>
        {
            if (sessionKey == "sk-OLD")
            {
                store.UpdateSession(store.Accounts[0].Id, "sk-NEWER");
            }
            return null;
        };

        await rig.SignInAsync(route, "sk-BOB");

        Assert.Equal(new[] { "org-1: Account 1 with sk-NEWER" }, rig.StoredEntries());
        Assert.True(rig.AskedToTryAgain);
    }

    [Fact]
    public async Task StoredSessionsAreAskedTogether_SoASlowConnectionCostsOneWait()
    {
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored("Account 1", "sk-1", "org-1"));
        store.UpsertAccount(SignInRig.Stored("Account 2", "sk-2", "org-2"));
        store.UpsertAccount(SignInRig.Stored("Account 3", "sk-1", "org-3")); // the first one's session
        var answer = new TaskCompletionSource<SessionOwner>();
        var api = new FakeClaudeApi
        {
            Orgs = new[] { Org("org-1"), Org("org-2"), Org("org-3") },
            Person = new SessionOwner(SessionOwnerKind.Named, "bob@example.com"),
            StoredSession = answer.Task,
        };
        var (manager, web, _, _, _) = NewManagerOn(store, api);

        manager.PresentLogin();
        web.RaiseCookiesObserved(FreshCookies());

        Assert.Equal(new[] { "sk-1", "sk-2" }, api.StoredSessionsAsked); // all out before any answer
        answer.SetResult(new SessionOwner(SessionOwnerKind.Refused));
        await manager.LastDiscoveryTask!;
        Assert.All(store.Accounts, a => Assert.Equal("sk-fresh", a.SessionKey));
    }

    [Fact]
    public async Task ClosingTheWindowWhileAStoredSessionIsAsked_WritesNothing()
    {
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored("Account 1", "sk-ALICE", "org-1"));
        var answer = new TaskCompletionSource<SessionOwner>();
        var api = new FakeClaudeApi
        {
            Orgs = new[] { Org("org-1") },
            Person = new SessionOwner(SessionOwnerKind.Named, "bob@example.com"),
            StoredSession = answer.Task,
        };
        var (manager, web, _, _, _) = NewManagerOn(store, api);
        manager.PresentLogin();
        web.RaiseCookiesObserved(FreshCookies());

        web.RaiseClosed();
        answer.SetResult(new SessionOwner(SessionOwnerKind.Named, "alice@example.com")); // already on its way
        await manager.LastDiscoveryTask!;

        Assert.Equal(LoginStateKind.Idle, manager.LoginState.Kind);
        Assert.Equal(("Account 1", "sk-ALICE"), (store.Accounts.Single().Email, store.Accounts.Single().SessionKey));
    }

    // --- A second organization of the same login can be added -----------------------------------

    [Fact]
    public async Task PersonalStored_PickingTheTeamOrganisationStoresBoth()
    {
        // Covers AE5: this used to be impossible, because the stored organization was reused
        // silently and the unadded one was never offered.
        var store = NewStore();
        store.UpsertAccount(Stored("org-personal"));

        var api = new FakeClaudeApi
        {
            Orgs = new[] { Org("org-personal", name: "Personal"), Org("org-team", name: "Team") }
        };
        var (manager, web, picker, _, _) = NewManagerOn(store, api);
        picker.Choice = Org("org-team", name: "Team");

        manager.PresentLogin();
        web.RaiseCookiesObserved(FreshCookies());
        await manager.LastDiscoveryTask!;

        Assert.True(picker.WasAsked);
        Assert.Equal(2, store.Accounts.Count);
        Assert.Contains(store.Accounts, a => a.OrganizationId == "org-team");
        Assert.Contains(store.Accounts, a => a.OrganizationId == "org-personal");
        Assert.Equal("org-team", store.ActiveAccount!.OrganizationId);
    }

    [Fact]
    public async Task AddingTheSecondOrganisation_AlsoRevivesTheFirst()
    {
        var store = NewStore();
        store.UpsertAccount(Stored("org-personal"));

        var api = new FakeClaudeApi { Orgs = new[] { Org("org-personal"), Org("org-team") } };
        var (manager, web, picker, _, confirmations) = NewManagerOn(store, api);
        picker.Choice = Org("org-team");

        manager.PresentLogin();
        web.RaiseCookiesObserved(FreshCookies());
        await manager.LastDiscoveryTask!;

        Assert.Equal("sk-fresh", store.Accounts.First(a => a.OrganizationId == "org-personal").SessionKey);
        // The organization signed in to was newly added, so only the sibling counts as repaired.
        Assert.Equal(new[] { "Refreshed 1 organization." }, confirmations.ToArray());
    }

    // --- The picker marks what is already stored ------------------------------------------------

    [Fact]
    public void Picker_MarksTheOrganisationsThatAlreadyHaveAnAccount()
    {
        var labels = OrgPickerView.BuildDisambiguatedLabels(
            new[] { Org("org-personal", name: "Personal"), Org("org-team", name: "Team") },
            new[] { "org-personal" });

        Assert.Equal(new[] { "Personal (already added)", "Team" }, labels.ToArray());
    }

    [Fact]
    public void Picker_WithNothingStored_MarksNothing()
    {
        var labels = OrgPickerView.BuildDisambiguatedLabels(
            new[] { Org("org-a", name: "Acme"), Org("org-b", name: "Beta") });

        Assert.Equal(new[] { "Acme", "Beta" }, labels.ToArray());
    }

    [WpfFact]
    public async Task PasteThatFindsTwoOrganisations_NamesEachOneInTheSettingsBox()
    {
        var store = NewStore();
        var api = new FakeClaudeApi { Orgs = new[] { Org("org-a", name: "Acme"), Org("org-b", name: "Beta") } };
        // The window is laid out but never shown, so nothing asks the updater or the registry anything.
        var window = new SettingsWindow(
            store,
            new ManualSignIn(api, store),
            new AutostartService(),
            new AppSettings(Path.Combine(_root, "settings.json")),
            new UpdateService(updater: null!, teardown: null!));

        window.CookieHeaderBox.Password = "sessionKey=sk-pasted; __cf_bm=cf-new";
        window.ValidateAddButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        for (var i = 0; i < 100 && window.OrgPickerPanel.Visibility != Visibility.Visible; i++)
        {
            await Task.Delay(50);
        }
        Assert.Equal(Visibility.Visible, window.OrgPickerPanel.Visibility);

        Assert.Equal("Acme", TextShownIn(window, window.OrgPicker));
        window.OrgPicker.SelectedIndex = 1;
        Assert.Equal("Beta", TextShownIn(window, window.OrgPicker));
    }

    /// <summary>The text a control draws once the window's content has been laid out.</summary>
    private static string TextShownIn(Window window, DependencyObject control)
    {
        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(window.Width, window.Height));
        content.Arrange(new Rect(0, 0, window.Width, window.Height));
        content.UpdateLayout();
        return string.Concat(TextBlocksIn(control).Select(t => t.Text));
    }

    private static IEnumerable<TextBlock> TextBlocksIn(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is TextBlock text)
            {
                yield return text;
            }
            foreach (var nested in TextBlocksIn(child))
            {
                yield return nested;
            }
        }
    }

    // --- A paste repairs without moving the user ------------------------------------------------

    [Fact]
    public async Task PasteThatOnlyRepairs_DoesNotSwitchTheActiveAccount()
    {
        // Covers R24: the user is looking at one account and fixed another; they must not find
        // themselves somewhere else.
        var store = NewStore();
        store.UpsertAccount(Stored("org-a"));
        store.UpsertAccount(Stored("org-b"));
        var viewing = store.Accounts.First(a => a.OrganizationId == "org-b");
        store.SwitchTo(viewing.Id);

        var api = new FakeClaudeApi { Orgs = new[] { Org("org-a"), Org("org-b") } };
        var result = await new ManualSignIn(api, store).SignInAsync("sessionKey=sk-pasted; __cf_bm=cf-new");

        Assert.Equal(ManualSignInResult.ResultKind.AlreadySignedInAllOrgs, result.Kind);
        Assert.Equal(2, result.RefreshedCount);
        Assert.True(result.ActiveAccountRefreshed);
        Assert.Equal(viewing.Id, store.ActiveAccountId); // unchanged
        Assert.All(store.Accounts, a => Assert.Equal("sk-pasted", a.SessionKey));
    }

    [Fact]
    public async Task PasteThatRepairsSomethingElse_SaysTheViewedAccountWasNotAmongThem()
    {
        var store = NewStore();
        store.UpsertAccount(Stored("org-a"));
        store.UpsertAccount(Stored("org-b"));
        store.UpsertAccount(Stored("org-untouched", key: "sk-other"));
        var viewing = store.Accounts.First(a => a.OrganizationId == "org-untouched");
        store.SwitchTo(viewing.Id);

        // The pasted login covers two stored organizations, and the one being viewed is not one of
        // them: everything it can reach is already stored, so it repairs and stops.
        var api = new FakeClaudeApi
        {
            Orgs = new[] { Org("org-a"), Org("org-b") },
            Person = new SessionOwner(SessionOwnerKind.Named, "me@example.com"),
        };
        var result = await new ManualSignIn(api, store).SignInAsync("sessionKey=sk-pasted; __cf_bm=cf-new");

        Assert.Equal(viewing.Id, store.ActiveAccountId);
        Assert.Equal("sk-other", store.Accounts.First(a => a.OrganizationId == "org-untouched").SessionKey);
        Assert.Contains("but not the one you're viewing", ConfirmationFor(result), StringComparison.Ordinal);
    }

    private static string ConfirmationFor(ManualSignInResult result) => result.Kind switch
    {
        ManualSignInResult.ResultKind.AlreadySignedInAllOrgs =>
            AuthManager.RepairConfirmation(result.RefreshedCount, result.ActiveAccountRefreshed),
        ManualSignInResult.ResultKind.Success =>
            AuthManager.SignInConfirmation(result.DisplayName ?? string.Empty, result.RefreshedCount),
        _ => string.Empty
    };

    [Fact]
    public async Task PasteThatAddsANewOrganisation_SwitchesToIt()
    {
        var store = NewStore();
        store.UpsertAccount(Stored("org-a"));
        var existing = store.Accounts[0];

        var api = new FakeClaudeApi { Orgs = new[] { Org("org-new") } };
        var result = await new ManualSignIn(api, store).SignInAsync("sessionKey=sk-pasted; __cf_bm=cf-new");

        Assert.Equal(ManualSignInResult.ResultKind.Success, result.Kind);
        Assert.Equal(2, store.Accounts.Count);
        Assert.NotEqual(existing.Id, store.ActiveAccountId);
        Assert.Equal("org-new", store.ActiveAccount!.OrganizationId);
    }

    // --- The steps a user follows to find the header -------------------------------------------

    [Fact]
    public void CookieHeaderHelp_ListsTheDeveloperToolsSteps()
    {
        var help = SettingsWindow.CookieHeaderHelpText;

        Assert.StartsWith("1. Sign in to claude.ai in your browser.", help, StringComparison.Ordinal);
        Assert.Contains("2. Open Developer Tools (F12) and select the Network tab.", help, StringComparison.Ordinal);
        Assert.Contains("3. Refresh the page, then click any request to claude.ai.", help, StringComparison.Ordinal);
        Assert.Contains("4. Under Request Headers, copy the entire value of the \"Cookie\" header.", help, StringComparison.Ordinal);
        Assert.EndsWith("5. Paste it above. Paste it only here, never into a web page.", help, StringComparison.Ordinal);
        Assert.DoesNotContain('—', help); // no em dash, matching the Mac
    }
}
