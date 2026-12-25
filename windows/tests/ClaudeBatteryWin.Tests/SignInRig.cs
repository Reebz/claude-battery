using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using ClaudeBatteryWin.Models;
using ClaudeBatteryWin.Services;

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

    /// Runs for each request, once it has left with its cookies and before its answer comes back.
    /// This is where a test puts what the user does in the meantime.
    public Action<string>? WhileAnswering { get; set; }

    /// <summary>
    /// Answers a request in place of the usual reply, given its path and the session it carried. Null
    /// leaves the usual reply.
    /// </summary>
    public Func<string, string?, HttpResponseMessage?>? AnswersInstead { get; set; }

    /// <summary>What claude.ai, or the way to it, can answer besides the usual reply.</summary>
    public static HttpResponseMessage Answer(string name) => name switch
    {
        "200 without an address" => Json(HttpStatusCode.OK, "{}"),
        "200 in another shape" => Json(HttpStatusCode.OK, "{\"email_address\":42}"),
        "200 web page" => Page(HttpStatusCode.OK),
        "401" => Json(HttpStatusCode.Unauthorized, "{}"),
        "403" => Json(HttpStatusCode.Forbidden, "{}"),
        "404" => Json(HttpStatusCode.NotFound, "{}"),
        "429" => Json(HttpStatusCode.TooManyRequests, "{}"),
        "500" => Json(HttpStatusCode.InternalServerError, "{}"),
        "region block" => Json(
            HttpStatusCode.Forbidden, "{\"error\":{\"details\":{\"error_code\":\"region_unavailable\"}}}"),
        "Cloudflare check" => Page(HttpStatusCode.Forbidden),
        "timeout" => throw new TaskCanceledException(),
        "no connection" => throw new HttpRequestException(),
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

        return Json(HttpStatusCode.OK, path == "/api/account"
            ? JsonSerializer.Serialize(new { email_address = person.Email })
            : JsonSerializer.Serialize(person.Organizations.Select(o => new { uuid = o, name = o })));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Page(HttpStatusCode status) =>
        new(status) { Content = new StringContent("<html></html>", Encoding.UTF8, "text/html") };

    private sealed class Handler(FakeClaudeServer server, CookieContainer jar) : HttpMessageHandler
    {
        private bool _disposed;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var sessionKey = SignInRig.SessionKeyIn(jar);
            // A real browser's name is stored as several values, one for each of its products.
            server.Requests.Add((path, sessionKey, string.Join(" ", request.Headers.GetValues("User-Agent"))));
            server.WhileAnswering?.Invoke(path);
            // Replacing a transport cuts off whatever is still running on it.
            if (_disposed)
            {
                throw new TaskCanceledException();
            }

            var answer = server.AnswersInstead?.Invoke(path, sessionKey) ?? server.UsualAnswer(path, sessionKey);
            // What an answer sets or clears is in the jar for the next request, as on a real connection.
            if (answer.Headers.TryGetValues("Set-Cookie", out var cookies))
            {
                foreach (var cookie in cookies)
                {
                    jar.SetCookies(request.RequestUri, cookie);
                }
            }
            return Task.FromResult(answer);
        }

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// The sign-in window, the manual paste and the store wired together the way the app wires them, on
/// one shared cookie jar and one shared transport. After an account change the app posts its handler
/// to the dispatcher; here it runs at once.
/// </summary>
internal sealed class SignInRig
{
    public const string WindowUserAgent = "UA/Window";

    private string _transportUserAgent;

    public FakeClaudeServer Server { get; } = new();
    public AccountStore Store { get; }
    public FakeLoginWebView Window { get; } = new();
    public FakeOrgPicker Picker { get; } = new();
    public AuthManager Manager { get; }
    public ManualSignIn Paste { get; }

    /// The session and User-Agent polling would go out with, each time it was resumed.
    public List<(string? SessionKey, string UserAgent)> Resumes { get; } = new();

    public SignInRig(AccountStore store, CookieContainer jar)
    {
        Store = store;
        _transportUserAgent = App.ResolveSeedUserAgent(store.ActiveAccount);
        var api = new SwappableClaudeApi(Server.Connect(jar, _transportUserAgent));

        void UseUserAgent(string userAgent)
        {
            if (App.ShouldRebuildTransport(_transportUserAgent, userAgent))
            {
                api.Swap(Server.Connect(jar, userAgent));
                _transportUserAgent = userAgent;
            }
        }

        void Resumed() => Resumes.Add((SessionKeyIn(jar), _transportUserAgent));

        store.ActiveAccountChanged += () => UseUserAgent(App.ResolveSeedUserAgent(store.ActiveAccount));
        Manager = new AuthManager(api, store, new FakeLoginWebViewFactory(Window), Picker)
        {
            OnTransportUserAgent = ua => UseUserAgent(ua ?? App.ResolveSeedUserAgent(store.ActiveAccount)),
            OnResumePolling = Resumed,
        };
        Manager.OnAuthSuccess = () => UseUserAgent(Manager.CapturedUserAgent ?? _transportUserAgent);
        Paste = new ManualSignIn(api, store) { OnResumePolling = Resumed };
    }

    /// Opens the sign-in window and finishes signing in as the holder of <paramref name="sessionKey"/>.
    public async Task SignInThroughTheWindowAsync(string sessionKey)
    {
        Manager.PresentLogin();
        Window.RaiseNavigationCompleted(Array.Empty<CapturedCookie>(), WindowUserAgent);
        Window.RaiseCookiesObserved(new[]
        {
            AuthManagerTests.Cookie("sessionKey", sessionKey),
            AuthManagerTests.Cookie("cf_clearance", "cl-" + sessionKey),
        });
        await Manager.LastDiscoveryTask!;
    }

    /// <summary>
    /// Switches to, or removes down to, the account of organization "org-c" once the organizations
    /// request is out, the way a user can from the panel or Settings while a sign-in is checked.
    /// </summary>
    public void ChangeAccountsWhileChecking(string change) => Server.WhileAnswering = _ =>
    {
        Server.WhileAnswering = null;
        if (change == "remove")
        {
            Store.RemoveAccount(Store.ActiveAccountId!.Value);
        }
        else
        {
            Store.SwitchTo(Store.Accounts.Single(a => a.OrganizationId == "org-c").Id);
        }
    };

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

    /// The session a jar would send to claude.ai.
    public static string? SessionKeyIn(CookieContainer jar) =>
        jar.GetCookies(new Uri("https://claude.ai"))["sessionKey"]?.Value;
}
