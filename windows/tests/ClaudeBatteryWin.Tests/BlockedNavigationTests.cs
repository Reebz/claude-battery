using System.IO;
using System.Net;
using ClaudeBatteryWin.Models;
using ClaudeBatteryWin.Services;
using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// U10: a blocked single sign-on redirect says what happened and offers a way through (R49), and the
/// host it blocked is recorded, by name only, for a bug report (R50).
///
/// Before this the window cancelled the hop silently. A user at a company that uses its own identity
/// provider saw the page stop, with no message, no explanation, and no reason to think the manual
/// paste under Settings would work.
/// </summary>
[Collection(DiagnosticsSharedLogger.Name)]
public sealed class BlockedNavigationTests : IDisposable
{
    private readonly string _root;
    private readonly CookieContainer _jar = new();

    public BlockedNavigationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "cbw-blocked-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        // Leave no test-owned logger installed as the app-wide one: a later test that emits a
        // milestone would write into a directory this test has already deleted.
        DiagnosticsLogger.SetShared(null);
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

    private (AuthManager Manager, FakeLoginWebView WebView) NewManager()
    {
        var store = new AccountStore(
            _jar, new SecretStore(Path.Combine(_root, "secrets")), Path.Combine(_root, "accounts.json"));
        var web = new FakeLoginWebView();
        var manager = new AuthManager(
            new FakeClaudeApi(), store, new FakeLoginWebViewFactory(web), new FakeOrgPicker());
        return (manager, web);
    }

    // --- The message ---------------------------------------------------------------------------

    [Fact]
    public void BlockedIdentityProvider_ShowsTheSingleSignOnMessage()
    {
        var (manager, web) = NewManager();
        manager.PresentLogin();

        var allowed = web.RaiseNavigationStarting("https://acme.okta.com/app/sso?state=LEAKEDSTATE");

        Assert.False(allowed); // blocked, not merely recorded
        Assert.Equal(LoginStateKind.Error, manager.LoginState.Kind);
        Assert.Equal(AuthManager.SsoBlockedMessage, manager.LoginState.Message);
    }

    [Fact]
    public void TheMessage_NamesTheWayThroughAndNeverTheHost()
    {
        var message = AuthManager.SsoBlockedMessage;

        Assert.Equal(
            "This sign-in window can't open that page. If your company uses single sign-on (SSO), choose "
            + "Sign in manually to copy your session from your browser into Settings.",
            message);
        Assert.DoesNotMatch(@"\w\.\w", message); // a host has a dot inside it
    }

    [Fact]
    public void ABlockAfterTheSessionWasCaptured_DoesNotReplaceTheInProgressState()
    {
        // A post-sign-in redirect must not turn "finishing sign-in" into an error card with a stale
        // "Try again" underneath a live discovery call.
        var (manager, web) = NewManager();
        manager.PresentLogin();
        web.RaiseCookiesObserved(new[]
        {
            AuthManagerTests.Cookie("sessionKey", "sk-live"),
            AuthManagerTests.Cookie("__cf_bm", "cf"),
        });

        var before = manager.LoginState;

        web.RaiseNavigationStarting("https://acme.okta.com/app/sso");

        Assert.Equal(before, manager.LoginState);
        Assert.NotEqual(AuthManager.SsoBlockedMessage, manager.LoginState.Message);
    }

    // --- What ends a sign-in, and what does not -------------------------------------------------

    private SignInRig NewRig()
    {
        var rig = new SignInRig(
            new AccountStore(_jar, new SecretStore(Path.Combine(_root, "secrets")), Path.Combine(_root, "accounts.json")),
            _jar);
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-b");
        return rig;
    }

    private static void LoginPageLoads(SignInRig rig) =>
        rig.Window.RaiseNavigationCompleted(Array.Empty<CapturedCookie>());

    /// WebView2 also reports the end of a navigation the app cancelled.
    private static void CancelledPageEnds(SignInRig rig) =>
        rig.Window.RaiseNavigationCompleted(Array.Empty<CapturedCookie>(), pageLoaded: false);

