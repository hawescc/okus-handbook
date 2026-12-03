using System.Collections.Concurrent;
using System.Reflection;
using Vintagestory.API.Client;

namespace OkusHandbook;

// Worker-built sections can trigger small text-texture uploads (for example
// trait labels on grid-recipe slideshows). Return a placeholder there and fill
// the real texture on the client thread before the components are shown.
internal static class OkusTextureDeferral
{
    private sealed record Deferred(TextTextureUtil Util, MethodInfo Method, object?[] Args, LoadedTexture Placeholder);
    private static readonly ConcurrentQueue<Deferred> Pending = new();

    public static bool Defer(TextTextureUtil __instance, MethodBase __originalMethod, object?[] __args,
        ref LoadedTexture __result)
    {
        var system = OkusHandbookSystem.Current;
        if (system == null || system.OnMainThread) return true;
        __result = new LoadedTexture(system.Api);
        Pending.Enqueue(new Deferred(__instance, (MethodInfo)__originalMethod, (object?[])__args.Clone(), __result));
        return false;
    }

    public static void Clear()
    {
        while (Pending.TryDequeue(out _)) { }
    }

    public static void Flush()
    {
        if (OkusHandbookSystem.Current?.OnMainThread != true) return;
        while (Pending.TryDequeue(out var deferred))
        {
            try
            {
                var real = (LoadedTexture)deferred.Method.Invoke(deferred.Util, deferred.Args)!;
                deferred.Placeholder.TextureId = real.TextureId;
                deferred.Placeholder.Width = real.Width;
                deferred.Placeholder.Height = real.Height;
                // ownership moved to the placeholder; keep the temporary from
                // deleting the GL texture when it is finalized
                real.TextureId = 0;
            }
            catch (Exception ex)
            {
                OkusHandbookSystem.Current?.Warn("deferred text texture failed; leaving it empty", ex);
            }
        }
    }
}
