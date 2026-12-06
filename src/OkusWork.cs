namespace OkusHandbook;

internal enum OkusLane
{
    Interactive,
    Background,
    Loading,
}

internal static class OkusWork
{
    private static readonly SemaphoreSlim InteractiveGate = new(1, 1);
    private static readonly SemaphoreSlim BackgroundGate = new(1, 1);
    private static readonly SemaphoreSlim LoadingGate = new(1, 1);

    public static Task Run(OkusLane lane, Action work) =>
        Run(lane, () => { work(); return true; });

    public static async Task<T> Run<T>(OkusLane lane, Func<T> work)
    {
        var gate = lane switch
        {
            OkusLane.Interactive => InteractiveGate,
            OkusLane.Background => BackgroundGate,
            _ => LoadingGate,
        };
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
