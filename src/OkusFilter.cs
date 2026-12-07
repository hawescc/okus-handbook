using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.GameContent;

namespace OkusHandbook;

internal sealed class OkusFilter(OkusHandbookSystem mod)
{
    private static readonly MethodInfo Target = AccessTools.DeclaredMethod(typeof(GuiDialogHandbook), nameof(GuiDialogHandbook.FilterItems), Type.EmptyTypes);
    private static readonly MethodInfo RegexFactory = AccessTools.DeclaredMethod(typeof(GuiDialog), nameof(GuiDialog.RegexFromSearchText), [typeof(string), typeof(bool)]);
    private static readonly MethodInfo MatchCount = AccessTools.DeclaredMethod(typeof(GuiDialog), nameof(GuiDialog.CountMatches), [typeof(string), typeof(Regex)]);
    private static readonly object RegexLock = new();
    private static string? regexSearch;
    private static Regex? looseRegex, strictRegex;
    private static readonly MethodInfo RenderTarget = AccessTools.DeclaredMethod(typeof(GuiDialogHandbook), nameof(GuiDialogHandbook.OnRenderGUI), [typeof(float)]);
    private static readonly AccessTools.FieldRef<GuiDialogHandbook, List<GuiHandbookPage>> Pages = Field<List<GuiHandbookPage>>("allHandbookPages");
    private static readonly AccessTools.FieldRef<GuiDialogHandbook, List<IFlatListItem>> Shown = Field<List<IFlatListItem>>("shownHandbookPages");
    private static readonly AccessTools.FieldRef<GuiDialogHandbook, bool> Loading = Field<bool>("loadingPagesAsync");
    private static readonly AccessTools.FieldRef<GuiDialogHandbook, string?> Search = Field<string?>("currentSearchText");
    private static readonly AccessTools.FieldRef<GuiDialogHandbook, GuiComposer> Overview = Field<GuiComposer>("overviewGui");
    private static readonly AccessTools.FieldRef<GuiDialogHandbook, double> Height = Field<double>("listHeight");
    private ConditionalWeakTable<GuiDialogHandbook, State> states = new();
    private int worldEpoch, dispatchFailed;
    private long applied, coalesced, snapshotTicks, workerTicks, applyTicks;
    private ArlCompat? arl;
    private bool arlInitialized, arlActive, arlLogged;
    private string? vanillaReason;

    private sealed class State
    {
        public long Generation;
        public long RunningGeneration;
        public bool Running, Pending, Disabled, Disposed;
        public Exception? DispatchError;
        public List<GuiHandbookPage>? Source;
        public int SourceCount;
        public string? Locale;
        public readonly List<int> LivePages = [];
        public readonly Dictionary<Type, bool> LiveTypes = [];
        public readonly List<Entry> Input = [];
        public readonly List<Score> Output = [];
        public CancellationTokenSource? Work;
    }

    internal readonly record struct Entry(GuiHandbookPage Page, string? Category, bool Excluded, string Title, string Text, float Weight);
    internal readonly record struct Score(int Index, int Strict, int Title, int Length, int Text, float Weight);

    private static AccessTools.FieldRef<GuiDialogHandbook, T> Field<T>(string name) =>
        AccessTools.FieldRefAccess<GuiDialogHandbook, T>(AccessTools.DeclaredField(typeof(GuiDialogHandbook), name)
            ?? throw new MissingFieldException(typeof(GuiDialogHandbook).FullName, name));

    public void Install()
    {
        var type = typeof(GuiDialogHandbook);
        RuntimeHelpers.RunClassConstructor(typeof(OkusFilter).TypeHandle);
        bool reload = mod.Patch(type, "loadEntries", Type.EmptyTypes, typeof(OkusFilter), nameof(ReloadPrefix));
        bool dispose = mod.Patch(type, nameof(GuiDialogHandbook.Dispose), Type.EmptyTypes, typeof(OkusFilter), nameof(DisposePrefix));
        bool recover = mod.Patch(type, nameof(GuiDialogHandbook.OnRenderGUI), [typeof(float)], typeof(OkusFilter), nameof(RenderPrefix));
        if (reload && dispose && recover) mod.Patch(type, nameof(GuiDialogHandbook.FilterItems), Type.EmptyTypes, typeof(OkusFilter), nameof(FilterPrefix), priority: Priority.First);
    }