    private static readonly string[] BobIsStored = { "org-b: bob@example.com with sk-BOB" };

    [Theory]
    [InlineData("https://support.claude.com/en/articles/9797557")]
    [InlineData("https://claude.com/pricing")]
    [InlineData("https://www.anthropic.com/legal/consumer-terms")]
    [InlineData("https://claude.com/blog/app-unavailable-in-region-explained")] // not the region page itself
    public async Task AnOrdinaryLink_LeavesTheWindowWaitingForASession(string link)
    {
        // The login page is still there behind a refused link. A card over it stopped the app from
        // seeing the sign-in that followed.
        var rig = NewRig();
        rig.Manager.PresentLogin();
        LoginPageLoads(rig);

        Assert.False(rig.Window.RaiseNavigationStarting(link)); // still refused
        CancelledPageEnds(rig);
        Assert.Equal(LoginState.Idle, rig.Manager.LoginState);

        await rig.SignInThroughTheWindowAsync("sk-BOB");
        Assert.Equal(BobIsStored, rig.StoredEntries());
    }

    [Fact]
    public async Task APopupThatIsSentToAnOrdinaryPage_ClosesWithoutAMessage()
    {
        var rig = NewRig();
        rig.Manager.PresentLogin();
        LoginPageLoads(rig);

        // The status page's old address is allowed, and sends every visitor on to the new one.
        var gate = rig.Window.RaiseNewWindowRequested("https://status.anthropic.com/").PopupNavigationGate!;
        Assert.True(gate("https://status.anthropic.com/"));
        Assert.False(gate("https://status.claude.com/"));

        Assert.True(rig.Window.PopupClosed);
        Assert.Equal(LoginState.Idle, rig.Manager.LoginState);
        await rig.SignInThroughTheWindowAsync("sk-BOB");
        Assert.Equal(BobIsStored, rig.StoredEntries());
    }

    [Theory]
    [InlineData("https://api.workos.com/sso/authorize?client_id=x")]
    [InlineData("https://login.microsoftonline.com/common/oauth2/v2.0/authorize")]
    [InlineData("https://acme.okta.com/app/x/sso/saml")]
    public async Task ABlockedSignInPage_ShowsTheCard_AndASessionThatComesLaterIsSaved(string page)
    {
        var rig = NewRig();
        rig.Manager.PresentLogin();
        LoginPageLoads(rig);

        Assert.False(rig.Window.RaiseNavigationStarting(page));
        CancelledPageEnds(rig);
        rig.Window.CheckCookies();
        Assert.Equal(LoginState.ErrorWith(AuthManager.SsoBlockedMessage), rig.Manager.LoginState);

        await rig.SignInThroughTheWindowAsync("sk-BOB");
        Assert.Equal(BobIsStored, rig.StoredEntries());
    }

    [Theory]
    [InlineData("nothing has loaded")]
    [InlineData("only the browser's blank first page has loaded")]
    public void ALinkBeforeAnyPageHasLoaded_ShowsTheCard(string before)
    {
        // The login page was sent somewhere else before it was drawn, so without a card the window
        // stays empty and says nothing.
        var rig = NewRig();
        rig.Manager.PresentLogin();
        if (before != "nothing has loaded")
        {
            rig.Window.RaiseNavigationCompleted(Array.Empty<CapturedCookie>(), pageLoaded: false);
        }

        Assert.False(rig.Window.RaiseNavigationStarting("https://claude.com/product"));

        Assert.Equal(LoginState.ErrorWith(AuthManager.SsoBlockedMessage), rig.Manager.LoginState);
    }

    [Fact]
    public async Task ANewWindow_RemembersNothingOfTheLastOne()
    {
        // The last window had shown a page and had tried a session.
        var rig = NewRig();
        await rig.SignInThroughTheWindowAsync("sk-DEAD");
        rig.Window.RaiseClosed();

        rig.Manager.PresentLogin();
        rig.Window.RaiseNavigationStarting("https://claude.com/product");
        Assert.Equal(LoginState.ErrorWith(AuthManager.SsoBlockedMessage), rig.Manager.LoginState);

        await rig.SignInThroughTheWindowAsync("sk-BOB");
        Assert.Equal(BobIsStored, rig.StoredEntries());
    }

