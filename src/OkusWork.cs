namespace OkusHandbook;

internal enum OkusLane
{
    Interactive,
    Background,
}

internal static class OkusWork
{
    private static readonly SemaphoreSlim InteractiveGate = new(1, 1);
    private static readonly SemaphoreSlim BackgroundGate = new(1, 1);

    public static Task Run(OkusLane lane, Action work) =>
        Run(lane, () => { work(); return true; });

    public static async Task<T> Run<T>(OkusLane lane, Func<T> work)
    {
        var gate = lane == OkusLane.Interactive ? InteractiveGate : BackgroundGate;
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(work).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }
}
