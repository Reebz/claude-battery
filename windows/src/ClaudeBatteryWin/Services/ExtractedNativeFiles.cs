using System.IO;

namespace ClaudeBatteryWin.Services;

/// <summary>
/// Stops a temp-file cleaner deleting the native DLLs that the single-file exe unpacks to
/// <c>%TEMP%\.net\ClaudeBatteryWin\&lt;id&gt;\</c> when it starts.
///
/// Several of them are not loaded until they are needed: WebView2Loader.dll at the first sign-in, and
/// wpfgfx_cor3.dll at the first window. Windows lets a cleaner such as Storage Sense delete a file
/// that nothing has open, and the exe only puts missing files back the next time it starts, so a
/// cleanup while the app sat in the tray broke sign-in, or the first tray click, for the rest of the
/// run. Windows refuses to delete a file that is open without <see cref="FileShare.Delete"/>.
/// </summary>
internal static class ExtractedNativeFiles
{
    /// <summary>Open every unpacked DLL and return the open files. The caller keeps them for the life
    /// of the process: closing one lets a cleaner delete it again.</summary>
    internal static List<FileStream> Hold() =>
        Hold(AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string, AppContext.BaseDirectory);

    internal static List<FileStream> Hold(string? searchDirectories, string appDirectory)
    {
        var held = new List<FileStream>();
        var notHeld = 0;
        var app = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDirectory));

        foreach (var entry in (searchDirectories ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry));
                if (string.Equals(directory, app, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(directory))
                {
                    continue; // files beside the exe are not temp files, and an update must be able to replace them
                }

                foreach (var file in Directory.EnumerateFiles(directory, "*.dll", SearchOption.AllDirectories))
                {
                    try
                    {
                        held.Add(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        notHeld++; // a virus scanner has it open, for one; the others can still be held
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Best effort: a folder that cannot be read must not stop the app from starting.
            }
        }

        if (notHeld > 0)
        {
            DiagnosticsLogger.Shared.EmitMilestone(
                "native-files-not-held", () => new Dictionary<string, object?> { ["count"] = notHeld });
        }

        return held;
    }
}
