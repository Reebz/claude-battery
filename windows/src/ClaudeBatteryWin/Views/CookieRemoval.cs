namespace ClaudeBatteryWin.Views;

/// <summary>
/// Deletes cookies from a browser and ends only once they are gone.
///
/// WebView2 deletes a cookie by sending a message to its browser process, and says neither when that is
/// done nor whether it found one. A page opened right after it can still be sent the old cookie. Only
/// another read shows that it is gone, so this reads, deletes what it found and reads again.
/// </summary>
internal static class CookieRemoval
{
    /// Between two reads, so that a cookie that cannot be deleted does not keep the browser busy.
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(20);

    /// <param name="read">Reads the cookies to delete, as the browser has them at that moment.</param>
    /// <param name="limit">When to give up. A browser that hangs or has ended may never answer.</param>
    /// <param name="cancellationToken">Once this is cancelled, nothing more is deleted.</param>
    /// <returns>The cookies the last answer still had, or null when there was no answer at all.</returns>
    public static async Task<IReadOnlyCollection<T>?> RunAsync<T>(
        Func<Task<IReadOnlyCollection<T>>> read, Action<T> delete, TimeSpan limit, CancellationToken cancellationToken)
    {
        IReadOnlyCollection<T>? left = null;
        using var timeUp = new CancellationTokenSource(limit);
        try
        {
            while (true)
            {
                left = await read().WaitAsync(timeUp.Token).ConfigureAwait(true);
                if (left.Count == 0)
                {
                    break;
                }

                cancellationToken.ThrowIfCancellationRequested();
                foreach (var cookie in left)
                {
                    delete(cookie);
                }

                await Task.Delay(Pause, timeUp.Token).ConfigureAwait(true);
            }
        }
        catch (Exception)
        {
            // The time is up, the browser has ended, or it was cancelled.
        }

        return left;
    }
}
