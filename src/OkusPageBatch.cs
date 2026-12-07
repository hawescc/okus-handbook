using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace OkusHandbook;

internal sealed class OkusPageBatch(OkusHandbookSystem mod)
{
    private static readonly MethodInfo? Target = AccessTools.DeclaredMethod(typeof(GuiDialogHandbook), "LoadPages_Async", Type.EmptyTypes);
    private static readonly FieldInfo? CreateHandler = AccessTools.Field(typeof(GuiDialogHandbook), "createPageHandlerAsync");
    private static readonly AccessTools.FieldRef<GuiDialogHandbook, List<GuiHandbookPage>>? Pages = Field<List<GuiHandbookPage>>("allHandbookPages");
    private static readonly AccessTools.FieldRef<GuiDialogHandbook, Dictionary<string, int>>? Numbers = Field<Dictionary<string, int>>("pageNumberByPageCode");
    private static readonly AccessTools.FieldRef<GuiDialogHandbook, bool>? Loading = Field<bool>("loadingPagesAsync");
    private static long worldGeneration;

    private readonly ConditionalWeakTable<GuiDialogHandbook, LoadState> states = new();
    private readonly HashSet<LoadState> pumps = new();
    private readonly Dictionary<Type, PropertyInfo?> stacksProperties = new();
    private bool installed;

    private sealed class LoadState
    {
        public readonly object Sync = new();
        public readonly Queue<List<GuiHandbookPage>?> Chunks = new();
        public List<GuiHandbookPage>? Result;
        public HashSet<GuiHandbookPage>? Early;
        public HashSet<string>? Published;
        public bool StagingDone;
        public bool Aborted;
        public long ListenerId;
        public long LastFilter;
        public bool LoadingCleared;
        public bool Finished;
    }

    private static AccessTools.FieldRef<GuiDialogHandbook, T>? Field<T>(string name)
    {
        try
        {
            var field = AccessTools.DeclaredField(typeof(GuiDialogHandbook), name);
            return field == null ? null : AccessTools.FieldRefAccess<GuiDialogHandbook, T>(field);
        }
        catch
        {
            return null;
        }
    }

    public void Install() =>
        installed = mod.Patch(typeof(GuiDialogHandbook), "LoadPages_Async", Type.EmptyTypes,
            typeof(OkusPageBatch), nameof(Prefix), priority: Priority.First);

    public string Status()
    {
        if (!installed) return "off - not installed";
        if (Pages == null || Numbers == null || Loading == null || CreateHandler == null)
            return "off - game fields missing";
        if (Target is { } target && OkusHandbookSystem.HasForeignPatches(target))
            return $"off - {OkusHandbookSystem.ForeignOwners(target)} patches LoadPages_Async";
        return "on";
    }

    internal bool IsStaging(GuiDialogHandbook dialog)
    {
        if (!states.TryGetValue(dialog, out var state)) return false;
        lock (state.Sync) return !state.Finished && !state.Aborted;
    }

    public void LeaveWorld()
    {
        Interlocked.Increment(ref worldGeneration);
        if (!mod.OnMainThread) return;
        foreach (var state in pumps)
        {
            Release(state);
            long listenerId = state.ListenerId;
            if (listenerId == 0) continue;
            state.ListenerId = 0;
            try { mod.Api.Event.UnregisterGameTickListener(listenerId); }
            catch { }
        }
        pumps.Clear();
    }

    private static bool Prefix(GuiDialogHandbook __instance)
    {
        var current = OkusHandbookSystem.Current;
        var batch = current?.PageBatch;
        if (current == null || batch == null || !current.Config.BatchPageLoading) return true;
        if (__instance is not GuiDialogSurvivalHandbook) return true;
        if (Target == null || OkusHandbookSystem.HasForeignPatches(Target)) return true;
        if (Pages == null || Numbers == null || Loading == null || CreateHandler == null) return true;

        ItemStack[]? stacks;
        Delegate? create;
        try
        {
            stacks = ObjectCacheUtil.TryGet<ItemStack[]>(current.Api, "handbookallstacks");
            create = CreateHandler.GetValue(__instance) as Delegate;
        }
        catch
        {
            return true;
        }
        if (stacks == null || create == null) return true;

        long generation = Volatile.Read(ref worldGeneration);
        var state = batch.Replace(__instance);
        _ = OkusWork.Run(OkusLane.Loading, ct => batch.Stage(stacks, create, state, generation, ct), CancellationToken.None);
        batch.Arm(__instance, state, generation);
        return false;
    }

