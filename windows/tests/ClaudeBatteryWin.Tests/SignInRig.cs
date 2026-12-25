using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using ClaudeBatteryWin.Icons;
using ClaudeBatteryWin.Models;
using ClaudeBatteryWin.Services;
using ClaudeBatteryWin.ViewModels;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// claude.ai as a sign-in sees it. Every answer is for the person whose session the request carried,
/// so a request sent with the wrong cookies gets the wrong person's answer, as it would for a user.
/// A fake that returns one scripted answer whatever it receives cannot catch that.
/// </summary>
internal sealed class FakeClaudeServer
{
    private readonly Dictionary<string, (string Email, string[] Organizations)> _people = new();

    /// Every request received, with the session and User-Agent it carried.
    public List<(string Path, string? SessionKey, string UserAgent)> Requests { get; } = new();

    /// Runs for each request while its connection is being opened. The cookies are read from the jar only
    /// after that, so whatever a test changes in the jar here is what the request carries.
    public Action<string>? WhileConnecting { get; set; }

    /// Runs for each request, once it has left with its cookies and before its answer comes back.
    /// This and <see cref="WhileConnecting"/> are where a test puts what the user does in the meantime.
    public Action<string>? WhileAnswering { get; set; }

    /// <summary>
    /// Answers a request in place of the usual reply, given its path and the session it carried. Null
    /// leaves the usual reply.
    /// </summary>
    public Func<string, string?, HttpResponseMessage?>? AnswersInstead { get; set; }

    /// What an organization can do, as the organizations request lists it: "chat" is a Claude plan and
    /// "api" is the API. One that is not in here is listed without it.
    public Dictionary<string, string[]> Capabilities { get; } = new();

    /// The usage answer of an organization. One that is not in here has used 10% of its 5-hour limit and
    /// 20% of its week.
    public Dictionary<string, string> UsageOf { get; } = new();

    /// Holds back the answers to one path, and lets the others through.
    public (string Path, Task Until)? Holds
    {
        get => _holds;
        set
        {
            _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _holds = value;
        }
    }

    private (string Path, Task Until)? _holds;
    private TaskCompletionSource _held = new();

    /// Ends once <see cref="Holds"/> has an answer to hold back.
    public Task Held => _held.Task;

    /// When set, Cloudflare stops every request that does not carry this cf_clearance cookie, or that
    /// carries a __cf_bm.
    public string? OnlyClearance { get; set; }

