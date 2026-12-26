using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Interop;
using ClaudeBatteryWin.Views;
using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// The sign-in window's own cards. The browser is a separate child window that Windows paints over
/// anything WPF draws in the same place, so a card can only be seen while the browser is hidden.
///
/// These pin the switch between the two. Nothing in a test run shows what was painted: the
/// smoke-launch job's <c>sign-in-card</c> picture is the check for that.
/// </summary>
public sealed class LoginWindowTests
{
    /// <summary>
    /// The constructor posts the browser start to the current context. Dropping that post keeps the
    /// test from starting a real browser and writing a profile folder.
    /// </summary>
    private sealed class DropsPostedWork : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }
    }

    private static LoginWindow NewWindowWithoutABrowser()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DropsPostedWork());
        try
        {
            return new LoginWindow();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [WpfFact]
    public void AnError_HidesTheBrowserUntilTheCardIsGone()
    {
        var window = NewWindowWithoutABrowser();

        window.ShowError("Connection error. Please try again.");

        Assert.Equal(Visibility.Hidden, window.WebView.Visibility);
        Assert.Equal(Visibility.Visible, window.ErrorOverlay.Visibility);
        Assert.Equal("Connection error. Please try again.", window.ErrorMessageText.Text);

        window.HideOverlays();

        Assert.Equal(Visibility.Visible, window.WebView.Visibility);
    }

    [WpfFact]
    public void FinishingSignIn_HidesTheBrowserUntilTheCardIsGone()
    {
        var window = NewWindowWithoutABrowser();

        window.ShowSigningInOverlay();

        Assert.Equal(Visibility.Hidden, window.WebView.Visibility);
        Assert.Equal(Visibility.Visible, window.SigningInOverlay.Visibility);

        // A sign-in that then fails goes straight from one card to the other.
        window.ShowError("Connection error. Please try again.");
        Assert.Equal(Visibility.Hidden, window.WebView.Visibility);
        Assert.Equal(Visibility.Collapsed, window.SigningInOverlay.Visibility);

        window.HideOverlays();
        Assert.Equal(Visibility.Visible, window.WebView.Visibility);
    }

    [WpfFact]
    public void AnErrorWhileTheUserIsInAnotherWindow_HasTryAgainReadyWhenTheyComeBack()
    {
        var window = NewWindowWithoutABrowser();
        try
        {
            window.ShowError("Connection error. Please try again."); // not shown yet, so not the active window
            Assert.False(window.RetryButton.IsFocused);

            window.Show();
            // The message Windows sends when the user comes to the window. Showing it normally brings
            // that already, but Windows may refuse to activate a window that a test run opens.
            SendMessage(new WindowInteropHelper(window).Handle, WM_ACTIVATE, WA_ACTIVE, IntPtr.Zero);

            Assert.True(window.RetryButton.IsFocused);
        }
        finally
        {
            window.Dispose();
            window.Close(); // Dispose closes only a window that has finished loading
        }
    }

    [WpfFact]
    public async Task TheBrowserHasItsNameOnceItIsUp_AndWhenItsProcessEnds_TheWindowCanStillShowTheCardAndClose()
    {
        // A real browser. It opens no page, so it asks claude.ai nothing.
        var window = new LoginWindow();
        var reported = new TaskCompletionSource<string>();
        window.InitFailed += message => reported.TrySetResult(message);
        try
        {
            window.Show();
            for (var i = 0; i < 300 && window.UserAgent is null && !reported.Task.IsCompleted; i++)
            {
                await Task.Delay(100);
            }
            // Its name is known before it opens a page, so no session can be found without it.
            Assert.StartsWith("Mozilla/5.0", window.UserAgent);

            using (var browser = Process.GetProcessById((int)window.WebView.CoreWebView2.BrowserProcessId))
            {
                browser.Kill();
            }

            var message = await reported.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal("The sign-in browser stopped working. Please try again.", message);
            window.ShowError(message);
            Assert.Equal(Visibility.Visible, window.ErrorOverlay.Visibility);
        }
        finally
        {
            window.Dispose();
            window.Close(); // Dispose closes only a window that has finished loading
        }
    }

    [WpfFact]
    public async Task TheSessionIsGoneFromTheBrowserOnceItsDeletionHasEnded()
    {
        // A real browser. It opens no page, so it asks claude.ai nothing.
        var window = new LoginWindow();
        try
        {
            window.Show();
            for (var i = 0; i < 300 && window.UserAgent is null; i++)
            {
                await Task.Delay(100);
            }
            var cookies = window.WebView.CoreWebView2.CookieManager;
            async Task<string[]> InTheBrowserAsync() => (await cookies.GetCookiesAsync(null))
                .Select(c => $"{c.Name} of {c.Domain}").Order(StringComparer.Ordinal).ToArray();
            foreach (var (name, domain) in new[]
            {
                // Two of the session, with the domain claude.ai gives them. The others have to stay.
                ("sessionKey", ".claude.ai"), ("sessionKeyV2", ".claude.ai"),
                ("cf_clearance", ".claude.ai"), ("sessionKey", ".example.com"),
            })
            {
                var cookie = cookies.CreateCookie(name, "invented", domain, "/");
                cookie.IsSecure = true;
                cookie.IsHttpOnly = true;
                cookies.AddOrUpdateCookie(cookie);
            }
            for (var i = 0; i < 100 && (await InTheBrowserAsync()).Length < 4; i++)
            {
                await Task.Delay(100);
            }
            Assert.Equal(4, (await InTheBrowserAsync()).Length);

            var left = await window.DeleteClaudeCookiesAsync(new[] { "sessionKey", "sessionKeyV2" }, default);

            Assert.Empty(left!);
            Assert.Equal(new[] { "cf_clearance of .claude.ai", "sessionKey of .example.com" }, await InTheBrowserAsync());
        }
        finally
        {
            window.Dispose();
            window.Close(); // Dispose closes only a window that has finished loading
        }
    }

    [WpfFact]
    public async Task APageThatDoesNotLoad_IsReportedWithTheNameOfTheError_AndTheStatusWhenAnAnswerCame()
    {
        // A real browser. The page is on this PC, so it asks claude.ai nothing.
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var page = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/";
        _ = AnswerWith403Async(server);

        var window = new LoginWindow();
        var failures = Channel.CreateUnbounded<(string Error, int Status)>();
        window.PageLoadFailed += (error, status) => failures.Writer.TryWrite((error, status));
        async Task<(string Error, int Status)> NextFailureAsync() =>
            await failures.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60));
        try
        {
            window.Show();
            window.Navigate(page); // waits for the browser to be up
            Assert.Equal(403, (await NextFailureAsync()).Status);

            // A name that can never exist (.invalid is reserved for that). A refused connection would not do:
            // WebView2 calls that one "Unknown".
            window.Navigate("http://claude-battery.invalid/");
            var (error, status) = await NextFailureAsync();
            Assert.Equal(0, status);
            Assert.Equal("HostNameNotResolved", error);
        }
        finally
        {
            server.Stop();
            window.Dispose();
            window.Close(); // Dispose closes only a window that has finished loading
        }
    }

    /// Refuses every request until the listener stops. The browser opens spare connections too.
    private static async Task AnswerWith403Async(TcpListener server)
    {
        async Task AnswerAsync(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                if (await stream.ReadAsync(new byte[8192]) > 0)
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        "HTTP/1.1 403 Forbidden\r\nContent-Type: text/html\r\nContent-Length: 13\r\nConnection: close\r\n\r\n<html></html>"));
                }
            }
        }

        try
        {
            while (true)
            {
                _ = AnswerAsync(await server.AcceptTcpClientAsync());
            }
        }
        catch (Exception) when (!server.Server.IsBound)
        {
            // Stopped by the test.
        }
    }

    private const int WM_ACTIVATE = 0x0006;
    private static readonly IntPtr WA_ACTIVE = new(1);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
}
