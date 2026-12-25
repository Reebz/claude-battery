using System.Text.Json;
using ClaudeBatteryWin.Models;
using ClaudeBatteryWin.Services;
using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// Tolerant-parsing tests for U4: <c>resets_at</c> across ISO8601 / int epoch / string epoch /
/// missing; both the legacy-tier and the newer <c>limits[]</c>/<c>spend</c> payloads decoding to
/// the same <see cref="UsageSnapshot"/> shape; and the credits/spend derivation. Mirrors the Mac
/// <c>ResetDate</c> and <c>UsageData.init(from:)</c> behavior (Services/UsageService.swift).
/// </summary>
public class UsageParsingTests
{
    // 2026-06-19T12:00:00Z as a UNIX epoch in seconds.
    private const long EpochSeconds = 1_781_870_400;
    private static readonly DateTimeOffset Expected =
        DateTimeOffset.FromUnixTimeSeconds(EpochSeconds);

    // MARK: - resets_at across forms

    [Fact]
    public void ResetsAt_ParsesIso8601_Plain()
    {
        var iso = Expected.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var doc = JsonDocument.Parse($"\"{iso}\"");
        var parsed = ResetDateParser.Parse(doc.RootElement);
        Assert.NotNull(parsed);
        Assert.Equal(Expected, parsed!.Value.ToUniversalTime());
    }

    [Fact]
    public void ResetsAt_ParsesIso8601_FractionalSeconds()
    {
        var iso = "2026-06-19T12:00:00.123Z";
        var doc = JsonDocument.Parse($"\"{iso}\"");
        var parsed = ResetDateParser.Parse(doc.RootElement);
        Assert.NotNull(parsed);
        Assert.Equal(new DateTimeOffset(2026, 6, 19, 12, 0, 0, 123, TimeSpan.Zero),
            parsed!.Value.ToUniversalTime());
    }

    [Fact]
    public void ResetsAt_OffsetNaiveIso_ResolvesAsUtc_NotLocalTime()
    {
        // An ISO value with no 'Z' and no offset must read as UTC (AssumeUniversal | AdjustToUniversal),
        // not the host's local zone. The retired RoundtripKind converter read it as local, shifting the
        // reset instant by the machine offset; this guards that regression now that /usage decodes
        // through ResetDateParser.
        var parsed = ResetDateParser.ParseString("2026-07-01T05:00:00");
        Assert.NotNull(parsed);
        Assert.Equal(new DateTimeOffset(2026, 7, 1, 5, 0, 0, TimeSpan.Zero), parsed!.Value.ToUniversalTime());
        Assert.Equal(TimeSpan.Zero, parsed.Value.Offset); // adjusted to universal, not left at local offset
    }

    [Fact]
    public void ResetsAt_ParsesIntegerEpoch_Seconds()
    {
        var doc = JsonDocument.Parse(EpochSeconds.ToString());
        var parsed = ResetDateParser.Parse(doc.RootElement);
        Assert.NotNull(parsed);
        Assert.Equal(Expected, parsed!.Value.ToUniversalTime());
    }

    [Fact]
    public void ResetsAt_ParsesIntegerEpoch_Milliseconds()
    {
        // Values >= 1e11 are treated as milliseconds (Mac dateFromEpoch cutoff).
        var millis = EpochSeconds * 1000L;
        var doc = JsonDocument.Parse(millis.ToString());
        var parsed = ResetDateParser.Parse(doc.RootElement);
        Assert.NotNull(parsed);
        Assert.Equal(Expected, parsed!.Value.ToUniversalTime());
    }

    [Fact]
    public void ResetsAt_ParsesStringEpoch()
    {
        var doc = JsonDocument.Parse($"\"{EpochSeconds}\"");
        var parsed = ResetDateParser.Parse(doc.RootElement);
        Assert.NotNull(parsed);
        Assert.Equal(Expected, parsed!.Value.ToUniversalTime());
    }

    [Fact]
    public void ResetsAt_MissingOrNull_IsNull_NotThrow()
    {
        var nullDoc = JsonDocument.Parse("null");
        Assert.Null(ResetDateParser.Parse(nullDoc.RootElement));

        // An absent field: the parser never sees a property, but ParseString of empty is null.
        Assert.Null(ResetDateParser.ParseString(null));
        Assert.Null(ResetDateParser.ParseString(""));
        Assert.Null(ResetDateParser.ParseString("   "));
    }