    /// <summary>What claude.ai, or the way to it, can answer besides the usual reply.</summary>
    public static HttpResponseMessage Answer(string name) => name switch
    {
        "200 without an address" => Json(HttpStatusCode.OK, "{}"),
        "200 in another shape" => Json(HttpStatusCode.OK, "{\"email_address\":42}"),
        "200 with one of the app's own labels" => Json(HttpStatusCode.OK, "{\"email_address\":\"Account 7\"}"),
        "200 web page" => Page(HttpStatusCode.OK),
        "401" => Json(HttpStatusCode.Unauthorized, "{}"),
        "403" => Json(HttpStatusCode.Forbidden, "{}"),
        "401 with Cloudflare's header" => WithCloudflareHeader(Json(HttpStatusCode.Unauthorized, "{}")),
        "404" => Json(HttpStatusCode.NotFound, "{}"),
        // What claude.ai says about an organization the session cannot see.
        "404 not_found_error" => Json(
            HttpStatusCode.NotFound, "{\"type\":\"error\",\"error\":{\"type\":\"not_found_error\",\"message\":\"Not found\"}}"),
        "429" => Json(HttpStatusCode.TooManyRequests, "{}"),
        "500" => Json(HttpStatusCode.InternalServerError, "{}"),
        "region block" => Json(
            HttpStatusCode.Forbidden, "{\"error\":{\"details\":{\"error_code\":\"region_unavailable\"}}}"),
        "region block with Cloudflare's header" => WithCloudflareHeader(Answer("region block")),
        // The status arrived and the reason did not, as when a VPN drops in between.
        "403 cut off" => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StreamContent(new CutOffStream()) { Headers = { ContentType = new("application/json") } },
        },
        "Cloudflare check" => Page(HttpStatusCode.Forbidden),
        // What a Cloudflare edge address sent to a request without an Accept header, seen on 2026-12-25.
        // It has none of the headers of a challenge.
        "Cloudflare's plain-text page" => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("error code: 1020", Encoding.UTF8, "text/plain"),
        },
        "a balance of $5" => Json(HttpStatusCode.OK, "{\"amount\":500,\"currency\":\"USD\"}"),
        "a balance of $0" => Json(HttpStatusCode.OK, "{\"amount\":0,\"currency\":\"USD\"}"),
        "timeout" => throw new TaskCanceledException(),
        "no connection" => throw new HttpRequestException(),
        "no such host" => throw new HttpRequestException(
            HttpRequestError.NameResolutionError, "No such host is known. (proxy.acme-corp.example:8080)"),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
    };

    /// Sessions nobody was registered for are refused.
    public void Knows(string sessionKey, string email, params string[] organizations) =>
        _people[sessionKey] = (email, organizations);

    public ClaudeApi Connect(CookieContainer jar, string userAgent) =>
        new(jar, userAgent, ownJar => new Handler(this, ownJar));

    private HttpResponseMessage UsualAnswer(string path, string? sessionKey)
    {
        if (sessionKey is null || !_people.TryGetValue(sessionKey, out var person))
        {
            return Json(HttpStatusCode.Forbidden, "{}");
        }

        return Json(HttpStatusCode.OK, path switch
        {
            "/api/account" => JsonSerializer.Serialize(new { email_address = person.Email }),
            // An organization has an address too, and gives the same one to everybody in it.
            "/api/organizations" => JsonSerializer.Serialize(person.Organizations.Select(
                o => new
                {
                    uuid = o,
                    name = o,
                    email_address = "billing@example.com",
                    capabilities = Capabilities.GetValueOrDefault(o),
                })),
            _ when path.EndsWith("/usage", StringComparison.Ordinal) => UsageOf.GetValueOrDefault(
                path.Split('/')[^2], """{ "five_hour": { "utilization": 10 }, "seven_day": { "utilization": 20 } }"""),
            _ => "{}",
        });
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Page(HttpStatusCode status) =>
        new(status) { Content = new StringContent("<html></html>", Encoding.UTF8, "text/html") };

    private static HttpResponseMessage WithCloudflareHeader(HttpResponseMessage answer)
    {
        answer.Headers.Add("cf-mitigated", "challenge");
        return answer;
    }

    /// A body whose connection is lost before anything of it arrives.
    private sealed class CutOffStream : MemoryStream
    {
        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) =>
            throw new IOException();
    }

    private sealed class Handler(FakeClaudeServer server, CookieContainer jar) : HttpMessageHandler
    {
        private bool _disposed;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            server.WhileConnecting?.Invoke(path);
            var sessionKey = SignInRig.SessionKeyIn(jar);
            // A real browser's name is stored as several values, one for each of its products.
            var userAgent = string.Join(" ", request.Headers.GetValues("User-Agent"));
            lock (server.Requests) // a poll asks for the balance while the check after it asks about the entries
            {
                server.Requests.Add((path, sessionKey, userAgent));
            }
            server.WhileAnswering?.Invoke(path);
            await Task.Yield(); // the caller has gone on by the time a real answer arrives
            if (server.Holds is { } held && held.Path == path)
            {
                server._held.TrySetResult();
                await held.Until;
            }
            // Replacing a transport cuts off whatever is still running on it.
            if (_disposed)
            {
                throw new TaskCanceledException();
            }

            var cookies = jar.GetCookies(request.RequestUri);
            var stopped = server.OnlyClearance is { } clearance
                && (cookies["cf_clearance"]?.Value != clearance || cookies["__cf_bm"] is not null);
            var answer = stopped
                ? Answer("Cloudflare check")
                : server.AnswersInstead?.Invoke(path, sessionKey) ?? server.UsualAnswer(path, sessionKey);
            // What an answer sets or clears is in the jar for the next request, as on a real connection.
            if (answer.Headers.TryGetValues("Set-Cookie", out var newCookies))
            {
                foreach (var cookie in newCookies)
                {
                    jar.SetCookies(request.RequestUri, cookie);
                }
            }
            return answer;
        }

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// The sign-in window, the manual paste, the poll and the store wired together the way the app wires
/// them, on one shared cookie jar and one shared transport. After an account change or a poll the app
/// posts its handler to the dispatcher; here it runs at once. Nothing polls until a test says so.
/// </summary>
internal sealed class SignInRig
{
    public const string WindowUserAgent = "UA/Window";

