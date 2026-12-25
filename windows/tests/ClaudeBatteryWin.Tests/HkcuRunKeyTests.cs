using ClaudeBatteryWin.Services;
using Microsoft.Win32;
using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// The registry side of launch-at-login, on a real registry. Every test gets a key of its own under
/// HKCU, laid out like the two that Windows has, and sets it up and checks it without the class under
/// test. The real Run key is never touched.
/// </summary>
public sealed class HkcuRunKeyTests : IDisposable
{
    private const string Name = "ClaudeBatteryWin";
    private const string Command = "\"C:\\Users\\u\\Claude Battery\\ClaudeBatteryWin.exe\"";

    /// <summary>What Task Manager writes when a program is switched off there.</summary>
    private static readonly byte[] SwitchedOff = { 3, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8 };

    private readonly string _root = @"Software\ClaudeBatteryWin.Tests-" + Guid.NewGuid().ToString("N");

    private string RunPath => _root + @"\Run";
    private string ApprovalPath => _root + @"\StartupApproved\Run";

    private HkcuRunKey NewKey() => new(RunPath, ApprovalPath);

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
        {
            Registry.CurrentUser.DeleteSubKeyTree(_root, throwOnMissingSubKey: false);
        }
    }

    private static void Store(string path, string name, object value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(path);
        key.SetValue(name, value);
    }

    private static object? Stored(string path, string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(path);
        return key?.GetValue(name);
    }

    [WindowsFact]
    public void AStoredCommand_IsPlainText_AndIsReadBack()
    {
        NewKey().SetValue(Name, Command);

        Assert.Equal(Command, Stored(RunPath, Name));
        using (var run = Registry.CurrentUser.OpenSubKey(RunPath))
        {
            Assert.Equal(RegistryValueKind.String, run!.GetValueKind(Name));
        }
        Assert.Equal(Command, NewKey().GetValue(Name));
    }

    [WindowsFact]
    public void RemovingTheCommand_LeavesTheOtherProgramsAlone()
    {
        Store(RunPath, Name, Command);
        Store(RunPath, "SomeoneElse", "other.exe");

        NewKey().DeleteValue(Name);

        Assert.Null(Stored(RunPath, Name));
        Assert.Equal("other.exe", Stored(RunPath, "SomeoneElse"));
    }

    [WindowsFact]
    public void TaskManagersRecord_IsReadFromItsOwnKey()
    {
        Store(RunPath, Name, Command);
        Store(ApprovalPath, Name, SwitchedOff);

        Assert.Equal(SwitchedOff, NewKey().GetApproval(Name));
    }

    [WindowsFact]
    public void ClearingTaskManagersRecord_RemovesThatRecordAndNothingElse()
    {
        Store(RunPath, Name, Command);
        Store(ApprovalPath, Name, SwitchedOff);
        Store(ApprovalPath, "SomeoneElse", SwitchedOff);

        NewKey().ClearApproval(Name);

        Assert.Null(Stored(ApprovalPath, Name));
        Assert.Equal(SwitchedOff, (byte[]?)Stored(ApprovalPath, "SomeoneElse"));
        Assert.Equal(Command, Stored(RunPath, Name));
    }

    [WindowsFact]
    public void KeysThatAreNotThere_ReadAsNothing_AndClearingThemIsNoError()
    {
        var key = NewKey();

        Assert.Null(key.GetValue(Name));
        Assert.Null(key.GetApproval(Name));
        key.DeleteValue(Name);
        key.ClearApproval(Name);
    }
}