    [Fact]
    public void ResetsAt_OutOfRangeEpoch_IsNull()
    {
        // Below ~2001 and above ~2100 degrade to "unavailable" rather than a trap-prone date.
        Assert.Null(ResetDateParser.FromEpoch(0));
        Assert.Null(ResetDateParser.FromEpoch(5_000_000_000)); // ~2128 in seconds
        Assert.Null(ResetDateParser.FromEpoch(double.NaN));
        Assert.Null(ResetDateParser.FromEpoch(double.PositiveInfinity));
    }

    [Fact]
    public void ResetsAt_UnparseableString_IsNull_NotThrow()
    {
        var doc = JsonDocument.Parse("\"not-a-date\"");
        Assert.Null(ResetDateParser.Parse(doc.RootElement));
    }

    [Fact]
    public void Snapshot_MissingResetField_YieldsUnavailable_NeverCrashes()
    {
        // A weekly_all limit with utilization but no resets_at: snapshot still resolves, reset is
        // null ("reset times unavailable"), no exception.
        const string json = """
        {
          "limits": [
            { "kind": "session", "percent": 10 },
            { "kind": "weekly_all", "percent": 40 }
          ]
        }
        """;
        var response = UsageResponseParser.Parse(json);
        var snapshot = UsageSnapshotResolver.Resolve(response, credits: null);
        Assert.Null(snapshot.SessionResetDate);
        Assert.Null(snapshot.WeeklyResetDate);
        Assert.Equal(90, snapshot.SessionRemaining);
        Assert.Equal(60, snapshot.WeeklyRemaining);
    }

    // MARK: - Both payload shapes decode to the same snapshot

    [Fact]
    public void LegacyTier_And_LimitsShape_ResolveToSameSnapshot()
    {
        // Legacy per-tier body: session via five_hour, weekly via seven_day, per-model via
        // seven_day_opus/seven_day_sonnet.
        const string legacy = """
        {
          "five_hour":        { "utilization": 25, "resets_at": 1781870400 },
          "seven_day":        { "utilization": 40, "resets_at": 1781870400 },
          "seven_day_opus":   { "utilization": 30, "resets_at": 1781870400 },
          "seven_day_sonnet": { "utilization": 10, "resets_at": 1781870400 }
        }
        """;

        // Newer limits[] body carrying the same numbers. weekly_scoped models use a different
        // identity (model id), so we compare the value-bearing fields, not the full record.
        const string limits = """
        {
          "limits": [
            { "kind": "session",   "percent": 25, "resets_at": 1781870400 },
            { "kind": "weekly_all", "percent": 40, "resets_at": 1781870400 },
            { "kind": "weekly_scoped", "percent": 30, "resets_at": 1781870400,
              "scope": { "model": { "id": "opus-id",   "display_name": "Opus" } } },
            { "kind": "weekly_scoped", "percent": 10, "resets_at": 1781870400,
              "scope": { "model": { "id": "sonnet-id", "display_name": "Sonnet" } } }
          ]
        }
        """;

        var fromLegacy = UsageSnapshotResolver.Resolve(UsageResponseParser.Parse(legacy), null);
        var fromLimits = UsageSnapshotResolver.Resolve(UsageResponseParser.Parse(limits), null);

        Assert.Equal(fromLegacy.SessionRemaining, fromLimits.SessionRemaining);
        Assert.Equal(fromLegacy.WeeklyRemaining, fromLimits.WeeklyRemaining);
        Assert.Equal(75, fromLimits.SessionRemaining);
        Assert.Equal(60, fromLimits.WeeklyRemaining);
        Assert.Equal(fromLegacy.SessionResetDate, fromLimits.SessionResetDate);
        Assert.Equal(fromLegacy.WeeklyResetDate, fromLimits.WeeklyResetDate);

        // Same model display names and remaining values from either shape.
        var legacyModels = fromLegacy.ModelUsages
            .Select(m => (m.DisplayName, m.RemainingPercent)).OrderBy(t => t.DisplayName).ToList();
        var limitsModels = fromLimits.ModelUsages
            .Select(m => (m.DisplayName, m.RemainingPercent)).OrderBy(t => t.DisplayName).ToList();
        Assert.Equal(legacyModels, limitsModels);
    }

