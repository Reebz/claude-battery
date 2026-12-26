using System.Collections.Concurrent;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// The app's UI thread as an await sees it, one turn at a time. WPF gives every turn a synchronization
/// context of its own, so what follows an await always runs in a later turn, also when the awaited work has
/// ended in this one. A test runs those turns itself and puts what the user does between any two of them.
/// </summary>
internal sealed class DispatcherTurns
{
    private readonly BlockingCollection<Action> _waiting = new();

    public void Run(Action turn)
    {
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new Turn(_waiting));
        try
        {
            turn();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
    }

    /// Runs turns until this work has ended.
    public void RunUntil(Task ended)
    {
        while (!ended.IsCompleted)
        {
            RunNext();
        }
        ended.GetAwaiter().GetResult();
    }

    /// Runs the next turn. Waits for it when what it is about has not happened yet.
    public void RunNext() =>
        Run(_waiting.TryTake(out var next, TimeSpan.FromSeconds(30)) ? next : throw new TimeoutException("No turn came."));

    /// Runs every turn that is waiting now, and those they lead to.
    public void RunWaiting()
    {
        while (_waiting.TryTake(out var next))
        {
            Run(next);
        }
    }

    /// Adds a turn, from any thread.
    public void Post(Action turn) => _waiting.Add(turn);

    /// Whether the thread takes another turn within this time, asked from work that is still going on. It takes
    /// none while one of its turns does that work itself or waits for it.
    public bool TakesAnotherTurn(TimeSpan within)
    {
        var taken = new ManualResetEventSlim();
        Post(taken.Set);
        return taken.Wait(within);
    }

    private sealed class Turn(BlockingCollection<Action> waiting) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => waiting.Add(() => d(state));
    }
}
