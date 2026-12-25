using System.IO;
using System.Net;
using System.Net.Http;
using ClaudeBatteryWin.Models;
using ClaudeBatteryWin.Services;
using ClaudeBatteryWin.Views;
using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// U7 org-discovery tests: the pure <see cref="AuthManager.SelectOrg"/> rule (never <c>orgs[0]</c>),
/// the multi-org picker that persists exactly the chosen org, the re-auth-updates-in-place path, and
/// the failure-edge contract - EVERY discovery failure resets the capture guard so a retry can
/// capture again, and the login window closes ONLY on success. Driven through the same injectable
/// fakes as <see cref="AuthManagerTests"/> (defined there), so no real WebView2/HTTP is needed.
/// </summary>
[Collection(DiagnosticsSharedLogger.Name)]
public sealed class OrgDiscoveryTests : IDisposable
{
    private readonly string _root;
    private readonly CookieContainer _jar = new();

    public OrgDiscoveryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "cbw-orgdiscovery-tests", Guid.NewGuid().ToString("N"));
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

    private (AuthManager Manager, FakeLoginWebView WebView, FakeOrgPicker Picker, AccountStore Store)
        NewManager(FakeClaudeApi api)
    {
        var store = NewStore();
        var web = new FakeLoginWebView();
        var picker = new FakeOrgPicker();
        var manager = new AuthManager(api, store, new FakeLoginWebViewFactory(web), picker);
        return (manager, web, picker, store);
    }

    private static Organization Org(string uuid, string? name = null) => new() { Uuid = uuid, Name = name };

    private static CapturedCookie[] SessionCookies() => new[]
    {
        AuthManagerTests.Cookie("sessionKey", "sk-live"),
        AuthManagerTests.Cookie("__cf_bm", "cf"),
    };

    // ---- pure SelectOrg rule -------------------------------------------------------------------

    [Fact]
    public void SelectOrg_SingleOrg_TakesIt()
    {
        var result = AuthManager.SelectOrg(new[] { Org("only") }, Array.Empty<Account>(), person: null);
        Assert.Equal(OrgSelectionKind.Single, result.Kind);
        Assert.Equal("only", result.Org!.Uuid);
    }

    [Fact]
    public void SelectOrg_MultiOrg_NoExistingMatch_NeedsChoice()
    {
        var result = AuthManager.SelectOrg(new[] { Org("a"), Org("b") }, Array.Empty<Account>(), person: null);
        Assert.Equal(OrgSelectionKind.NeedsChoice, result.Kind);
        Assert.Equal(2, result.Orgs!.Count);
    }

    [Fact]
    public void SelectOrg_MultiOrg_OneStoredOneNot_StillNeedsChoice()
    {
        // Covers R17: silently reusing the stored organization is exactly what made a second
        // organization of the same login impossible to add.
        var existing = new Account { Email = "e@x.com", SessionKey = "old", OrganizationId = "b" };
        var result = AuthManager.SelectOrg(new[] { Org("a"), Org("b") }, new[] { existing }, person: null);

        Assert.Equal(OrgSelectionKind.NeedsChoice, result.Kind);
        Assert.Equal(new[] { "a", "b" }, result.Orgs!.Select(o => o.Uuid).ToArray());
    }

    [Fact]
    public void SelectOrg_MultiOrg_AllStored_IsARepair()
    {
        var accounts = new[]
        {
            new Account { Email = "e@x.com", SessionKey = "old", OrganizationId = "a" },
            new Account { Email = "e@x.com", SessionKey = "old", OrganizationId = "b" },
        };

        var result = AuthManager.SelectOrg(new[] { Org("a"), Org("b") }, accounts, person: null);

        Assert.Equal(OrgSelectionKind.AllAlreadyAdded, result.Kind);
        Assert.Equal(new[] { "a", "b" }, result.Orgs!.Select(o => o.Uuid).ToArray()); // order preserved
    }

    // ---- single org auto-selects, no picker ----------------------------------------------------

    [Fact]
    public async Task SingleOrg_AutoSelects_NoPicker()
    {
        var api = new FakeClaudeApi
        {
            Orgs = new[] { Org("solo") },
            Person = new SessionOwner(SessionOwnerKind.Named, "user@x.com"),
        };
        var (manager, web, picker, store) = NewManager(api);

        manager.PresentLogin();
        web.RaiseCookiesObserved(SessionCookies());
        await manager.LastDiscoveryTask!;

        Assert.False(picker.WasAsked);
        Assert.Single(store.Accounts);
        Assert.Equal("solo", store.Accounts[0].OrganizationId);
        Assert.Equal("user@x.com", store.Accounts[0].Email);
        Assert.Equal(LoginStateKind.Active, manager.LoginState.Kind);
        Assert.True(web.Disposed); // closed only on success
    }

    // ---- multi-org picker persists exactly the chosen org --------------------------------------

    [Fact]
    public async Task MultiOrg_PresentsPicker_PersistsChosenOrg()
    {
        var api = new FakeClaudeApi { Orgs = new[] { Org("a"), Org("b"), Org("c") } };
        var (manager, web, picker, store) = NewManager(api);
        picker.Choice = Org("b"); // user picks the second org

        manager.PresentLogin();
        web.RaiseCookiesObserved(SessionCookies());
        await manager.LastDiscoveryTask!;

        Assert.True(picker.WasAsked);
        Assert.Equal(3, picker.PresentedOrgs!.Count);
        Assert.Single(store.Accounts);
        Assert.Equal("b", store.Accounts[0].OrganizationId); // EXACTLY the chosen org, not orgs[0]
        Assert.Equal(LoginStateKind.Active, manager.LoginState.Kind);
    }

    [Fact]
    public async Task MultiOrg_PickerCancelled_SurfacesErrorAndResetsGuard()
    {
        var api = new FakeClaudeApi { Orgs = new[] { Org("a"), Org("b") } };
        var (manager, web, picker, store) = NewManager(api);
        picker.Choice = null; // cancel

        manager.PresentLogin();
        web.RaiseCookiesObserved(SessionCookies());
        await manager.LastDiscoveryTask!;

        Assert.Empty(store.Accounts);
        Assert.Equal(LoginStateKind.Error, manager.LoginState.Kind);
        Assert.False(manager.HasCapturedSession); // guard reset
        Assert.True(manager.HasActiveLoginWebView); // NOT torn down on failure - user recovers in place
    }

    // ---- re-auth updates in place --------------------------------------------------------------

    [Fact]
    public async Task ReAuth_ForExistingOrg_UpdatesInPlace_NoDuplicate()
    {
        // Seed an existing account for org "team" via a first login.
        var api = new FakeClaudeApi { Orgs = new[] { Org("team") } };
        var (manager, web, _, store) = NewManager(api);
        manager.PresentLogin();
        web.RaiseCookiesObserved(new[]
        {
            AuthManagerTests.Cookie("sessionKey", "sk-OLD"),
            AuthManagerTests.Cookie("__cf_bm", "cf-old"),
        });
        await manager.LastDiscoveryTask!;
        Assert.Single(store.Accounts);
        var originalId = store.Accounts[0].Id;
        Assert.Equal("sk-OLD", store.Accounts[0].SessionKey);

        // Re-auth: a fresh login resolving to the SAME org must update in place, not duplicate or
        // reject (the Mac once permanently locked out re-login here).
        manager.PresentLogin();
        web.RaiseCookiesObserved(new[]
        {
            AuthManagerTests.Cookie("sessionKey", "sk-NEW"),
            AuthManagerTests.Cookie("__cf_bm", "cf-new"),
        });
        await manager.LastDiscoveryTask!;

        Assert.Single(store.Accounts); // still one account
        Assert.Equal(originalId, store.Accounts[0].Id); // same identity, updated in place
        Assert.Equal("sk-NEW", store.Accounts[0].SessionKey); // session refreshed
        Assert.Equal(LoginStateKind.Active, manager.LoginState.Kind);
    }

    // ---- failure edges all reset the guard, leave the window open ------------------------------

    [Fact]
    public async Task AuthFailure_401_ResetsGuard_ShowsError_KeepsWindowOpen()
    {
        var api = new FakeClaudeApi { OrganizationsThrows = new ClaudeAuthException(401) };
        var (manager, web, _, store) = NewManager(api);

        manager.PresentLogin();
        web.RaiseCookiesObserved(SessionCookies());
        await manager.LastDiscoveryTask!;

        Assert.Empty(store.Accounts);
        Assert.Equal(LoginStateKind.Error, manager.LoginState.Kind);
        Assert.False(manager.HasCapturedSession); // reset so retry can capture again
        Assert.True(manager.HasActiveLoginWebView);
    }

    [Fact]
    public async Task EmptyOrgs_ResetsGuard_ShowsError()
    {
        var api = new FakeClaudeApi { Orgs = Array.Empty<Organization>() };
        var (manager, web, _, store) = NewManager(api);

        manager.PresentLogin();
        web.RaiseCookiesObserved(SessionCookies());
        await manager.LastDiscoveryTask!;

        Assert.Empty(store.Accounts);
        Assert.Equal(LoginStateKind.Error, manager.LoginState.Kind);
        Assert.False(manager.HasCapturedSession);
    }

    [Fact]
    public async Task NetworkError_ResetsGuard_ShowsError()
    {
        var api = new FakeClaudeApi { OrganizationsThrows = new HttpRequestException("no network") };
        var (manager, web, _, store) = NewManager(api);

        manager.PresentLogin();
        web.RaiseCookiesObserved(SessionCookies());
        await manager.LastDiscoveryTask!;

        Assert.Empty(store.Accounts);
        Assert.Equal(LoginStateKind.Error, manager.LoginState.Kind);
        Assert.False(manager.HasCapturedSession);
    }

    [Fact]
    public async Task RequestTimeout_DuringDiscovery_IsAFailure_NotACancel_AndLeavesTheActiveAccountsCookies()
    {
        // ClaudeApi's own 30s deadline throws TaskCanceledException while the discovery token is
        // NOT cancelled. The old unfiltered catch read that as a teardown and returned silently: the
        // spinner stayed up until the inactivity timer, and the capture guard stayed set.
        var api = new FakeClaudeApi { OrganizationsThrows = new TaskCanceledException("request timed out") };
        var (manager, web, _, store) = NewManager(api);
        store.UpsertAccount(new Account { Email = "a@x.com", SessionKey = "sk-ACTIVE", OrganizationId = "org-active" });
        var resumes = 0;
        manager.OnResumePolling = () => resumes++;

        manager.PresentLogin();
        web.RaiseCookiesObserved(new[]
        {
            AuthManagerTests.Cookie("sessionKey", "sk-NEW"),
            AuthManagerTests.Cookie("__cf_bm", "cf-new"),
        });
        await manager.LastDiscoveryTask!;

        Assert.Equal(LoginStateKind.Error, manager.LoginState.Kind);
        Assert.Equal("Connection error. Please try again.", manager.LoginState.Message);
        Assert.False(manager.HasCapturedSession);   // guard reset so a retry can capture again
        Assert.Null(manager.PendingSessionKey);
        Assert.True(manager.HasActiveLoginWebView); // window stays open showing the error
        Assert.Equal("sk-ACTIVE", _jar.GetCookies(new Uri("https://claude.ai"))["sessionKey"]!.Value);
        Assert.Equal(1, resumes);                    // polling resumed on the failure exit
        Assert.Single(store.Accounts);               // nothing added
    }

    [Fact]
    public async Task ServerOutage_DuringDiscovery_ShowsConnectionError_NotNoOrganizations()
    {
        // B2, end to end through the real ClaudeApi: a 503 used to decode as an empty list and show
        // "No Claude organizations were found ... a Pro or Max plan may be required".
        using var client = new HttpClient(new StatusHandler(HttpStatusCode.ServiceUnavailable));
        var api = new ClaudeApi(client, "UA/Test");
        var store = NewStore();
        var web = new FakeLoginWebView();
        var manager = new AuthManager(api, store, new FakeLoginWebViewFactory(web), new FakeOrgPicker());

        manager.PresentLogin();
        web.RaiseCookiesObserved(SessionCookies());
        await manager.LastDiscoveryTask!;

        Assert.Equal(LoginStateKind.Error, manager.LoginState.Kind);
        Assert.Equal("Connection error. Please try again.", manager.LoginState.Message);
        Assert.False(manager.HasCapturedSession);
        Assert.Empty(store.Accounts);
    }

    [Fact]
    public async Task EmptyOrgList_From200_StillShowsNoOrganizations()
    {
        // The real "no organizations" case keeps its message: a 2xx that lists none.
        using var client = new HttpClient(new StatusHandler(HttpStatusCode.OK, "[]"));
        var api = new ClaudeApi(client, "UA/Test");
        var store = NewStore();
        var web = new FakeLoginWebView();
        var manager = new AuthManager(api, store, new FakeLoginWebViewFactory(web), new FakeOrgPicker());

        manager.PresentLogin();
        web.RaiseCookiesObserved(SessionCookies());
        await manager.LastDiscoveryTask!;

        Assert.Equal(LoginStateKind.Error, manager.LoginState.Kind);
        Assert.StartsWith("No Claude organizations were found", manager.LoginState.Message);
    }

    [Fact]
    public async Task FailureThenRetry_CanCaptureAgain()
    {
        // First attempt: 403 fails and resets the guard.
        var api = new FakeClaudeApi { OrganizationsThrows = new ClaudeAuthException(403) };
        var (manager, web, _, store) = NewManager(api);

        manager.PresentLogin();
        web.RaiseCookiesObserved(SessionCookies());
        await manager.LastDiscoveryTask!;
        Assert.Equal(LoginStateKind.Error, manager.LoginState.Kind);
        Assert.False(manager.HasCapturedSession);

        // Retry clears the error and reloads; the guard is reset so the session of the new sign-in is
        // captured. This time discovery succeeds.
        api.OrganizationsThrows = null;
        api.Orgs = new[] { Org("recovered") };
        manager.RetryLogin();
        Assert.Equal(LoginStateKind.Idle, manager.LoginState.Kind);

        web.RaiseCookiesObserved(new[] { AuthManagerTests.Cookie("sessionKey", "sk-new") });
        await manager.LastDiscoveryTask!;

        Assert.Single(store.Accounts);
        Assert.Equal("recovered", store.Accounts[0].OrganizationId);
        Assert.Equal(LoginStateKind.Active, manager.LoginState.Kind);
    }

    [Fact]
    public void Capture_WhileErrorShown_DoesNotReCapture()
    {
        // The capture funnel skips while an error card is shown: a cancelled/failed login leaves the
        // session cookie live and the poll armed; without this gate the next tick would re-capture
        // and silently undo the user's failure state. (Mac !loginState.isError gate.)
        var api = new FakeClaudeApi { OrganizationsThrows = new ClaudeAuthException(401) };
        var (manager, web, _, store) = NewManager(api);

        manager.PresentLogin();
        web.RaiseCookiesObserved(SessionCookies());
        // discovery ran synchronously (FakeClaudeApi throws immediately) → error state
        Assert.Equal(LoginStateKind.Error, manager.LoginState.Kind);

        // A subsequent poll tick with the still-live session cookie must be ignored.
        web.RaiseCookiesObserved(SessionCookies());
        Assert.False(manager.HasCapturedSession);
        Assert.Equal(LoginStateKind.Error, manager.LoginState.Kind);
        Assert.Empty(store.Accounts);
    }

    // ---- what a failed sign-in says, and what Try again starts from ----------------------------

    [Theory]
    [InlineData("a refused session", "Sign-in failed. Please try again.")]
    [InlineData("401 with Cloudflare's header", "Sign-in failed. Please try again.")]
    [InlineData("an empty list", "No Claude organizations were found for this account. A Pro or Max plan may be required.")]
    [InlineData("only an API organization", "No Claude organizations were found for this account. A Pro or Max plan may be required.")]
    public async Task ASessionThatCannotBeUsed_IsTriedOnce_AndTryAgainStartsWithoutIt(string cause, string message)
    {
        var rig = new SignInRig(NewStore(), _jar);
        if (cause.StartsWith("401", StringComparison.Ordinal))
        {
            rig.Server.AnswersInstead = (_, session) => session == "sk-DEAD" ? FakeClaudeServer.Answer(cause) : null;
        }
        else if (cause != "a refused session")
        {
            rig.Server.Knows("sk-DEAD", "bob@example.com", cause == "an empty list" ? Array.Empty<string>() : new[] { "org-api" });
            rig.Server.Capabilities["org-api"] = new[] { "api" };
        }
        rig.Window.Profile.AddRange(
            new[] { "sessionKey", "sessionKeyV2", "sessionKeyV3", "sessionKeyLC", "sessionKeyV3LC", "cf_clearance", "lastActiveOrg" }
                .Select(name => AuthManagerTests.Cookie(name, "sk-DEAD")));
        rig.Manager.PresentLogin();
        rig.Window.RaiseNavigationCompleted(Array.Empty<CapturedCookie>());
        // Behind the card of a blocked page the window goes on looking for a session.
        rig.Window.RaiseNavigationStarting("https://acme.okta.com/app/sso");

        for (var i = 0; i < 200; i++)
        {
            rig.Window.CheckCookies();
        }
        await rig.Manager.LastDiscoveryTask!;

        Assert.Equal(LoginState.ErrorWith(message), rig.Manager.LoginState);
        Assert.Empty(rig.Store.Accounts);
        Assert.Single(rig.Server.Requests);

        rig.Manager.RetryLogin();

        Assert.Equal("https://claude.ai/login", rig.Window.LastNavigatedUrl);
        Assert.Equal(new[] { "cf_clearance", "lastActiveOrg" }, rig.Window.CookiesSentWithNavigation);
        rig.Window.CheckCookies();
        Assert.Equal(LoginState.Idle, rig.Manager.LoginState);
        Assert.Single(rig.Server.Requests);

        // The next try can meet a blocked page too, and still finishes when a session comes.
        rig.Window.RaiseNavigationStarting("https://acme.okta.com/app/sso");
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-b");
        await rig.SignInThroughTheWindowAsync("sk-BOB");
        Assert.Equal(new[] { "org-b: bob@example.com with sk-BOB" }, rig.StoredEntries());
    }

    [Theory]
    [InlineData("region block", "Claude isn't available in your region. Check your VPN, then try again.")]
    [InlineData("Cloudflare check", "Claude is blocking this connection. This can happen on a VPN or shared network. Please try again.")]
    [InlineData("Cloudflare's plain-text page", "Claude is blocking this connection. This can happen on a VPN or shared network. Please try again.")]
    [InlineData("no connection", "Connection error. Please try again.")]
    [InlineData("404 not_found_error", "Connection error. Please try again.")]
    [InlineData("a full account list", "You can have up to 10 accounts. Remove one first in Settings, then try again.")]
    public async Task ASessionThatIsStillGood_IsTriedOnce_AndTryAgainUsesItAgain(string cause, string message)
    {
        var store = NewStore();
        for (var i = 0; cause == "a full account list" && i < AccountStore.MaxAccounts; i++)
        {
            store.UpsertAccount(SignInRig.Stored("alice@example.com", "sk-ALICE", $"org-{i}"));
        }
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-b");
        if (cause != "a full account list")
        {
            rig.Server.AnswersInstead = (_, _) => FakeClaudeServer.Answer(cause);
        }

        await rig.SignInThroughTheWindowAsync("sk-BOB");
        var asked = rig.Server.Requests.Count;
        for (var i = 0; i < 200; i++)
        {
            rig.Window.CheckCookies();
        }

        Assert.Equal(LoginState.ErrorWith(message), rig.Manager.LoginState);
        Assert.Equal(asked, rig.Server.Requests.Count);

        rig.Server.AnswersInstead = null;
        if (cause == "a full account list")
        {
            store.RemoveAccount(store.Accounts[0].Id);
        }
        rig.Manager.RetryLogin();
        rig.Window.CheckCookies();
        await rig.Manager.LastDiscoveryTask!;

        Assert.Contains("org-b: bob@example.com with sk-BOB", rig.StoredEntries());
    }

    [Fact]
    public async Task AGoodSessionThatFollowsARefusedOne_IsKeptForTryAgain()
    {
        var rig = new SignInRig(NewStore(), _jar);
        await rig.SignInThroughTheWindowAsync("sk-DEAD");
        rig.Manager.RetryLogin();
        rig.Server.AnswersInstead = (_, _) => FakeClaudeServer.Answer("region block");
        await rig.SignInThroughTheWindowAsync("sk-BOB");

        rig.Manager.RetryLogin();

        Assert.Equal(new[] { "sessionKey", "cf_clearance" }, rig.Window.CookiesSentWithNavigation);
    }

    /// The sign-in window with the card of a refused session up. The browser still has that session.
    private async Task<SignInRig> AfterARefusedSessionAsync()
    {
        var rig = new SignInRig(NewStore(), _jar);
        await rig.SignInThroughTheWindowAsync("sk-DEAD");
        Assert.Equal(LoginState.ErrorWith("Sign-in failed. Please try again."), rig.Manager.LoginState);
        Assert.Equal(1, rig.Window.NavigationCount);
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-b");
        return rig;
    }

    [Fact]
    public async Task TryAgain_OpensThePageOnceAndOnlyWhenTheBrowserNoLongerHasTheRefusedSession()
    {
        var rig = await AfterARefusedSessionAsync();
        var ui = new DispatcherTurns();
        var deleted = new TaskCompletionSource();
        rig.Window.Deleting = deleted.Task;

        ui.Run(rig.Manager.RetryLogin);
        ui.Run(rig.Manager.RetryLogin); // the card was still there for a second click

        Assert.Equal(LoginState.Idle, rig.Manager.LoginState); // the card is gone already
        Assert.Equal(1, rig.Window.NavigationCount);
        rig.Window.CheckCookies(); // the browser still has the session
        rig.Window.RaiseNavigationCompleted(rig.Window.Profile.ToArray()); // and the old page has only now loaded
        Assert.Equal(LoginState.Idle, rig.Manager.LoginState);

        deleted.SetResult();
        ui.RunWaiting();

        Assert.Equal((1, 2), (rig.WindowsOpened, rig.Window.NavigationCount));
        Assert.Equal(new[] { "cf_clearance" }, rig.Window.CookiesSentWithNavigation);
    }

    [Theory]
    [InlineData("the window is closed")]
    [InlineData("the window is closed and opened again")]
    [InlineData("the user signs in manually")]
    [InlineData("the browser ends")]
    public async Task WhatHappensWhileTheRefusedSessionIsDeleted_IsNotUndoneByTryAgain(string meanwhile)
    {
        var rig = await AfterARefusedSessionAsync();
        var ui = new DispatcherTurns();
        var deleted = new TaskCompletionSource();
        rig.Window.Deleting = deleted.Task;
        ui.Run(rig.Manager.RetryLogin);
        ui.Run(rig.Manager.RetryLogin); // the card was still there for a second click

        switch (meanwhile)
        {
            case "the user signs in manually":
                rig.Manager.RequestManualSignIn();
                break;
            case "the browser ends":
                rig.Window.BrowserHasEnded = true;
                rig.Window.RaiseInitFailed("The sign-in browser stopped working. Please try again.");
                break;
            default:
                rig.Window.RaiseClosed();
                if (meanwhile.EndsWith("opened again", StringComparison.Ordinal))
                {
                    rig.Manager.PresentLogin();
                }
                break;
        }
        var pages = rig.Window.NavigationCount;
        deleted.SetResult();
        ui.RunWaiting();

        Assert.Equal(pages, rig.Window.NavigationCount);
        if (!rig.Window.BrowserHasEnded)
        {
            Assert.Equal(LoginState.Idle, rig.Manager.LoginState);
            return;
        }

        // The card says so, and Try again opens a window with a new browser.
        Assert.Equal(
            LoginState.ErrorWith("The sign-in browser stopped working. Please try again."), rig.Manager.LoginState);
        rig.Manager.RetryLogin();
        Assert.Equal((2, pages + 1), (rig.WindowsOpened, rig.Window.NavigationCount));
    }

    // A browser that ends tells the app a moment later. Opening a page in between throws, and that would end the
    // app. Try again opens one on two ways.

    [Fact]
    public async Task ABrowserThatHasJustEnded_LeavesACardOnTryAgain()
    {
        var rig = new SignInRig(NewStore(), _jar);
        rig.Server.AnswersInstead = (_, _) => FakeClaudeServer.Answer("500");
        await rig.SignInThroughTheWindowAsync("sk-BOB");
        rig.Window.BrowserHasEnded = true;

        rig.Manager.RetryLogin();

        TheCardSaysThatTheBrowserStopped_AndTryAgainOpensANewWindow(rig);
    }

    [Fact]
    public async Task ABrowserThatEndsRightAfterItDeletedTheRefusedSession_LeavesACard()
    {
        var rig = await AfterARefusedSessionAsync();
        var ui = new DispatcherTurns();
        var deleted = new TaskCompletionSource();
        rig.Window.Deleting = deleted.Task;
        ui.Run(rig.Manager.RetryLogin);
        deleted.SetResult();
        ui.RunNext(); // the deletion. The page opens in the turn after it.
        Assert.Equal(1, rig.Window.NavigationCount);
        rig.Window.BrowserHasEnded = true;

        ui.RunWaiting();

        TheCardSaysThatTheBrowserStopped_AndTryAgainOpensANewWindow(rig);
    }

    private static void TheCardSaysThatTheBrowserStopped_AndTryAgainOpensANewWindow(SignInRig rig)
    {
        Assert.Equal(
            LoginState.ErrorWith("The sign-in browser stopped working. Please try again."), rig.Manager.LoginState);
        rig.Manager.RetryLogin();
        Assert.Equal((2, 2), (rig.WindowsOpened, rig.Window.NavigationCount));
        Assert.Equal(LoginState.Idle, rig.Manager.LoginState);
    }

    [Theory]
    [InlineData("the browser does not delete it", "names: sessionKey")]
    [InlineData("the browser has ended and the app does not know yet", "names: null")]
    [InlineData("an answer to the old page sets it again", null)]
    public async Task WhenTheBrowserStillHasTheRefusedSession_TryAgainGoesOnInANewWindow(string cause, string? record)
    {
        // claude.ai may not ask a browser to sign in that has a session, also when that one reaches no Claude
        // plan. The user would then be looking at claude.ai, with no card and nothing to try.
        using var log = new RecordingLog();
        var rig = await AfterARefusedSessionAsync();
        var refused = AuthManagerTests.Cookie("sessionKey", "sk-DEAD");
        rig.Window.KeepsItsCookies = cause == "the browser does not delete it";
        rig.Window.BrowserHasEnded = cause.StartsWith("the browser has ended", StringComparison.Ordinal);

        rig.Manager.RetryLogin();
        if (record is null)
        {
            Assert.Equal((1, 2), (rig.WindowsOpened, rig.Window.NavigationCount));
            rig.Window.Profile.Add(refused);
            rig.Window.RaiseNavigationCompleted(rig.Window.Profile.ToArray());
        }

        Assert.Equal(2, rig.WindowsOpened);
        Assert.Equal("https://claude.ai/login", rig.Window.LastNavigatedUrl);
        Assert.Empty(rig.Window.CookiesSentWithNavigation);
        Assert.Equal(LoginState.Idle, rig.Manager.LoginState);
        Assert.Equal(record is null ? Array.Empty<string>() : new[] { record }, log.Records("session-cookie-left"));

        // No window opens the next one by itself. If the session came back even here, it would be tried once
        // and end at the card again.
        for (var i = 0; i < 20; i++)
        {
            rig.Window.RaiseNavigationCompleted(new[] { refused });
            await rig.Manager.LastDiscoveryTask!;
        }
        Assert.Equal(LoginState.ErrorWith("Sign-in failed. Please try again."), rig.Manager.LoginState);
        Assert.Equal(2, rig.WindowsOpened);
    }

    [Theory]
    [InlineData("sessionKey", true)]
    [InlineData("sessionKey", false)]
    [InlineData("sessionKeyV2", true)]
    [InlineData("sessionKeyV2", false)]
    public async Task ARefusedSessionThatShowsUpAgain_IsNotTakenAgain_NorSentWithTheNextOne(
        string name, bool isReadFirst)
    {
        var rig = await AfterARefusedSessionAsync();
        var underWay = rig.Window.Profile.ToArray();
        var asked = rig.Server.Requests.Count;

        rig.Manager.RetryLogin();
        rig.Window.RaiseCookiesObserved(underWay); // a read that was under way at the click brings it back

        Assert.Equal(LoginState.Idle, rig.Manager.LoginState);
        Assert.Equal(asked, rig.Server.Requests.Count);
        Assert.Equal((1, 2), (rig.WindowsOpened, rig.Window.NavigationCount));

        // Nor is it sent beside the session of the sign-in that follows, whichever of the two is read first.
        var cookies = new[] { AuthManagerTests.Cookie(name, "sk-DEAD"), AuthManagerTests.Cookie("sessionKey", "sk-BOB") };
        rig.Window.RaiseCookiesObserved(isReadFirst ? cookies : Enumerable.Reverse(cookies).ToArray());
        await rig.Manager.LastDiscoveryTask!;
        Assert.Equal(new[] { "org-b: bob@example.com with sk-BOB" }, rig.StoredEntries());
        Assert.Equal("sessionKey=sk-BOB", rig.Store.Accounts[0].AllCookieHeader);
    }

    [Theory]
    [InlineData("the check does not reach claude.ai")]
    [InlineData("the user is asked which organization to use")]
    public async Task ASessionTakenWhileTheRefusedOneIsDeleted_EndsThatTryAgain(string then)
    {
        // The old page is still open and can finish a sign-in. Its session must stay in the browser, for the
        // next Try again, and no login page may open behind the check.
        var rig = await AfterARefusedSessionAsync();
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-b", "org-c");
        rig.Picker.Gate = new TaskCompletionSource<Organization?>();
        var ui = new DispatcherTurns();
        var deleted = new TaskCompletionSource();
        rig.Window.Deleting = deleted.Task;
        ui.Run(rig.Manager.RetryLogin);

        var isUnreachable = then == "the check does not reach claude.ai";
        if (isUnreachable)
        {
            rig.Server.AnswersInstead = (_, _) => FakeClaudeServer.Answer("500");
        }
        rig.Window.Profile.Clear();
        rig.Window.Profile.Add(AuthManagerTests.Cookie("sessionKey", "sk-BOB"));
        ui.Run(rig.Window.CheckCookies);
        ui.RunUntil(isUnreachable ? rig.Manager.LastDiscoveryTask! : rig.Picker.Asked);
        deleted.SetResult();
        ui.RunWaiting();

        Assert.Equal((1, 1), (rig.WindowsOpened, rig.Window.NavigationCount));
        Assert.Equal("sk-BOB", Assert.Single(rig.Window.Profile).Value);
    }

    [Fact]
    public async Task ARefusedSession_CanBeTriedAgainInANewWindow()
    {
        // A refusal that was only temporary must not lock the user out until the app is restarted.
        var rig = await AfterARefusedSessionAsync();
        rig.Window.RaiseClosed();
        rig.Server.Knows("sk-DEAD", "bob@example.com", "org-b");

        await rig.SignInThroughTheWindowAsync("sk-DEAD");

        Assert.Equal(new[] { "org-b: bob@example.com with sk-DEAD" }, rig.StoredEntries());
    }

    // ---- what a sign-in leaves for an export ----------------------------------------------------

    [Theory]
    // how claude.ai answers the organizations request, what the record says
    [InlineData("the list", "status: 200, reason: null, error: null")]
    [InlineData("401", "status: 401, reason: Session, error: null")]
    [InlineData("403", "status: 403, reason: Session, error: null")]
    [InlineData("region block", "status: 403, reason: RegionUnavailable, error: null")]
    [InlineData("Cloudflare check", "status: 403, reason: CloudflareBlock, error: null")]
    [InlineData("500", "status: 500, reason: null, error: HttpRequestException")]
    [InlineData("200 web page", "status: 200, reason: null, error: JsonException")]
    [InlineData("no such host", "status: null, reason: null, error: NameResolutionError")]
    [InlineData("timeout", "status: null, reason: null, error: TaskCanceledException")]
    public async Task TheOrganizationLookup_WritesOneRecordThatSaysHowItWasAnswered(string answer, string record)
    {
        foreach (var (route, path) in new[] { ("window", "webview"), ("paste", "manual") })
        {
            using var log = new RecordingLog();
            var rig = new SignInRig(NewStore(), _jar);
            rig.Server.Knows("sk-BOB", "bob@example.com", "org-b");
            if (answer != "the list")
            {
                rig.Server.AnswersInstead = (_, _) => FakeClaudeServer.Answer(answer);
            }

            await rig.SignInAsync(route, "sk-BOB");

            // The whole record: whatever else it said could be about a person or a company.
            Assert.Equal(new[] { $"path: {path}, {record}" }, log.Records("org-discovery-status"));
        }
    }

    // ---- organizations that have the API and no Claude plan -------------------------------------

    [Theory]
    [InlineData("window", "api", false)]
    [InlineData("window", "api,chat", true)]
    [InlineData("window", null, true)] // not known, so it is not left out
    [InlineData("window", "something new", true)] // neither of the two, so that is not known either
    [InlineData("paste", "api", false)]
    [InlineData("paste", "api,chat", true)]
    [InlineData("paste", null, true)]
    public async Task OnlyAnApiOrganization_IsLeftOutOfTheChoice(string route, string? capabilities, bool offered)
    {
        var rig = new SignInRig(NewStore(), _jar);
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-other", "org-plan"); // the other one comes first
        rig.Server.Capabilities["org-plan"] = new[] { "claude_max", "chat" };
        if (capabilities is not null)
        {
            rig.Server.Capabilities["org-other"] = capabilities.Split(',');
        }

        await rig.SignInAsync(route, "sk-BOB");

        if (offered)
        {
            var organizations = route == "window" ? rig.Picker.PresentedOrgs : rig.PasteResult!.Orgs;
            Assert.Equal(new[] { "org-other", "org-plan" }, organizations!.Select(o => o.Uuid));
        }
        else
        {
            Assert.False(rig.Picker.WasAsked);
            Assert.Equal(new[] { "org-plan: bob@example.com with sk-BOB" }, rig.StoredEntries());
        }
    }

    [Fact]
    public async Task APasteThatFindsOnlyAnApiOrganization_SaysThereIsNoPlan()
    {
        var rig = new SignInRig(NewStore(), _jar);
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-api");
        rig.Server.Capabilities["org-api"] = new[] { "api" };

        await rig.SignInAsync("paste", "sk-BOB");

        Assert.Equal(ManualSignInResult.ResultKind.NoOrganizations, rig.PasteResult!.Kind);
        Assert.Empty(rig.Store.Accounts);
    }

    [Theory]
    [InlineData("window")]
    [InlineData("paste")]
    public async Task ASignInThatFindsEverythingStored_LeavesAnApiOrganizationForAPlan(string route)
    {
        // An API organization never has usage to show, so going back to it shows the same refusal.
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored("bob@example.com", "sk-OLD", "org-api"));
        store.UpsertAccount(SignInRig.Stored("bob@example.com", "sk-OLD", "org-plan-1"));
        store.UpsertAccount(SignInRig.Stored("bob@example.com", "sk-OLD", "org-plan-2"));
        Assert.Equal("org-api", store.ActiveAccount!.OrganizationId);
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-api", "org-plan-1", "org-plan-2");
        rig.Server.Capabilities["org-api"] = new[] { "api" };

        await rig.SignInAsync(route, "sk-BOB");

        Assert.True(rig.SignedIn);
        Assert.Equal("org-plan-1", store.ActiveAccount!.OrganizationId);
        Assert.Equal("sk-BOB", SignInRig.SessionKeyIn(_jar));
        // The entry that is left behind still gets the new session, like every other one of this person.
        Assert.Equal(
            new[]
            {
                "org-api: bob@example.com with sk-BOB",
                "org-plan-1: bob@example.com with sk-BOB",
                "org-plan-2: bob@example.com with sk-BOB",
            },
            rig.StoredEntries());
    }

    // ---- one browser identity from the first request to the last --------------------------------

    [Theory]
    [InlineData("nobody is signed in")]
    [InlineData("another person signed in through the window earlier")]
    [InlineData("another person pasted their session")]
    [InlineData("the same person signs in again after a browser update")]
    public async Task EveryRequestOfASignIn_CarriesThatWindowsOwnUserAgent(string before)
    {
        // Cloudflare ties its clearance cookie to the browser it was issued to, so a sign-in that
        // sends it under another browser's name can be refused right after a good sign-in.
        var store = NewStore();
        if (before != "nobody is signed in")
        {
            store.UpsertAccount(SignInRig.Stored("alice@example.com", "sk-ALICE", "org-a",
                userAgent: before == "another person pasted their session" ? null : "UA/Earlier"));
        }
        var rig = new SignInRig(store, _jar);
        rig.Server.Knows("sk-NEW", "new@example.com",
            before == "the same person signs in again after a browser update" ? "org-a" : "org-b");

        await rig.SignInThroughTheWindowAsync("sk-NEW");

        Assert.Equal(LoginStateKind.Active, rig.Manager.LoginState.Kind);
        Assert.Equal(
            new[]
            {
                ("/api/organizations", "sk-NEW", SignInRig.WindowUserAgent),
                ("/api/account", "sk-NEW", SignInRig.WindowUserAgent),
            },
            rig.Server.Requests.ToArray());
    }

    [Fact]
    public async Task ASessionSeenBeforeTheFirstPageHasLoaded_IsCheckedAndStoredUnderTheWindowsUserAgent()
    {
        var rig = new SignInRig(NewStore(), _jar);
        rig.Server.Knows("sk-NEW", "new@example.com", "org-b");

        rig.Manager.PresentLogin();
        rig.Window.Profile.Add(AuthManagerTests.Cookie("sessionKey", "sk-NEW"));
        rig.Window.CheckCookies();
        await rig.Manager.LastDiscoveryTask!;

        Assert.All(rig.Server.Requests, r => Assert.Equal(("sk-NEW", SignInRig.WindowUserAgent), (r.SessionKey, r.UserAgent)));
        Assert.Equal(SignInRig.WindowUserAgent, Assert.Single(rig.Store.Accounts).UserAgent);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("closed")]
    [InlineData("timed out")]
    [InlineData("cancelled in the picker")]
    public async Task ASignInThatDoesNotFinish_LeavesPollingOnTheActiveAccountsCookiesAndUserAgent(string ending)
    {
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored("alice@example.com", "sk-ALICE", "org-a", userAgent: "UA/Alice"));
        var rig = new SignInRig(store, _jar, ending == "timed out" ? TimeSpan.FromMilliseconds(40) : null);
        if (ending != "refused")
        {
            rig.Server.Knows("sk-NEW", "new@example.com", "org-b", "org-c");
        }
        if (ending == "timed out")
        {
            rig.Server.WhileAnswering = path => rig.Server.Holds = (path, rig.Manager.LastTimeoutTask!);
        }
        if (ending == "closed")
        {
            rig.Server.WhileAnswering = _ => rig.Window.RaiseClosed();
        }

        await rig.SignInThroughTheWindowAsync("sk-NEW");

        Assert.NotEmpty(rig.Resumes);
        Assert.All(rig.Resumes, resume => Assert.Equal(("sk-ALICE", "UA/Alice"), resume));
        Assert.Equal(ending == "cancelled in the picker", rig.Picker.WasAsked);
        Assert.Equal("sk-ALICE", Assert.Single(store.Accounts).SessionKey);
    }

    [Theory]
    [InlineData("window", "refused")]
    [InlineData("window", "asks which organization to use")]
    [InlineData("window", "closed before there was a session")]
    [InlineData("window", "timed out before there was a session")]
    [InlineData("window", "the browser did not start")]
    [InlineData("paste", "refused")]
    [InlineData("paste", "asks which organization to use")]
    public async Task ASignInThatStoresNothing_LeavesTheCookiesThatPollsBroughtBack(string route, string ending)
    {
        // __cf_bm lives for about half an hour. Cloudflare sends a new one with its answers and can refuse
        // an old one, so putting back what was stored at the last sign-in could get the next poll refused.
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored("alice@example.com", "sk-ALICE", "org-a", userAgent: "UA/Alice") with
        {
            AllCookieHeader = "sessionKey=sk-ALICE; __cf_bm=from-the-sign-in",
        });
        var rig = new SignInRig(
            store, _jar, ending.StartsWith("timed out", StringComparison.Ordinal) ? TimeSpan.FromMilliseconds(40) : null);
        rig.Server.Knows("sk-ALICE", "alice@example.com", "org-a");
        rig.Server.AnswersInstead = (path, _) =>
        {
            if (path != "/api/organizations/org-a/usage")
            {
                return null;
            }
            var answer = FakeClaudeServer.Answer("200 without an address");
            answer.Headers.Add("Set-Cookie", "__cf_bm=from-the-last-poll; Domain=.claude.ai; Path=/; Secure");
            return answer;
        };
        await rig.PollAsync();
        var transports = rig.TransportChanges;

        void PollingGoesOnAsBefore()
        {
            Assert.Equal(
                new[] { "__cf_bm=from-the-last-poll", "sessionKey=sk-ALICE" },
                _jar.GetCookies(new Uri("https://claude.ai"))
                    .Select(c => $"{c.Name}={c.Value}").Order(StringComparer.Ordinal));
            Assert.Equal(transports, rig.TransportChanges); // nor was the transport of a running poll replaced
            Assert.False(rig.Usage.IsSuspended);
        }

        var signIn = Task.CompletedTask;
        switch (ending)
        {
            case "refused":
                await rig.SignInAsync(route, "sk-NEW");
                Assert.False(rig.SignedIn);
                break;
            case "asks which organization to use":
                rig.Server.Knows("sk-NEW", "new@example.com", "org-b", "org-c");
                rig.Picker.Gate = new TaskCompletionSource<Organization?>();
                signIn = rig.SignInAsync(route, "sk-NEW");
                await (route == "window" ? rig.Picker.Asked : signIn);
                break;
            default:
                rig.Manager.PresentLogin();
                if (ending == "timed out before there was a session")
                {
                    await rig.Manager.LastTimeoutTask!;
                }
                else if (ending == "the browser did not start")
                {
                    rig.Window.RaiseInitFailed("Could not start the sign-in browser. Please try again.");
                }
                break;
        }
        PollingGoesOnAsBefore();

        rig.Window.RaiseClosed(); // the question, the error or the login page. A paste has no window.
        await signIn;

        PollingGoesOnAsBefore();
        Assert.Equal(new[] { "org-a: alice@example.com with sk-ALICE" }, rig.StoredEntries());
    }

    [Theory]
    // how somebody signs in, what comes of it, and what the poll after it carries
    [InlineData("window", "repairs other entries", "org-b", "sk-NEW", "UA/Window")]
    [InlineData("paste", "repairs other entries", "org-a", "sk-ALICE", "UA/Alice")] // a paste moves nobody
    [InlineData("window", "repairs another entry", "org-b", "sk-NEW", "UA/Window")]
    [InlineData("paste", "repairs another entry", "org-b", "sk-NEW", "UA/Bob")] // a paste knows no browser
    [InlineData("window", "repairs the open entry", "org-a", "sk-NEW", "UA/Window")]
    [InlineData("paste", "repairs the open entry", "org-a", "sk-NEW", "UA/Alice")]
    [InlineData("window", "repairs the open entry of a full list", "org-a", "sk-NEW", "UA/Window")]
    [InlineData("paste", "repairs the open entry of a full list", "org-a", "sk-NEW", "UA/Alice")]
    [InlineData("window", "finds the list full", "org-a", "sk-ALICE", "UA/Alice")]
    [InlineData("paste", "finds the list full", "org-a", "sk-ALICE", "UA/Alice")]
    [InlineData("window", "adds an entry, and the open one cannot be saved", "org-a", "sk-ALICE", "UA/Alice")]
    [InlineData("paste", "adds an entry, and the open one cannot be saved", "org-a", "sk-ALICE", "UA/Alice")]
    [InlineData("window", "repairs the open entry, and the next one cannot be saved", "org-a", "sk-NEW", "UA/Window")]
    [InlineData("paste", "repairs the open entry, and the next one cannot be saved", "org-a", "sk-NEW", "UA/Alice")]
    [InlineData("window", "is refused, and the open entry was removed meanwhile", "org-b", "sk-BOB", "UA/Bob")]
    [InlineData("paste", "is refused, and the open entry was removed meanwhile", "org-b", "sk-BOB", "UA/Bob")]
    [InlineData("window", "is refused, and every entry was removed meanwhile", null, null, null)]
    [InlineData("paste", "is refused, and every entry was removed meanwhile", null, null, null)]
    public async Task ThePollAfterASignIn_CarriesTheOpenEntrysOwnCookiesAndBrowser(
        string route, string outcome, string? organization, string? session, string? userAgent)
    {
        var store = NewStore();
        store.UpsertAccount(SignInRig.Stored("alice@example.com", "sk-ALICE", "org-a", userAgent: "UA/Alice"));
        store.UpsertAccount(SignInRig.Stored("bob@example.com", "sk-BOB", "org-b", userAgent: "UA/Bob"));
        store.UpsertAccount(SignInRig.Stored("bob@example.com", "sk-BOB", "org-c", userAgent: "UA/Bob"));
        store.UpsertAccount(SignInRig.Stored("alice@example.com", "sk-ALICE", "org-d", userAgent: "UA/Alice"));
        for (var i = store.Accounts.Count; outcome.Contains("full") && i < AccountStore.MaxAccounts; i++)
        {
            store.UpsertAccount(SignInRig.Stored("cat@example.com", "sk-CAT", $"org-{i}", userAgent: "UA/Cat"));
        }
        var rig = new SignInRig(store, _jar);
        var (person, organizations) = outcome switch
        {
            "repairs other entries" => ("bob@example.com", new[] { "org-b", "org-c" }),
            "repairs another entry" => ("bob@example.com", new[] { "org-b" }),
            "finds the list full" => ("dan@example.com", new[] { "org-e" }),
            "adds an entry, and the open one cannot be saved" => ("alice@example.com", new[] { "org-a", "org-e" }),
            "repairs the open entry, and the next one cannot be saved" => ("alice@example.com", new[] { "org-a", "org-d" }),
            _ => ("alice@example.com", new[] { "org-a" }),
        };
        if (!outcome.StartsWith("is refused", StringComparison.Ordinal))
        {
            rig.Server.Knows("sk-NEW", person, organizations);
        }
        if (outcome.EndsWith("cannot be saved", StringComparison.Ordinal))
        {
            // A folder where the new secret file has to be written first.
            var blocked = outcome.Contains("the next one") ? "org-d" : "org-a";
            var entry = store.Accounts.Single(a => a.OrganizationId == blocked);
            Directory.CreateDirectory(new SecretStore(Path.Combine(_root, "secrets")).BlobPath(entry.Id) + ".tmp");
        }
        if (outcome.EndsWith("removed meanwhile", StringComparison.Ordinal))
        {
            rig.Server.WhileAnswering = _ =>
            {
                rig.Server.WhileAnswering = null;
                foreach (var entry in store.Accounts.Take(organization is null ? store.Accounts.Count : 1).ToList())
                {
                    store.RemoveAccount(entry.Id);
                }
            };
        }

        await rig.SignInAsync(route, "sk-NEW", choice: "org-e");

        Assert.Equal(outcome.StartsWith("repairs", StringComparison.Ordinal) && !outcome.Contains("cannot be saved"), rig.SignedIn);
        Assert.Equal(organization is not null, rig.IsPollScheduled);
        if (organization is null)
        {
            Assert.Empty(_jar.GetCookies(new Uri("https://claude.ai")));
            return;
        }
        rig.Server.Requests.Clear();
        await rig.RunScheduledPollAsync();
        Assert.Equal(($"/api/organizations/{organization}/usage", session, userAgent), rig.Server.Requests[0]);
        Assert.Equal("cl-" + session, _jar.GetCookies(new Uri("https://claude.ai"))["cf_clearance"]?.Value);
    }

    [Theory]
    [InlineData("401")]
    [InlineData("500")]
    public async Task ClosingTheWindowJustAsAFailureArrives_LeavesNoErrorBehind(string answer)
    {
        // The panel would show an error card for a sign-in the user has given up.
        var rig = new SignInRig(NewStore(), _jar);
        rig.Server.AnswersInstead = (_, _) =>
        {
            rig.Window.RaiseClosed();
            return FakeClaudeServer.Answer(answer);
        };

        await rig.SignInThroughTheWindowAsync("sk-NEW");

        Assert.Equal(LoginState.Idle, rig.Manager.LoginState);
    }

    [Theory]
    [InlineData("an organization to choose")]
    [InlineData("every organization stored")]
    [InlineData("a new organization")]
    [InlineData("an entry that cannot be saved")]
    public void ClosingTheWindowBetweenAnyTwoTurnsOfASignIn_EndsIt(string finds)
    {
        // An answer and what the sign-in does with it are two turns of the UI thread. A window that is closed
        // in between, by the user or by the 10-minute limit, has to end the sign-in there too.
        var turns = 0;
        while (CloseTheWindowAfter(turns))
        {
            turns++;
        }
        Assert.True(turns >= 4, $"The sign-in was over after {turns} turns.");

        // Answers false when the sign-in was over by then.
        bool CloseTheWindowAfter(int turnsOfTheSignIn)
        {
            var folder = Path.Combine(_root, turnsOfTheSignIn.ToString());
            var secrets = new SecretStore(Path.Combine(folder, "secrets"));
            var store = new AccountStore(new CookieContainer(), secrets, Path.Combine(folder, "accounts.json"));
            var rig = new SignInRig(store, new CookieContainer());
            rig.Server.Knows(
                "sk-BOB", "bob@example.com", finds == "a new organization" ? new[] { "org-1" } : new[] { "org-1", "org-2" });
            rig.Picker.Choice = Org("org-2");
            if (finds == "every organization stored")
            {
                store.UpsertAccount(SignInRig.Stored("bob@example.com", "sk-OLD", "org-1"));
                store.UpsertAccount(SignInRig.Stored("bob@example.com", "sk-OLD", "org-2"));
            }
            if (finds == "an entry that cannot be saved")
            {
                // Alice's second session has to join the entry she already has, and a folder is in the way there.
                rig.Server.Knows("sk-ALICE", "alice@example.com", "org-1");
                rig.Server.Knows("sk-ALICE-2", "alice@example.com", "org-1");
                SignInRig.StoreTogether(store, "org-1", ("alice@example.com", "sk-ALICE"), ("Account 2", "sk-ALICE-2"));
                Directory.CreateDirectory(secrets.BlobPath(store.Accounts[0].Id) + ".tmp");
            }
            var before = rig.StoredEntries().Select(entry => entry.Split(" with ")[1]).ToArray();
            var ui = new DispatcherTurns();
            var signIn = Task.CompletedTask;

            ui.Run(() => signIn = rig.SignInThroughTheWindowAsync("sk-BOB"));
            for (var i = 0; i < turnsOfTheSignIn && !signIn.IsCompleted; i++)
            {
                ui.RunNext();
            }
            if (rig.Manager.LoginState.Kind is LoginStateKind.Active or LoginStateKind.Error)
            {
                return false;
            }

            ui.Run(rig.Window.RaiseClosed);
            ui.RunUntil(signIn);

            Assert.Equal(LoginState.Idle, rig.Manager.LoginState);
            Assert.Equal(before, rig.StoredEntries().Select(entry => entry.Split(" with ")[1]));
            Assert.False(rig.Usage.IsSuspended);
            ui.Run(rig.Manager.PresentLogin);
            Assert.True(rig.Manager.HasActiveLoginWebView); // the user can start again
            return true;
        }
    }

    [Theory]
    [InlineData("/api/organizations")]
    [InlineData("/api/account")]
    public async Task ASecondTryAgainWhileTheSessionIsChecked_StillStoresItWithItsOwnCookies(string during)
    {
        // A second click on the card can reach the app after the window has already found the session again.
        var rig = new SignInRig(NewStore(), _jar);
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-b");
        rig.Server.WhileAnswering = path =>
        {
            if (path == during)
            {
                rig.Manager.RetryLogin();
            }
        };

        await rig.SignInThroughTheWindowAsync("sk-BOB");

        Assert.Equal("sessionKey=sk-BOB; cf_clearance=cl-sk-BOB", Assert.Single(rig.Store.Accounts).AllCookieHeader);
    }

    [Fact]
    public async Task ABrowserThatStopsWhileItsSessionIsChecked_DoesNotEndTheSignIn()
    {
        // The session is already taken, and nothing after that needs the browser.
        var rig = new SignInRig(NewStore(), _jar);
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-b");
        rig.Server.WhileAnswering = _ =>
            rig.Window.RaiseInitFailed("The sign-in browser stopped working. Please try again.");
        var states = new List<LoginStateKind>();
        rig.Manager.LoginStateChanged += state => states.Add(state.Kind);

        await rig.SignInThroughTheWindowAsync("sk-BOB");

        Assert.DoesNotContain(LoginStateKind.Error, states);
        Assert.Equal(new[] { "org-b: bob@example.com with sk-BOB" }, rig.StoredEntries());
        Assert.Equal("sessionKey=sk-BOB; cf_clearance=cl-sk-BOB", rig.Store.Accounts[0].AllCookieHeader);
    }

    // ---- save failure surfaces a visible error instead of a silently faulted task ---------------

    [Fact]
    public async Task SaveFailure_SurfacesSaveError_ResetsGuard_NoPhantomAccount_KeepsWindowOpen()
    {
        // Occupy the secrets directory path with a FILE so the blob write in UpsertAccount fails.
        // Before the commit tail was guarded, this faulted the un-awaited discovery task and left
        // the signing-in overlay up until the inactivity timeout with no error at all.
        File.WriteAllText(Path.Combine(_root, "secrets"), "not a directory");
        var api = new FakeClaudeApi { Orgs = new[] { Org("solo") } };
        var (manager, web, _, store) = NewManager(api);

        manager.PresentLogin();
        web.RaiseCookiesObserved(SessionCookies());
        await manager.LastDiscoveryTask!; // completes normally: the throw was caught, not faulted

        Assert.Equal(LoginStateKind.Error, manager.LoginState.Kind);
        Assert.Contains("Could not save sign-in data", manager.LoginState.Message);
        Assert.False(manager.HasCapturedSession);   // guard reset so a retry can capture again
        Assert.Empty(store.Accounts);               // no phantom account
        Assert.False(store.IsAuthenticated);
        Assert.True(manager.HasActiveLoginWebView); // window stays open showing the error
    }

    // ---- picker label disambiguation (pure) ----------------------------------------------------

    [Fact]
    public void PickerLabels_DisambiguateGenericAndDuplicateNames()
    {
        var orgs = new[]
        {
            Org("a"),                      // no name → "Organization 1"
            Org("b", name: "Acme"),
            Org("c", name: "Acme"),        // duplicate display name → "Acme (2)"
            Org("d"),                      // → "Organization 4"
        };

        var labels = OrgPickerView.BuildDisambiguatedLabels(orgs);

        Assert.Equal("Organization 1", labels[0]);
        Assert.Equal("Acme", labels[1]);
        Assert.Equal("Acme (2)", labels[2]);
        Assert.Equal("Organization 4", labels[3]);
    }

    /// Answers every request with one fixed status and body, so the real ClaudeApi decode runs.
    private sealed class StatusHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;

        public StatusHandler(HttpStatusCode status, string body = "")
        {
            _status = status;
            _body = body;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body, System.Text.Encoding.UTF8, "application/json"),
            });
    }
}