    [Fact]
    public void LimitsShape_PreferredOverLegacy_WhenBothPresent()
    {
        // When a body carries both shapes, the resolver prefers limits[] (KTD1).
        const string both = """
        {
          "five_hour": { "utilization": 99 },
          "seven_day": { "utilization": 99 },
          "limits": [
            { "kind": "session",   "percent": 25 },
            { "kind": "weekly_all", "percent": 40 }
          ]
        }
        """;
        var snapshot = UsageSnapshotResolver.Resolve(UsageResponseParser.Parse(both), null);
        Assert.Equal(75, snapshot.SessionRemaining); // 100-25, not 100-99
        Assert.Equal(60, snapshot.WeeklyRemaining);  // 100-40, not 100-99
    }

    [Fact]
    public void Remaining_IsClampedTo0And100()
    {
        const string json = """
        {
          "limits": [
            { "kind": "session",    "percent": 150 },
            { "kind": "weekly_all", "percent": -20 }
          ]
        }
        """;
        var snapshot = UsageSnapshotResolver.Resolve(UsageResponseParser.Parse(json), null);
        Assert.Equal(0, snapshot.SessionRemaining);   // clamp(100-150)
        Assert.Equal(100, snapshot.WeeklyRemaining);  // clamp(100-(-20))
    }

    [Fact]
    public void NoData_YieldsEmptyModels_AndFullRemaining()
    {
        var snapshot = UsageSnapshotResolver.Resolve(UsageResponseParser.Parse("{}"), null);
        Assert.Equal(100, snapshot.SessionRemaining);
        Assert.Equal(100, snapshot.WeeklyRemaining);
        Assert.Empty(snapshot.ModelUsages);
        Assert.Null(snapshot.Credits);
    }

    [Fact]
    public void WeeklyScoped_MissingDisplayNameOrPercent_HidesBar_NotFake100()
    {
        // KTD3: an absent model hides its bar rather than faking a 100% remaining bar.
        const string json = """
        {
          "limits": [
            { "kind": "weekly_scoped", "percent": 20,
              "scope": { "model": { "display_name": "Opus", "id": "opus" } } },
            { "kind": "weekly_scoped", "percent": 30 },
            { "kind": "weekly_scoped",
              "scope": { "model": { "display_name": "NoPercent" } } }
          ]
        }
        """;
        var snapshot = UsageSnapshotResolver.Resolve(UsageResponseParser.Parse(json), null);
        Assert.Single(snapshot.ModelUsages);
        Assert.Equal("Opus", snapshot.ModelUsages[0].DisplayName);
        Assert.Equal(80, snapshot.ModelUsages[0].RemainingPercent);
    }

    [Fact]
    public void ModelUsage_PrefersModelId_OverDisplayName_ForIdentity()
    {
        const string json = """
        {
          "limits": [
            { "kind": "weekly_scoped", "percent": 20,
              "scope": { "model": { "display_name": "Claude", "id": "model-a" } } },
            { "kind": "weekly_scoped", "percent": 30,
              "scope": { "model": { "display_name": "Claude", "id": "model-b" } } }
          ]
        }
        """;
        var snapshot = UsageSnapshotResolver.Resolve(UsageResponseParser.Parse(json), null);
        Assert.Equal(2, snapshot.ModelUsages.Count);
        // Two scoped limits sharing a display name do not collide because id is the identity.
        Assert.Equal(new[] { "model-a", "model-b" },
            snapshot.ModelUsages.Select(m => m.Id).OrderBy(s => s).ToArray());
    }

    // MARK: - Which limits an answer reports

    [Theory]
    [MemberData(nameof(UsageAnswers.Names), MemberType = typeof(UsageAnswers))]
    public void AnAnswer_CountsOnlyTheLimitsItReports(string answer)
    {
        var snapshot = UsageAnswers.Read(answer);

        var shown = !snapshot.HasPlanLimits ? UsageAnswers.None
            : snapshot.HasSessionLimit ? UsageAnswers.Both
            : UsageAnswers.WeeklyOnly;

        Assert.Equal(UsageAnswers.Expected(answer), shown);
    }

    // MARK: - Lenient field handling

