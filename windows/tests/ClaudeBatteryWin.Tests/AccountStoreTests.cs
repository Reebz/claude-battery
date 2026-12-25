using System.IO;
using System.Net;
using ClaudeBatteryWin.Models;
using ClaudeBatteryWin.Services;
using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// U5 account-store tests: the account cap, org-uniqueness vs in-place re-auth update, switch
/// concurrency (the load-bearing correctness model - a late prior-generation response can never
/// flag the new account), corrupt-blob drop-and-reauth, and the last-account-removed cookie clear.
///
/// Each test gets an isolated temp metadata path and secret directory plus a fresh
/// <see cref="CookieContainer"/>, so DPAPI blobs and JSON never collide across tests. DPAPI is a
/// real Windows API; the suite runs on the CI Windows host.
/// </summary>
public sealed class AccountStoreTests : IDisposable
{
    private static readonly Uri ClaudeUri = new("https://claude.ai");

    private readonly string _root;
    private readonly string _secretsDir;
    private readonly string _metadataPath;

    public AccountStoreTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "cbw-accountstore-tests", Guid.NewGuid().ToString("N"));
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
            // Best-effort temp cleanup.
        }
    }

    private AccountStore NewStore(CookieContainer jar) =>
        new(jar, new SecretStore(_secretsDir), _metadataPath);

    private static Account NewAccount(string org, string? sessionKey = null, string? cookieHeader = null) =>
        new()
        {
            Email = $"user-{org}@example.com",
            SessionKey = sessionKey ?? $"sk-{org}",
            OrganizationId = org,
            AllCookieHeader = cookieHeader,
        };

    private static int CountClaudeCookies(CookieContainer jar) => jar.GetCookies(ClaudeUri).Count;

    // ---- the account cap ----

    [Fact]
    public void EleventhAccount_IsRejected_AndTheLimitIsTen()
    {
        // The literal ten is asserted, not derived: the Settings message names this number (R23).
        Assert.Equal(10, AccountStore.MaxAccounts);

        var store = NewStore(new CookieContainer());

        for (var i = 1; i <= 10; i++)
        {
            Assert.Equal(UpsertOutcome.Added, store.UpsertAccount(NewAccount($"org-{i}")).Outcome);
        }

        Assert.False(store.CanAddAccount);
        Assert.Equal(UpsertOutcome.LimitReached, store.UpsertAccount(NewAccount("org-11")).Outcome);
        Assert.Equal(10, store.Accounts.Count);
        Assert.DoesNotContain(store.Accounts, a => a.OrganizationId == "org-11");
    }

    // ---- duplicate org updates in place (the corrected Mac lockout) ----

    [Fact]
    public void DuplicateOrg_UpdatesExistingAccount_DoesNotCreateSecond()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-old"));
        var originalId = store.Accounts[0].Id;

        // Re-auth to the same org with a fresh session.
        var reauth = NewAccount("org-A", sessionKey: "sk-new", cookieHeader: "sessionKey=sk-new; __cf_bm=abc");
        Assert.Equal(new UpsertResult(UpsertOutcome.Updated, originalId), store.UpsertAccount(reauth));

        Assert.Single(store.Accounts);
        Assert.Equal(originalId, store.Accounts[0].Id); // id preserved, not a new account
        Assert.Equal("sk-new", store.Accounts[0].SessionKey);
        Assert.Equal("sessionKey=sk-new; __cf_bm=abc", store.Accounts[0].AllCookieHeader);
    }

    [Fact]
    public void DuplicateOrg_UpdateInPlace_DoesNotConsumeASlot()
    {
        // Covers AE15 / R58: repairing an account never counts against the limit, because the
        // existing-organization branch is taken before the cap is ever consulted.
        var store = NewStore(new CookieContainer());
        for (var i = 1; i <= 10; i++)
        {
            Assert.Equal(UpsertOutcome.Added, store.UpsertAccount(NewAccount($"org-{i}")).Outcome);
        }

        Assert.False(store.CanAddAccount);
        // Re-auth to an existing org while full must still succeed (no slot consumed).
        Assert.Equal(UpsertOutcome.Updated, store.UpsertAccount(NewAccount("org-3", sessionKey: "sk-refreshed")).Outcome);
        Assert.Equal(10, store.Accounts.Count);
        Assert.Equal("sk-refreshed", store.Accounts.First(a => a.OrganizationId == "org-3").SessionKey);
    }

    // ---- two people in one organization each have their own entry (issue #64) ----

    private static Account EntryOf(string person, string org, string sessionKey) => new()
    {
        Email = person,
        SessionKey = sessionKey,
        OrganizationId = org,
        AllCookieHeader = $"sessionKey={sessionKey}; cf_clearance=cl-{sessionKey}",
    };

    private static string[] Entries(AccountStore store) => store.Accounts
        .Select(a => $"{a.OrganizationId}: {a.Email} with {a.SessionKey}")
        .ToArray();

    [Fact]
    public void ASecondPersonInAStoredOrganization_GetsTheirOwnEntry_AndEachIsUpdatedAlone()
    {
        var store = NewStore(new CookieContainer());
        var alice = store.UpsertAccount(EntryOf("alice@example.com", "org-A", "sk-ALICE"));

        var bob = store.UpsertAccount(EntryOf("bob@example.com", "org-A", "sk-BOB"));

        Assert.Equal(UpsertOutcome.Added, bob.Outcome);
        Assert.Equal("sk-ALICE", store.Accounts.Single(a => a.Id == alice.EntryId).SessionKey);
        Assert.Equal("sk-BOB", store.Accounts.Single(a => a.Id == bob.EntryId).SessionKey);

        // Each signs in again, and only their own entry changes. An address has no case.
        Assert.Equal(
            new UpsertResult(UpsertOutcome.Updated, bob.EntryId),
            store.UpsertAccount(EntryOf("Bob@Example.com", "org-A", "sk-BOB-2")));
        Assert.Equal(
            new UpsertResult(UpsertOutcome.Updated, alice.EntryId),
            store.UpsertAccount(EntryOf("alice@example.com", "org-A", "sk-ALICE-2")));

        var expected = new[] { "org-A: alice@example.com with sk-ALICE-2", "org-A: bob@example.com with sk-BOB-2" };
        Assert.Equal(expected, Entries(store));
        Assert.Equal(expected, Entries(NewStore(new CookieContainer()))); // and after a restart
    }

    [Fact]
    public void WhenNobodyIsNamed_AndTwoPeopleAreStored_NothingIsWritten()
    {
        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(EntryOf("alice@example.com", "org-A", "sk-ALICE"));
        store.UpsertAccount(EntryOf("bob@example.com", "org-A", "sk-BOB"));
        var generation = store.CurrentGeneration;
        var file = File.ReadAllText(_metadataPath);

        var result = store.UpsertAccount(EntryOf("Account 3", "org-A", "sk-WHO"));

        Assert.Equal(new UpsertResult(UpsertOutcome.CannotChoose), result);
        Assert.Equal(
            new[] { "org-A: alice@example.com with sk-ALICE", "org-A: bob@example.com with sk-BOB" }, Entries(store));
        Assert.Equal(generation, store.CurrentGeneration);
        Assert.Equal("sk-ALICE", jar.GetCookies(ClaudeUri)["sessionKey"]!.Value);
        Assert.Equal(file, File.ReadAllText(_metadataPath));
        Assert.Equal(2, Directory.GetFiles(_secretsDir).Length);
    }

    [Fact]
    public void ASecondPersonTakesASlot_SoAtTheLimitNothingIsWritten()
    {
        var store = NewStore(new CookieContainer());
        for (var i = 1; i <= 10; i++)
        {
            store.UpsertAccount(EntryOf("alice@example.com", $"org-{i}", "sk-ALICE"));
        }

        var result = store.UpsertAccount(EntryOf("bob@example.com", "org-3", "sk-BOB"));

        Assert.Equal(new UpsertResult(UpsertOutcome.LimitReached), result);
        Assert.Equal(10, store.Accounts.Count);
        Assert.All(store.Accounts, a => Assert.Equal("sk-ALICE", a.SessionKey));
        Assert.Equal(10, Directory.GetFiles(_secretsDir).Length);
    }

    // ---- claude.ai has said whose session an entry holds ----

    [Fact]
    public void NameSessionOwner_WritesTheAddressOnEveryEntryThatHoldsTheSession()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(EntryOf("Account 1", "org-A", "sk-1"));
        store.UpsertAccount(EntryOf("wrong@example.com", "org-B", "sk-1"));
        store.UpsertAccount(EntryOf("Account 3", "org-C", "sk-2"));

        Assert.True(store.NameSessionOwner("sk-1", "alice@example.com", mayReplace: _ => true));

        var expected = new[]
        {
            "org-A: alice@example.com with sk-1", "org-B: alice@example.com with sk-1", "org-C: Account 3 with sk-2",
        };
        Assert.Equal(expected, Entries(store));
        Assert.Equal(expected, Entries(NewStore(new CookieContainer()))); // and after a restart
        Assert.False(store.NameSessionOwner("sk-1", "Alice@Example.com", mayReplace: _ => true)); // it says so already
    }

    [Theory]
    [InlineData("Account 1", "Work")]
    [InlineData("wrong@example.com", null)]
    public void NameSessionOwner_TakesANicknameAwayWithAnotherPersonsAddress(string label, string? expected)
    {
        // The user gave it to the person the entry named, and lists show it instead of the address.
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(EntryOf(label, "org-A", "sk-1") with { Nickname = "Work" });

        store.NameSessionOwner("sk-1", "alice@example.com", mayReplace: _ => true);

        Assert.Equal(("alice@example.com", expected), (store.Accounts[0].Email, store.Accounts[0].Nickname));
        Assert.Equal(expected, NewStore(new CookieContainer()).Accounts[0].Nickname); // and after a restart
    }

    [Theory]
    [InlineData(true, "Account 3", "Work")]
    [InlineData(false, "Account 3", "Work")]
    [InlineData(true, "wrong@example.com", null)]
    public void NameSessionOwner_WhenThePersonHasAnEntryThereAlready_LeavesThatOneWithTheCheckedSession(
        bool duplicateIsActive, string label, string? nickname)
    {
        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(EntryOf("cat@example.com", "org-A", "sk-CAT"));
        var own = store.UpsertAccount(EntryOf("alice@example.com", "org-A", "sk-UNCHECKED") with { UserAgent = "UA/Old" }).EntryId;
        var duplicate = store.UpsertAccount(
            EntryOf("wrong@example.com", "org-A", "sk-CHECKED") with { UserAgent = "UA/New", Nickname = "Work" }).EntryId;
        store.UpdateEmail(duplicate, label);
        store.SwitchTo(duplicateIsActive ? duplicate : own);
        var changes = 0;
        store.ActiveAccountChanged += () => changes++;

        store.NameSessionOwner("sk-CHECKED", "alice@example.com", mayReplace: stored => stored == "sk-UNCHECKED");

        var expected = new[] { "org-A: cat@example.com with sk-CAT", "org-A: alice@example.com with sk-CHECKED" };
        Assert.Equal(expected, Entries(store));
        var entry = store.Accounts[1];
        Assert.Equal((own, nickname, "UA/New"), (entry.Id, entry.Nickname, entry.UserAgent));

        // The user stays on that account, and polling goes on with the session just checked.
        Assert.Equal(own, store.ActiveAccountId);
        Assert.Equal(1, changes);
        Assert.Equal("cl-sk-CHECKED", jar.GetCookies(ClaudeUri)["cf_clearance"]!.Value);

        Assert.False(File.Exists(new SecretStore(_secretsDir).BlobPath(duplicate)));
        Assert.Equal(expected, Entries(NewStore(new CookieContainer()))); // and after a restart
    }

    // ---- a bare-key paste keeps the stored cookie header (R18) ----

    [Theory]
    [InlineData("sessionKey=old; __cf_bm=cf; anthropic-csrf-token=csrf", "new",
                "sessionKey=new; __cf_bm=cf; anthropic-csrf-token=csrf")]
    [InlineData("__cf_bm=cf", "new", "__cf_bm=cf; sessionKey=new")]
    [InlineData("__cf_bm=cf;sessionKey=old", "new", "__cf_bm=cf; sessionKey=new")]
    [InlineData("sessionKeyBackup=keepme; sessionKey=old", "new", "sessionKeyBackup=keepme; sessionKey=new")]
    [InlineData("sessionKey=old==; __cf_bm=a=b", "new==", "sessionKey=new==; __cf_bm=a=b")]
    [InlineData("sessionKeyV3=old; sessionKey=old; sessionKeyV2=old; sessionKeyV3LC=1; cf_clearance=cl", "new",
                "sessionKey=new; sessionKeyV3LC=1; cf_clearance=cl")]
    public void HeaderReplacingSessionKey_SwapsTheKeyAndKeepsEverythingElse(string header, string key, string expected) =>
        Assert.Equal(expected, AccountStore.HeaderReplacingSessionKey(header, key));

    [Fact]
    public void BareKeyPaste_KeepsTheStoredHeaderSoTheAccountSurvivesARestart()
    {
        // Covers AE6: the header carries the Cloudflare cookie the poll needs; replacing it with a
        // lone key is what used to kill the account on the next launch.
        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-old", cookieHeader: "sessionKey=sk-old; __cf_bm=cf-1"));

        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-fresh", cookieHeader: null));

        var account = Assert.Single(store.Accounts);
        Assert.Equal("sk-fresh", account.SessionKey);
        Assert.Equal("sessionKey=sk-fresh; __cf_bm=cf-1", account.AllCookieHeader);

        // And the live jar carries both, so the very next poll is not a 403.
        Assert.Equal("sk-fresh", jar.GetCookies(ClaudeUri)["sessionKey"]!.Value);
        Assert.Equal("cf-1", jar.GetCookies(ClaudeUri)["__cf_bm"]!.Value);
    }

    [Fact]
    public void BareKeyPaste_WithNoStoredHeader_LeavesTheHeaderAlone()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-old", cookieHeader: null));

        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-fresh", cookieHeader: null));

        Assert.Null(Assert.Single(store.Accounts).AllCookieHeader);
    }

    [Fact]
    public void FullHeaderPaste_ReplacesTheStoredHeaderOutright()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-old", cookieHeader: "sessionKey=sk-old; __cf_bm=cf-1"));

        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-new", cookieHeader: "sessionKey=sk-new; __cf_bm=cf-2"));

        Assert.Equal("sessionKey=sk-new; __cf_bm=cf-2", Assert.Single(store.Accounts).AllCookieHeader);
    }

    [Fact]
    public void ReauthActiveAccount_BumpsGeneration_AndNotifies()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-old"));
        var notified = 0;
        store.ActiveAccountChanged += () => notified++;
        var genBefore = store.CurrentGeneration;

        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-new"));

        Assert.True(store.CurrentGeneration > genBefore);
        Assert.Equal(1, notified);
    }

    // ---- secret round-trip via the store ----

    [Fact]
    public void Reload_RehydratesSecretsFromDpapi()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-secret", cookieHeader: "sessionKey=sk-secret; __cf_bm=v"));

        // A new store instance over the same paths must recover the encrypted secrets.
        var reloaded = NewStore(new CookieContainer());

        Assert.Single(reloaded.Accounts);
        Assert.Equal("sk-secret", reloaded.Accounts[0].SessionKey);
        Assert.Equal("sessionKey=sk-secret; __cf_bm=v", reloaded.Accounts[0].AllCookieHeader);
        Assert.Empty(reloaded.DroppedAccountIds);
    }

    [Fact]
    public void Metadata_NeverPersistsSecretInPlaintext()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-PLAINTEXT-MARKER", cookieHeader: "sessionKey=sk-PLAINTEXT-MARKER"));

        var rawMetadata = File.ReadAllText(_metadataPath);

        // The metadata JSON holds only non-secret fields; the secret lives in the DPAPI blob.
        Assert.DoesNotContain("sk-PLAINTEXT-MARKER", rawMetadata);
        Assert.Contains("org-A", rawMetadata); // org id is non-secret metadata
    }

    // ---- U1: the captured session UA persists as non-secret metadata (R1) ----

    [Fact]
    public void Reload_RehydratesUserAgent_AsPlaintextMetadata_NotInDpapiBlob()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(new Account
        {
            Email = "u@x.com",
            SessionKey = "sk-A",
            OrganizationId = "org-A",
            AllCookieHeader = "sessionKey=sk-A",
            UserAgent = "UA/Reload-Test",
        });

        // The UA is non-secret, so it lives in plaintext accounts.json - never the DPAPI blob.
        var rawMetadata = File.ReadAllText(_metadataPath);
        Assert.Contains("UA/Reload-Test", rawMetadata);

        var blobBytes = File.ReadAllBytes(new SecretStore(_secretsDir).BlobPath(store.Accounts[0].Id));
        Assert.DoesNotContain("UA/Reload-Test", System.Text.Encoding.Latin1.GetString(blobBytes));

        // A second store over the same paths exposes the persisted UA on the active account.
        var reloaded = NewStore(new CookieContainer());
        Assert.Equal("UA/Reload-Test", reloaded.ActiveAccount!.UserAgent);
    }

    [Fact]
    public void Reload_AccountWithNoUserAgent_LoadsAsNull_NoError()
    {
        // A legacy accounts.json (pre-U1, no userAgent key) loads as UserAgent == null without error;
        // persisting an account whose UA is null produces the same on-disk shape.
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A")); // NewAccount sets no UserAgent
        Assert.Null(store.Accounts[0].UserAgent);

        var reloaded = NewStore(new CookieContainer());
        Assert.Single(reloaded.Accounts);
        Assert.Null(reloaded.Accounts[0].UserAgent);
    }

    [Fact]
    public void DuplicateOrg_Reauth_RefreshesUserAgentInPlace()
    {
        // A re-auth to an org we already track must refresh the captured UA in place; leaving the
        // stale UA is the wrong-UA-then-403 failure mode U1/U2 fix.
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(new Account
        {
            Email = "a@x.com", SessionKey = "old", OrganizationId = "org-A", UserAgent = "UA/Old",
        });
        var originalId = store.Accounts[0].Id;

        store.UpsertAccount(new Account
        {
            Email = "a@x.com", SessionKey = "new", OrganizationId = "org-A", UserAgent = "UA/New",
        });

        Assert.Single(store.Accounts);
        Assert.Equal(originalId, store.Accounts[0].Id); // updated in place, not a new account
        Assert.Equal("UA/New", store.Accounts[0].UserAgent);
    }

    [Fact]
    public void DuplicateOrg_Reauth_WithNullUserAgent_PreservesExistingUserAgent()
    {
        // The other half of the coalesce guard (`account.UserAgent ?? existing.UserAgent`): a
        // re-auth that brings NO UA, as a paste does, must never clobber a known-good persisted UA to
        // null. (Empty string cannot reach here: AuthManager takes an empty UA for none.)
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(new Account
        {
            Email = "a@x.com", SessionKey = "old", OrganizationId = "org-A", UserAgent = "UA/Old",
        });

        store.UpsertAccount(new Account
        {
            Email = "a@x.com", SessionKey = "new", OrganizationId = "org-A", UserAgent = null,
        });

        Assert.Single(store.Accounts);
        Assert.Equal("UA/Old", store.Accounts[0].UserAgent); // preserved, not clobbered to null
    }

    [Fact]
    public void DuplicateOrg_Reauth_RefreshesOrganizationNameInPlace()
    {
        // The in-place re-auth used to drop the organization name, so the account signed in to was
        // the one row whose name never refreshed while its repaired siblings' names did (R20).
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(new Account
        {
            Email = "a@x.com", SessionKey = "old", OrganizationId = "org-A", OrganizationName = "Old Name",
        });

        store.UpsertAccount(new Account
        {
            Email = "a@x.com", SessionKey = "new", OrganizationId = "org-A", OrganizationName = "New Name",
        });

        Assert.Equal("New Name", Assert.Single(store.Accounts).OrganizationName);
        Assert.Equal("New Name", NewStore(new CookieContainer()).Accounts[0].OrganizationName); // persisted
    }

    [Fact]
    public void DuplicateOrg_Reauth_WithNoOrganizationName_KeepsTheStoredOne()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(new Account
        {
            Email = "a@x.com", SessionKey = "old", OrganizationId = "org-A", OrganizationName = "Acme",
        });

        store.UpsertAccount(new Account { Email = "a@x.com", SessionKey = "new", OrganizationId = "org-A" });

        Assert.Equal("Acme", Assert.Single(store.Accounts).OrganizationName);
    }

    [Fact]
    public void UpdateSession_WithUserAgent_StoresIt_AndNullKeepsTheStoredOne()
    {
        // A repair persists the UA its fresh cookies were captured under (cf_clearance is bound to
        // it, and the next launch seeds the poll from the stored UA); a repair that knows no UA
        // (a manual paste) never wipes a known-good one (U1/U2).
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(new Account
        {
            Email = "a@x.com", SessionKey = "old", OrganizationId = "org-A", UserAgent = "UA/Old",
        });
        var id = store.Accounts[0].Id;

        store.UpdateSession(id, "fresh", "sessionKey=fresh; cf_clearance=cf", userAgent: "UA/New");
        Assert.Equal("UA/New", store.Accounts[0].UserAgent);
        Assert.Equal("UA/New", NewStore(new CookieContainer()).Accounts[0].UserAgent); // persisted

        store.UpdateSession(id, "fresher", "sessionKey=fresher; cf_clearance=cf2", userAgent: null);
        Assert.Equal("fresher", store.Accounts[0].SessionKey);
        Assert.Equal("UA/New", store.Accounts[0].UserAgent);
    }

    [Fact]
    public void RepairFromSignIn_WritesSessionUserAgentOrganizationNameAndPlaceholderEmail()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(new Account
        {
            Email = "Account 1", SessionKey = "old", OrganizationId = "org-A", OrganizationName = "Old",
        });
        var account = store.Accounts[0];
        var orgs = new[] { new Organization { Uuid = "org-A", Name = "Renamed" } };

        store.RepairFromSignIn(account, orgs, "fresh", "sessionKey=fresh; cf_clearance=cf", "UA/Captured", "me@x.com");

        var repaired = Assert.Single(store.Accounts);
        Assert.Equal("fresh", repaired.SessionKey);
        Assert.Equal("sessionKey=fresh; cf_clearance=cf", repaired.AllCookieHeader);
        Assert.Equal("UA/Captured", repaired.UserAgent);
        Assert.Equal("Renamed", repaired.OrganizationName);
        Assert.Equal("me@x.com", repaired.Email); // the "Account N" placeholder was replaced
    }

    // ---- corrupt blob drops the account + deletes the file + flags re-auth ----

    [Fact]
    public void CorruptBlob_OnReload_DropsAccount_DeletesFile_FlagsReauth_NoCrash()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-A"));
        store.UpsertAccount(NewAccount("org-B", sessionKey: "sk-B"));
        var corruptId = store.Accounts.First(a => a.OrganizationId == "org-A").Id;

        // Corrupt account A's blob, then reload.
        var secretStore = new SecretStore(_secretsDir);
        File.WriteAllBytes(secretStore.BlobPath(corruptId), new byte[] { 9, 8, 7, 6, 5 });

        var reloaded = NewStore(new CookieContainer());

        // A is dropped and flagged; B survives.
        Assert.Single(reloaded.Accounts);
        Assert.Equal("org-B", reloaded.Accounts[0].OrganizationId);
        Assert.Contains(corruptId, reloaded.DroppedAccountIds);

        // The corrupt blob file is deleted.
        Assert.False(File.Exists(secretStore.BlobPath(corruptId)));
    }

    [Fact]
    public void CorruptBlob_OfActiveAccount_ReassignsActiveToSurvivor()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-A")); // becomes active (first)
        store.UpsertAccount(NewAccount("org-B", sessionKey: "sk-B"));
        var activeId = store.ActiveAccountId!.Value;
        Assert.Equal("org-A", store.Accounts.First(a => a.Id == activeId).OrganizationId);

        var secretStore = new SecretStore(_secretsDir);
        File.WriteAllBytes(secretStore.BlobPath(activeId), new byte[] { 1, 2, 3 });

        var reloaded = NewStore(new CookieContainer());

        Assert.Single(reloaded.Accounts);
        Assert.Equal("org-B", reloaded.ActiveAccount!.OrganizationId);
        Assert.Contains(activeId, reloaded.DroppedAccountIds);
    }

    // ---- transient read failure (locked blob) defers the account, never drops it ----

    [Fact]
    public void LockedBlob_OnReload_IsDeferred_NotDropped_MetadataKept_ThenLoadsOnceReleased()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-A", cookieHeader: "sessionKey=sk-A"));
        var id = store.Accounts[0].Id;
        var blobPath = new SecretStore(_secretsDir).BlobPath(id);

        // A second launch while something else holds the blob open (antivirus / backup / sync).
        using (new FileStream(blobPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var locked = NewStore(new CookieContainer());

            // Not an account this session (no session key to poll with)...
            Assert.Empty(locked.Accounts);
            Assert.False(locked.IsAuthenticated);
            // ...but NOT dropped either: no re-auth flag, and the metadata entry is still on disk.
            Assert.Empty(locked.DroppedAccountIds);
            Assert.Contains(id.ToString(), File.ReadAllText(_metadataPath));
            Assert.False(ClaudeBatteryWin.App.ShouldFlagSecurityDataUnreadable(locked));

            // A write in the same session (adding another account) must carry the deferred entry
            // along instead of rewriting accounts.json without it.
            store = locked;
            store.UpsertAccount(NewAccount("org-B", sessionKey: "sk-B"));
            Assert.Contains(id.ToString(), File.ReadAllText(_metadataPath));
            Assert.Contains("org-A", File.ReadAllText(_metadataPath));
        }

        // Lock released: the next launch loads the deferred account with its secret intact.
        var recovered = NewStore(new CookieContainer());
        Assert.Equal(2, recovered.Accounts.Count);
        var a = recovered.Accounts.First(x => x.OrganizationId == "org-A");
        Assert.Equal(id, a.Id);
        Assert.Equal("sk-A", a.SessionKey);
        Assert.Equal("sessionKey=sk-A", a.AllCookieHeader);
        Assert.Empty(recovered.DroppedAccountIds);
        Assert.True(File.Exists(blobPath));
    }

    [Fact]
    public void LockedBlob_OfActiveAccount_FallsBackToSurvivor_ThisSessionOnly()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-A")); // active (first)
        store.UpsertAccount(NewAccount("org-B", sessionKey: "sk-B"));
        var activeId = store.ActiveAccountId!.Value;
        var blobPath = new SecretStore(_secretsDir).BlobPath(activeId);

        using (new FileStream(blobPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var locked = NewStore(new CookieContainer());

            Assert.Single(locked.Accounts);
            Assert.Equal("org-B", locked.ActiveAccount!.OrganizationId); // survivor active for now
            Assert.Empty(locked.DroppedAccountIds);
        }

        var recovered = NewStore(new CookieContainer());
        Assert.Equal(2, recovered.Accounts.Count); // A is back
        Assert.Contains(recovered.Accounts, x => x.Id == activeId && x.SessionKey == "sk-A");
    }

    // ---- transient read failure (locked accounts.json) never lets a later write clobber the list ----

    [Fact]
    public void LockedMetadata_OnReload_StartsEmpty_ThenMergesOnDiskListIntoNextWrite()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-A", cookieHeader: "sessionKey=sk-A"));
        var originalId = store.Accounts[0].Id;

        // A second launch while something else holds accounts.json open (antivirus / backup / sync).
        AccountStore locked;
        using (new FileStream(_metadataPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            locked = NewStore(new CookieContainer());
        }

        // Starts empty and signed out, but nothing is dropped or flagged: the list is fine, just locked.
        Assert.Empty(locked.Accounts);
        Assert.False(locked.IsAuthenticated);
        Assert.Empty(locked.DroppedAccountIds);
        Assert.False(ClaudeBatteryWin.App.ShouldFlagSecurityDataUnreadable(locked));
        Assert.Contains(originalId.ToString(), File.ReadAllText(_metadataPath)); // the launch itself wrote nothing

        // Lock long gone; the user signs into a NEW org. Before the fix this write replaced
        // accounts.json with only org-B and orphaned org-A for good.
        locked.UpsertAccount(NewAccount("org-B", sessionKey: "sk-B"));
        var rawMetadata = File.ReadAllText(_metadataPath);
        Assert.Contains(originalId.ToString(), rawMetadata);
        Assert.Contains("org-B", rawMetadata);

        // The next launch has both, org-A with its untouched secret.
        var recovered = NewStore(new CookieContainer());
        Assert.Equal(2, recovered.Accounts.Count);
        var a = recovered.Accounts.First(x => x.OrganizationId == "org-A");
        Assert.Equal(originalId, a.Id);
        Assert.Equal("sk-A", a.SessionKey);
        Assert.Equal("sessionKey=sk-A", a.AllCookieHeader);
        Assert.Contains(recovered.Accounts, x => x.OrganizationId == "org-B" && x.SessionKey == "sk-B");
        Assert.Empty(recovered.DroppedAccountIds);
    }

    [Fact]
    public void LockedMetadata_StillLockedAtFirstWrite_SignInSucceedsInMemory_DiskUntouched_ThenPersistsAfterRelease()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-A", cookieHeader: "sessionKey=sk-A"));
        var originalId = store.Accounts[0].Id;

        AccountStore locked;
        var b = NewAccount("org-B", sessionKey: "sk-B");
        using (new FileStream(_metadataPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            locked = NewStore(new CookieContainer());
            Assert.Empty(locked.Accounts);

            // The lock is still held when the user signs in. The sign-in must succeed in memory
            // (blob written, account active, no exception) while the locked file is left alone.
            Assert.Equal(new UpsertResult(UpsertOutcome.Added, b.Id), locked.UpsertAccount(b));
            Assert.Equal(b.Id, locked.ActiveAccountId);
            Assert.True(locked.IsAuthenticated);
        }

        // On disk: still the original list and nothing about org-B (the accepted cost of a file
        // locked through the write; the next write recovers it).
        var rawMetadata = File.ReadAllText(_metadataPath);
        Assert.Contains(originalId.ToString(), rawMetadata);
        Assert.DoesNotContain(b.Id.ToString(), rawMetadata);
        Assert.DoesNotContain("org-B", rawMetadata);

        // A later write after release merges the on-disk list back in and persists both.
        locked.UpdateNickname(b.Id, "Work");
        rawMetadata = File.ReadAllText(_metadataPath);
        Assert.Contains(originalId.ToString(), rawMetadata);
        Assert.Contains(b.Id.ToString(), rawMetadata);

        var recovered = NewStore(new CookieContainer());
        Assert.Equal(2, recovered.Accounts.Count);
        Assert.Contains(recovered.Accounts, x => x.Id == originalId && x.SessionKey == "sk-A");
        Assert.Contains(recovered.Accounts, x => x.Id == b.Id && x.SessionKey == "sk-B" && x.Nickname == "Work");
        Assert.Empty(recovered.DroppedAccountIds);
    }

    [Fact]
    public void LockedMetadata_ResignInToSameOrg_MergeSupersedesOnDiskEntry_OneEntryAndStaleBlobGone()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-OLD"));
        var staleId = store.Accounts[0].Id;
        var secretStore = new SecretStore(_secretsDir);
        Assert.True(File.Exists(secretStore.BlobPath(staleId)));

        AccountStore locked;
        using (new FileStream(_metadataPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            locked = NewStore(new CookieContainer());
        }
        Assert.Empty(locked.Accounts);

        // The empty store sees the re-sign-in as a brand-new account under a fresh id. The merge must
        // treat the on-disk org-A entry as superseded, not carry it along as a second org-A.
        Assert.Equal(UpsertOutcome.Added, locked.UpsertAccount(NewAccount("org-A", sessionKey: "sk-NEW")).Outcome);
        var freshId = locked.Accounts[0].Id;
        Assert.NotEqual(staleId, freshId);

        var rawMetadata = File.ReadAllText(_metadataPath);
        Assert.Contains(freshId.ToString(), rawMetadata);
        Assert.DoesNotContain(staleId.ToString(), rawMetadata);
        Assert.Equal(1, rawMetadata.Split("\"org-A\"").Length - 1); // exactly one entry for the org
        Assert.False(File.Exists(secretStore.BlobPath(staleId))); // superseded blob deleted
        Assert.True(File.Exists(secretStore.BlobPath(freshId)));

        var recovered = NewStore(new CookieContainer());
        Assert.Single(recovered.Accounts);
        Assert.Equal(freshId, recovered.Accounts[0].Id);
        Assert.Equal("sk-NEW", recovered.Accounts[0].SessionKey);
        Assert.Empty(recovered.DroppedAccountIds);
    }

    /// A second launch while another program holds the account list, or one entry's secret, open.
    private AccountStore LaunchWithLocked(string what, Guid entryId)
    {
        var path = what == "list" ? _metadataPath : new SecretStore(_secretsDir).BlobPath(entryId);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            return NewStore(new CookieContainer());
        }
    }

    [Theory]
    [InlineData("list", "Account 1", "bob@example.com")]
    [InlineData("list", "alice@example.com", "bob@example.com")]
    [InlineData("list", "alice@example.com", "Account 1")]
    [InlineData("list", "Account 1", "Account 1")]
    [InlineData("secret", "Account 1", "bob@example.com")]
    [InlineData("secret", "alice@example.com", "bob@example.com")]
    [InlineData("secret", "alice@example.com", "Account 1")]
    [InlineData("secret", "Account 1", "Account 1")]
    public void AnEntryLockedAtLaunch_SurvivesASignInThatIsNotKnownToBeTheSamePerson(
        string locked, string lockedLabel, string signedInLabel)
    {
        var first = NewStore(new CookieContainer());
        var lockedId = first.UpsertAccount(EntryOf(lockedLabel, "org-A", "sk-LOCKED")).EntryId;
        first.UpdateNickname(lockedId, "Work");

        var store = LaunchWithLocked(locked, lockedId);
        store.UpsertAccount(EntryOf(signedInLabel, "org-A", "sk-NEW"));

        var recovered = NewStore(new CookieContainer());
        Assert.Equal(2, recovered.Accounts.Count);
        var kept = recovered.Accounts.Single(a => a.Id == lockedId);
        Assert.Equal("sk-LOCKED", kept.SessionKey);
        Assert.Equal("Work", kept.Nickname);
        Assert.Equal("sk-NEW", recovered.Accounts.Single(a => a.Id != lockedId).SessionKey);
        Assert.Empty(recovered.DroppedAccountIds);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("secret")]
    public void AnEntryLockedAtLaunch_LeavesItsSettingsToTheSamePersonsNewEntry(string locked)
    {
        var first = NewStore(new CookieContainer());
        var lockedId = first.UpsertAccount(
            EntryOf("alice@example.com", "org-A", "sk-LOCKED") with { UserAgent = "UA/Stored" }).EntryId;
        first.UpdateNickname(lockedId, "Work");
        first.UpdateThreshold(lockedId, 35);
        first.UpdateDidNotify(lockedId, true);

        var store = LaunchWithLocked(locked, lockedId);
        store.UpsertAccount(EntryOf("Alice@Example.com", "org-A", "sk-NEW")); // a paste knows no User-Agent

        var entry = Assert.Single(NewStore(new CookieContainer()).Accounts);
        Assert.NotEqual(lockedId, entry.Id);
        Assert.Equal("sk-NEW", entry.SessionKey);
        Assert.Equal("Work", entry.Nickname);
        Assert.Equal(35, entry.NotificationThreshold);
        Assert.True(entry.DidNotifyBelowThreshold); // or this week's alert would arrive a second time
        Assert.Equal("UA/Stored", entry.UserAgent);
        Assert.False(File.Exists(new SecretStore(_secretsDir).BlobPath(lockedId)));
    }

    [Fact]
    public void WhatTheUserSetThisSession_WinsOverTheEntryThatWasLocked()
    {
        var first = NewStore(new CookieContainer());
        var lockedId = first.UpsertAccount(
            EntryOf("alice@example.com", "org-A", "sk-LOCKED") with { UserAgent = "UA/Stored" }).EntryId;
        first.UpdateNickname(lockedId, "Old name");
        first.UpdateThreshold(lockedId, 35);

        // The list stays locked past the sign-in, so the two only meet at the first write after that.
        AccountStore store;
        Guid freshId;
        using (new FileStream(_metadataPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            store = NewStore(new CookieContainer());
            freshId = store.UpsertAccount(
                EntryOf("alice@example.com", "org-A", "sk-NEW") with { UserAgent = "UA/New" }).EntryId;
            store.UpdateNickname(freshId, "New name");
            store.UpdateThreshold(freshId, 10);
        }
        store.UpdateDidNotify(freshId, false);

        var entry = Assert.Single(NewStore(new CookieContainer()).Accounts);
        Assert.Equal(freshId, entry.Id);
        Assert.Equal("New name", entry.Nickname);
        Assert.Equal(10, entry.NotificationThreshold);
        Assert.Equal("UA/New", entry.UserAgent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnEntryLockedAtLaunch_StaysWhenNobodyIsNamed_AlsoBesideAnEntryWithTheSameAddress(bool asARepair)
    {
        // Two entries of one person are what an earlier locked file can leave. The session on the one that can be
        // read has ended, so a sign-in without a name may go on it. That says nothing about the locked one.
        var first = NewStore(new CookieContainer());
        first.UpsertAccount(EntryOf("Account 1", "org-A", "sk-LOCKED"));
        first.UpsertAccount(EntryOf("alice@example.com", "org-B", "sk-OTHER"));
        var lockedId = first.Accounts[0].Id;
        File.WriteAllText(_metadataPath, File.ReadAllText(_metadataPath)
            .Replace("\"org-B\"", "\"org-A\"").Replace("\"Account 1\"", "\"alice@example.com\""));
        var store = LaunchWithLocked("secret", lockedId);
        var readable = Assert.Single(store.Accounts);

        if (asARepair)
        {
            store.RepairFromSignIn(
                readable, Array.Empty<Organization>(), "sk-NEW", cookieHeader: null, userAgent: null, resolvedEmail: null);
        }
        else
        {
            store.UpsertAccount(EntryOf("Account 2", "org-A", "sk-NEW"));
        }

        Assert.Equal(
            new[] { "sk-LOCKED", "sk-NEW" },
            NewStore(new CookieContainer()).Accounts.Select(a => a.SessionKey).Order());
    }

    [Theory]
    [InlineData("list", false)]
    [InlineData("secret", false)]
    [InlineData("list", true)]
    [InlineData("secret", true)]
    public void AnEntryLockedAtLaunch_IsMergedOnceALaterSignInNamesThePerson(string locked, bool asARepair)
    {
        // Nobody was named the first time, so both entries were kept. The second sign-in settles it,
        // whether it is to this organization or repairs it along with another. Unmerged, the person would
        // keep two rows, because after that neither of them is in doubt.
        var first = NewStore(new CookieContainer());
        var lockedId = first.UpsertAccount(EntryOf("alice@example.com", "org-A", "sk-LOCKED")).EntryId;
        first.UpdateNickname(lockedId, "Work");
        var store = LaunchWithLocked(locked, lockedId);
        var id = store.UpsertAccount(EntryOf("Account 1", "org-A", "sk-NEW")).EntryId;

        if (asARepair)
        {
            store.RepairFromSignIn(
                store.Accounts.Single(a => a.Id == id), Array.Empty<Organization>(), "sk-NEWER",
                cookieHeader: null, userAgent: null, "alice@example.com");
        }
        else
        {
            store.UpsertAccount(EntryOf("alice@example.com", "org-A", "sk-NEWER"));
        }

        var entry = Assert.Single(NewStore(new CookieContainer()).Accounts);
        Assert.Equal("alice@example.com", entry.Email);
        Assert.Equal("sk-NEWER", entry.SessionKey);
        Assert.Equal("Work", entry.Nickname);
    }

    // ---- save failure: nothing changes in memory, the caller gets a typed exception ----

    [Fact]
    public void SaveFailure_OnAdd_ThrowsTyped_LeavesAccountsActiveAndJarUntouched()
    {
        // Occupy the secrets directory path with a FILE so the blob can never be written.
        File.WriteAllText(_secretsDir, "not a directory");
        var jar = new CookieContainer();
        var store = NewStore(jar);

        Assert.Throws<AccountPersistenceException>(
            () => store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-A", cookieHeader: "sessionKey=sk-A; __cf_bm=cf")));

        Assert.Empty(store.Accounts);         // no phantom account
        Assert.Null(store.ActiveAccount);
        Assert.False(store.IsAuthenticated);
        Assert.Equal(0, CountClaudeCookies(jar)); // jar never primed
        Assert.False(File.Exists(_metadataPath)); // metadata never written for it either
    }

    [Fact]
    public void SaveFailure_OnReauth_ThrowsTyped_KeepsExistingSessionAndJar()
    {
        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-OLD", cookieHeader: "sessionKey=sk-OLD"));
        var id = store.Accounts[0].Id;
        var genBefore = store.CurrentGeneration;
        var notified = 0;
        store.ActiveAccountChanged += () => notified++;

        // Lock the existing blob so the atomic move-into-place of the re-auth's new blob fails.
        using (new FileStream(new SecretStore(_secretsDir).BlobPath(id), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Throws<AccountPersistenceException>(
                () => store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-NEW", cookieHeader: "sessionKey=sk-NEW")));
        }

        // The in-memory account, the jar, and the generation are exactly as before the attempt.
        Assert.Single(store.Accounts);
        Assert.Equal("sk-OLD", store.Accounts[0].SessionKey);
        Assert.Equal("sk-OLD", jar.GetCookies(ClaudeUri)["sessionKey"]!.Value);
        Assert.Equal(genBefore, store.CurrentGeneration);
        Assert.Equal(0, notified);
    }

    // ---- cookie-jar per-domain cap: a large capture must not evict sessionKey ----

    [Fact]
    public void LargeCookieSet_SurvivesUpsertAndReload_SessionKeyNotEvicted()
    {
        // 25 distinct names with sessionKey FIRST (the first evicted on a default jar) and no
        // __cf_bm (so the restore path drops nothing). Every cookie lands under the one .claude.ai
        // domain key; .NET's default per-domain cap of 20 would silently evict the first five.
        var names = new List<string> { "sessionKey" };
        for (var i = 1; i < 25; i++)
        {
            names.Add($"cookie{i:D2}");
        }
        var header = string.Join("; ", names.Select(n => $"{n}={n}-value"));

        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sessionKey-value", cookieHeader: header));

        Assert.Equal(25, CountClaudeCookies(jar));
        Assert.NotNull(jar.GetCookies(ClaudeUri)["sessionKey"]);

        // Cold-start restore into a fresh jar over the same paths: still all 25.
        var restoreJar = new CookieContainer();
        _ = NewStore(restoreJar);

        Assert.Equal(25, CountClaudeCookies(restoreJar));
        Assert.Equal("sessionKey-value", restoreJar.GetCookies(ClaudeUri)["sessionKey"]!.Value);
    }

    [Fact]
    public void CookieJar_PerDomainCapacity_IsRaisedOnAnyJarTheStoreIsGiven()
    {
        // The factory the app uses is pre-configured...
        Assert.Equal(AccountStore.CookieJarPerDomainCapacity, AccountStore.CreateCookieJar().PerDomainCapacity);

        // ...and a default jar handed to the store is raised in place, so the fix rides the
        // injection path rather than one construction site.
        var jar = new CookieContainer();
        Assert.True(jar.PerDomainCapacity < AccountStore.CookieJarPerDomainCapacity);
        _ = NewStore(jar);
        Assert.Equal(AccountStore.CookieJarPerDomainCapacity, jar.PerDomainCapacity);
    }

    // ---- U6: App startup latch predicate (producer -> latch chain, R4) ----

    [Fact]
    public void App_ShouldFlagSecurityDataUnreadable_TrueOnDpapiDropWithNoSurvivor()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-A"));
        var id = store.Accounts[0].Id;

        // Healthy reload: no drop -> not flagged.
        Assert.False(ClaudeBatteryWin.App.ShouldFlagSecurityDataUnreadable(NewStore(new CookieContainer())));

        // Corrupt the only account's blob, reload: dropped, no survivor, signed out -> flagged.
        File.WriteAllBytes(new SecretStore(_secretsDir).BlobPath(id), new byte[] { 9, 8, 7 });
        var dropped = NewStore(new CookieContainer());
        Assert.NotEmpty(dropped.DroppedAccountIds);
        Assert.False(dropped.IsAuthenticated);
        Assert.True(ClaudeBatteryWin.App.ShouldFlagSecurityDataUnreadable(dropped));
    }

    [Fact]
    public void App_ShouldFlagSecurityDataUnreadable_FalseWhenASurvivorIsAuthenticated()
    {
        // A drop alongside a surviving account: the user is signed in via the survivor, so the DPAPI
        // nudge must NOT show (it would be misleading) - the predicate gates on !IsAuthenticated.
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-A")); // active
        store.UpsertAccount(NewAccount("org-B", sessionKey: "sk-B"));
        var aId = store.Accounts.First(a => a.OrganizationId == "org-A").Id;

        File.WriteAllBytes(new SecretStore(_secretsDir).BlobPath(aId), new byte[] { 1, 2, 3 });
        var reloaded = NewStore(new CookieContainer());

        Assert.NotEmpty(reloaded.DroppedAccountIds); // A dropped
        Assert.True(reloaded.IsAuthenticated);       // B survived and is active
        Assert.False(ClaudeBatteryWin.App.ShouldFlagSecurityDataUnreadable(reloaded));
    }

    [Fact]
    public void App_RetireSecurityDataUnreadable_RetiredOnAuth_NeverRelatchesAfterSignOut()
    {
        // The latch lifecycle promise (U6/R4): flagged at startup, retired by the FIRST
        // authenticated state observed, and a later deliberate sign-out must NOT resurface the
        // "security data could not be read" copy - the plain Sign In surface shows instead.
        Assert.True(ClaudeBatteryWin.App.RetireSecurityDataUnreadable(latched: true, isAuthenticated: false));   // pre-auth: still latched
        Assert.False(ClaudeBatteryWin.App.RetireSecurityDataUnreadable(latched: true, isAuthenticated: true));   // auth observed: retired
        Assert.False(ClaudeBatteryWin.App.RetireSecurityDataUnreadable(latched: false, isAuthenticated: false)); // sign-out later: never re-latches
    }

    // ---- switch concurrency: a late prior-generation response cannot flag the new account ----

    [Fact]
    public void SwitchMidPoll_LatePriorGenerationResponse_IsNotCurrent()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A"));
        store.UpsertAccount(NewAccount("org-B"));
        var accountA = store.Accounts.First(a => a.OrganizationId == "org-A");
        var accountB = store.Accounts.First(a => a.OrganizationId == "org-B");

        // Account A active; the poller dispatches a request stamped with the current generation.
        store.SwitchTo(accountA.Id);
        var genWhenPollStartedOnA = store.CurrentGeneration;

        // User switches to B mid-poll. Generation bumps.
        store.SwitchTo(accountB.Id);

        // A's in-flight response arrives now. The poller would gate on IsCurrentGeneration before
        // applying any result (including setting authFailed): it must be rejected as superseded.
        Assert.False(store.IsCurrentGeneration(genWhenPollStartedOnA));
        Assert.True(store.IsCurrentGeneration(store.CurrentGeneration));

        // The active account is B, untouched by A's late response.
        Assert.Equal(accountB.Id, store.ActiveAccountId);
    }

    [Fact]
    public void SwitchTo_PrimesNewAccountCookies_AndClearsPrior()
    {
        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-A",
            cookieHeader: "sessionKey=sk-A; __cf_bm=cf-A; lastActiveOrg=org-A"));
        store.UpsertAccount(NewAccount("org-B", sessionKey: "sk-B",
            cookieHeader: "sessionKey=sk-B; __cf_bm=cf-B"));

        store.SwitchTo(store.Accounts.First(a => a.OrganizationId == "org-A").Id);
        var aCookies = jar.GetCookies(ClaudeUri);
        Assert.Equal("sk-A", aCookies["sessionKey"]!.Value);
        Assert.Equal("cf-A", aCookies["__cf_bm"]!.Value);
        Assert.Equal("org-A", aCookies["lastActiveOrg"]!.Value);

        // Switching to B must clear A's cookies (including A-only "lastActiveOrg") and prime B's.
        store.SwitchTo(store.Accounts.First(a => a.OrganizationId == "org-B").Id);
        var bCookies = jar.GetCookies(ClaudeUri);
        Assert.Equal("sk-B", bCookies["sessionKey"]!.Value);
        Assert.Equal("cf-B", bCookies["__cf_bm"]!.Value);
        Assert.Null(bCookies["lastActiveOrg"]); // A-only cookie did not leak into B's session
    }

    [Theory]
    [InlineData("a switch", "sk-B")]
    [InlineData("a removal", "sk-B")]
    [InlineData("a removal of every account", null)]
    [InlineData("a sign-in to the open account", "sk-A2")]
    [InlineData("a repair of the open account", "sk-A2")]
    public void AnAnswerThatArrivesBeforeThePollIsStopped_LeavesNoSessionInTheJar(string change, string? expected)
    {
        var jar = new CookieContainer();
        var store = NewStore(jar);
        var a = store.UpsertAccount(EntryOf("alice@example.com", "org-A", "sk-A")).EntryId;
        var b = store.UpsertAccount(EntryOf("bob@example.com", "org-B", "sk-B")).EntryId;
        // The event is what stops the poll, so up to here its answer can arrive, with a new session key.
        store.ActiveAccountChanged += () =>
            jar.SetCookies(ClaudeUri, "sessionKey=sk-A-LATE; Domain=.claude.ai; Path=/; Secure");

        switch (change)
        {
            case "a switch": store.SwitchTo(b); break;
            case "a removal": store.RemoveAccount(a); break;
            case "a removal of every account":
                store.RemoveAccount(b);
                store.RemoveAccount(a);
                break;
            case "a sign-in to the open account":
                store.UpsertAccount(EntryOf("alice@example.com", "org-A", "sk-A2"));
                break;
            case "a repair of the open account": store.UpdateSession(a, "sk-A2"); break;
        }

        Assert.Equal(expected, SignInRig.SessionKeyIn(jar));
    }

    [Fact]
    public void Switch_BumpsGeneration_AndNotifiesPoller()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A"));
        store.UpsertAccount(NewAccount("org-B"));
        var notifications = 0;
        store.ActiveAccountChanged += () => notifications++;
        var genBefore = store.CurrentGeneration;

        store.SwitchTo(store.Accounts.First(a => a.OrganizationId == "org-B").Id);

        Assert.True(store.CurrentGeneration > genBefore);
        Assert.Equal(1, notifications);
    }

    // ---- first account auto-activates and primes cookies ----

    [Fact]
    public void FirstAccount_AutoActivates_AndPrimesCookies()
    {
        var jar = new CookieContainer();
        var store = NewStore(jar);

        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-A", cookieHeader: "sessionKey=sk-A; __cf_bm=cf"));

        Assert.True(store.IsAuthenticated);
        Assert.Equal("org-A", store.ActiveAccount!.OrganizationId);
        Assert.Equal("sk-A", jar.GetCookies(ClaudeUri)["sessionKey"]!.Value);
    }

    [Fact]
    public void AccountWithNoCookieHeader_PrimesSessionKeyOnly()
    {
        var jar = new CookieContainer();
        var store = NewStore(jar);

        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-fallback", cookieHeader: null));

        var cookies = jar.GetCookies(ClaudeUri);
        Assert.Equal(1, cookies.Count);
        Assert.Equal("sk-fallback", cookies["sessionKey"]!.Value);
    }

    // ---- U5: cold-start restore drops the stale __cf_bm (restore-only) ----

    [Fact]
    public void Load_DropsStaleCfBm_KeepsSessionKeyAndOtherCookies()
    {
        // Persist an account whose captured header carries a __cf_bm (the in-session add primes the
        // full set into the seed jar).
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-A",
            cookieHeader: "sessionKey=sk-A; __cf_bm=stale; lastActiveOrg=org-A"));

        // A cold start (a fresh store over the same paths) primes via the restore path: the stale
        // __cf_bm is dropped so Cloudflare issues a fresh one; sessionKey + other cookies stay.
        var restoreJar = new CookieContainer();
        _ = NewStore(restoreJar);

        var cookies = restoreJar.GetCookies(ClaudeUri);
        Assert.Equal("sk-A", cookies["sessionKey"]!.Value);
        Assert.Equal("org-A", cookies["lastActiveOrg"]!.Value);
        Assert.Null(cookies["__cf_bm"]); // stale __cf_bm dropped on restore
    }

    [Fact]
    public void AddAndSwitch_StillInjectFullSet_InclCfBm_SkipIsRestoreOnly()
    {
        var jar = new CookieContainer();
        var store = NewStore(jar);

        // Add (auto-activate) injects the full set incl __cf_bm in-session - NOT the restore path.
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-A", cookieHeader: "sessionKey=sk-A; __cf_bm=cf-A"));
        Assert.Equal("cf-A", jar.GetCookies(ClaudeUri)["__cf_bm"]!.Value);

        // Switch also keeps __cf_bm (the drop is restore-only).
        store.UpsertAccount(NewAccount("org-B", sessionKey: "sk-B", cookieHeader: "sessionKey=sk-B; __cf_bm=cf-B"));
        store.SwitchTo(store.Accounts.First(a => a.OrganizationId == "org-B").Id);
        Assert.Equal("cf-B", jar.GetCookies(ClaudeUri)["__cf_bm"]!.Value);
    }

    [Fact]
    public void ReauthOfActiveAccount_ReinjectsFullSet_InclCfBm()
    {
        // The one full-set ActivateCookies caller the U5 cluster did not jar-assert: an in-place
        // re-auth of the currently ACTIVE org re-primes the jar with the FRESH full set including
        // __cf_bm - the restore-only drop must never leak into this path (KTD5).
        var jar = new CookieContainer();
        var store = NewStore(jar);

        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-1", cookieHeader: "sessionKey=sk-1; __cf_bm=cf-OLD"));
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-2", cookieHeader: "sessionKey=sk-2; __cf_bm=cf-NEW"));

        var cookies = jar.GetCookies(ClaudeUri);
        Assert.Equal("sk-2", cookies["sessionKey"]!.Value);
        Assert.Equal("cf-NEW", cookies["__cf_bm"]!.Value); // full set injected, __cf_bm kept
    }

    [Fact]
    public void Load_LeavesStoredCookieHeaderVerbatim_DropIsInjectionTimeOnly()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-A",
            cookieHeader: "sessionKey=sk-A; __cf_bm=stale"));

        var reloaded = NewStore(new CookieContainer());
        // The persisted header is stored verbatim - the __cf_bm drop happens at injection, not on disk.
        Assert.Equal("sessionKey=sk-A; __cf_bm=stale", reloaded.Accounts[0].AllCookieHeader);
    }

    // ---- removing the only account clears the jar and stops polling ----

    [Fact]
    public void RemovingOnlyAccount_ClearsJar_AndStopsPolling()
    {
        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-A", cookieHeader: "sessionKey=sk-A; __cf_bm=cf"));
        Assert.True(CountClaudeCookies(jar) > 0);

        var notified = 0;
        store.ActiveAccountChanged += () => notified++;
        var genBefore = store.CurrentGeneration;

        store.RemoveAccount(store.Accounts[0].Id);

        Assert.Empty(store.Accounts);
        Assert.Null(store.ActiveAccountId);
        Assert.False(store.IsAuthenticated); // poller sees no active account → stops
        Assert.Equal(0, CountClaudeCookies(jar)); // jar cleared of claude.ai cookies
        Assert.True(store.CurrentGeneration > genBefore); // late prior poll discarded
        Assert.Equal(1, notified);
    }

    [Fact]
    public void RemovingActiveAccount_WithOthers_ActivatesSurvivor_AndPrimesItsCookies()
    {
        var jar = new CookieContainer();
        var store = NewStore(jar);
        store.UpsertAccount(NewAccount("org-A", sessionKey: "sk-A", cookieHeader: "sessionKey=sk-A; __cf_bm=cf-A")); // active
        store.UpsertAccount(NewAccount("org-B", sessionKey: "sk-B", cookieHeader: "sessionKey=sk-B; __cf_bm=cf-B"));
        var activeId = store.ActiveAccountId!.Value;

        store.RemoveAccount(activeId);

        Assert.Single(store.Accounts);
        Assert.Equal("org-B", store.ActiveAccount!.OrganizationId);
        Assert.Equal("sk-B", jar.GetCookies(ClaudeUri)["sessionKey"]!.Value); // B's cookies primed
    }

    [Fact]
    public void RemovingNonActiveAccount_DoesNotChangeActiveOrGeneration()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A")); // active
        store.UpsertAccount(NewAccount("org-B"));
        var activeId = store.ActiveAccountId!.Value;
        var notified = 0;
        store.ActiveAccountChanged += () => notified++;
        var genBefore = store.CurrentGeneration;
        var bId = store.Accounts.First(a => a.OrganizationId == "org-B").Id;

        store.RemoveAccount(bId);

        Assert.Equal(activeId, store.ActiveAccountId); // active unchanged
        Assert.Equal(genBefore, store.CurrentGeneration); // no in-flight poll to supersede
        Assert.Equal(0, notified);
    }

    [Fact]
    public void RemoveAccount_DeletesSecretBlob()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A"));
        var id = store.Accounts[0].Id;
        var secretStore = new SecretStore(_secretsDir);
        Assert.True(File.Exists(secretStore.BlobPath(id)));

        store.RemoveAccount(id);

        Assert.False(File.Exists(secretStore.BlobPath(id)));
    }

    // ---- nickname / threshold parity ----

    [Fact]
    public void UpdateNickname_TrimsAndCapsAt30_EmptyBecomesNull()
    {
        var store = NewStore(new CookieContainer());
        store.UpsertAccount(NewAccount("org-A"));
        var id = store.Accounts[0].Id;

        store.UpdateNickname(id, "   Work Account   ");
        Assert.Equal("Work Account", store.Accounts[0].Nickname);

        store.UpdateNickname(id, new string('x', 40));
        Assert.Equal(30, store.Accounts[0].Nickname!.Length);

        store.UpdateNickname(id, "   ");
        Assert.Null(store.Accounts[0].Nickname);
    }
}
