using Vintagestory.API.Common;

namespace OkusHandbook;

// The world's FrameProfiler is a main-thread object. Worker-built handbook
// sections only use it for timing marks, so drop those marks off the main thread.
internal static class OkusThreadSafety
{
    public static bool MainThreadMark() => OkusHandbookSystem.Current?.OnMainThread ?? true;
    public static bool MainThreadHover() => OkusHandbookSystem.Current?.OnMainThread ?? true;
}
