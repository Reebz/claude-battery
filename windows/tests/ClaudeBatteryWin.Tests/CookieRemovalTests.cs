using System.Diagnostics;
using ClaudeBatteryWin.Views;
using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// The browser deletes a cookie some time after it was told to, and never says so. What follows, a page
/// that must open without the cookie, has to wait until a read no longer finds it.
/// </summary>
public sealed class CookieRemovalTests
{
    private static readonly TimeSpan LongEnough = TimeSpan.FromSeconds(30);

    /// A browser that has done what it was told only after a few more reads.
    private sealed class SlowBrowser(int readsUntilDeleted, params string[] cookies)
    {
        private readonly Dictionary<string, int> _deletedAtRead = new();

        public int Reads { get; private set; }

        public string[] Has { get; private set; } = cookies;

        public async Task<IReadOnlyCollection<string>> ReadAsync()
        {
            await Task.Yield();
            Reads++;
            Has = Has.Where(c => _deletedAtRead.GetValueOrDefault(c, int.MaxValue) > Reads).ToArray();
            return Has;
        }

        public void Delete(string cookie) => _deletedAtRead.TryAdd(cookie, Reads + readsUntilDeleted);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ItEndsOnlyOnceARead_FindsNothingToDelete(int readsUntilDeleted)
    {
        var browser = new SlowBrowser(readsUntilDeleted, "sessionKey", "sessionKeyV2");

        var left = await CookieRemoval.RunAsync(browser.ReadAsync, browser.Delete, LongEnough, default);

        Assert.Empty(left!);
        Assert.Empty(browser.Has);
        Assert.Equal(1 + readsUntilDeleted, browser.Reads);
    }

    [Fact]
    public async Task ABrowserWithNothingToDelete_IsReadOnceAndToldNothing()
    {
        var browser = new SlowBrowser(1);

        var left = await CookieRemoval.RunAsync(browser.ReadAsync, _ => Assert.Fail("Nothing to delete."), LongEnough, default);

        Assert.Empty(left!);
        Assert.Equal(1, browser.Reads);
    }

    [Theory]
    [InlineData("a cookie that stays", "sessionKey")]
    [InlineData("a browser that never answers", null)]
    [InlineData("a browser that ends before it answers", null)]
    [InlineData("a browser that ends after its first answer", "sessionKey")]
    [InlineData("a browser that ends as a cookie is deleted", "sessionKey")]
    public async Task ItGivesUp_AndSaysWhatTheLastAnswerStillHad(string trouble, string? stillThere)
    {
        var reads = 0;
        Task<IReadOnlyCollection<string>> ReadAsync() => trouble switch
        {
            "a browser that never answers" => new TaskCompletionSource<IReadOnlyCollection<string>>().Task,
            "a browser that ends before it answers" => throw new InvalidOperationException(),
            "a browser that ends after its first answer" when ++reads > 1 =>
                Task.FromException<IReadOnlyCollection<string>>(new InvalidOperationException()),
            _ => Task.FromResult<IReadOnlyCollection<string>>(new[] { "sessionKey" }),
        };
        void Delete(string cookie)
        {
            if (trouble == "a browser that ends as a cookie is deleted")
            {
                throw new InvalidOperationException();
            }
        }

        var took = Stopwatch.StartNew();
        var left = await CookieRemoval.RunAsync(ReadAsync, Delete, TimeSpan.FromMilliseconds(100), default).WaitAsync(LongEnough);

        Assert.Equal(stillThere, left?.Single());
        Assert.True(took.Elapsed < TimeSpan.FromSeconds(10), $"It took {took.Elapsed}.");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task OnceItIsCancelled_NothingMoreIsDeleted(int duringRead)
    {
        // The app has taken a new session while a read was on its way, and that read finds the new one too.
        using var cancel = new CancellationTokenSource();
        var reads = 0;
        var deletions = 0;
        Task<IReadOnlyCollection<string>> ReadAsync()
        {
            if (++reads == duringRead)
            {
                cancel.Cancel();
            }
            return Task.FromResult<IReadOnlyCollection<string>>(new[] { "sessionKey" });
        }

        await CookieRemoval.RunAsync(ReadAsync, _ => deletions++, LongEnough, cancel.Token).WaitAsync(LongEnough);

        Assert.Equal((duringRead, duringRead - 1), (reads, deletions));
    }
}