    [Fact]
    public void MalformedFieldTypes_DegradeToNull_NotThrow()
    {
        // Wrong-typed fields must not throw; they decode to null and the snapshot still resolves.
        const string json = """
        {
          "five_hour": { "utilization": "not-a-number", "resets_at": {} },
          "spend": { "percent": "oops", "enabled": "yes" }
        }
        """;
        var response = UsageResponseParser.Parse(json);
        var snapshot = UsageSnapshotResolver.Resolve(response, null);
        // utilization unparseable -> treated as 0 used -> 100 remaining (Mac ?? 0 behavior).
        Assert.Equal(100, snapshot.SessionRemaining);
        // enabled not a real bool -> null -> disabled branch.
        Assert.NotNull(snapshot.Credits);
        Assert.Equal(CreditsStateKind.Disabled, snapshot.Credits!.StateKind);
    }

    [Fact]
    public void ExtraUsage_ParsesAllFields_FromCanonicalShape()
    {
        // The extra_usage tier (the prepaid-overage block) decodes its four fields. Covers the
        // ParseExtraUsage path the resolver/credits derivation does not otherwise exercise (U12).
        const string json = """
        {
          "extra_usage": {
            "is_enabled": true,
            "monthly_limit": 5000,
            "used_credits": 1234.5,
            "utilization": 24.69
          }
        }
        """;
        var response = UsageResponseParser.Parse(json);
        Assert.NotNull(response.ExtraUsage);
        var e = response.ExtraUsage!;
        Assert.True(e.IsEnabled);
        Assert.Equal(5000d, e.MonthlyLimit!.Value, 3);
        Assert.Equal(1234.5, e.UsedCredits!.Value, 3);
        Assert.Equal(24.69, e.Utilization!.Value, 3);
    }

    [Fact]
    public void ExtraUsage_StringTypedIsEnabled_DegradesToNull_NotThrow()
    {
        // A string-typed is_enabled is not a real bool, so the tolerant reader yields null rather than
        // throwing the decode (KTD1). The block still parses; only the bad field degrades.
        const string json = """
        { "extra_usage": { "is_enabled": "yes", "monthly_limit": 100 } }
        """;
        var response = UsageResponseParser.Parse(json);
        Assert.NotNull(response.ExtraUsage);
        Assert.Null(response.ExtraUsage!.IsEnabled); // "yes" is not a bool -> null, not a throw
        Assert.Equal(100d, response.ExtraUsage.MonthlyLimit!.Value, 3);
    }

    [Fact]
    public void NumericString_Utilization_IsParsed()
    {
        // The Mac uses try? decode(Double) which does not coerce strings, but the brainstorm shows
        // the API sometimes string-wraps numerics; the lenient reader accepts a numeric string.
        const string json = """{ "seven_day": { "utilization": "40" } }""";
        var snapshot = UsageSnapshotResolver.Resolve(UsageResponseParser.Parse(json), null);
        Assert.Equal(60, snapshot.WeeklyRemaining);
    }

    // MARK: - Credits / spend derivation

    [Fact]
    public void Credits_EnabledSpend_ConvertsMinorToMajorOnce()
    {
        // KTD4: amount_minor / 10^exponent, done once. 1234 minor at exponent 2 = 12.34 major.
        const string json = """
        {
          "spend": {
            "enabled": true,
            "percent": 42.5,
            "used":  { "amount_minor": 1234, "currency": "USD", "exponent": 2 },
            "limit": { "amount_minor": 5000, "currency": "USD", "exponent": 2 }
          }
        }
        """;
        var snapshot = UsageSnapshotResolver.Resolve(UsageResponseParser.Parse(json), null);
        Assert.NotNull(snapshot.Credits);
        var c = snapshot.Credits!;
        Assert.Equal(CreditsStateKind.Enabled, c.StateKind);
        Assert.Equal(12.34, c.Spent, 3);
        Assert.Equal(50.0, c.SpendLimit!.Value, 3);
        Assert.Equal(42.5, c.SpendPercent, 3);
        Assert.Equal("USD", c.SpendCurrency);
    }

    [Fact]
    public void Credits_DisabledSpend_CarriesReason()
    {
        const string json = """
        { "spend": { "enabled": false, "disabled_reason": "paused_by_admin" } }
        """;
        var snapshot = UsageSnapshotResolver.Resolve(UsageResponseParser.Parse(json), null);
        Assert.NotNull(snapshot.Credits);
        Assert.Equal(CreditsStateKind.Disabled, snapshot.Credits!.StateKind);
        Assert.Equal("paused_by_admin", snapshot.Credits.DisabledReason);
    }