    private LoadState Replace(GuiDialogHandbook dialog)
    {
        var state = new LoadState();
        states.AddOrUpdate(dialog, state);
        return state;
    }

    private int ChunkSize => Math.Max(1, mod.Config.PageBatchSize);

    private void Arm(GuiDialogHandbook dialog, LoadState state, long generation)
    {
        try
        {
            mod.Api.Event.EnqueueMainThreadTask(() => StartPump(dialog, state, generation), "okushandbook-pagebatch");
        }
        catch (Exception ex)
        {
            mod.Warn("could not schedule batch page loading", ex);
            Release(state);
        }
    }

    private void StartPump(GuiDialogHandbook dialog, LoadState state, long generation)
    {
        if (state.ListenerId != 0 || !IsCurrent(dialog, state, generation)) return;
        try
        {
            state.ListenerId = mod.Api.Event.RegisterGameTickListener(_ => Pump(dialog, state, generation), 1);
            pumps.Add(state);
        }
        catch (Exception ex)
        {
            mod.Warn("could not start batch page loading", ex);
            try { Finish(dialog, state, generation); }
            catch { }
            Release(state);
        }
    }

    private void Stage(ItemStack[] stacks, Delegate create, LoadState state, long generation, CancellationToken token)
    {
        var published = new HashSet<string>(StringComparer.Ordinal);
        var early = new HashSet<GuiHandbookPage>(ReferenceEqualityComparer.Instance);
        try
        {
            foreach (var group in Partition(stacks))
            {
                token.ThrowIfCancellationRequested();
                if (!PublishItems(state, group, published, early, generation, token)) return;
                if (!EnqueuePhase(state)) return;
            }
            if (generation != Volatile.Read(ref worldGeneration)) return;
            token.ThrowIfCancellationRequested();

            var result = create.DynamicInvoke() as List<GuiHandbookPage>;
            if (generation != Volatile.Read(ref worldGeneration)) return;
            lock (state.Sync)
            {
                if (state.Aborted) return;
                state.Published = published;
                state.Early = early;
                state.Result = result;
                state.StagingDone = true;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            mod.Warn("batch page loading failed; showing the pages built so far", ex);
            lock (state.Sync)
            {
                if (!state.Aborted) state.StagingDone = true;
            }
        }
    }

    private static List<ItemStack>[] Partition(ItemStack[] stacks)
    {
        var game = new List<ItemStack>();
        var toolsmith = new List<ItemStack>();
        var other = new List<ItemStack>();
        foreach (var stack in stacks)
        {
            string? domain = stack?.Collectible?.Code?.Domain;
            if (string.Equals(domain, "game", StringComparison.Ordinal)) game.Add(stack!);
            else if (string.Equals(domain, "toolsmith", StringComparison.OrdinalIgnoreCase)) toolsmith.Add(stack!);
            else other.Add(stack!);
        }
        return [game, toolsmith, other];
    }

    private bool PublishItems(LoadState state, List<ItemStack> group, HashSet<string> published,
        HashSet<GuiHandbookPage> early, long generation, CancellationToken token)
    {
        int size = ChunkSize;
        for (int i = 0; i < group.Count; i += size)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(size, group.Count - i);
            var chunk = new List<GuiHandbookPage>(count);
            for (int j = 0; j < count; j++)
            {
                if (group[i + j] is not { } stack) continue;
                var page = new GuiHandbookItemStackPage(mod.Api, stack) { Visible = true };
                chunk.Add(page);
                early.Add(page);
                if (page.PageCode is { } code) published.Add(code);
            }
            if (chunk.Count != 0 && !Enqueue(state, chunk)) return false;
            if (generation != Volatile.Read(ref worldGeneration)) return false;
        }
        return true;
    }

