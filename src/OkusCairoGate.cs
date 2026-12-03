using System.Threading;
using Vintagestory.API.Client;

namespace OkusHandbook;

// Cairo/Skia font metrics are shared with the client renderer. Detail sections
// run on a worker only while this gate serializes text measurement with the
// main thread.
internal static class OkusCairoGate
{
    private static readonly object Gate = new();

    public static void Begin(out bool __state)
    {
        Monitor.Enter(Gate);
        __state = true;
    }

    public static void End(bool __state)
    {
        if (__state) Monitor.Exit(Gate);
    }
}
