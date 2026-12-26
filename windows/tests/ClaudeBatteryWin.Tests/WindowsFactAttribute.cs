using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>A test of something only Windows has or does. It is skipped everywhere else.</summary>
internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Windows only";
        }
    }
}
