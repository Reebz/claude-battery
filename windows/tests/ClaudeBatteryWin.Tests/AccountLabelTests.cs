using System.IO;
using System.Net;
using ClaudeBatteryWin.Models;
using ClaudeBatteryWin.Services;
using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// U8: accounts show the address they belong to (R19), two organizations of one login are told apart
/// (R20), and no later sign-in renames a row someone else set up (R21).
///
/// Every account currently reads "Account 1", "Account 2" and so on, which is useless the moment
/// there is more than one. The address comes from the account endpoint and from nowhere else, and
/// nothing about that lookup is allowed to fail a sign-in that adds an account.
/// </summary>
public sealed class AccountLabelTests : IDisposable
{
    private readonly string _root;
    private readonly CookieContainer _jar = new();

    public AccountLabelTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "cbw-labels-tests", Guid.NewGuid().ToString("N"));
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

    private static CapturedCookie[] FreshCookies() => new[]
    {
        AuthManagerTests.Cookie("sessionKey", "sk-fresh"),
        AuthManagerTests.Cookie("__cf_bm", "cf-new"),
    };

    private (AuthManager Manager, FakeLoginWebView WebView, AccountStore Store) NewManager(
        FakeClaudeApi api, AccountStore? store = null)
    {
        store ??= NewStore();
        var web = new FakeLoginWebView();
        var manager = new AuthManager(api, store, new FakeLoginWebViewFactory(web), new FakeOrgPicker());
        return (manager, web, store);
    }

    // --- Which label an account gets ------------------------------------------------------------

    [Fact]
    public async Task TheLabelIsTheAddressFromTheAccountEndpoint()
    {
        var api = new FakeClaudeApi
        {
            Orgs = new[] { Org("org-1") },
            Person = new SessionOwner(SessionOwnerKind.Named, "real@example.com"),
        };
        var (manager, web, store) = NewManager(api);

        manager.PresentLogin();
        web.RaiseCookiesObserved(FreshCookies());
        await manager.LastDiscoveryTask!;

        Assert.Equal("real@example.com", Assert.Single(store.Accounts).Email);
        Assert.Equal(1, api.PersonLookups); // once per sign-in, never on a poll
    }

    [Theory]
    [InlineData("window", "200 without an address")]
    [InlineData("window", "403")]
    [InlineData("window", "timeout")]
    [InlineData("paste", "200 without an address")]
    [InlineData("paste", "403")]
    [InlineData("paste", "timeout")]
    public async Task WhenClaudeNamesNobody_ANewAccountGetsAPlaceholder_NeverTheOrganizationsAddress(
        string route, string answer)
    {
        // Everybody in an organization shares its address, so as a label it would pass one person off
        // as another. A placeholder can be replaced later.
        var store = NewStore();
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");
        rig.Server.AnswersInstead = (path, _) => path == "/api/account" ? FakeClaudeServer.Answer(answer) : null;

        await rig.SignInAsync(route, "sk-BOB");

        Assert.True(rig.SignedIn);
        Assert.Equal("Account 1", Assert.Single(store.Accounts).Email);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChoosingAnOrganisationInThePicker_StoresTheAddressOfThePersonWhoSignedIn(bool someoneElseIsActive)
    {
        // While the picker is up, the shared jar holds the active account's cookies, or nobody's.
        var store = NewStore();
        if (someoneElseIsActive)
        {
            store.UpsertAccount(SignInRig.Stored("alice@example.com", "sk-ALICE", "org-a"));
        }
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-ALICE", "alice@example.com", "org-a");
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-b", "org-c");
        rig.Picker.Choice = Org("org-c");

        await rig.SignInThroughTheWindowAsync("sk-BOB");

        Assert.Equal("bob@example.com", store.Accounts.Single(a => a.OrganizationId == "org-c").Email);
    }

    [Theory]
    [InlineData("switch", "connecting", SignInRig.WindowUserAgent)]
    [InlineData("switch", "answered", "UA/Cat")]
    [InlineData("remove", "connecting", SignInRig.WindowUserAgent)]
    [InlineData("remove", "answered", "UA/Cat")]
    public async Task ChangingAccountsWhileAWindowSignInIsChecked_ChangesNothingAboutIt(
        string change, string moment, string catsUserAgent)
    {
        // The change puts Cat's cookies in the shared jar, and when she was captured in another browser
        // version it replaces the shared transport as well.
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored("alice@example.com", "sk-ALICE", "org-a", SignInRig.WindowUserAgent));
        store.UpsertAccount(SignInRig.Stored("cat@example.com", "sk-CAT", "org-c", catsUserAgent));
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-ALICE", "alice@example.com", "org-a");
        rig.Server.Knows("sk-CAT", "cat@example.com", "org-c");
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-b");
        rig.ChangeAccountsWhileChecking(change, moment);

        await rig.SignInThroughTheWindowAsync("sk-BOB");

        Assert.True(rig.SignedIn);
        Assert.Equal(SignInRig.EntriesAfterBobSignedIn(change), rig.StoredEntries());
    }

    // --- What counts as a placeholder ----------------------------------------------------------

    [Theory]
    [InlineData("Account 1", true)]
    [InlineData("Account 12", true)]
    [InlineData("", true)]
    [InlineData("  ", true)]
    [InlineData("me@x.com", false)]
    [InlineData("account 1", false)]
    [InlineData("Account", false)]
    [InlineData("Account x", false)]
    [InlineData("Accountant 2", false)]
    [InlineData("Account 1 (work)", false)]
    public void IsPlaceholderEmail_MatchesOnlyTheAppsOwnLabels(string email, bool expected) =>
        Assert.Equal(expected, AuthManager.IsPlaceholderEmail(email));

    // --- Never relabel a real address -----------------------------------------------------------

    [Fact]
    public async Task ReAuthOverAPlaceholder_PutsTheRealAddressIn()
    {
        var store = NewStore();
        store.UpsertAccount(new Account
        {
            Email = "Account 1",
            SessionKey = "sk-old",
            OrganizationId = "org-1",
        });

        var api = new FakeClaudeApi
        {
            Orgs = new[] { Org("org-1") },
            Person = new SessionOwner(SessionOwnerKind.Named, "real@example.com"),
        };
        var (manager, web, _) = NewManager(api, store);

        manager.PresentLogin();
        web.RaiseCookiesObserved(FreshCookies());
        await manager.LastDiscoveryTask!;

        Assert.Equal("real@example.com", Assert.Single(store.Accounts).Email);
    }

    [Fact]
    public void RepairPlaceholder_NeverSwapsOnePlaceholderForAnother()
    {
        var store = NewStore();
        store.UpsertAccount(new Account { Email = "Account 1", SessionKey = "sk", OrganizationId = "org-1" });
        var account = store.Accounts[0];

        AuthManager.RepairPlaceholderEmail(store, account, "Account 2");

        Assert.Equal("Account 1", store.Accounts[0].Email);
    }

    // --- Telling two organizations of one login apart -------------------------------------------

    [Fact]
    public void UniqueAddress_ShowsJustTheAddress()
    {
        var solo = new Account
        {
            Email = "solo@x.com",
            SessionKey = "sk",
            OrganizationId = "org-1",
            OrganizationName = "Acme",
        };

        Assert.Equal("solo@x.com", AccountStore.DisambiguatedName(solo, new[] { solo }));
    }

    [Fact]
    public void SharedAddress_AppendsTheOrganisationName()
    {
        var first = new Account { Email = "me@x.com", SessionKey = "sk", OrganizationId = "a", OrganizationName = "Acme" };
        var second = new Account { Email = "me@x.com", SessionKey = "sk", OrganizationId = "b", OrganizationName = "Beta" };
        var accounts = new[] { first, second };

        Assert.Equal("me@x.com (Acme)", AccountStore.DisambiguatedName(first, accounts));
        Assert.Equal("me@x.com (Beta)", AccountStore.DisambiguatedName(second, accounts));
        Assert.NotEqual(
            AccountStore.DisambiguatedName(first, accounts),
            AccountStore.DisambiguatedName(second, accounts));
    }

    [Fact]
    public void ANicknameAlwaysWins()
    {
        var first = new Account
        {
            Email = "me@x.com", SessionKey = "sk", OrganizationId = "a",
            OrganizationName = "Acme", Nickname = "Work",
        };
        var second = new Account { Email = "me@x.com", SessionKey = "sk", OrganizationId = "b", OrganizationName = "Beta" };

        Assert.Equal("Work", AccountStore.DisambiguatedName(first, new[] { first, second }));
    }

    [Fact]
    public void SharedAddressWithNoOrganisationName_FallsBackToTheAddress()
    {
        // An account stored before organization names were kept has nothing to append.
        var first = new Account { Email = "me@x.com", SessionKey = "sk", OrganizationId = "a" };
        var second = new Account { Email = "me@x.com", SessionKey = "sk", OrganizationId = "b" };

        Assert.Equal("me@x.com", AccountStore.DisambiguatedName(first, new[] { first, second }));
    }

    [Fact]
    public async Task SigningIn_StoresTheOrganisationName()
    {
        var api = new FakeClaudeApi { Orgs = new[] { Org("org-1", name: "Acme Inc") } };
        var (manager, web, store) = NewManager(api);

        manager.PresentLogin();
        web.RaiseCookiesObserved(FreshCookies());
        await manager.LastDiscoveryTask!;

        Assert.Equal("Acme Inc", Assert.Single(store.Accounts).OrganizationName);
    }
}