    private static bool FilterPrefix(GuiDialogHandbook __instance) =>
        OkusHandbookSystem.Current?.Filter?.Request(__instance) ?? true;

    private static void ReloadPrefix(GuiDialogHandbook __instance) =>
        OkusHandbookSystem.Current?.Filter?.Invalidate(__instance, disposing: false);

    private static void DisposePrefix(GuiDialogHandbook __instance) =>
        OkusHandbookSystem.Current?.Filter?.Invalidate(__instance, disposing: true);

    private static void RenderPrefix(GuiDialogHandbook __instance)
    {
        var filter = OkusHandbookSystem.Current?.Filter;
        if (filter != null && Volatile.Read(ref filter.dispatchFailed) != 0 && RenderTarget != null
            && !OkusHandbookSystem.HasForeignPatches(RenderTarget)
            && filter.states.TryGetValue(__instance, out var state) && Volatile.Read(ref state.DispatchError) != null)
            __instance.FilterItems();
    }

    internal void Refresh(GuiDialogHandbook dialog) => Invalidate(dialog, disposing: false);

    private void Invalidate(GuiDialogHandbook dialog, bool disposing)
    {
        if (!states.TryGetValue(dialog, out var state)) return;
        Interlocked.Increment(ref state.Generation);
        state.Pending = false;
        state.Source = null;
        state.Disposed |= disposing;
        state.Work?.Cancel();
        if (!disposing) ResetArl();
    }

    public void LeaveWorld()
    {
        Interlocked.Increment(ref worldEpoch);
        states = new();
        Volatile.Write(ref dispatchFailed, 0);
        ResetArl();
    }

    private void ResetArl()
    {
        arl = null;
        arlInitialized = false;
        arlActive = false;
        arlLogged = false;
    }

    private bool UseVanilla()
    {
        if (Target == null || RegexFactory == null || MatchCount == null)
            return Off("game methods missing");
        if (OkusHandbookSystem.HasForeignPatches(RegexFactory))
            return Off($"{OkusHandbookSystem.ForeignOwners(RegexFactory)} patches RegexFromSearchText");
        if (OkusHandbookSystem.HasForeignPatches(MatchCount) && !OnlyAstroEmptySearchPatch())
            return Off($"{OkusHandbookSystem.ForeignOwners(MatchCount)} patches CountMatches");
        if (!OkusHandbookSystem.HasForeignPatches(Target))
        {
            arlActive = false;
            vanillaReason = null;
            return false;
        }
        arlActive = Arl != null && OnlyArlFilterPatches();
        if (arlActive && !arlLogged)
        {
            arlLogged = true;
            mod.Debug("Attribute Rendering Library 3.2.0 filter integration active");
        }
        vanillaReason = arlActive ? null : $"{OkusHandbookSystem.ForeignOwners(Target)} patches GuiDialogHandbook.FilterItems";
        return !arlActive;
    }

    private bool Off(string reason)
    {
        arlActive = false;
        vanillaReason = reason;
        return true;
    }

    public string Status()
    {
        if (UseVanilla()) return "off - " + (vanillaReason ?? "vanilla fallback");
        return arlActive ? "on (ARL filter integration)" : "on";
    }

    private static bool OnlyAstroEmptySearchPatch()
    {
        var info = Harmony.GetPatchInfo(MatchCount!);
        if (info == null) return false;
        bool saw = false;
        foreach (var patch in info.Prefixes)
        {
            if (patch.owner == OkusHandbookSystem.Id) continue;
            var method = patch.PatchMethod;
            if (patch.owner != "astroshandbookloadingfix" || method.Name != "Prefix" ||
                method.DeclaringType?.FullName != "AstrosHandbookLoadingFix.HandbookEmptySearchPatch") return false;
            saw = true;
        }
        foreach (var patch in info.Postfixes.Concat(info.Transpilers).Concat(info.Finalizers))
            if (patch.owner != OkusHandbookSystem.Id) return false;
        return saw;
    }

    private ArlCompat? Arl
    {
        get
        {
            if (!arlInitialized)
            {
                arlInitialized = true;
                arl = ArlCompat.TryCreate(mod.Api);
            }
            return arl;
        }
    }

