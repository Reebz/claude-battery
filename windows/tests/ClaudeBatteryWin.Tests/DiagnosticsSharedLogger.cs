using ClaudeBatteryWin.Services;
using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// The test classes that install their own app-wide diagnostics logger, or that make code emit
/// into whatever logger is installed, share this collection so xUnit never runs them at the same
/// time.
///
/// <c>DiagnosticsLogger.SetShared</c> is one static slot for the whole process. Two classes running
/// in parallel means one class's milestone lands in the other's file, and the test that counts its
/// own records fails for a reason that has nothing to do with the code under test.
/// </summary>
[CollectionDefinition(Name)]
public sealed class DiagnosticsSharedLogger
{
    public const string Name = "diagnostics-shared-logger";
}

/// <summary>
/// The app-wide log for one test, which keeps what this test's own calls write, before the redactor sees
/// it. Other tests run at the same time and write to the same app-wide log. A test class that uses this
/// belongs to the <see cref="DiagnosticsSharedLogger"/> collection.
/// </summary>
internal sealed class RecordingLog : IDiagnosticsLogger, IDisposable
{
    private readonly AsyncLocal<bool> _isThisTest = new() { Value = true };
    private readonly List<(string Kind, string Text)> _records = new();

    public RecordingLog() => DiagnosticsLogger.SetShared(this);

    public void Dispose() => DiagnosticsLogger.SetShared(null);

    public IEnumerable<string> Kinds => _records.Select(r => r.Kind);

    /// Everything in each record of one kind, as "key: value, key: value".
    public string[] Records(string kind) => _records.Where(r => r.Kind == kind).Select(r => r.Text).ToArray();

    public void EmitMilestone(string kind, Func<IDictionary<string, object?>> payload)
    {
        if (_isThisTest.Value)
        {
            _records.Add((kind, string.Join(", ", payload().Select(field => $"{field.Key}: {field.Value ?? "null"}"))));
        }
    }

    public void Flush()
    {
    }

    public string? CurrentSessionFilePath => null;
}