    private readonly FakeClock _clock = new();
    private readonly LaunchOwnerCheck _launchCheck;
    private readonly FlyoutViewModel _panel;
    private readonly FakeLoginWebViewFactory _windows;
    private string _transportUserAgent;

    /// What the changes in the poll's state led to.
    private Task _afterPoll = Task.CompletedTask;

    public FakeClaudeServer Server { get; } = new();
    public FakeNetwork Network { get; } = new() { IsAvailable = true };
    public UsageService Usage { get; }
    public AccountStore Store { get; }
    public FakeLoginWebView Window { get; } = new();
    public FakeOrgPicker Picker { get; } = new();

    /// How many sign-in windows were opened, one after another. <see cref="Window"/> stands for all of them.
    public int WindowsOpened => _windows.CreateCount;

    public AuthManager Manager { get; }
    public ManualSignIn Paste { get; }

    /// What the window said about a sign-in that repaired stored entries.
    public List<string> Confirmations { get; } = new();

    /// The organizations the last sign-in marked as already added when it asked which one to use.
    public IEnumerable<string>? MarkedOrganizations { get; private set; }

    /// What the last paste answered. Null when the last sign-in went through the window.
    public ManualSignInResult? PasteResult { get; private set; }

    /// How often the check after a poll said that it changed an entry.
    public int Corrections { get; private set; }

    /// How often the shared transport was replaced, which cuts off a poll that is still running on it.
    public int TransportChanges { get; private set; }

    /// The session and User-Agent polling would go out with, each time it was resumed.
    public List<(string? SessionKey, string UserAgent)> Resumes { get; } = new();

    public SignInRig(AccountStore store, CookieContainer jar, TimeSpan? loginTimeout = null)
    {
        Store = store;
        _panel = new FlyoutViewModel(() => _clock.Now);
        _transportUserAgent = ClaudeApi.ResolveSeedUserAgent(store.ActiveAccount);
        var api = new SwappableClaudeApi(Server.Connect(jar, _transportUserAgent));

        void UseUserAgent(string userAgent)
        {
            if (App.ShouldRebuildTransport(_transportUserAgent, userAgent))
            {
                api.Swap(Server.Connect(jar, userAgent));
                _transportUserAgent = userAgent;
                TransportChanges++;
            }
        }

        void Resumed()
        {
            Resumes.Add((SessionKeyIn(jar), _transportUserAgent));
            Usage!.ResumePolling();
        }

        Usage = new UsageService(
            api, Network, _clock, () => store.CurrentGeneration, activeAccount: () => store.ActiveAccount);
        if (store.ActiveAccount is { } restored)
        {
            Usage.StartPolling(restored.OrganizationId);
        }
        store.ActiveAccountChanged += () =>
        {
            if (store.ActiveAccount is { } active)
            {
                UseUserAgent(ClaudeApi.ResolveSeedUserAgent(active));
                Usage.SwitchAccount(active.OrganizationId);
            }
            else
            {
                Usage.ClearAccount();
            }
        };
        _windows = new FakeLoginWebViewFactory(Window);
        Manager = new AuthManager(api, store, _windows, Picker, loginTimeout)
        {
            OnSuspendPolling = Usage.SuspendPollingAsync,
            OnResumePolling = Resumed,
            OnSignInConfirmation = Confirmations.Add,
        };
        Paste = new ManualSignIn(api, store) { OnSuspendPolling = Usage.SuspendPollingAsync, OnResumePolling = Resumed };
        _panel.SwitchAccountRequested += store.SwitchTo;
        _panel.RetryRequested += Usage.RetryNow;
        _launchCheck = new LaunchOwnerCheck(api, store, Usage, Manager) { OnCorrected = () => Corrections++ };
        Usage.StateChanged += (_, _) => _afterPoll = Task.WhenAll(_afterPoll, _launchCheck.RunAsync());
    }

