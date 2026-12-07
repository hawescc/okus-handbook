using System.Collections.Concurrent;
using System.Reflection;
using Vintagestory.API.Client;

namespace OkusHandbook;

internal static class OkusTextureDeferral
{
    internal sealed class Owner
    {
        private readonly object sync = new();
        private readonly List<Deferred> pending = [];
        private bool closed;

        internal Owner() => Owners[this] = 0;

        internal bool Enqueue(Deferred deferred)
        {
            lock (sync)
            {
                if (closed) return false;
                pending.Add(deferred);
                return true;
            }
        }

        internal List<Deferred> Take(int max = int.MaxValue)
        {
            lock (sync)
            {
                if (pending.Count == 0 || max <= 0) return [];
                if (max >= pending.Count)
                {
                    var list = pending.ToList();
                    pending.Clear();
                    return list;
                }
                int count = Math.Min(max, pending.Count);
                var part = pending.GetRange(pending.Count - count, count);
                pending.RemoveRange(pending.Count - count, count);
                return part;
            }
        }

        internal int Count
        {
            get { lock (sync) return pending.Count; }
        }

        internal List<Deferred> Seal()
        {
            lock (sync)
            {
                closed = true;
                var list = pending.ToList();
                pending.Clear();
                return list;
            }
        }
    }

    internal sealed record Deferred(TextTextureUtil Util, MethodInfo Method, object?[] Args, LoadedTexture Placeholder);

    private static readonly ConcurrentDictionary<Owner, byte> Owners = new();
    private static readonly AsyncLocal<Owner?> CurrentOwner = new();

    internal static IDisposable Own(Owner owner)
    {
        var previous = CurrentOwner.Value;
        CurrentOwner.Value = owner;
        return new Scope(previous);
    }

    private sealed class Scope(Owner? previous) : IDisposable
    {
        public void Dispose() => CurrentOwner.Value = previous;
    }

    public static bool Defer(TextTextureUtil __instance, MethodBase __originalMethod, object?[] __args,
        ref LoadedTexture __result)
    {
        var system = OkusHandbookSystem.Current;
        if (system == null || system.OnMainThread) return true;
        var owner = CurrentOwner.Value;
        if (owner == null) return true;
        __result = new LoadedTexture(system.Api);
        if (!owner.Enqueue(new Deferred(__instance, (MethodInfo)__originalMethod, (object?[])__args.Clone(), __result)))
        {
            __result.Dispose();
            return false;
        }
        return false;
    }

    public static void Discard(Owner owner)
    {
        Owners.TryRemove(owner, out _);
        foreach (var deferred in owner.Seal()) deferred.Placeholder.Dispose();
    }

    public static void Clear()
    {
        foreach (var owner in Owners.Keys)
            if (Owners.TryRemove(owner, out _))
                foreach (var deferred in owner.Seal()) deferred.Placeholder.Dispose();
    }

    public static int Flush(Owner owner, int max = int.MaxValue)
    {
        if (OkusHandbookSystem.Current?.OnMainThread != true) return owner.Count;
        foreach (var deferred in owner.Take(max))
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
        return owner.Count;
    }
}
