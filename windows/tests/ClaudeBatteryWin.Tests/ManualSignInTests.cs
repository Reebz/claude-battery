using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls.Primitives;
using ClaudeBatteryWin.Models;
using ClaudeBatteryWin.Services;
using ClaudeBatteryWin.Views;
using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// U11 manual-sign-in tests: the universal cookie-paste floor.
///
/// Covers the plan's scenarios: a value with no <c>sessionKey</c> is rejected; a value containing a
/// CRLF sequence is sanitized before use; a valid multi-org header routes to the picker; plus the
/// bare-key vs full-header distinction (which drives the Cloudflare "paste the full header" hint),
/// single-org auto-select, the 401/403 auth-failed mapping, and the empty-orgs case.
///
/// The HTTP surface is a fake <see cref="IClaudeApi"/> (no network); the account store is real (DPAPI
/// on the CI Windows host, with isolated temp paths) so the add/re-auth + jar-priming side effects
/// are exercised exactly as in production.
/// </summary>
public sealed class ManualSignInTests : IDisposable
{
    private readonly string _root;
    private readonly string _secretsDir;
    private readonly string _metadataPath;

    public ManualSignInTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "cbw-manualsignin-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _secretsDir = Path.Combine(_root, "secrets");
        _metadataPath = Path.Combine(_root, "accounts.json");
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

    private AccountStore NewStore(CookieContainer jar)
        => new(jar, new SecretStore(_secretsDir), _metadataPath);

    private sealed class FakeApi : IClaudeApi
    {
        public IReadOnlyList<Organization> Orgs = Array.Empty<Organization>();
        public int? AuthFailStatus; // when set, GetOrganizationsAsync throws ClaudeAuthException
        public bool Throw;          // when set, GetOrganizationsAsync throws a transport error
        public SessionOwner Person = new(SessionOwnerKind.Refused); // whose session was pasted
        public SessionOwner StoredPerson = new(SessionOwnerKind.Refused); // whose session every stored entry holds
        public Exception? OrganizationsThrows; // when set, GetOrganizationsAsync throws exactly this

        // When set, the account-email lookup cancels this source and then honours the token, the way
        // a user cancel that lands during the lookup would surface.
        public CancellationTokenSource? CancelOnEmailLookup;

        // The session org discovery asked about (issue #13).
        public string? SessionKeySeenAtDiscovery;

        // When set, every request completes on a thread-pool thread (like the real transport after a
        // network round trip) instead of synchronously via Task.FromResult, so a test can prove where
        // SignInAsync's continuation lands. A synchronously-completed fake never yields, so it cannot
        // tell ConfigureAwait(true) from ConfigureAwait(false).
        public bool CompleteOffThread;

        public Task<UsageApiResponse> GetUsageAsync(string organizationId, CancellationToken cancellationToken)
            => Task.FromResult(new UsageApiResponse());

        public Task<Credits?> GetCreditsAsync(string organizationId, CancellationToken cancellationToken)
            => Task.FromResult<Credits?>(null);

        public Task<SessionOwner> GetSessionOwnerAsync(
            string sessionKey, string? cookieHeader, string? userAgent, CancellationToken cancellationToken)
        {
            if (CancelOnEmailLookup is not null)
            {
                CancelOnEmailLookup.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            return AnswerAsync(Person);
        }

        public Task<SessionOwner> GetStoredSessionOwnerAsync(
            string sessionKey, string? cookieHeader, string? userAgent, bool accountEndpointRefusesEveryone,
            CancellationToken cancellationToken)
            => AnswerAsync(StoredPerson);

        public Task<IReadOnlyList<Organization>> GetOrganizationsAsync(
            string sessionKey, string? cookieHeader, string? userAgent, CancellationToken cancellationToken)
        {
            SessionKeySeenAtDiscovery = sessionKey;
            if (AuthFailStatus is { } status)
            {
                throw new ClaudeAuthException(status);
            }
            if (Throw)
            {
                throw new HttpRequestException("simulated transport failure");
            }
            if (OrganizationsThrows is not null)
            {
                throw OrganizationsThrows;
            }
            return AnswerAsync(Orgs);
        }

        private async Task<T> AnswerAsync<T>(T answer)
        {
            if (CompleteOffThread)
            {
                // Task.Delay always goes async (timer), and ConfigureAwait(false) keeps the completion on
                // the timer's pool thread rather than posting back to the test's context.
                await Task.Delay(10).ConfigureAwait(false);
            }
            return answer;
        }
    }

    /// <summary>
    /// A stand-in for the WPF dispatcher: a <see cref="SynchronizationContext"/> that runs every
    /// posted callback on ONE dedicated thread. Lets a test assert that a continuation came back to
    /// "the UI thread" (this thread) rather than running wherever the awaited task completed.
    /// </summary>
    private sealed class SingleThreadSyncContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
        private readonly Thread _thread;
        private int _postCount;

        public int ThreadId => _thread.ManagedThreadId;
        public int PostCount => Volatile.Read(ref _postCount);

        public SingleThreadSyncContext()
        {
            _thread = new Thread(Pump) { IsBackground = true, Name = "test-ui-thread" };
            _thread.Start();
        }

        private void Pump()
        {
            SetSynchronizationContext(this);
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
            {
                callback(state);
            }
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _postCount);
            _queue.Add((d, state));
        }

        public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();