    /// <summary>
    /// The next poll. Answers once the poll is over and hands back what it led to, which can still be
    /// waiting for an answer that claude.ai holds back.
    /// </summary>
    public async Task<Task> StartPollAsync()
    {
        _clock.Advance(TimeSpan.FromMinutes(2));
        await Usage.PollUsageAsync(CancellationToken.None);
        await Task.WhenAny(_afterPoll, Server.Held); // that request leaves on a thread of its own
        return _afterPoll;
    }

    /// The next poll and everything it leads to.
    public async Task PollAsync() => await await StartPollAsync();

    /// Whether the timer is set for another poll. It is not once polling has stopped.
    public bool IsPollScheduled => _clock.IsArmed;

    /// How long until the poll the timer is set for.
    public TimeSpan NextPollIn => _clock.Due - _clock.Uptime;

    /// Windows, or the user, sets the PC's clock. No time passes.
    public void SetPcClock(TimeSpan by) => _clock.SetPcClock(by);

    /// The PC sleeps, and Windows does not tell the app about it.
    public void Sleep(TimeSpan by) => _clock.Sleep(by);

    /// Lets time pass, and runs every poll that comes due with everything it leads to.
    public async Task LetPassAsync(TimeSpan time)
    {
        var end = _clock.Uptime + time;
        while (_clock.IsArmed && _clock.Due <= end)
        {
            _clock.Advance(NextPollIn);
            _clock.Fire();
            await Usage.WaitForRearmAfterFireAsync();
            await _afterPoll;
        }
        _clock.Advance(end - _clock.Uptime);
    }

    /// The poll the timer is set for, which sets it again unless polling stops, and everything it leads to.
    public async Task RunScheduledPollAsync()
    {
        _clock.Advance(TimeSpan.FromMinutes(2));
        _clock.Fire();
        await Usage.WaitForRearmAfterFireAsync();
        await _afterPoll;
    }

    /// The panel as it is now, filled from the services the way the app fills it. It is the same one every
    /// time, as in the app, so what an earlier state left on it shows.
    public FlyoutViewModel Panel()
    {
        using (_panel.SuspendRefresh())
        {
            _panel.IsAuthenticated = Store.IsAuthenticated;
            _panel.Accounts = Store.Accounts;
            _panel.ActiveAccountId = Store.ActiveAccountId;
            _panel.CanAddAccount = Store.CanAddAccount;
            _panel.LoginState = Manager.LoginState;
            _panel.LatestReading = Usage.LatestReading;
            _panel.Refusal = Usage.Refusal;
            _panel.IsFailing = Usage.IsFailing;
            _panel.NoAnswerCame = Usage.NoAnswerCame;
            _panel.IsRequestRunning = Usage.IsRequestRunning;
        }
        return _panel;
    }

    /// Clicks this account's row on the panel. Fails when the panel does not show it.
    public void ClickRow(string name)
    {
        var panel = Panel();
        panel.SwitchAccountCommand.Execute(panel.AccountRows.Single(r => r.DisplayName == name).Id);
    }

    /// What the tray icon shows now: "!", "...", "-" or "battery".
    public string Icon() => TrayRenderState.Resolve(
        Store.IsAuthenticated, serviceReady: true, Usage.Refusal, Usage.LatestReading, Usage.IsFailing) switch
        {
            TrayRenderState.AuthFailed or TrayRenderState.StatusError => "!",
            TrayRenderState.StatusLoading => "...",
            TrayRenderState.NoPlanLimits => "-",
            TrayRenderState.Battery => "battery",
            var other => other.ToString(),
        };

    /// The sessions claude.ai was asked about, in order, sign-ins included.
    public string?[] SessionsAskedAbout() =>
        Server.Requests.Where(r => r.Path == "/api/account").Select(r => r.SessionKey).ToArray();

    public bool SignedIn => PasteResult is { } paste
        ? paste.Kind is ManualSignInResult.ResultKind.Success or ManualSignInResult.ResultKind.AlreadySignedInAllOrgs
        : Manager.LoginState.Kind == LoginStateKind.Active;

    /// Settings has its own words for a paste, and they are the same.
    public bool AskedToTryAgain => PasteResult is { } paste
        ? paste.Kind == ManualSignInResult.ResultKind.ConnectionError
        : Manager.LoginState == LoginState.ErrorWith("Connection error. Please try again.");