    [Fact]
    public void Credits_SpendPercent_IsUncapped()
    {
        // KTD7: percent can exceed 100; the value is preserved (the bar clamps at display).
        const string json = """{ "spend": { "enabled": true, "percent": 137.0 } }""";
        var snapshot = UsageSnapshotResolver.Resolve(UsageResponseParser.Parse(json), null);
        Assert.Equal(137.0, snapshot.Credits!.SpendPercent, 3);
    }

    [Fact]
    public void Credits_PrepaidBalance_ShownWhenPositive_Independent_OfSpend()
    {
        // No spend object, but a positive prepaid balance: balance still shows. cents/100 = major.
        var credits = new Credits { Amount = 2500, Currency = "EUR" };
        var snapshot = UsageSnapshotResolver.Resolve(UsageResponseParser.Parse("{}"), credits);
        Assert.NotNull(snapshot.Credits);
        Assert.Equal(CreditsStateKind.None, snapshot.Credits!.StateKind);
        Assert.Equal(25.0, snapshot.Credits.BalanceMajor!.Value, 3);
        Assert.Equal("EUR", snapshot.Credits.BalanceCurrency);
    }

    [Fact]
    public void Credits_ZeroOrNegativeBalance_NotShown()
    {
        var zero = UsageSnapshotResolver.Resolve(UsageResponseParser.Parse("{}"),
            new Credits { Amount = 0 });
        Assert.Null(zero.Credits);

        var negative = UsageSnapshotResolver.Resolve(UsageResponseParser.Parse("{}"),
            new Credits { Amount = -100 });
        Assert.Null(negative.Credits);
    }

    [Fact]
    public void Credits_Null_WhenNoSpendAndNoBalance()
    {
        var snapshot = UsageSnapshotResolver.Resolve(UsageResponseParser.Parse("{}"), null);
        Assert.Null(snapshot.Credits);
    }

    [Fact]
    public void Credits_EnabledSpend_PlusBalance_BothPresent()
    {
        const string json = """{ "spend": { "enabled": true, "percent": 10 } }""";
        var credits = new Credits { Amount = 1000, Currency = "USD" };
        var snapshot = UsageSnapshotResolver.Resolve(UsageResponseParser.Parse(json), credits);
        Assert.Equal(CreditsStateKind.Enabled, snapshot.Credits!.StateKind);
        Assert.Equal(10.0, snapshot.Credits.BalanceMajor!.Value, 3);
    }

    [Fact]
    public void Money_ToMajor_DefaultsExponentTo2()
    {
        // When exponent is absent, default to 2 (cents), matching the Mac.
        var money = new Money { AmountMinor = 999 };
        Assert.Equal(9.99, money.ToMajor(), 3);
    }
}

/// <summary>
/// Usage answers and the limits the app may show for each. They are what people published in the issues
/// of other tools, cut down to the fields the app reads, and the ones the Mac tests use. Claude has no
/// documentation for this answer, so these are the only record of what an account without a limit gets.
/// </summary>
internal static class UsageAnswers
{
    public const string None = "none";
    public const string WeeklyOnly = "weekly only";
    public const string Both = "both";

    public const string Enterprise = "Enterprise seat billed by use";
    public const string NoFiveHourLimit = "no 5-hour limit";
    public const string IdleFiveHourWindow = "idle 5-hour window";
    public const string OnlyAModel = "only a model's number";
    public const string WeekWithoutANumber = "week without a number";

    private const string Reset = "\"resets_at\": \"2026-11-08T07:00:00.670832+00:00\"";

