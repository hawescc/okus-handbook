using System.Diagnostics;

namespace OkusHandbook;

internal enum OkusLane
{
    Search,
    Interactive,
    Background,
    Loading,
}

internal static class OkusWork
{
    private static readonly SemaphoreSlim SearchGate = new(1, 1);
    private static readonly SemaphoreSlim InteractiveGate = new(1, 1);
    private static readonly SemaphoreSlim BackgroundGate = new(1, 1);
    private static readonly SemaphoreSlim LoadingGate = new(1, 1);
    private static SemaphoreSlim backgroundBudget = new(DefaultBudget, DefaultBudget);
    private static CancellationTokenSource lifetime = new();
    private static long queued, started, completed, canceled, waitTicks, runTicks;

    public static int BackgroundBudget { get; private set; } = DefaultBudget;
    public static long QueueDepth => Interlocked.Read(ref queued);

    private static int DefaultBudget => Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    public static void Configure(int budget)
    {
        BackgroundBudget = budget <= 0 ? DefaultBudget : Math.Clamp(budget, 1, 8);
        backgroundBudget = new SemaphoreSlim(BackgroundBudget, BackgroundBudget);
    }

    public static void Reset()
    {
        var previous = Interlocked.Exchange(ref lifetime, new CancellationTokenSource());
        previous.Cancel();
    }

    public static Task Run(OkusLane lane, Action work) => Run(lane, _ => work(), CancellationToken.None);

    public static Task Run(OkusLane lane, Action<CancellationToken> work, CancellationToken token = default) =>
        Run(lane, ct => { work(ct); return true; }, token);

    public static Task<T> Run<T>(OkusLane lane, Func<T> work) =>
        Run(lane, _ => work(), CancellationToken.None);

    public static async Task<T> Run<T>(OkusLane lane, Func<CancellationToken, T> work, CancellationToken token = default)
    {
        var lifetimeToken = Volatile.Read(ref lifetime).Token;
        if (token.IsCancellationRequested)
        {
            Interlocked.Increment(ref canceled);
            throw new OperationCanceledException(token);
        }
        if (lifetimeToken.IsCancellationRequested)
        {
            Interlocked.Increment(ref canceled);
            throw new OperationCanceledException(lifetimeToken);
        }

        CancellationTokenSource? linked = null;
        var ct = lifetimeToken;
        if (token.CanBeCanceled)
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetimeToken);
            ct = linked.Token;
        }
        var gate = Gate(lane);
        var budget = backgroundBudget;
        bool gateHeld = false, budgetHeld = false;
        Interlocked.Increment(ref queued);
        long waitStart = Stopwatch.GetTimestamp();
        try
        {
            ct.ThrowIfCancellationRequested();
            await gate.WaitAsync(ct).ConfigureAwait(false);
            gateHeld = true;
            if (lane is OkusLane.Background or OkusLane.Loading)
            {
                await budget.WaitAsync(ct).ConfigureAwait(false);
                budgetHeld = true;
            }
            Interlocked.Add(ref waitTicks, Stopwatch.GetTimestamp() - waitStart);
            Interlocked.Increment(ref started);
            long runStart = Stopwatch.GetTimestamp();
            try
            {
                return await Task.Run(() => work(ct), ct).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Add(ref runTicks, Stopwatch.GetTimestamp() - runStart);
                Interlocked.Increment(ref completed);
            }
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref canceled);
            throw;
        }
        finally
        {
            if (budgetHeld) budget.Release();
            if (gateHeld) gate.Release();
            linked?.Dispose();
            Interlocked.Decrement(ref queued);
        }
    }

    public static string Stats()
    {
        long starts = Interlocked.Read(ref started);
        double wait = Interlocked.Read(ref waitTicks) * 1000.0 / Stopwatch.Frequency;
        double run = Interlocked.Read(ref runTicks) * 1000.0 / Stopwatch.Frequency;
        return $"background budget {BackgroundBudget}, queued {QueueDepth}, started {starts}, completed {Interlocked.Read(ref completed)}, " +
            $"canceled {Interlocked.Read(ref canceled)}, avg wait {(starts == 0 ? 0 : wait / starts):F1} ms, " +
            $"avg run {(starts == 0 ? 0 : run / starts):F1} ms";
    }

    private static SemaphoreSlim Gate(OkusLane lane) => lane switch
    {
        OkusLane.Search => SearchGate,
        OkusLane.Interactive => InteractiveGate,
        OkusLane.Background => BackgroundGate,
        _ => LoadingGate,
    };
}