    /// <summary>
    /// Signs in as the holder of <paramref name="sessionKey"/>, through the "window" or by "paste". When
    /// asked which organization to use, chooses <paramref name="choice"/>.
    /// </summary>
    public async Task SignInAsync(string route, string sessionKey, string? choice = null)
    {
        var chosen = choice is null ? null : new Organization { Uuid = choice };
        PasteResult = null;
        if (route == "window")
        {
            Picker.Choice = chosen;
            await SignInThroughTheWindowAsync(sessionKey);
            MarkedOrganizations = Picker.MarkedOrgIds;
            return;
        }

        PasteResult = await Paste.SignInAsync($"sessionKey={sessionKey}; cf_clearance=cl-{sessionKey}");
        MarkedOrganizations = PasteResult.StoredOrgIds;
        if (chosen is not null && PasteResult.Kind == ManualSignInResult.ResultKind.NeedsOrgChoice)
        {
            PasteResult = Paste.CompleteWithChosenOrg(chosen);
        }
    }

    /// Opens the sign-in window and finishes signing in as the holder of <paramref name="sessionKey"/>.
    public async Task SignInThroughTheWindowAsync(string sessionKey)
    {
        Manager.PresentLogin();
        Window.RaiseNavigationCompleted(Array.Empty<CapturedCookie>());
        Window.Profile.Clear();
        Window.Profile.Add(AuthManagerTests.Cookie("sessionKey", sessionKey));
        Window.Profile.Add(AuthManagerTests.Cookie("cf_clearance", "cl-" + sessionKey));
        Window.CheckCookies();
        await (Manager.LastDiscoveryTask ?? throw new InvalidOperationException("The window did not take the session."));
    }

    /// <summary>
    /// Switches to, or removes down to, the account of organization "org-c" while the organizations
    /// request is "connecting" or being "answered", the way a user can from the panel or Settings while a
    /// sign-in is checked.
    /// </summary>
    public void ChangeAccountsWhileChecking(string change, string moment)
    {
        void Change(string path)
        {
            Server.WhileConnecting = Server.WhileAnswering = null;
            if (change == "remove")
            {
                Store.RemoveAccount(Store.ActiveAccountId!.Value);
            }
            else
            {
                Store.SwitchTo(Store.Accounts.Single(a => a.OrganizationId == "org-c").Id);
            }
        }

        if (moment == "connecting")
        {
            Server.WhileConnecting = Change;
        }
        else
        {
            Server.WhileAnswering = Change;
        }
    }

    /// What is stored once Bob signed in to his own organization beside Alice and Cat, and Alice's account
    /// was removed or only switched away from meanwhile.
    public static IEnumerable<string> EntriesAfterBobSignedIn(string change) => new[]
    {
        "org-a: alice@example.com with sk-ALICE",
        "org-b: bob@example.com with sk-BOB",
        "org-c: cat@example.com with sk-CAT",
    }.Skip(change == "remove" ? 1 : 0);

    /// Who is stored where, and with whose session.
    public string[] StoredEntries() => Store.Accounts
        .Select(a => $"{a.OrganizationId}: {a.Email} with {a.SessionKey}")
        .Order(StringComparer.Ordinal)
        .ToArray();

    public static Account Stored(string email, string sessionKey, string organization, string? userAgent = null) => new()
    {
        Email = email,
        SessionKey = sessionKey,
        OrganizationId = organization,
        AllCookieHeader = $"sessionKey={sessionKey}; cf_clearance=cl-{sessionKey}",
        UserAgent = userAgent,
    };

    /// <summary>
    /// Stores entries beside each other in one organization, whatever their labels. A save joins an
    /// entry nobody is named on, so each gets a name of its own first.
    /// </summary>
    public static void StoreTogether(
        AccountStore store, string organization, params (string Label, string SessionKey)[] entries)
    {
        var ids = entries
            .Select(e => store.UpsertAccount(Stored(e.SessionKey + "@example.com", e.SessionKey, organization)).EntryId)
            .ToList();
        foreach (var (id, entry) in ids.Zip(entries))
        {
            store.UpdateEmail(id, entry.Label);
        }
    }

    /// The session a jar would send to claude.ai.
    public static string? SessionKeyIn(CookieContainer jar) =>
        jar.GetCookies(new Uri("https://claude.ai"))["sessionKey"]?.Value;
}
