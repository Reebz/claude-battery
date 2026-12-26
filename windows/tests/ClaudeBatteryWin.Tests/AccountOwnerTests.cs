using System.Net;
using System.Net.Http;
using ClaudeBatteryWin.Models;
using ClaudeBatteryWin.Services;
using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// Whose entry is it (issue #64)? First the rule that matches a person to a stored entry, then the
/// question to claude.ai that finds out who a session belongs to. An answer that is misread here lets
/// one person's sign-in overwrite another person's entry.
/// </summary>
public sealed class AccountOwnerTests
{
    private static Account Entry(string label, string organization = "org-1") =>
        new() { Email = label, SessionKey = "sk", OrganizationId = organization };

    // --- Which stored entry a person has in an organization --------------------------------------

    [Theory]
    [InlineData("bob@example.com")]
    [InlineData(" BOB@Example.com ")]
    public void APersonsOwnEntry_IsFoundWhateverTheCase_AndBeforeAnUnnamedOne(string label)
    {
        var bobs = Entry(label);
        var entries = new[] { Entry("Account 1"), Entry("alice@example.com"), Entry("bob@example.com", "org-2"), bobs };

        Assert.Same(bobs, AccountOwner.FindEntry(entries, "org-1", "bob@example.com", out var cannotChoose));
        Assert.False(cannotChoose);
    }

    [Fact]
    public void AnUnnamedEntry_GoesToAPersonWithoutOneOfTheirOwn()
    {
        var unnamed = Entry("Account 1");

        Assert.Same(unnamed, AccountOwner.FindEntry(
            new[] { Entry("alice@example.com"), unnamed }, "org-1", "bob@example.com", out var cannotChoose));
        Assert.False(cannotChoose);
    }

    [Fact]
    public void SomebodyElsesEntry_IsNeverThisPersons()
    {
        Assert.Null(AccountOwner.FindEntry(
            new[] { Entry("alice@example.com"), Entry("Account 1", "org-2") }, "org-1", "bob@example.com", out var cannotChoose));
        Assert.False(cannotChoose);
    }

    [Fact]
    public void WhenNobodyIsNamed_OnlyALoneEntryCanBeMeant()
    {
        var alices = Entry("alice@example.com");
        var entries = new[] { alices, Entry("alice@example.com", "org-2"), Entry("Account 2", "org-2") };

        Assert.Same(alices, AccountOwner.FindEntry(entries, "org-1", person: null, out var cannotChoose));
        Assert.False(cannotChoose);

        Assert.Null(AccountOwner.FindEntry(entries, "org-2", person: null, out cannotChoose));
        Assert.True(cannotChoose);

        Assert.Null(AccountOwner.FindEntry(entries, "org-3", person: null, out cannotChoose));
        Assert.False(cannotChoose); // not stored at all, so a new entry harms nobody
    }

    // --- Who a session belongs to ----------------------------------------------------------------

    private readonly FakeClaudeServer _server = new();
    private readonly CookieContainer _sharedJar = new();

    /// Through the wrapper the app holds, so a call it forwards wrongly shows up here too.
    private IClaudeApi Api() => new SwappableClaudeApi(_server.Connect(_sharedJar, "UA/Shared"));

    private Task<SessionOwner> AskWhoIsSigningIn() =>
        Api().GetSessionOwnerAsync("sk-ALICE", "sessionKey=sk-ALICE; cf_clearance=cl", "UA/Alice", default);

    private Task<SessionOwner> AskAboutTheStoredSession(
        bool accountEndpointRefusesEveryone = false, CancellationToken token = default) =>
        Api().GetStoredSessionOwnerAsync(
            "sk-ALICE", "sessionKey=sk-ALICE; cf_clearance=cl", "UA/Alice", accountEndpointRefusesEveryone, token);

    /// Null leaves the usual reply: the person's name, or their organizations.
    private void AnswerWith(string? account, string? organizations) => _server.AnswersInstead = (path, _) =>
        (path == "/api/account" ? account : organizations) is { } name ? FakeClaudeServer.Answer(name) : null;

    [Fact]
    public async Task ASessionThatAnswers_NamesItsPerson()
    {
        _server.Knows("sk-ALICE", " alice@example.com ", "org-1");
        var alice = new SessionOwner(SessionOwnerKind.Named, "alice@example.com");

        Assert.Equal(alice, await AskWhoIsSigningIn());
        Assert.Equal(alice, await AskAboutTheStoredSession());

        // One request each: a name leaves nothing to find out.
        Assert.Equal(new[] { "/api/account", "/api/account" }, _server.Requests.Select(r => r.Path));
    }

    [Theory]
    [InlineData("200 without an address")]
    [InlineData("200 in another shape")]
    [InlineData("200 with one of the app's own labels")] // it stands for "nobody named" everywhere else
    [InlineData("200 web page")]
    [InlineData("404")]
    [InlineData("404 not_found_error")]
    public async Task AnAnswerWithNoAddressInIt_NamesNobody(string answer)
    {
        AnswerWith(account: answer, organizations: null);

        Assert.Equal(new SessionOwner(SessionOwnerKind.Unnamed), await AskWhoIsSigningIn());
    }

