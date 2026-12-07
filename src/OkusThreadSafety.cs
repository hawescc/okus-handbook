using Vintagestory.API.Common;

namespace OkusHandbook;

internal static class OkusThreadSafety
{
    public static bool MainThread() => OkusHandbookSystem.Current?.OnMainThread ?? true;
}
