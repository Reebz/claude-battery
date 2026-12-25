using System.IO;
using ClaudeBatteryWin.Services;
using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// The app holds the DLLs that the single-file exe unpacks to the temp folder, so that a cleaner
/// cannot delete them while they are still needed. Each test gets its own folder, laid out like a real
/// one: the unpacked DLLs in one place, the exe in another.
/// </summary>
public sealed class ExtractedNativeFilesTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "cbw-extracted-tests", Guid.NewGuid().ToString("N"));
    private List<FileStream> _held = new();

    private string Unpacked => Path.Combine(_root, "unpacked");
    private string AppFolder => Path.Combine(_root, "app");

    public void Dispose()
    {
        _held.ForEach(file => file.Dispose());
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

    private static string AddFile(params string[] path)
    {
        var file = Path.Combine(path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "native code");
        return file;
    }

    /// <summary>Whether another handle is open on the file: an exclusive open is then refused.</summary>
    private static bool IsHeld(string file)
    {
        try
        {
            using var exclusive = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    [Fact]
    public void EveryUnpackedDll_IsHeld_IncludingTheOnesInSubfolders()
    {
        var graphics = AddFile(Unpacked, "wpfgfx_cor3.dll");
        var signIn = AddFile(Unpacked, "runtimes", "win-x64", "native", "WebView2Loader.dll");

        _held = ExtractedNativeFiles.Hold(Unpacked + Path.DirectorySeparatorChar, AppFolder);

        Assert.True(IsHeld(graphics));
        Assert.True(IsHeld(signIn));
    }

    [Fact]
    public void ADllBesideTheExe_IsLeftFree_SoAnUpdateCanReplaceIt()
    {
        var besideTheExe = AddFile(AppFolder, "WebView2Loader.dll");
        var unpacked = AddFile(Unpacked, "WebView2Loader.dll");

        // The host lists folders with a trailing separator; the app folder must match without one too.
        var folders = string.Join(Path.PathSeparator, AppFolder + Path.DirectorySeparatorChar, Unpacked);
        _held = ExtractedNativeFiles.Hold(folders, AppFolder);

        Assert.False(IsHeld(besideTheExe));
        Assert.True(IsHeld(unpacked));
    }

    [Fact]
    public void AMissingFolder_DoesNotStopTheNextOneBeingHeld()
    {
        var unpacked = AddFile(Unpacked, "WebView2Loader.dll");

        _held = ExtractedNativeFiles.Hold(
            string.Join(Path.PathSeparator, Path.Combine(_root, "gone"), Unpacked), AppFolder);

        Assert.True(IsHeld(unpacked));
    }

    [Fact]
    public void ARunThatUnpackedNothing_HoldsNothing()
    {
        _held = ExtractedNativeFiles.Hold(null, AppFolder);

        Assert.Empty(_held);
    }

    /// <summary>Skipped elsewhere, because only Windows refuses to delete a file that is open.</summary>
    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows())
            {
                Skip = "Windows only";
            }
        }
    }

    [WindowsFact]
    public void AHeldDll_CannotBeDeletedButCanStillBeRead()
    {
        var unpacked = AddFile(Unpacked, "WebView2Loader.dll");
        _held = ExtractedNativeFiles.Hold(Unpacked, AppFolder);

        Assert.Throws<IOException>(() => File.Delete(unpacked));
        Assert.Equal("native code", File.ReadAllText(unpacked)); // Windows can still load it
    }
}
