using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Vintagestory.API.Client;

namespace OkusHandbook;

internal static class OkusTextureDeferral
{
    private sealed record Deferred(TextTextureUtil Util, MethodInfo Method, object?[] Args, LoadedTexture Placeholder);
    private static readonly object NoOwner = new();
    private static readonly AsyncLocal<object?> CurrentOwner = new();
    private static readonly ConcurrentDictionary<object, ConcurrentQueue<Deferred>> Pending = new();
    private static ConditionalWeakTable<object, object> Abandoned = new();
    private static readonly object Marker = new();

    internal static IDisposable Own(object owner)
    {
        var previous = CurrentOwner.Value;
        CurrentOwner.Value = owner;
        return new Scope(previous);
    }

    private sealed class Scope(object? previous) : IDisposable
    {
        public void Dispose() => CurrentOwner.Value = previous;
    }

    public static bool Defer(TextTextureUtil __instance, MethodBase __originalMethod, object?[] __args,
        ref LoadedTexture __result)
    {
        var system = OkusHandbookSystem.Current;
        if (system == null || system.OnMainThread) return true;
        __result = new LoadedTexture(system.Api);
        var owner = CurrentOwner.Value ?? NoOwner;
        if (Abandoned.TryGetValue(owner, out _))
        {
            __result.Dispose();
            return false;
        }
        Pending.GetOrAdd(owner, _ => new ConcurrentQueue<Deferred>()).Enqueue(new Deferred(
            __instance, (MethodInfo)__originalMethod, (object?[])__args.Clone(), __result));
        return false;
    }

    public static void Discard(object owner)
    {
        Abandoned.Remove(owner);
        Abandoned.Add(owner, Marker);
        if (!Pending.TryRemove(owner, out var queue)) return;
        while (queue.TryDequeue(out var deferred)) deferred.Placeholder.Dispose();
    }

    public static void Clear()
    {
        Abandoned = new();
        foreach (var key in Pending.Keys)
            if (Pending.TryRemove(key, out var queue))
                while (queue.TryDequeue(out var deferred)) deferred.Placeholder.Dispose();
    }

    public static void Flush()
    {
        if (OkusHandbookSystem.Current?.OnMainThread != true) return;
        foreach (var pair in Pending)
        {
            while (pair.Value.TryDequeue(out var deferred))
            {
                try
                {
                    var real = (LoadedTexture)deferred.Method.Invoke(deferred.Util, deferred.Args)!;
                    deferred.Placeholder.TextureId = real.TextureId;
                    deferred.Placeholder.Width = real.Width;
                    deferred.Placeholder.Height = real.Height;
                    real.TextureId = 0;
                }
                catch (Exception ex)
                {
                    OkusHandbookSystem.Current?.Warn("deferred text texture failed; leaving it empty", ex);
                }
            }
            if (pair.Value.IsEmpty) Pending.TryRemove(pair.Key, out _);
        }
    }
}