    private static bool Enqueue(LoadState state, List<GuiHandbookPage> chunk)
    {
        lock (state.Sync)
        {
            if (state.Aborted) return false;
            state.Chunks.Enqueue(chunk);
            return true;
        }
    }

    private static bool EnqueuePhase(LoadState state)
    {
        lock (state.Sync)
        {
            if (state.Aborted) return false;
            state.Chunks.Enqueue(null);
            return true;
        }
    }

    private bool IsCurrent(GuiDialogHandbook dialog, LoadState state, long generation) =>
        generation == Volatile.Read(ref worldGeneration)
        && !state.Finished
        && states.TryGetValue(dialog, out var current)
        && ReferenceEquals(current, state);

    private void Pump(GuiDialogHandbook dialog, LoadState state, long generation)
    {
        if (!IsCurrent(dialog, state, generation))
        {
            Release(state);
            StopPump(state);
            return;
        }
        var pagesRef = Pages;
        var numbersRef = Numbers;
        var loadingRef = Loading;
        if (pagesRef == null || numbersRef == null || loadingRef == null)
        {
            Release(state);
            StopPump(state);
            return;
        }

        bool hasChunk;
        List<GuiHandbookPage>? pages;
        bool drained, stagingDone;
        List<GuiHandbookPage>? result;
        HashSet<GuiHandbookPage>? early;
        HashSet<string>? published;
        lock (state.Sync)
        {
            hasChunk = state.Chunks.Count != 0;
            pages = hasChunk ? state.Chunks.Dequeue() : null;
            drained = state.Chunks.Count == 0;
            stagingDone = state.StagingDone;
            result = state.Result;
            early = state.Early;
            published = state.Published;
        }

        try
        {
            if (hasChunk && pages != null)
            {
                Publish(dialog, state, generation, pages);
                if (!state.LoadingCleared)
                {
                    state.LoadingCleared = true;
                    loadingRef(dialog) = false;
                    if (!(drained && stagingDone)) Filter(dialog, state);
                }
            }
            else if (hasChunk && state.LoadingCleared && !(drained && stagingDone))
            {
                Filter(dialog, state);
            }

            if (drained && stagingDone)
            {
                if (result != null && early != null && published != null)
                    Reconcile(dialog, state, generation, result, early, published);
                else
                    Finish(dialog, state, generation);
                Release(state);
                StopPump(state);
            }
        }
        catch (Exception ex)
        {
            mod.Warn("batch page loading failed; showing the pages built so far", ex);
            try { Finish(dialog, state, generation); }
            catch { }
            Release(state);
            StopPump(state);
        }
    }

    private static void Filter(GuiDialogHandbook dialog, LoadState state)
    {
        long now = Stopwatch.GetTimestamp();
        if (state.LastFilter != 0 && Stopwatch.GetElapsedTime(state.LastFilter, now).TotalMilliseconds < 50) return;
        state.LastFilter = now;
        dialog.FilterItems();
    }

    private static void Release(LoadState state)
    {
        lock (state.Sync)
        {
            state.Aborted = true;
            state.Chunks.Clear();
            state.Result = null;
            state.Early = null;
            state.Published = null;
        }
    }

    private void StopPump(LoadState state)
    {
        pumps.Remove(state);
        long listenerId = state.ListenerId;
        if (listenerId == 0) return;
        state.ListenerId = 0;
        try { mod.Api.Event.UnregisterGameTickListener(listenerId); }
        catch (Exception ex) { mod.Debug($"could not stop batch page loading: {ex.Message}"); }
    }

