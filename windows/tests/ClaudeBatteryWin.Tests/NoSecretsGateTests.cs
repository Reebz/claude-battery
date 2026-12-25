using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// Build-failing source scan (U19/#17), the cheaper of the two redaction gates. The expensive one is
/// <see cref="NoSecretsExportGateTests"/>, which runs the real logger and exporter end to end; this
/// one catches a leak the moment it is typed, in any sink, without running anything.
/// Source-scans every production .cs file and fails if any logging/diagnostics sink call interpolates
/// a secret-bearing value (a sessionKey, the full cookie header, or a captured cookie value), or puts
/// somebody's name or a URL in a diagnostics record. A value that is copied into a local variable or
/// built in another method first is out of its sight; the end-to-end gate covers those. This is
/// the cross-sink safety net: the per-class runtime test only proves ClaudeApi does not leak, whereas
/// a future DEBUG-build leak in ANY service (AccountStore, AuthManager, LoginWindow, ...) would fail
/// CI here. Cheap, runs without WinRT, and is itself tested (the detector flags planted leaks).
/// </summary>
public class NoSecretsGateTests
{
    [Fact]
    public void NoLogSinkInterpolatesASecret_AcrossAllProductionSources()
    {
        var offenders = new List<string>();

        foreach (var root in ScanRoots())
        {
            foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                var lines = File.ReadAllLines(file);
                offenders.AddRange(LeaksIn(lines).Select(i => $"{Path.GetFileName(file)}:{i + 1}: {lines[i].Trim()}"));
            }
        }