    [Theory]
    [InlineData("region block")]
    [InlineData("403 cut off")]
    [InlineData("Cloudflare check")]
    [InlineData("Cloudflare's plain-text page")]
    [InlineData("429")]
    [InlineData("500")]
    [InlineData("timeout")]
    [InlineData("no connection")]
    public async Task ALookupThatNeverReachedTheSession_CannotTell(string answer)
    {
        AnswerWith(account: answer, organizations: null);

        Assert.Equal(new SessionOwner(SessionOwnerKind.CannotTell), await AskWhoIsSigningIn());
    }

    [Theory]
    [InlineData("401")]
    [InlineData("401 with Cloudflare's header")]
    [InlineData("403")]
    public async Task ARefusedSession_IsRefusedWithoutAskingFurther(string answer)
    {
        AnswerWith(account: answer, organizations: null);
        var refused = new SessionOwner(SessionOwnerKind.Refused);

        Assert.Equal(refused, await AskWhoIsSigningIn());
        Assert.Equal(refused, await AskAboutTheStoredSession());
        Assert.Equal(new[] { "/api/account", "/api/account" }, _server.Requests.Select(r => r.Path));
    }

    [Theory]
    [InlineData("404", "401")]
    [InlineData("200 without an address", "403")]
    [InlineData("500", "403")]
    [InlineData("Cloudflare check", "401")]
    [InlineData("timeout", "403")]
    public async Task AStoredSessionNobodyIsNamedFor_HasEndedWhenItCannotListItsOrganizations(
        string account, string organizations)
    {
        AnswerWith(account, organizations);

        Assert.Equal(new SessionOwner(SessionOwnerKind.Refused), await AskAboutTheStoredSession());

        // Both questions are about this one session and leave as its own browser.
        Assert.Equal(
            new (string, string?, string)[]
            {
                ("/api/account", "sk-ALICE", "UA/Alice"),
                ("/api/organizations", "sk-ALICE", "UA/Alice"),
            },
            _server.Requests.ToArray());
    }

    [Theory]
    [InlineData("404", null)]
    [InlineData("404", "timeout")]
    [InlineData("200 without an address", "Cloudflare check")]
    public async Task AStoredSessionNobodyIsNamedFor_HasNotEndedWithoutARefusal(string account, string? organizations)
    {
        _server.Knows("sk-ALICE", "alice@example.com", "org-1");
        AnswerWith(account, organizations);

        Assert.Equal(new SessionOwner(SessionOwnerKind.Unnamed), await AskAboutTheStoredSession());
    }

    [Theory]
    [InlineData("500", null)]
    [InlineData("500", "500")]
    [InlineData("timeout", "timeout")]
    [InlineData("Cloudflare check", "Cloudflare check")]
    [InlineData("Cloudflare's plain-text page", "Cloudflare's plain-text page")]
    [InlineData("region block", "region block")]
    public async Task AStoredSessionThatWasNotReached_IsAskedAboutAgainLater(string account, string? organizations)
    {
        _server.Knows("sk-ALICE", "alice@example.com", "org-1");
        AnswerWith(account, organizations);

        Assert.Equal(new SessionOwner(SessionOwnerKind.CannotTell), await AskAboutTheStoredSession());
    }

    [Theory]
    [InlineData(null)] // it still lists its organizations
    [InlineData("404")]
    [InlineData("500")]
    [InlineData("timeout")]
    [InlineData("Cloudflare check")]
    public async Task WhenTheAccountEndpointRefusesEveryone_ItsRefusalEndsNobodysSession(string? organizations)
    {
        _server.Knows("sk-ALICE", "alice@example.com", "org-1");
        AnswerWith(account: "403", organizations);

        Assert.Equal(
            new SessionOwner(SessionOwnerKind.CannotTell),
            await AskAboutTheStoredSession(accountEndpointRefusesEveryone: true));
    }

    [Theory]
    [InlineData("401")]
    [InlineData("403")]
    public async Task WhenTheAccountEndpointRefusesEveryone_ASessionRefusedItsOrganizationsHasEnded(string organizations)
    {
        AnswerWith(account: "403", organizations);

        Assert.Equal(
            new SessionOwner(SessionOwnerKind.Refused),
            await AskAboutTheStoredSession(accountEndpointRefusesEveryone: true));
    }

    [Fact]
    public async Task ARefusalThatClearsTheSessionCookie_DoesNotMakeAWorkingSessionLookEnded()
    {
        _server.Knows("sk-ALICE", "alice@example.com", "org-1");
        _server.AnswersInstead = (path, _) =>
        {
            if (path != "/api/account")
            {
                return null;
            }

            var refusal = FakeClaudeServer.Answer("403");
            refusal.Headers.Add(
                "Set-Cookie", "sessionKey=gone; Domain=.claude.ai; Path=/; Expires=Thu, 01 Jan 1970 00:00:00 GMT");
            return refusal;
        };

        Assert.NotEqual(
            SessionOwnerKind.Refused, (await AskAboutTheStoredSession(accountEndpointRefusesEveryone: true)).Kind);
        Assert.Equal(("/api/organizations", "sk-ALICE", "UA/Alice"), _server.Requests[^1]);
    }

    [Theory]
    [InlineData("/api/account")]
    [InlineData("/api/organizations")]
    public async Task ACheckTheUserCancels_IsNotAnAnswer(string cancelledDuring)
    {
        using var cancel = new CancellationTokenSource();
        _server.AnswersInstead = (path, _) =>
        {
            if (path != cancelledDuring)
            {
                return FakeClaudeServer.Answer("404");
            }
            cancel.Cancel();
            throw new TaskCanceledException();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AskAboutTheStoredSession(token: cancel.Token));
    }
}