    [Theory]
    [InlineData("the window, before any page", "https://claude.com/app-unavailable-in-region")]
    [InlineData("the window, after the login page", "https://www.anthropic.com/de/app-unavailable-in-region?from=login")]
    [InlineData("a popup", "https://claude.com/app-unavailable-in-region")]
    [InlineData("a new window", "https://claude.com/app-unavailable-in-region")]
    public async Task TheRegionPage_NamesTheRegion_AndASessionThatComesLaterIsSaved(string where, string page)
    {
        var rig = NewRig();
        rig.Manager.PresentLogin();
        if (where != "the window, before any page")
        {
            LoginPageLoads(rig);
        }

        var allowed = where switch
        {
            "a popup" => rig.Window.RaiseNewWindowRequested("https://accounts.google.com/gsi").PopupNavigationGate!(page),
            "a new window" => rig.Window.RaiseNewWindowRequested(page).Allowed,
            _ => rig.Window.RaiseNavigationStarting(page),
        };

        Assert.False(allowed);
        Assert.Equal(
            LoginState.ErrorWith("Claude isn't available in your region. Check your VPN, then try again."),
            rig.Manager.LoginState);
        await rig.SignInThroughTheWindowAsync("sk-BOB");
        Assert.Equal(BobIsStored, rig.StoredEntries());
    }

    // --- What is recorded ----------------------------------------------------------------------

    [Theory]
    [InlineData("claude.ai", "claude.ai")]
    [InlineData("acme.okta.com", "acme.okta.com")]
    [InlineData("a-b.example.co.uk", "a-b.example.co.uk")]
    [InlineData("", "(invalid)")]
    [InlineData("a..b", "(invalid)")]
    [InlineData(".leading.dot", "(invalid)")]
    [InlineData("trailing.dot.", "(invalid)")]
    [InlineData("user@evil.com", "(invalid)")]
    [InlineData("host/path", "(invalid)")]
    [InlineData("host?query=1", "(invalid)")]
    [InlineData("müller.de", "(invalid)")]
    public void HostForDiagnostics_AcceptsOnlyAPlainDomainName(string host, string expected) =>
        Assert.Equal(expected, AuthManager.HostForDiagnostics(host));

    [Fact]
    public void HostForDiagnostics_RefusesAnOverlongHost() =>
        Assert.Equal("(invalid)", AuthManager.HostForDiagnostics(new string('a', 254)));

    [Fact]
    public void HostForDiagnostics_RefusesAnOverlongLabel() =>
        Assert.Equal("(invalid)", AuthManager.HostForDiagnostics(new string('a', 64) + ".com"));

    [Fact]
    public void ABlockedHop_RecordsTheKindAndTheHostButNotTheUrl()
    {
        var dir = Path.Combine(_root, "logs");
        var logger = new DiagnosticsLogger(settings: null, directoryOverride: dir, enabledOverride: true);
        DiagnosticsLogger.SetShared(logger);
        try
        {
            var (manager, web) = NewManager();
            manager.PresentLogin();

            web.RaiseNavigationStarting("https://acme.okta.com/app/sso?state=LEAKEDSTATE");

            var text = ReadWhileOpen(logger.CurrentSessionFilePath!);
            Assert.Contains("\"kind\":\"main\"", text.Replace(" ", string.Empty), StringComparison.Ordinal);
            Assert.Contains("acme.okta.com", text, StringComparison.Ordinal);
            Assert.DoesNotContain("LEAKEDSTATE", text, StringComparison.Ordinal);
            Assert.DoesNotContain("state=", text, StringComparison.Ordinal);
            Assert.DoesNotContain("/app/sso", text, StringComparison.Ordinal);
        }
        finally
        {
            logger.Dispose();
        }
    }