        Assert.True(
            offenders.Count == 0,
            "A logging sink interpolates a secret. Log a status/shape, never the value:\n"
                + string.Join("\n", offenders));
    }

    [Fact]
    public void Detector_FlagsPlantedLeaks_AndPassesRedactedLogs()
    {
        // Obvious leak forms MUST be flagged.
        Assert.True(LineLogsSecret("Debug.WriteLine($\"cookie={cookie.Value}\");"));
        Assert.True(LineLogsSecret("DebugLog($\"sessionKey={key}\");"));
        Assert.True(LineLogsSecret("Debug.WriteLine($\"header={account.AllCookieHeader}\");"));
        // Clipboard is a sink too (a diagnostics "copy" must never carry a secret) (U10).
        Assert.True(LineLogsSecret("Clipboard.SetText($\"cookie={cookie.Value}\");"));
        Assert.True(LineLogsSecret("Clipboard.SetDataObject($\"sessionKey={key}\");"));

        // The U2 sinks: a planted secret in any of them fails the build the same way.
        Assert.True(LineLogsSecret("_diagnostics.EmitMilestone(\"probe\", () => new Dictionary<string, object?> { [\"k\"] = sessionKey });"));
        Assert.True(LineLogsSecret("WriteCrashLog($\"sessionKey={key}\", ex);"));
        Assert.True(LineLogsSecret("File.AppendAllText(path, $\"cookie={cookie.Value}\");"));
        Assert.True(LineLogsSecret("LogsExporter.WriteArchive(sessionKey, destination);"));

        // Redacted status logs and non-sink lines MUST NOT be flagged.
        Assert.False(LineLogsSecret("DebugLog($\"Unexpected HTTP status: {status}\");"));
        Assert.False(LineLogsSecret("Debug.WriteLine(\"Session cookie captured\");"));
        Assert.False(LineLogsSecret("// the cookie.Value is never logged"));
        Assert.False(LineLogsSecret("_pendingSessionKey = sessionCookie.Value;")); // assignment, not a sink
        // A Clipboard copy of an already-redacted log box is a sink with no secret token: not flagged.
        Assert.False(LineLogsSecret("Clipboard.SetText(LogBox.Text);"));
        // A milestone that carries a status or a host, not a value, is the shape producers must use.
        Assert.False(LineLogsSecret("_diagnostics.EmitMilestone(\"nav-decision\", () => Payload((\"host\", host)));"));
        Assert.False(LineLogsSecret("File.AppendAllText(path, FormatCrashEntry(now, version, source, ex));"));
    }

    [Fact]
    public void Detector_ReadsAWholeCall_HoweverManyLinesItHas()
    {
        // The shape of the app's own records: the value stands lines below the name of the sink.
        Assert.Equal(new[] { 1 }, LeaksIn(new[]
        {
            "LoginState = LoginState.SigningIn;",
            "_diagnostics.EmitMilestone(\"captured :)\", () => new Dictionary<string, object?>",
            "{",
            "    [\"domain\"] = session.Domain, // the host (never more",
            "    [\"value\"] = session.Value,",
            "});",
        }));
        Assert.Equal(new[] { 0 }, LeaksIn(new[]
        {
            "(_diagnostics ?? DiagnosticsLogger.Shared).EmitMilestone(",
            "    PollFailedKind,",
            "    () => Payload(account.SessionKey));",
        }));

        // What stands after the call, or in a comment inside it, is not logged.
        Assert.Empty(LeaksIn(new[]
        {
            "DebugLog(\"Session cookie captured\");",
            "_pendingSessionKey = sessionCookie.Value;",
        }));
        Assert.Empty(LeaksIn(new[]
        {
            "Run(() => logger.EmitMilestone(\"probe\",",
            "    // never the cookie's .Value",
            "    () => Payload(status)),",
            "    sessionKey);",
        }));
    }

    [Theory]
    [InlineData("[\"who\"] = account.Email,")]
    [InlineData("[\"org\"] = account.OrganizationId,")]
    [InlineData("[\"org\"] = organization.DisplayName,")]
    [InlineData("[\"org\"] = organization.Name,")]
    [InlineData("[\"org\"] = chosenOrg.Uuid,")]
    [InlineData("[\"account\"] = account.Nickname,")]
    [InlineData("[\"page\"] = url,")]
    [InlineData("[\"page\"] = e.Uri,")]
    [InlineData("[\"error\"] = refusal.Message,")]
    public void Detector_FlagsARecordThatSaysWhoOrWhere(string field)
    {
        // The redactor cannot tell an organization's name or a company's proxy from any other word.
        Assert.Equal(new[] { 0 }, LeaksIn(new[]
        {
            "_diagnostics.EmitMilestone(\"nav-failed\", () => new Dictionary<string, object?>",
            "{",
            "    " + field,
            "});",
        }));
    }

    [Fact]
    public void ScanRoots_IncludesSpikesTree_SoHarnessLeaksAreCaught()
    {
        // U10 scope: the gate must walk the throwaway spikes/ tree, not just src/, so a secret leak in
        // a spike harness (which replays real cookies) fails CI the same way a production leak does.
        var hasSpikes = false;
        foreach (var root in ScanRoots())
        {
            var normalized = root.Replace('\\', '/');
            if (normalized.EndsWith("/spikes", StringComparison.Ordinal)
                || normalized.Contains("/spikes/", StringComparison.Ordinal))
            {
                hasSpikes = true;
            }
        }

        Assert.True(hasSpikes, "the redaction gate must scan the spikes/ tree (U10)");
    }

    /// <summary>The lines where a call starts that logs a secret, counted from 0.</summary>
    private static List<int> LeaksIn(string[] lines) =>
        Enumerable.Range(0, lines.Length).Where(i => LineLogsSecret(CallStartingAt(lines, i))).ToList();

    /// <summary>
    /// The line itself, and when a sink call on it goes on, the rest of that call without its comment
    /// lines. Every record the app writes has its values below the line that names the sink.
    /// </summary>
    private static string CallStartingAt(string[] lines, int start)
    {
        var sink = SinkIn(lines[start]);
        if (sink < 0 || IsComment(lines[start]))
        {
            return lines[start];
        }

        var call = new StringBuilder(lines[start]);
        var open = OpenAfter(lines[start][sink..], openBefore: 0);
        for (var i = start + 1; open > 0 && i < lines.Length; i++)
        {
            if (!IsComment(lines[i]))
            {
                call.Append('\n').Append(lines[i]);
                open = OpenAfter(lines[i], open);
            }
        }
        return call.ToString();
    }

    /// How many parentheses are open after this code. One that was opened before the sink is not counted
    /// when it closes, and those in a text or a comment are not counted at all.
    private static int OpenAfter(string code, int openBefore)
    {
        var open = openBefore;
        foreach (var c in NotCode.Replace(code, string.Empty))
        {
            open = c switch { '(' => open + 1, ')' when open > 0 => open - 1, _ => open };
        }
        return open;
    }

    private static readonly Regex NotCode = new(@"""(\\.|[^""\\])*""|'(\\.|[^'\\])'|//.*");

    private static bool IsComment(string line) =>
        line.TrimStart().StartsWith("//", StringComparison.Ordinal)
        || line.TrimStart().StartsWith("*", StringComparison.Ordinal);

    private static readonly string[] Sinks =
    {
        "Debug.WriteLine", "DebugLog(", "Trace.Write", "Console.Write", "logger.",
        // The clipboard is an egress sink: a diagnostics "copy" must never carry a secret (U10).
        "Clipboard.SetText", "Clipboard.SetDataObject",
        // U2 sinks: the diagnostics logger, the crash log, and the export writer all put text
        // somewhere a user can read or attach it.
        "EmitMilestone(", "WriteCrashLog(", "FormatCrashEntry(", "File.AppendAllText", "WriteArchive(",
    };

    /// Where the first sink on this line is named, or -1.
    private static int SinkIn(string line) =>
        Sinks.Select(sink => line.IndexOf(sink, StringComparison.OrdinalIgnoreCase)).Where(at => at >= 0)
            .DefaultIfEmpty(-1).Min();

    /// <summary>
    /// True when <paramref name="line"/> is a logging/diagnostics sink call that also references a
    /// secret-bearing value. Comments are excluded (they cannot emit at runtime). Conservative by
    /// design: a sink call that mentions a cookie value or session key fails the gate.
    /// </summary>
    private static bool LineLogsSecret(string line)
    {
        if (IsComment(line) || SinkIn(line) < 0)
        {
            return false;
        }

        var lower = line.ToLowerInvariant();
        return lower.Contains("sessionkey")
            || lower.Contains("cookieheader")
            || lower.Contains("capturedcookie")
            || ((lower.Contains("cookie") || lower.Contains("session")) && lower.Contains(".value"))
            || (lower.Contains("emitmilestone(") && SaysWhoOrWhere.IsMatch(line));
    }

    /// What a diagnostics record must not say, because the file is made to be attached to a public issue.
    /// An exception's message can quote any of it. The one message a record does carry is the text the
    /// sign-in window shows, which is the <c>value.Message</c> of the login state.
    private static readonly Regex SaysWhoOrWhere = new(
        @"(email\w*|nickname|displayname|organizationid|organizationname|org\w*\.name|uuid|ur[il]|(?<!\bvalue)\.message)\b",
        RegexOptions.IgnoreCase);

    /// <summary>
    /// The roots the gate scans: the production source tree AND the throwaway <c>spikes/</c> tree (a
    /// spike harness project-references production code and replays real cookies, so it must honor the
    /// same redaction discipline) (U10). The spikes root is a sibling of <c>src</c> under
    /// <c>windows/</c>; it is included only when present (it is absent in some checkouts).
    /// </summary>
    private static IEnumerable<string> ScanRoots()
    {
        var srcDir = FindSourceDir();                 // .../windows/src/ClaudeBatteryWin
        yield return srcDir;

        var windowsRoot = new DirectoryInfo(srcDir).Parent?.Parent; // .../windows
        if (windowsRoot is not null)
        {
            var spikes = Path.Combine(windowsRoot.FullName, "spikes");
            if (Directory.Exists(spikes))
            {
                yield return spikes;
            }
        }
    }

    /// <summary>
    /// Locate <c>src/ClaudeBatteryWin</c> by walking up from the test output directory. Works on the CI
    /// runner (the repo is checked out) and a dev box; throws a clear error if the layout changed.
    /// </summary>
    private static string FindSourceDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "ClaudeBatteryWin");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException(
            "Could not locate src/ClaudeBatteryWin from " + AppContext.BaseDirectory);
    }
}