    private void Reconcile(GuiDialogHandbook dialog, LoadState state, long generation,
        List<GuiHandbookPage> result, HashSet<GuiHandbookPage> early, HashSet<string> published)
    {
        if (generation != Volatile.Read(ref worldGeneration) || state.Finished) return;
        if (!states.TryGetValue(dialog, out var current) || !ReferenceEquals(current, state)) return;
        var pagesRef = Pages;
        var numbersRef = Numbers;
        var loadingRef = Loading;
        if (pagesRef == null || numbersRef == null || loadingRef == null) return;

        try
        {
            var finalCodes = new HashSet<string>(StringComparer.Ordinal);
            var groupedCodes = new HashSet<string>(StringComparer.Ordinal);
            CollectCodes(result, finalCodes, groupedCodes);
            var keep = new HashSet<string>(finalCodes, StringComparer.Ordinal);
            keep.UnionWith(groupedCodes);

            var list = pagesRef(dialog);
            var removed = new List<GuiHandbookPage>();
            list.RemoveAll(page =>
            {
                if (!early.Contains(page)) return false;
                bool drop = page.PageCode is not { } code
                    || !keep.Contains(code)
                    || (groupedCodes.Contains(code) && !finalCodes.Contains(code));
                if (drop) removed.Add(page);
                return drop;
            });
            foreach (var page in removed) page.Dispose();

            var map = numbersRef(dialog);
            map.Clear();
            for (int i = 0; i < list.Count; i++)
            {
                var page = list[i];
                page.PageNumber = i;
                if (page.PageCode is { } code) map[code] = i;
            }

            foreach (var page in result)
            {
                if (page == null) continue;
                if (page is GuiHandbookItemStackPage item && item.PageCode is { } code
                    && published.Contains(code) && keep.Contains(code)) continue;
                int index = list.Count;
                list.Add(page);
                page.PageNumber = index;
                if (page.PageCode is { } pageCode) map[pageCode] = index;
            }
        }
        catch (Exception ex)
        {
            mod.Warn("page reconciliation failed; using the pages already published", ex);
        }

        state.Finished = true;
        loadingRef(dialog) = false;
        mod.Filter?.Refresh(dialog);
        dialog.FilterItems();
    }

    private void CollectCodes(List<GuiHandbookPage> result, HashSet<string> finalCodes, HashSet<string> groupedCodes)
    {
        foreach (var page in result)
        {
            if (page == null) continue;
            if (page is GuiHandbookItemStackPage item)
            {
                try
                {
                    if (item.PageCode is { } code) finalCodes.Add(code);
                }
                catch
                {
                }
            }
            if (StacksOf(page) is not { } stacks) continue;
            foreach (var stack in stacks)
            {
                if (stack?.Collectible == null) continue;
                try { groupedCodes.Add(GuiHandbookItemStackPage.PageCodeForStack(stack)); }
                catch { }
            }
        }
    }

    private IEnumerable<ItemStack>? StacksOf(GuiHandbookPage page)
    {
        var type = page.GetType();
        if (!stacksProperties.TryGetValue(type, out var property))
        {
            property = type.GetProperty("Stacks", BindingFlags.Public | BindingFlags.Instance);
            if (property != null && (property.GetIndexParameters().Length != 0
                || !typeof(IEnumerable<ItemStack>).IsAssignableFrom(property.PropertyType)))
                property = null;
            stacksProperties[type] = property;
        }
        if (property == null) return null;
        try { return property.GetValue(page) as IEnumerable<ItemStack>; }
        catch { return null; }
    }

    private void Publish(GuiDialogHandbook dialog, LoadState state, long generation, List<GuiHandbookPage> chunk)
    {
        if (generation != Volatile.Read(ref worldGeneration) || state.Finished) return;
        if (!states.TryGetValue(dialog, out var current) || !ReferenceEquals(current, state)) return;
        var pages = Pages;
        var numbers = Numbers;
        if (pages == null || numbers == null) return;

        var list = pages(dialog);
        var map = numbers(dialog);
        foreach (var page in chunk)
        {
            if (page == null) continue;
            int index = list.Count;
            list.Add(page);
            if (page.PageCode is { } code) map[code] = page.PageNumber = index;
        }
    }

    private void Finish(GuiDialogHandbook dialog, LoadState state, long generation)
    {
        if (generation != Volatile.Read(ref worldGeneration) || state.Finished) return;
        if (!states.TryGetValue(dialog, out var current) || !ReferenceEquals(current, state)) return;

        state.Finished = true;
        if (Loading != null) Loading(dialog) = false;
        dialog.FilterItems();
    }
}