    [Fact]
    public void TheSameHopRetried_IsRecordedOnce()
    {
        var dir = Path.Combine(_root, "logs-dedup");
        var logger = new DiagnosticsLogger(settings: null, directoryOverride: dir, enabledOverride: true);
        DiagnosticsLogger.SetShared(logger);
        try
        {
            var (manager, web) = NewManager();
            manager.PresentLogin();

            for (var i = 0; i < 50; i++)
            {
                web.RaiseNavigationStarting("https://acme.okta.com/app/sso");
            }

            var lines = ReadWhileOpen(logger.CurrentSessionFilePath!)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(l => l.Contains("nav-decision", StringComparison.Ordinal))
                .ToList();

            Assert.Single(lines);
        }
        finally
        {
            logger.Dispose();
        }
    }

    [Fact]
    public void ADifferentHost_IsANewRecord()
    {
        var dir = Path.Combine(_root, "logs-two");
        var logger = new DiagnosticsLogger(settings: null, directoryOverride: dir, enabledOverride: true);
        DiagnosticsLogger.SetShared(logger);
        try
        {
            var (manager, web) = NewManager();
            manager.PresentLogin();

            web.RaiseNavigationStarting("https://acme.okta.com/app/sso");
            web.RaiseNavigationStarting("https://login.microsoftonline.com/x");

            var lines = ReadWhileOpen(logger.CurrentSessionFilePath!)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(l => l.Contains("nav-decision", StringComparison.Ordinal))
                .ToList();

            Assert.Equal(2, lines.Count);
        }
        finally
        {
            logger.Dispose();
        }
    }

    // --- A page that does not load ---------------------------------------------------------------

    [Fact]
    public void AFailedPageLoad_IsRecordedOnceForEachError_AndChangesNothingElse()
    {
        using var log = new RecordingLog();
        var (manager, web) = NewManager();
        manager.PresentLogin();
        var before = manager.LoginState;

        for (var i = 0; i < 50; i++)
        {
            web.RaisePageLoadFailed("HostNameNotResolved");
        }
        web.RaisePageLoadFailed("Unknown", status: 403); // a Cloudflare check, say
        web.RaisePageLoadFailed("Unknown", status: 500);

        // The whole record: the address of a sign-in page can carry a code that signs somebody in.
        Assert.Equal(
            new[]
            {
                "code: HostNameNotResolved, domain: WebView2, status: null",
                "code: Unknown, domain: WebView2, status: 403",
                "code: Unknown, domain: WebView2, status: 500",
            },
            log.Records("nav-failed"));
        Assert.Equal(before, manager.LoginState);
    }

    [Theory]
    [InlineData("try again")]
    [InlineData("a new window")]
    [InlineData("a new window after signing in manually")]
    public void TheNextTry_RecordsTheSameErrorsAgain(string next)
    {
        using var log = new RecordingLog();
        var (manager, web) = NewManager();
        manager.PresentLogin();
        web.RaisePageLoadFailed("Timeout");
        web.RaiseNavigationStarting("https://acme.okta.com/app/sso");

        if (next == "try again")
        {
            manager.RetryLogin();
        }
        else
        {
            if (next == "a new window")
            {
                web.RaiseClosed();
            }
            else
            {
                manager.RequestManualSignIn();
            }
            manager.PresentLogin();
        }
        web.RaisePageLoadFailed("Timeout");
        web.RaiseNavigationStarting("https://acme.okta.com/app/sso");

        Assert.Equal(2, log.Records("nav-failed").Length);
        Assert.Equal(2, log.Records("nav-decision").Length);
    }

    [Fact]
    public void WithLoggingOff_NothingIsRecordedAtAllButTheMessageStillShows()
    {
        var dir = Path.Combine(_root, "logs-off");
        var logger = new DiagnosticsLogger(settings: null, directoryOverride: dir, enabledOverride: false);
        DiagnosticsLogger.SetShared(logger);
        try
        {
            var (manager, web) = NewManager();
            manager.PresentLogin();

            web.RaiseNavigationStarting("https://acme.okta.com/app/sso");

            Assert.False(Directory.Exists(dir));
            Assert.Equal(LoginStateKind.Error, manager.LoginState.Kind);
        }
        finally
        {
            logger.Dispose();
        }
    }

    private static string ReadWhileOpen(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