    private static readonly Dictionary<string, (string Shown, string Json)> All = new()
    {
        // Neither window and no entry in the list.
        [Enterprise] = (None, """
            { "five_hour": null, "seven_day": null, "seven_day_opus": null, "seven_day_sonnet": null, "limits": [],
              "extra_usage": { "is_enabled": true, "monthly_limit": 10000, "used_credits": 9, "utilization": 0.09, "disabled_reason": null },
              "spend": { "used": { "amount_minor": 9, "currency": "USD", "exponent": 2 },
                         "limit": { "amount_minor": 10000, "currency": "USD", "exponent": 2 },
                         "percent": 0, "severity": "normal", "enabled": true, "disabled_reason": null } }
            """),
        ["Enterprise seat near its spend limit"] = (None, """
            { "five_hour": null, "seven_day": null, "limits": [],
              "spend": { "used": { "amount_minor": 40000, "currency": "USD", "exponent": 2 },
                         "limit": { "amount_minor": 50000, "currency": "USD", "exponent": 2 }, "percent": 80 } }
            """),
        ["Team member without a seat"] = (None, """
            { "five_hour": null, "seven_day": null, "limits": [],
              "extra_usage": { "is_enabled": false, "disabled_reason": "unassigned_seat" } }
            """),
        ["Free account"] = (None, """{ "five_hour": null, "seven_day": null }"""),
        ["nothing at all"] = (None, "{}"),
        [OnlyAModel] = (None, """{ "five_hour": null, "seven_day": null, "seven_day_opus": { "utilization": 80 } }"""),

        // The week was read, and nothing mentions a 5-hour limit.
        [NoFiveHourLimit] = (WeeklyOnly, $$"""
            { "five_hour": null, "seven_day": { "utilization": 95, {{Reset}} }, "seven_day_opus": null, "seven_day_sonnet": null,
              "limits": [
                { "kind": "weekly_all", "group": "weekly", "percent": 95, "is_active": true, {{Reset}}, "scope": null },
                { "kind": "weekly_scoped", "group": "weekly", "percent": 21, "is_active": false, {{Reset}},
                  "scope": { "model": { "display_name": "Fable", "id": null }, "surface": null } } ],
              "pace": null }
            """),
        ["no 5-hour limit, first day of the week"] = (WeeklyOnly, $$"""
            { "five_hour": null, "seven_day": { "utilization": 1.0, "utilization_precise": 0.3, {{Reset}} },
              "limits": [
                { "kind": "weekly_all", "percent": 1, {{Reset}}, "scope": null, "is_active": true, "percent_precise": 0.3 },
                { "kind": "weekly_scoped", "percent": 0, "scope": { "model": { "display_name": "Fable" } }, "is_active": false } ] }
            """),
        ["no 5-hour limit, older answer"] = (WeeklyOnly, $$"""{ "five_hour": null, "seven_day": { "utilization": 30, {{Reset}} } }"""),
        ["no 5-hour limit, empty list"] = (WeeklyOnly, """{ "five_hour": null, "seven_day": { "utilization": 40 }, "limits": [] }"""),

        // The list has the 5-hour limit. An idle window has nothing used and no reset time.
        ["idle session in the list"] = (Both, $$"""
            { "five_hour": null,
              "limits": [ { "kind": "session", "percent": 0, "resets_at": null, "is_active": false }, { "kind": "weekly_all", "percent": 40, {{Reset}} } ] }
            """),
        ["session in the list without a percentage"] = (Both, """
            { "limits": [ { "kind": "session", "percent": null }, { "kind": "weekly_all", "percent": 40 } ] }
            """),

        // The 5-hour window is there, with or without numbers.
        [IdleFiveHourWindow] = (Both, $$"""{ "five_hour": { "utilization": 0.0, "resets_at": null }, "seven_day": { "utilization": 100, {{Reset}} } }"""),
        ["5-hour window without a week"] = (Both, $$"""{ "five_hour": { "utilization": 30, {{Reset}} }, "seven_day": null, "limits": [] }"""),
        ["Mac fixture, older answer"] = (Both, RepoFixtures.Read("usage_full.json")),
        ["Mac fixture, list of limits"] = (Both, RepoFixtures.Read("usage_limits_spend.json")),
        ["Mac fixture, windows without numbers"] = (Both, RepoFixtures.Read("usage_nil_fields.json")),

        // Something is there, but not the week. A half-read answer must not change the layout.
        [WeekWithoutANumber] = (Both, """{ "five_hour": null, "seven_day": { "utilization": null, "resets_at": null } }"""),
        ["list without the week"] = (Both, """
            { "five_hour": null, "seven_day": null, "limits": [ { "kind": "weekly_scoped", "percent": 20, "scope": { "model": { "display_name": "Opus" } } } ] }
            """),
    };

    public static IEnumerable<object[]> Names() => All.Keys.Select(name => new object[] { name });

    /// The limits the app may show for an answer: none, weekly only, or both.
    public static string Expected(string name) => All[name].Shown;

    /// The answer as Claude sends it.
    public static string Json(string name) => All[name].Json;

    /// The answer as the app reads it.
    public static UsageSnapshot Read(string name) =>
        UsageSnapshotResolver.Resolve(UsageResponseParser.Parse(Json(name)), credits: null);
}
