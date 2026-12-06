using Vintagestory.API.Common;

namespace OkusHandbook;

internal static class OkusThreadSafety
{
    public static bool MainThreadMark() => OkusHandbookSystem.Current?.OnMainThread ?? true;
    public static bool MainThreadHover() => OkusHandbookSystem.Current?.OnMainThread ?? true;
}