        public void Dispose() => _queue.CompleteAdding();
    }

    private static Organization Org(string uuid, string? name = null) => new() { Uuid = uuid, Name = name };

    // ---- pure parse / sanitize ----

    [Fact]
    public void Parse_NoSessionKey_ReturnsNull()
    {
        // A header that has cookies but no sessionKey pair is not usable.
        Assert.Null(ManualSignIn.ParsePastedCredentials("__cf_bm=abc; other=def"));
        // Empty / whitespace.
        Assert.Null(ManualSignIn.ParsePastedCredentials("   "));
        // A multi-token value with whitespace but no sessionKey is not a bare key either.
        Assert.Null(ManualSignIn.ParsePastedCredentials("not a cookie header"));
    }

    [Fact]
    public void Parse_EmptySessionKeyValue_ReturnsNull()
    {
        Assert.Null(ManualSignIn.ParsePastedCredentials("sessionKey=; __cf_bm=abc"));
    }

    [Fact]
    public void Parse_BareSessionKey_KeepsKey_NoHeader()
    {
        var parsed = ManualSignIn.ParsePastedCredentials("sk-ant-xyz123");
        Assert.NotNull(parsed);
        Assert.Equal("sk-ant-xyz123", parsed!.SessionKey);
        Assert.Null(parsed.CookieHeader); // bare key -> no full header (drives the Cloudflare hint)
    }

    [Fact]
    public void Parse_LoneSessionKeyPair_TreatedAsBareKey()
    {
        // "sessionKey=value" with no other cookies is a bare key, not a full header.
        var parsed = ManualSignIn.ParsePastedCredentials("sessionKey=sk-only");
        Assert.NotNull(parsed);
        Assert.Equal("sk-only", parsed!.SessionKey);
        Assert.Null(parsed.CookieHeader);
    }

    [Fact]
    public void Parse_FullHeaderWithOtherCookies_KeepsWholeHeader()
    {
        var parsed = ManualSignIn.ParsePastedCredentials("sessionKey=sk-1; __cf_bm=cf-1; lastOrg=o");
        Assert.NotNull(parsed);
        Assert.Equal("sk-1", parsed!.SessionKey);
        Assert.Equal("sessionKey=sk-1; __cf_bm=cf-1; lastOrg=o", parsed.CookieHeader);
    }

    [Theory]
    [InlineData("Cookie: sessionKey=sk-1; __cf_bm=cf-1", "sessionKey=sk-1; __cf_bm=cf-1")]
    [InlineData("cookie:__cf_bm=cf-1; sessionKey=sk-1", "__cf_bm=cf-1; sessionKey=sk-1")]
    [InlineData("Cookie: sessionKey=sk-1", null)]
    public void Parse_AWholeHeaderLine_IsReadWithoutItsName(string pasted, string? header)
    {
        // Kept, the name became part of the first cookie: a session key there was not found, and any
        // other cookie was lost.
        var parsed = ManualSignIn.ParsePastedCredentials(pasted);

        Assert.Equal(new ParsedCredentials("sk-1", header), parsed);
    }

    [Fact]
    public void Sanitize_StripsCarriageReturnAndNewline()
    {
        Assert.Equal("ab", ManualSignIn.Sanitize("a\r\nb"));
        Assert.Equal("sessionKey=sk-1; x=y", ManualSignIn.Sanitize("sessionKey=sk-1;\r\n x=y\r"));
    }

    [Fact]
    public void Parse_CrlfContainingValue_IsSanitizedBeforeUse()
    {
        // A CRLF injected into the header must not survive into the parsed sessionKey or header
        // (header-injection guard). The newline between cookies is also stripped, so the trailing
        // "__cf_bm" pair still parses as a same-line cookie and the whole (cleaned) header is kept.
        var parsed = ManualSignIn.ParsePastedCredentials("sessionKey=sk-\r\nINJECT; __cf_bm=cf");
        Assert.NotNull(parsed);
        Assert.DoesNotContain('\r', parsed!.SessionKey);
        Assert.DoesNotContain('\n', parsed.SessionKey);
        Assert.Equal("sk-INJECT", parsed.SessionKey);
        Assert.NotNull(parsed.CookieHeader);
        Assert.DoesNotContain('\r', parsed.CookieHeader!);
        Assert.DoesNotContain('\n', parsed.CookieHeader!);
    }

    // ---- pure org selection ----

    [Fact]
    public void SelectOrg_SingleOrg_TakesIt()
    {
        var selection = AuthManager.SelectOrg(new[] { Org("o1") }, Array.Empty<Account>(), person: null);
        Assert.Equal(OrgSelectionKind.Single, selection.Kind);
        Assert.Equal("o1", selection.Org!.Uuid);
    }

    [Fact]
    public void SelectOrg_MultiOrg_NoExistingMatch_NeedsChoice()
    {
        var selection = AuthManager.SelectOrg(new[] { Org("o1"), Org("o2") }, Array.Empty<Account>(), person: null);
        Assert.Equal(OrgSelectionKind.NeedsChoice, selection.Kind);
        Assert.Equal(2, selection.Orgs!.Count);
    }

    [Fact]
    public void SelectOrg_MultiOrg_OneStoredOneNot_StillNeedsChoice()
    {
        var existing = new Account { Email = "u@e.com", SessionKey = "sk", OrganizationId = "o2" };
        var selection = AuthManager.SelectOrg(new[] { Org("o1"), Org("o2") }, new[] { existing }, person: null);

        // Never blindly orgs[0], and never a silent reuse of the one already stored (R17).
        Assert.Equal(OrgSelectionKind.NeedsChoice, selection.Kind);
        Assert.Equal(2, selection.Orgs!.Count);
    }

    // ---- async router ----

    [Fact]
    public async Task SignIn_InvalidInput_RejectedBeforeAnyNetworkCall()
    {
        var api = new FakeApi { Orgs = new[] { Org("o1") } };
        var store = NewStore(new CookieContainer());
        var manual = new ManualSignIn(api, store);

        var result = await manual.SignInAsync("not a cookie");

        Assert.Equal(ManualSignInResult.ResultKind.InvalidInput, result.Kind);
        Assert.Empty(store.Accounts); // nothing added
    }

    [Fact]
    public async Task SignIn_SingleOrg_AddsAccount_AndActivates()
    {
        var api = new FakeApi
        {
            Orgs = new[] { Org("o1", name: "Acme") },
            Person = new SessionOwner(SessionOwnerKind.Named, "u@acme.com"),
        };
        var jar = new CookieContainer();
        var store = NewStore(jar);
        var manual = new ManualSignIn(api, store);

        var result = await manual.SignInAsync("sessionKey=sk-1; __cf_bm=cf-1");

        Assert.Equal(ManualSignInResult.ResultKind.Success, result.Kind);
        Assert.Single(store.Accounts);
        Assert.Equal("o1", store.ActiveAccount!.OrganizationId);
        Assert.Equal("u@acme.com", store.ActiveAccount.Email);
        // The full header (carrying __cf_bm) was kept and primed into the shared jar.
        Assert.Equal("sk-1", jar.GetCookies(new Uri("https://claude.ai"))["sessionKey"]!.Value);
        Assert.Equal("cf-1", jar.GetCookies(new Uri("https://claude.ai"))["__cf_bm"]!.Value);
    }

    [Fact]
    public async Task SignIn_MultiOrg_NoMatch_RoutesToPicker_ThenCompletes()
    {
        var api = new FakeApi { Orgs = new[] { Org("o1", "First"), Org("o2", "Second") } };
        var store = NewStore(new CookieContainer());
        var manual = new ManualSignIn(api, store);

        var result = await manual.SignInAsync("sessionKey=sk-1; __cf_bm=cf");

        // A valid multi-org header routes to the picker rather than auto-picking orgs[0].
        Assert.Equal(ManualSignInResult.ResultKind.NeedsOrgChoice, result.Kind);
        Assert.Equal(2, result.Orgs!.Count);
        Assert.Empty(store.Accounts); // nothing committed until the user chooses

        // Completing with the chosen org commits exactly that org.
        var chosen = result.Orgs!.First(o => o.Uuid == "o2");
        var done = manual.CompleteWithChosenOrg(chosen);
        Assert.Equal(ManualSignInResult.ResultKind.Success, done.Kind);
        Assert.Single(store.Accounts);
        Assert.Equal("o2", store.ActiveAccount!.OrganizationId);
    }

    [Fact]
    public async Task SignIn_BareKey_AuthFailed_SuggestsFullHeader()
    {
        var api = new FakeApi { AuthFailStatus = 403 };
        var store = NewStore(new CookieContainer());
        var manual = new ManualSignIn(api, store);

        var result = await manual.SignInAsync("sk-bare-key"); // bare key, no full header

        Assert.Equal(ManualSignInResult.ResultKind.AuthFailed, result.Kind);
        Assert.True(result.SuggestFullHeader); // bare key -> likely Cloudflare block, steer to header
        Assert.Empty(store.Accounts);
    }

    [Fact]
    public async Task SignIn_FullHeader_AuthFailed_DoesNotSuggestFullHeader()
    {
        var api = new FakeApi { AuthFailStatus = 401 };
        var store = NewStore(new CookieContainer());
        var manual = new ManualSignIn(api, store);

        var result = await manual.SignInAsync("sessionKey=sk-1; __cf_bm=cf");

        Assert.Equal(ManualSignInResult.ResultKind.AuthFailed, result.Kind);
        Assert.False(result.SuggestFullHeader); // already a full header; expired-cookies message
    }

    [Theory]
    [InlineData("region block", "sessionKey=sk-1; __cf_bm=cf", ManualSignInResult.ResultKind.RegionUnavailable, false)]
    [InlineData("region block", "sk-1", ManualSignInResult.ResultKind.RegionUnavailable, false)]
    [InlineData("Cloudflare check", "sessionKey=sk-1; __cf_bm=cf", ManualSignInResult.ResultKind.ConnectionBlocked, false)]
    [InlineData("Cloudflare's plain-text page", "sessionKey=sk-1; __cf_bm=cf", ManualSignInResult.ResultKind.ConnectionBlocked, false)]
    // Cloudflare stops a key that comes without its cookies, and pasting those too is the way out.
    [InlineData("Cloudflare check", "sk-1", ManualSignInResult.ResultKind.AuthFailed, true)]
    [InlineData("401 with Cloudflare's header", "sessionKey=sk-1; __cf_bm=cf", ManualSignInResult.ResultKind.AuthFailed, false)]
    public async Task ARefusedPaste_SaysWhatRefusedIt(
        string answer, string pasted, ManualSignInResult.ResultKind expected, bool asksForTheFullHeader)
    {
        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(SignInRig.Stored("alice@example.com", "sk-ALICE", "org-a"));
        var rig = new SignInRig(store, jar);
        rig.Server.AnswersInstead = (_, _) => FakeClaudeServer.Answer(answer);

        var result = await rig.Paste.SignInAsync(pasted);

        Assert.Equal((expected, asksForTheFullHeader), (result.Kind, result.SuggestFullHeader));
        Assert.Equal("sk-ALICE", SignInRig.SessionKeyIn(jar)); // the active account goes on as before
    }

    [WpfTheory]
    [InlineData("region block", "Claude isn't available in your region. Check your VPN, then try again.")]
    [InlineData("Cloudflare check", "Claude is blocking this connection. This can happen on a VPN or shared network. Please try again.")]
    public async Task ARefusedPaste_NamesTheReasonInSettings(string answer, string expected)
    {
        var jar = new CookieContainer();
        var store = NewStore(jar);
        var rig = new SignInRig(store, jar);
        rig.Server.AnswersInstead = (_, _) => FakeClaudeServer.Answer(answer);
        // The window is laid out but never shown, so nothing asks the updater or the registry anything.
        var window = new SettingsWindow(
            store,
            rig.Paste,
            new AutostartService(),
            new AppSettings(Path.Combine(_root, "settings.json")),
            new UpdateService(updater: null!, teardown: null!));

        window.CookieHeaderBox.Password = "sessionKey=sk-pasted; __cf_bm=cf-new";
        window.ValidateAddButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        for (var i = 0; i < 100 && window.ManualStatus.Visibility != Visibility.Visible; i++)
        {
            await Task.Delay(50);
        }

        Assert.Equal(expected, window.ManualStatus.Text);
    }

    [Fact]
    public async Task SignIn_EmptyOrgs_NoOrganizations()
    {
        var api = new FakeApi { Orgs = Array.Empty<Organization>() };
        var store = NewStore(new CookieContainer());
        var manual = new ManualSignIn(api, store);

        var result = await manual.SignInAsync("sessionKey=sk-1; __cf_bm=cf");

        Assert.Equal(ManualSignInResult.ResultKind.NoOrganizations, result.Kind);
        Assert.Empty(store.Accounts);
    }

    [Fact]
    public async Task SignIn_TransportThrow_ConnectionError()
    {
        var api = new FakeApi { Throw = true };
        var store = NewStore(new CookieContainer());
        var manual = new ManualSignIn(api, store);

        var result = await manual.SignInAsync("sessionKey=sk-1; __cf_bm=cf");

        Assert.Equal(ManualSignInResult.ResultKind.ConnectionError, result.Kind);
    }

    [Fact]
    public async Task SignIn_ExistingOrg_ReauthsInPlace_NoDuplicate()
    {
        // Seed an account for o1, then manually re-auth the same org: it updates in place (the
        // corrected Mac re-auth path) rather than creating a second account.
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(new Account { Email = "old@e.com", SessionKey = "sk-old", OrganizationId = "o1" });
        var originalId = store.Accounts[0].Id;

        var api = new FakeApi { Orgs = new[] { Org("o1", "Acme") } };
        var manual = new ManualSignIn(api, store);

        var result = await manual.SignInAsync("sessionKey=sk-new; __cf_bm=cf-new");

        Assert.Equal(ManualSignInResult.ResultKind.Success, result.Kind);
        Assert.Single(store.Accounts);
        Assert.Equal(originalId, store.Accounts[0].Id);     // same account, updated in place
        Assert.Equal("sk-new", store.Accounts[0].SessionKey);
    }

    // ---- issue #13: discovery uses the pasted credential, not the active account's jar ----

    [Fact]
    public async Task SignIn_DiscoversWithPastedCredential_NotActiveAccountJar()
    {
        // Seed + activate account A so the shared jar starts primed with A's session.
        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(new Account
        {
            Email = "a@x.com", SessionKey = "sk-A", OrganizationId = "org-A",
            AllCookieHeader = "sessionKey=sk-A; __cf_bm=cfA",
        });
        Assert.Equal("sk-A", jar.GetCookies(new Uri("https://claude.ai"))["sessionKey"]!.Value);

        // Paste a DIFFERENT identity (B). Discovery must run with B's credential, not A's.
        var api = new FakeApi { Orgs = new[] { Org("org-B") } };
        var manual = new ManualSignIn(api, store);

        var result = await manual.SignInAsync("sessionKey=sk-B; __cf_bm=cfB");

        Assert.Equal(ManualSignInResult.ResultKind.Success, result.Kind);
        Assert.Equal("sk-B", api.SessionKeySeenAtDiscovery);    // discovery used the PASTED credential
        Assert.Equal("org-B", store.ActiveAccount!.OrganizationId);
        Assert.Equal(2, store.Accounts.Count);                  // A retained, B onboarded
    }

    [Fact]
    public async Task SignIn_Failed_LeavesTheActiveAccountsCookiesInTheJar()
    {
        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(new Account
        {
            Email = "a@x.com", SessionKey = "sk-A", OrganizationId = "org-A",
            AllCookieHeader = "sessionKey=sk-A; __cf_bm=cfA",
        });

        // The pasted credential is tried, but discovery 401s.
        var api = new FakeApi { AuthFailStatus = 401 };
        var manual = new ManualSignIn(api, store);

        var result = await manual.SignInAsync("sessionKey=sk-BAD; __cf_bm=cfBAD");

        Assert.Equal(ManualSignInResult.ResultKind.AuthFailed, result.Kind);
        Assert.Equal("sk-BAD", api.SessionKeySeenAtDiscovery); // it tried the pasted value
        // ...but only account A's cookies are in the jar the polls use, not the bad paste's.
        Assert.Equal("sk-A", jar.GetCookies(new Uri("https://claude.ai"))["sessionKey"]!.Value);
        Assert.Single(store.Accounts);
        Assert.Equal("org-A", store.ActiveAccount!.OrganizationId);
    }

    [Fact]
    public async Task SignIn_AfterNeedsOrgChoice_FreshSignIn_DiscardsPendingContext_AndSucceeds()
    {
        // After a multi-org paste parks a pending pick, a brand-new SignInAsync must discard that
        // stale context (_pending is cleared at the top of SignInAsync) and resolve on its own merits -
        // here a single-org paste that succeeds, NOT an InvalidInput from a leftover pending pick (U12).
        var api = new FakeApi { Orgs = new[] { Org("o1", "First"), Org("o2", "Second") } };
        var store = NewStore(new CookieContainer());
        var manual = new ManualSignIn(api, store);

        var first = await manual.SignInAsync("sessionKey=sk-1; __cf_bm=cf");
        Assert.Equal(ManualSignInResult.ResultKind.NeedsOrgChoice, first.Kind);
        Assert.Empty(store.Accounts);

        // A fresh sign-in for a single-org identity succeeds; the prior pending pick is not consulted.
        api.Orgs = new[] { Org("solo") };
        var second = await manual.SignInAsync("sessionKey=sk-2; __cf_bm=cf2");
        Assert.Equal(ManualSignInResult.ResultKind.Success, second.Kind);
        Assert.Single(store.Accounts);
        Assert.Equal("solo", store.ActiveAccount!.OrganizationId);

        // The stale pending pick is gone: completing the OLD choice now is InvalidInput (no context).
        var staleComplete = manual.CompleteWithChosenOrg(Org("o2"));
        Assert.Equal(ManualSignInResult.ResultKind.InvalidInput, staleComplete.Kind);
    }

    [Fact]
    public async Task CompleteWithChosenOrg_WithNoPendingContext_IsInvalidInput()
    {
        var api = new FakeApi();
        var store = NewStore(new CookieContainer());
        var manual = new ManualSignIn(api, store);

        // No prior SignInAsync that needed a choice -> no pending context.
        var result = manual.CompleteWithChosenOrg(Org("o1"));
        Assert.Equal(ManualSignInResult.ResultKind.InvalidInput, result.Kind);
    }

    // ---- save failure: a distinct result, no throw, the shared jar as it was ----

    [Fact]
    public async Task SignIn_FirstAccount_SaveFailure_ReturnsSaveFailed_NoThrow_JarEmpty()
    {
        // Occupy the secrets directory path with a FILE so the blob can never be written.
        File.WriteAllText(_secretsDir, "not a directory");
        var api = new FakeApi { Orgs = new[] { Org("o1") } };
        var jar = new CookieContainer();
        var store = NewStore(jar);
        var manual = new ManualSignIn(api, store);

        var result = await manual.SignInAsync("sessionKey=sk-1; __cf_bm=cf-1");

        Assert.Equal(ManualSignInResult.ResultKind.SaveFailed, result.Kind);
        Assert.Empty(store.Accounts);
        Assert.Null(store.ActiveAccount);
        // Nobody is signed in, so the jar the polls use holds nobody's cookies.
        Assert.Empty(jar.GetCookies(new Uri("https://claude.ai")));
    }

    [Fact]
    public async Task SignIn_Reauth_SaveFailure_ReturnsSaveFailed_LeavesTheActiveAccountsCookiesInTheJar()
    {
        // A healthy active account A, primed into the jar.
        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(new Account
        {
            Email = "a@x.com", SessionKey = "sk-A", OrganizationId = "org-A",
            AllCookieHeader = "sessionKey=sk-A; __cf_bm=cfA",
        });
        var id = store.Accounts[0].Id;

        // Re-auth the same org by paste, with a folder where the new secret file has to be written first.
        var api = new FakeApi { Orgs = new[] { Org("org-A") } };
        var manual = new ManualSignIn(api, store);
        Directory.CreateDirectory(new SecretStore(_secretsDir).BlobPath(id) + ".tmp");

        var result = await manual.SignInAsync("sessionKey=sk-NEW; __cf_bm=cfNEW");

        Assert.Equal(ManualSignInResult.ResultKind.SaveFailed, result.Kind);
        Assert.Equal("sk-NEW", api.SessionKeySeenAtDiscovery); // discovery did run with the paste
        // ...but the store is unchanged and the jar holds the prior active account's cookies.
        Assert.Single(store.Accounts);
        Assert.Equal("sk-A", store.Accounts[0].SessionKey);
        Assert.Equal("sk-A", jar.GetCookies(new Uri("https://claude.ai"))["sessionKey"]!.Value);
        Assert.Equal("cfA", jar.GetCookies(new Uri("https://claude.ai"))["__cf_bm"]!.Value);
    }

    [Fact]
    public async Task ASaveFailureWhileCheckingWhoseEntryItIs_ReturnsSaveFailed_LeavesTheActiveAccountsCookiesInTheJar()
    {
        // Claude says that "Account 2" is Alice's, who has an entry there already. The two become one,
        // and that cannot be written.
        var jar = new CookieContainer();
        var store = NewStore(jar);
        SignInRig.StoreTogether(store, "org-1", ("alice@example.com", "sk-ALICE"), ("Account 2", "sk-ALICE-2"));
        var rig = new SignInRig(store, jar);
        rig.Server.Knows("sk-ALICE-2", "alice@example.com", "org-1");
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-1");

        // A folder where the new secret file has to be written first.
        Directory.CreateDirectory(new SecretStore(_secretsDir).BlobPath(store.Accounts[0].Id) + ".tmp");

        await rig.SignInAsync("paste", "sk-BOB");

        Assert.Equal(ManualSignInResult.SaveFailed, rig.PasteResult);
        Assert.Equal(
            new[] { "org-1: Account 2 with sk-ALICE-2", "org-1: alice@example.com with sk-ALICE" }, rig.StoredEntries());
        Assert.Equal("sk-ALICE", JarSessionKey(jar));
    }

    // ---- thread affinity: the commit runs on the caller's context, not the transport's thread ----

    [Fact]
    public async Task SignIn_CommitsOnCallerSynchronizationContext_NotOnTransportThread()
    {
        // Two writes: claude.ai says that "Account 2" is Alice's, so it joins the entry she already has,
        // and then Bob's own entry is added.
        var api = new FakeApi
        {
            Orgs = new[] { Org("o1") },
            Person = new SessionOwner(SessionOwnerKind.Named, "bob@example.com"),
            StoredPerson = new SessionOwner(SessionOwnerKind.Named, "alice@example.com"),
            CompleteOffThread = true,
        };
        var store = NewStore(new CookieContainer());
        SignInRig.StoreTogether(store, "o1", ("alice@example.com", "sk-ALICE"), ("Account 2", "sk-ALICE-2"));
        store.SwitchTo(store.Accounts[1].Id);
        var manual = new ManualSignIn(api, store);

        var commitThreadIds = new List<int>();
        store.ActiveAccountChanged += () => commitThreadIds.Add(Environment.CurrentManagedThreadId);

        using var uiContext = new SingleThreadSyncContext();
        var previous = SynchronizationContext.Current;
        Task<ManualSignInResult> signIn;
        SynchronizationContext.SetSynchronizationContext(uiContext);
        try
        {
            // Start the call with the "UI" context current so SignInAsync captures it at its await;
            // the fake then completes on a pool thread, which is where the commit used to run.
            signIn = manual.SignInAsync("sessionKey=sk-1; __cf_bm=cf-1");
        }
        finally
        {
            // Restore this thread's context BEFORE awaiting so the test's own continuation goes
            // back through xUnit's context, not ours.
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        var result = await signIn;

        Assert.Equal(ManualSignInResult.ResultKind.Success, result.Kind);
        Assert.True(uiContext.PostCount >= 1);                // the continuation was posted back...
        Assert.Equal(new[] { uiContext.ThreadId, uiContext.ThreadId }, commitThreadIds); // ...and the store mutated on that thread
        Assert.Equal(new[] { "alice@example.com", "bob@example.com" }, store.Accounts.Select(a => a.Email));
    }

    // ---- a paste that stores nothing leaves the active account's cookies in the shared jar ----

    private static Account ActiveA() => new()
    {
        Email = "a@x.com", SessionKey = "sk-A", OrganizationId = "org-A",
        AllCookieHeader = "sessionKey=sk-A; __cf_bm=cfA",
    };

    private static string? JarSessionKey(CookieContainer jar) =>
        jar.GetCookies(new Uri("https://claude.ai"))["sessionKey"]?.Value;

    [Fact]
    public async Task SignIn_AccountLimitReached_LeavesTheActiveAccountsCookiesInTheJar()
    {
        // With the account list full, a paste for an 11th organization is refused. With the pasted
        // identity's cookies in the shared jar, the resumed poll would send them for the active account,
        // get a 401/403 and mark a healthy account expired.
        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(ActiveA());
        for (var i = 1; i < AccountStore.MaxAccounts; i++)
        {
            store.UpsertAccount(new Account
            {
                Email = $"u{i}@x.com", SessionKey = $"sk-{i}", OrganizationId = $"org-{i}",
                AllCookieHeader = $"sessionKey=sk-{i}; __cf_bm=cf{i}",
            });
        }
        Assert.Equal(AccountStore.MaxAccounts, store.Accounts.Count);

        var api = new FakeApi { Orgs = new[] { Org("org-new") } };
        var result = await new ManualSignIn(api, store).SignInAsync("sessionKey=sk-PASTED; __cf_bm=cfP");

        Assert.Equal(ManualSignInResult.ResultKind.AccountLimitReached, result.Kind);
        Assert.Equal("sk-PASTED", api.SessionKeySeenAtDiscovery); // the paste did get that far
        Assert.Equal(AccountStore.MaxAccounts, store.Accounts.Count);
        Assert.Equal("org-A", store.ActiveAccount!.OrganizationId);
        Assert.Equal("sk-A", JarSessionKey(jar));
        Assert.Equal("cfA", jar.GetCookies(new Uri("https://claude.ai"))["__cf_bm"]!.Value);
    }

    [Theory]
    [InlineData("the list is full", ManualSignInResult.ResultKind.AccountLimitReached)]
    [InlineData("it cannot be saved", ManualSignInResult.ResultKind.SaveFailed)]
    public async Task AChoiceThatStoresNothing_LeavesTheCookiesOfARunningPollAlone(
        string because, ManualSignInResult.ResultKind outcome)
    {
        // Polling goes on while the question is up. Putting the stored cookies back after it would take away
        // the newer ones claude.ai has sent since.
        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(ActiveA());
        for (var i = 1; because == "the list is full" && i < AccountStore.MaxAccounts; i++)
        {
            store.UpsertAccount(SignInRig.Stored($"u{i}@example.com", $"sk-{i}", $"org-{i}"));
        }
        var manual = new ManualSignIn(new FakeApi { Orgs = new[] { Org("o1"), Org("o2") } }, store);
        Assert.Equal(
            ManualSignInResult.ResultKind.NeedsOrgChoice, (await manual.SignInAsync("sessionKey=sk-PASTED; __cf_bm=cfP")).Kind);
        jar.Add(new Cookie("__cf_bm", "from-the-last-poll", "/", ".claude.ai") { Secure = true });
        if (because == "it cannot be saved")
        {
            Directory.Delete(_secretsDir, recursive: true);
            File.WriteAllText(_secretsDir, "a file where the folder has to be");
        }

        Assert.Equal(outcome, manual.CompleteWithChosenOrg(Org("o1")).Kind);

        Assert.Equal("sk-A", JarSessionKey(jar));
        Assert.Equal("from-the-last-poll", jar.GetCookies(new Uri("https://claude.ai"))["__cf_bm"]!.Value);
    }

    [Fact]
    public async Task SignIn_OrganizationsServerError_IsConnectionError_LeavesTheActiveAccountsCookiesInTheJar()
    {
        // GetOrganizationsAsync throws HttpRequestException for a non-2xx, non-auth answer instead
        // of returning an empty list, so a server error is a connection error, never "no
        // organizations".
        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(ActiveA());

        var api = new FakeApi
        {
            Orgs = new[] { Org("org-B") },
            OrganizationsThrows = new HttpRequestException("Organizations request failed."),
        };
        var result = await new ManualSignIn(api, store).SignInAsync("sessionKey=sk-B; __cf_bm=cfB");

        Assert.Equal(ManualSignInResult.ResultKind.ConnectionError, result.Kind);
        Assert.Single(store.Accounts);
        Assert.Equal("sk-A", JarSessionKey(jar));
    }

    [Fact]
    public async Task SignIn_OrganizationsTimeout_WithTokenNotCancelled_IsConnectionError_NotACancel()
    {
        // ClaudeApi's internal 30s timeout surfaces as a TaskCanceledException while the caller's
        // token is NOT cancelled. That is a network failure, so it must map to ConnectionError rather
        // than propagate as if the user had cancelled.
        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(ActiveA());

        var api = new FakeApi { OrganizationsThrows = new TaskCanceledException("The request timed out.") };
        using var cts = new CancellationTokenSource();
        var result = await new ManualSignIn(api, store).SignInAsync("sessionKey=sk-B; __cf_bm=cfB", cts.Token);

        Assert.False(cts.IsCancellationRequested);
        Assert.Equal(ManualSignInResult.ResultKind.ConnectionError, result.Kind);
        Assert.Equal("sk-A", JarSessionKey(jar));
    }

    [Fact]
    public async Task SignIn_UserCancelDuringDiscovery_Propagates_LeavesTheActiveAccountsCookiesInTheJar()
    {
        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(ActiveA());

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var api = new FakeApi { OrganizationsThrows = new OperationCanceledException(cts.Token) };
        var resumed = 0;
        var manual = new ManualSignIn(api, store) { OnResumePolling = () => resumed++ };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => manual.SignInAsync("sessionKey=sk-B; __cf_bm=cfB", cts.Token));

        Assert.Equal("sk-A", JarSessionKey(jar));
        Assert.Equal(1, resumed); // polling still resumes on the cancel exit
    }

    [Fact]
    public async Task SignIn_UserCancelDuringEmailLookup_Propagates_LeavesTheActiveAccountsCookiesInTheJar()
    {
        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(ActiveA());

        using var cts = new CancellationTokenSource();
        var api = new FakeApi { Orgs = new[] { Org("org-B") }, CancelOnEmailLookup = cts };
        var manual = new ManualSignIn(api, store);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => manual.SignInAsync("sessionKey=sk-B; __cf_bm=cfB", cts.Token));

        Assert.Equal("sk-B", api.SessionKeySeenAtDiscovery);
        Assert.Single(store.Accounts);
        Assert.Equal("sk-A", JarSessionKey(jar));
    }

    [Fact]
    public void SignIn_CancelledBetweenAnyTwoTurns_StoresNothing()
    {
        // An answer and what the paste does with it are two turns of the UI thread.
        var turns = 0;
        while (CancelAfter(turns))
        {
            turns++;
        }
        Assert.True(turns >= 3, $"The paste was over after {turns} turns.");

        // Answers false when the paste was over by then.
        bool CancelAfter(int turnsOfThePaste)
        {
            var store = NewStore(new CookieContainer());
            store.UpsertAccount(ActiveA());
            var api = new FakeApi { Orgs = new[] { Org("org-B") }, CompleteOffThread = true };
            using var cts = new CancellationTokenSource();
            var ui = new DispatcherTurns();
            Task<ManualSignInResult>? signIn = null;

            ui.Run(() => signIn = new ManualSignIn(api, store).SignInAsync("sessionKey=sk-B; __cf_bm=cfB", cts.Token));
            for (var i = 0; i < turnsOfThePaste && !signIn!.IsCompleted; i++)
            {
                ui.RunNext();
            }
            if (store.Accounts.Count > 1)
            {
                return false;
            }

            cts.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => ui.RunUntil(signIn!));
            Assert.Equal("org-A", Assert.Single(store.Accounts).OrganizationId);
            store.RemoveAccount(store.Accounts[0].Id); // the store of the next round reads the same file
            return true;
        }
    }

    // ---- a paste asks about its own session, whatever else happens meanwhile ----

    [Theory]
    [InlineData("switch", "connecting", null)]
    [InlineData("switch", "answered", "UA/Cat")]
    [InlineData("remove", "connecting", null)]
    [InlineData("remove", "answered", "UA/Cat")]
    public async Task ChangingAccountsWhileAPasteIsChecked_ChangesNothingAboutIt(
        string change, string moment, string? catsUserAgent)
    {
        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(SignInRig.Stored("alice@example.com", "sk-ALICE", "org-a"));
        store.UpsertAccount(SignInRig.Stored("cat@example.com", "sk-CAT", "org-c", catsUserAgent));
        var rig = new SignInRig(store, jar);
        rig.Server.Knows("sk-ALICE", "alice@example.com", "org-a");
        rig.Server.Knows("sk-CAT", "cat@example.com", "org-c");
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-b");
        rig.ChangeAccountsWhileChecking(change, moment);

        var result = await rig.Paste.SignInAsync("sessionKey=sk-BOB; __cf_bm=cf");

        Assert.Equal(ManualSignInResult.ResultKind.Success, result.Kind);
        Assert.Equal(SignInRig.EntriesAfterBobSignedIn(change), rig.StoredEntries());
    }

    [Theory]
    [InlineData("connecting")]
    [InlineData("answered")]
    public async Task APasteDuringSomeoneElsesWindowSignIn_StoresEachUnderTheirOwnAddress(string moment)
    {
        var jar = new CookieContainer();
        var store = NewStore(jar);
        var rig = new SignInRig(store, jar);
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-b");
        rig.Server.Knows("sk-CAT", "cat@example.com", "org-c");
        var ui = new DispatcherTurns(); // both write to the store, which only the UI thread may do
        Task<ManualSignInResult>? paste = null;
        void PasteCats(string path)
        {
            rig.Server.WhileConnecting = rig.Server.WhileAnswering = null;
            ui.Post(() => paste = rig.Paste.SignInAsync("sessionKey=sk-CAT; __cf_bm=cf"));
        }
        if (moment == "connecting")
        {
            rig.Server.WhileConnecting = PasteCats;
        }
        else
        {
            rig.Server.WhileAnswering = PasteCats;
        }

        var window = Task.CompletedTask;
        ui.Run(() => window = rig.SignInThroughTheWindowAsync("sk-BOB"));
        ui.RunUntil(window);
        ui.RunUntil(paste!);

        Assert.Equal(ManualSignInResult.ResultKind.Success, (await paste!).Kind);
        Assert.Equal(
            new[] { "org-b: bob@example.com with sk-BOB", "org-c: cat@example.com with sk-CAT" },
            rig.StoredEntries());
    }

    [Theory]
    [InlineData("window", "org-b", "sk-BOB", SignInRig.WindowUserAgent)]
    [InlineData("paste", "org-c", "sk-CAT", null)]
    public async Task OfAWindowSignInAndAPasteAtOnce_TheOneThatEndsLastIsPolledAsItself(
        string last, string organization, string session, string? userAgent)
    {
        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(SignInRig.Stored("alice@example.com", "sk-ALICE", "org-a", userAgent: "UA/Alice"));
        var rig = new SignInRig(store, jar);
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-b", "org-b2");
        rig.Server.Knows("sk-CAT", "cat@example.com", "org-c");
        rig.Picker.Gate = new TaskCompletionSource<Organization?>();
        var window = rig.SignInThroughTheWindowAsync("sk-BOB");
        await rig.Picker.Asked;
        var pasteMayGoOn = new TaskCompletionSource();
        rig.Server.Holds = ("/api/organizations", pasteMayGoOn.Task);
        var paste = rig.Paste.SignInAsync("sessionKey=sk-CAT; cf_clearance=cl-sk-CAT");

        foreach (var ends in last == "paste" ? new[] { "window", "paste" } : new[] { "paste", "window" })
        {
            if (ends == "window")
            {
                rig.Picker.Gate.SetResult(Org("org-b"));
                await window;
            }
            else
            {
                pasteMayGoOn.SetResult();
                await paste;
            }
        }
        rig.Server.Requests.Clear();
        await rig.RunScheduledPollAsync();

        Assert.Equal(
            ($"/api/organizations/{organization}/usage", session, userAgent ?? ClaudeApi.ResolveSeedUserAgent(null)),
            rig.Server.Requests[0]);
        Assert.Equal("cl-" + session, jar.GetCookies(new Uri("https://claude.ai"))["cf_clearance"]?.Value);
    }

    [Fact]
    public async Task AnOlderPasteThatFinishesLast_LeavesTheChoiceToTheNewerOne()
    {
        // Settings can be closed and opened again while a paste is still being checked. The
        // organizations on screen are then the newer paste's.
        var jar = new CookieContainer();
        var store = NewStore(jar);
        var rig = new SignInRig(store, jar);
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-b1", "org-b2");
        rig.Server.Knows("sk-CAT", "cat@example.com", "org-c1", "org-c2");
        Task<ManualSignInResult>? newer = null;
        rig.Server.WhileAnswering = _ =>
        {
            rig.Server.WhileAnswering = null;
            newer = rig.Paste.SignInAsync("sessionKey=sk-CAT; __cf_bm=cf");
        };
        await rig.Paste.SignInAsync("sessionKey=sk-BOB; __cf_bm=cf");
        Assert.Equal(ManualSignInResult.ResultKind.NeedsOrgChoice, (await newer!).Kind);

        rig.Paste.CompleteWithChosenOrg(Org("org-c1"));

        Assert.Equal(new[] { "org-c1: cat@example.com with sk-CAT" }, rig.StoredEntries());
    }

    [Theory]
    [InlineData("the open account came through the window", "UA/Alice")]
    [InlineData("the open account was pasted too", null)]
    [InlineData("nobody is signed in", null)]
    [InlineData("the only account was removed", null)]
    [InlineData("another account is opened meanwhile", "UA/Alice")]
    [InlineData("somebody is signing in through the window meanwhile", "UA/Alice")]
    public async Task APaste_IsCheckedUnderOneUserAgent(string when, string? expected)
    {
        // The browser a header was copied from is not known here, but both requests of one paste
        // still have to look like the same browser.
        var jar = new CookieContainer();
        var store = NewStore(jar);
        if (when != "nobody is signed in")
        {
            store.UpsertAccount(SignInRig.Stored("alice@example.com", "sk-ALICE", "org-a",
                userAgent: when == "the open account was pasted too" ? null : "UA/Alice"));
        }
        var rig = new SignInRig(store, jar);
        rig.Server.Knows("sk-BOB", "bob@example.com", "org-b");
        rig.Server.Knows("sk-DAN", "dan@example.com", "org-d");
        Task? paste = null;
        Task PasteBobs() => rig.Paste.SignInAsync("sessionKey=sk-BOB; __cf_bm=cf");
        switch (when)
        {
            case "the only account was removed":
                store.RemoveAccount(store.ActiveAccountId!.Value);
                break;
            case "another account is opened meanwhile":
                store.UpsertAccount(SignInRig.Stored("cat@example.com", "sk-CAT", "org-c", userAgent: "UA/Cat"));
                rig.ChangeAccountsWhileChecking("switch", "answered");
                break;
            case "somebody is signing in through the window meanwhile":
                var ui = new DispatcherTurns(); // both write to the store, which only the UI thread may do
                rig.Server.WhileAnswering = _ =>
                {
                    rig.Server.WhileAnswering = null;
                    ui.Post(() => paste = PasteBobs());
                };
                var window = Task.CompletedTask;
                ui.Run(() => window = rig.SignInThroughTheWindowAsync("sk-DAN"));
                ui.RunUntil(window);
                ui.RunUntil(paste!);
                break;
        }

        await (paste ?? PasteBobs());

        expected ??= ClaudeApi.ResolveSeedUserAgent(null); // what an account without a browser of its own polls with
        Assert.Equal(
            new[]
            {
                ("/api/organizations", "sk-BOB", expected),
                ("/api/account", "sk-BOB", expected),
            },
            rig.Server.Requests.Where(r => r.SessionKey == "sk-BOB").ToArray());
    }

    // ---- what a paste writes onto accounts it already knows ----

    [Fact]
    public async Task SignIn_ExistingOrg_Reauth_RefreshesOrganizationName()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(new Account
        {
            Email = "a@x.com", SessionKey = "sk-old", OrganizationId = "o1", OrganizationName = "Old Name",
        });

        var api = new FakeApi { Orgs = new[] { Org("o1", name: "New Name") } };
        var result = await new ManualSignIn(api, store).SignInAsync("sessionKey=sk-new; __cf_bm=cf-new");

        Assert.Equal(ManualSignInResult.ResultKind.Success, result.Kind);
        Assert.Equal("New Name", Assert.Single(store.Accounts).OrganizationName);
    }

    [Fact]
    public async Task ABareKeyRepair_LeavesNoTraceOfTheOldKeyInTheJar()
    {
        // claude.ai keeps the same key under more than one name. An old one left beside the new one
        // asks for two sessions at once.
        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(new Account
        {
            Email = "a@x.com", SessionKey = "sk-old", OrganizationId = "o1",
            AllCookieHeader = "sessionKey=sk-old; sessionKeyV2=sk-old; sessionKeyV3=sk-old; cf_clearance=cl; sessionKeyBackup=keep",
        });

        var result = await new ManualSignIn(new FakeApi { Orgs = new[] { Org("o1") } }, store).SignInAsync("sk-new");

        Assert.Equal(ManualSignInResult.ResultKind.Success, result.Kind);
        Assert.Equal(
            new[] { "cf_clearance=cl", "sessionKey=sk-new", "sessionKeyBackup=keep" },
            jar.GetCookies(new Uri("https://claude.ai")).Select(c => $"{c.Name}={c.Value}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task SignIn_RepairWithoutUserAgent_KeepsTheStoredUserAgent()
    {
        // A pasted header comes from the user's own browser, whose UA this app never sees. The
        // repair writes the fresh cookies but must not wipe the UA each account already has.
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(new Account
        {
            Email = "a@x.com", SessionKey = "sk-old", OrganizationId = "org-a", UserAgent = "UA/Stored-A",
        });
        store.UpsertAccount(new Account
        {
            Email = "a@x.com", SessionKey = "sk-old", OrganizationId = "org-b", UserAgent = "UA/Stored-B",
        });

        var api = new FakeApi { Orgs = new[] { Org("org-a"), Org("org-b") } };
        var result = await new ManualSignIn(api, store).SignInAsync("sessionKey=sk-pasted; __cf_bm=cf-new");

        Assert.Equal(ManualSignInResult.ResultKind.AlreadySignedInAllOrgs, result.Kind);
        Assert.All(store.Accounts, a => Assert.Equal("sk-pasted", a.SessionKey));
        Assert.Equal("UA/Stored-A", store.Accounts.First(a => a.OrganizationId == "org-a").UserAgent);
        Assert.Equal("UA/Stored-B", store.Accounts.First(a => a.OrganizationId == "org-b").UserAgent);
    }
}