    private static bool OnlyArlFilterPatches()
    {
        var info = Harmony.GetPatchInfo(Target!);
        if (info == null) return false;
        bool sawArl = false;
        foreach (var patch in info.Prefixes)
        {
            if (patch.owner == OkusHandbookSystem.Id) continue;
            if (patch.PatchMethod is not { } method || !IsArlFilterPatch(method)) return false;
            sawArl = true;
        }
        foreach (var patch in info.Postfixes)
            if (patch.owner != OkusHandbookSystem.Id) return false;
        foreach (var patch in info.Transpilers)
            if (patch.owner != OkusHandbookSystem.Id) return false;
        foreach (var patch in info.Finalizers)
            if (patch.owner != OkusHandbookSystem.Id) return false;
        return sawArl;
    }

    private static bool IsArlFilterPatch(MethodInfo method) =>
        method.DeclaringType?.Assembly.GetName().Name == "AttributeRenderingLibrary"
        && method.DeclaringType?.Name == "GuiDialogHandbook_FilterItems_Patch";

    private sealed class ArlCompat
    {
        private readonly MethodInfo lookup;
        private readonly MethodInfo exclude;
        private readonly Dictionary<CollectibleObject, System.Func<ItemStack, bool>?> checks = new(ReferenceEqualityComparer.Instance);

        private ArlCompat(MethodInfo lookup, MethodInfo exclude)
        {
            this.lookup = lookup;
            this.exclude = exclude;
        }

        public static ArlCompat? TryCreate(ICoreClientAPI api)
        {
            try
            {
                if (api.ModLoader.GetMod("attributerenderinglibrary")?.Info.Version != "3.2.0") return null;
                Type? iface = AccessTools.TypeByName("AttributeRenderingLibrary.IHandbookARL");
                if (iface == null) return null;
                MethodInfo? lookup = typeof(CollectibleObject).GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .FirstOrDefault(m => m.Name == "GetCollectibleInterface" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0)
                    ?.MakeGenericMethod(iface);
                MethodInfo? exclude = iface.GetMethod("ExcludeFromHandbookSearch", [typeof(ItemStack)]);
                return lookup == null || exclude == null ? null : new ArlCompat(lookup, exclude);
            }
            catch
            {
                return null;
            }
        }

        public bool Excludes(GuiHandbookPage page)
        {
            if (page is not GuiHandbookItemStackPage item || item.Stack?.Collectible is not { } collectible) return false;
            if (!checks.TryGetValue(collectible, out System.Func<ItemStack, bool>? check))
            {
                object? handler = lookup.Invoke(collectible, null);
                if (handler == null) check = null;
                else
                {
                    try { check = (System.Func<ItemStack, bool>)exclude.CreateDelegate(typeof(System.Func<ItemStack, bool>), handler); }
                    catch { check = stack => (bool)exclude.Invoke(handler, [stack])!; }
                }
                checks[collectible] = check;
            }
            return check?.Invoke(item.Stack) ?? false;
        }
    }

    private bool Request(GuiDialogHandbook dialog)
    {
        if (!mod.OnMainThread) return true;
        State state = states.GetOrCreateValue(dialog);
        long generation = Interlocked.Increment(ref state.Generation);
        state.Pending = false;
        if (Interlocked.Exchange(ref state.DispatchError, null) is { } dispatchError)
        {
            state.Running = false;
            state.RunningGeneration = 0;
            Disable(state, dispatchError);
        }
        if (state.Disabled || state.Disposed || Loading(dialog) || UseVanilla()) return true;
        if (state.Running)
        {
            state.Pending = true;
            coalesced++;
            return false;
        }

        try
        {
            state.Running = true;
            state.RunningGeneration = generation;
            Start(dialog, state, generation);
            return false;
        }
        catch (Exception ex)
        {
            state.Running = false;
            state.RunningGeneration = 0;
            Disable(state, ex);
            return true;
        }
    }

    private void Start(GuiDialogHandbook dialog, State state, long generation)
    {
        var rawSearch = Search(dialog);
        var category = dialog.currentCatgoryCode;
        int epoch = Volatile.Read(ref worldEpoch);
        long started = Stopwatch.GetTimestamp();
        Snapshot(dialog, category, state);
        snapshotTicks += Stopwatch.GetTimestamp() - started;
        int batch = mod.Config.BatchFiltering ? mod.Config.BatchSize : int.MaxValue;
        state.Work?.Cancel();
        state.Work?.Dispose();
        state.Work = new CancellationTokenSource();
        var token = state.Work.Token;
        var task = OkusWork.Run(OkusLane.Search, _ =>
        {
            Exception? error = null;
            long workStarted = Stopwatch.GetTimestamp();
            try
            {
                Match(state.Input, rawSearch ?? "", category, batch, state.Output, () =>
                    token.IsCancellationRequested || generation != Volatile.Read(ref state.Generation)
                    || epoch != Volatile.Read(ref worldEpoch));
            }
            catch (OperationCanceledException)
            {
                DispatchAbandon(dialog, state, generation, epoch, null);
                return;
            }
            catch (Exception ex)
            {
                error = ex;
            }
            long elapsed = Stopwatch.GetTimestamp() - workStarted;
            if (token.IsCancellationRequested || epoch != Volatile.Read(ref worldEpoch))
            {
                DispatchAbandon(dialog, state, generation, epoch, null);
                return;
            }
            try
            {
                mod.Api.Event.EnqueueMainThreadTask(() => Complete(dialog, state, generation, epoch, rawSearch, category, elapsed, error), "okushandbook-filter");
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref state.DispatchError, ex);
                Volatile.Write(ref dispatchFailed, 1);
            }
        }, token);
        _ = task.ContinueWith(t =>
        {
            if (!t.IsCanceled && !t.IsFaulted) return;
            DispatchAbandon(dialog, state, generation, epoch, t.Exception?.GetBaseException());
        }, TaskScheduler.Default);
    }

    private void Snapshot(GuiDialogHandbook dialog, string? category, State state)
    {
        List<GuiHandbookPage> source = Pages(dialog);
        string locale = Lang.CurrentLocale;
        bool sameSource = ReferenceEquals(state.Source, source) && state.Locale == locale;
        if (sameSource && state.SourceCount == source.Count)
        {
            foreach (int i in state.LivePages) state.Input[i] = CaptureEntry(source[i], category, live: true);
            return;
        }
        if (sameSource && source.Count > state.SourceCount && state.Input.Count == state.SourceCount)
        {
            bool samePrefix = true;
            for (int i = 0; i < state.SourceCount; i++)
                if (!ReferenceEquals(state.Input[i].Page, source[i])) { samePrefix = false; break; }
            if (samePrefix)
            {
                var liveTypes = state.LiveTypes;
                foreach (int i in state.LivePages) state.Input[i] = CaptureEntry(source[i], category, live: true);
                state.Input.EnsureCapacity(source.Count);
                for (int i = state.SourceCount; i < source.Count; i++)
                {
                    var page = source[i];
                    var type = page.GetType();
                    if (!liveTypes.TryGetValue(type, out bool live)) liveTypes[type] = live = NeedsLiveCapture(type);
                    if (live) state.LivePages.Add(state.Input.Count);
                    state.Input.Add(CaptureEntry(page, category, live));
                }
                state.SourceCount = source.Count;
                return;
            }
        }

        state.Input.Clear();
        state.Input.EnsureCapacity(source.Count);
        state.LivePages.Clear();
        var types = state.LiveTypes;
        types.Clear();
        foreach (GuiHandbookPage page in source)
        {
            Type type = page.GetType();
            if (!types.TryGetValue(type, out bool live)) types[type] = live = NeedsLiveCapture(type);
            if (live) state.LivePages.Add(state.Input.Count);
            state.Input.Add(CaptureEntry(page, category, live));
        }
        state.Source = source;
        state.SourceCount = source.Count;
        state.Locale = locale;
    }

    private static bool NeedsLiveCapture(Type type)
    {
        if (type != typeof(GuiHandbookTextPage) && type != typeof(GuiHandbookTutorialPage)
            && type != typeof(GuiHandbookItemStackPage) && type != typeof(GuiHandbookGroupedItemstackPage)
            && type != typeof(GuiHandbookCommandPage) && type != typeof(GuiHandbookMealRecipePage)) return true;
        return Patched(nameof(GuiHandbookPage.GetPageText)) || Patched("get_CategoryCode") || Patched("get_IsDuplicate") || Patched("get_SearchWeightOffset");

        bool Patched(string name) => AccessTools.Method(type, name, Type.EmptyTypes) is { } method && OkusHandbookSystem.HasForeignPatches(method);
    }

    private Entry CaptureEntry(GuiHandbookPage page, string? category, bool live)
    {
        string? pageCategory = page.CategoryCode;
        if ((arlActive && Arl?.Excludes(page) == true) || (live && category != null && pageCategory != category) || page.IsDuplicate)
            return new Entry(page, pageCategory, true, "", "", 0);
        PageText text = page.GetPageText();
        if (!live && page.GetType() == typeof(GuiHandbookTextPage))
            text = mod.Corpus?.Reuse((GuiHandbookTextPage)page, text) ?? text;
        return new Entry(page, pageCategory, false, text.Title ?? "", text.Text ?? "", 1f + page.SearchWeightOffset);
    }

    private static (Regex? Loose, Regex? Strict) SearchRegex(string search, bool baseline)
    {
        if (baseline)
            return (GuiDialog.RegexFromSearchText(search, false), GuiDialog.RegexFromSearchText(search, true));
        lock (RegexLock)
        {
            if (regexSearch == search) return (looseRegex, strictRegex);
            regexSearch = search;
            looseRegex = search.Length == 0 ? null : GuiDialog.RegexFromSearchText(search, false);
            strictRegex = looseRegex == null ? null : GuiDialog.RegexFromSearchText(search, true);
            return (looseRegex, strictRegex);
        }
    }

    internal static void Match(List<Entry> input, string search, string? category, int batch, List<Score> output, Func<bool>? cancelled = null, bool baseline = false)
    {
        output.Clear();
        if (cancelled?.Invoke() == true) return;
        var (regex, strict) = SearchRegex(search, baseline);
        for (int i = 0; i < input.Count;)
        {
            int end = i + Math.Min(batch, input.Count - i);
            for (; i < end; i++)
            {
                Entry entry = input[i];
                if (entry.Excluded || (category != null && entry.Category != category)) continue;
                if (regex == null)
                {
                    output.Add(new Score(i, 0, 0, 0, 0, 0));
                    continue;
                }
                int title = baseline ? GuiDialog.CountMatches(entry.Title, regex) : regex.Count(entry.Title.AsSpan());
                int exact = baseline ? GuiDialog.CountMatches(entry.Title, strict!) : 0;
                int text = baseline ? GuiDialog.CountMatches(entry.Text, regex) : regex.Count(entry.Text.AsSpan());
                if (title == 0 && text == 0) continue;
                if (!baseline && title != 0) exact = strict!.Count(entry.Title.AsSpan());
                output.Add(new Score(i, exact, title, entry.Title.Length, text, entry.Weight));
            }
            if (cancelled?.Invoke() == true) return;
        }
        if (search.Length > 0) output.Sort(CompareScores);
    }

    private static int CompareScores(Score a, Score b)
    {
        int cmp = b.Strict - a.Strict;
        if (cmp != 0) return cmp;
        cmp = b.Title - a.Title;
        if (cmp != 0) return cmp;
        cmp = b.Weight.CompareTo(a.Weight);
        if (cmp != 0) return cmp;
        cmp = a.Length - b.Length;
        return cmp != 0 ? cmp : b.Text - a.Text;
    }

    private void DispatchAbandon(GuiDialogHandbook dialog, State state, long generation, int epoch, Exception? error)
    {
        try
        {
            mod.Api.Event.EnqueueMainThreadTask(() => Abandon(dialog, state, generation, epoch, error), "okushandbook-filter-abandon");
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref state.DispatchError, ex);
            Volatile.Write(ref dispatchFailed, 1);
        }
    }

    private void Abandon(GuiDialogHandbook dialog, State state, long generation, int epoch, Exception? error)
    {
        if (state.RunningGeneration != generation) return;
        state.Running = false;
        state.RunningGeneration = 0;
        bool pending = state.Pending;
        state.Pending = false;
        if (state.Disposed || epoch != Volatile.Read(ref worldEpoch) || OkusHandbookSystem.Current != mod) return;
        if (error != null) Disable(state, error);
        if (pending) dialog.FilterItems();
    }

    private void Complete(GuiDialogHandbook dialog, State state, long generation, int epoch, string? search, string? category, long elapsed, Exception? error)
    {
        if (state.RunningGeneration != generation) return;
        state.Running = false;
        state.RunningGeneration = 0;
        bool pending = state.Pending;
        state.Pending = false;
        if (state.Disposed || epoch != Volatile.Read(ref worldEpoch) || OkusHandbookSystem.Current != mod) return;
        workerTicks += elapsed;
        if (error != null) Disable(state, error);
        if (pending)
        {
            dialog.FilterItems();
            return;
        }
        if (generation != Volatile.Read(ref state.Generation) || Loading(dialog)) return;
        if (error != null || search != Search(dialog) || category != dialog.currentCatgoryCode || UseVanilla())
        {
            dialog.FilterItems();
            return;
        }

        try
        {
            long started = Stopwatch.GetTimestamp();
            var shown = Shown(dialog);
            shown.Clear();
            shown.EnsureCapacity(state.Output.Count);
            foreach (Score score in state.Output) shown.Add(state.Input[score.Index].Page);
            var overview = Overview(dialog);
            var flatList = overview.GetFlatList("stacklist");
            flatList.CalcTotalHeight();
            overview.GetScrollbar("scrollbar").SetHeights((float)Height(dialog), (float)flatList.insideBounds.fixedHeight);
            applyTicks += Stopwatch.GetTimestamp() - started;
            applied++;
        }
        catch (Exception ex)
        {
            Disable(state, ex);
            dialog.FilterItems();
        }
    }

    private void Disable(State state, Exception error)
    {
        state.Disabled = true;
        mod.Warn("async filtering failed; using vanilla for this handbook", error);
    }

    public void ResetStats()
    {
        applied = coalesced = snapshotTicks = workerTicks = applyTicks = 0;
    }

    public string Stats() => $"filter: {applied} applied, {coalesced} coalesced; total snapshot/worker/apply {Ms(snapshotTicks):N1}/{Ms(workerTicks):N1}/{Ms(applyTicks):N1} ms";

    public string Benchmark()
    {
        foreach (var gui in mod.Api.Gui.LoadedGuis)
        {
            if (gui is not GuiDialogHandbook dialog || Loading(dialog) || Pages(dialog).Count == 0) continue;
            List<Entry> input = [];
            long start = Stopwatch.GetTimestamp();
            foreach (GuiHandbookPage page in Pages(dialog))
            {
                var entry = CaptureEntry(page, null, live: true);
                if (!entry.Excluded) input.Add(entry);
                if (input.Count == 4000) break;
            }
            double snapshot = Ms(Stopwatch.GetTimestamp() - start);
            string search = Search(dialog) is { Length: > 0 } query ? query : "clay";
            List<Score> baseline = [], optimized = [];
            Match(input, search, null, int.MaxValue, baseline, baseline: true);
            Match(input, search, null, mod.Config.BatchSize, optimized);
            start = Stopwatch.GetTimestamp();
            Match(input, search, null, int.MaxValue, baseline, baseline: true);
            double vanilla = Ms(Stopwatch.GetTimestamp() - start);
            start = Stopwatch.GetTimestamp();
            Match(input, search, null, mod.Config.BatchSize, optimized);
            double fast = Ms(Stopwatch.GetTimestamp() - start);
            bool equal = baseline.Count == optimized.Count;
            for (int i = 0; equal && i < baseline.Count; i++) equal = baseline[i].Index == optimized[i].Index;
            double gain = vanilla > 0 ? (1.0 - fast / vanilla) * 100.0 : 0;
            return $"{input.Count} live pages, {optimized.Count} matches for '{search}', order {(equal ? "identical" : "DIFFERS")}; snapshot {snapshot:N2} ms, vanilla matcher {vanilla:N2} ms, Okus matcher {fast:N2} ms ({gain:N0}% less matcher CPU; excludes GUI updates).";
        }
        return "No loaded handbook pages. Open the handbook first.";
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
}
