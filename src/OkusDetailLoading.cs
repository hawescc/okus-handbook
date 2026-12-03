using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.GameContent;

namespace OkusHandbook;

internal sealed class OkusDetailLoading(OkusHandbookSystem mod)
{
    private static readonly Type DialogType = typeof(GuiDialogHandbook);
    private static readonly Type PageType = typeof(GuiHandbookItemStackPage);
    private static readonly Type BehaviorType = typeof(CollectibleBehaviorHandbookTextAndExtraInfo);
    private static readonly MethodInfo Info = AccessTools.DeclaredMethod(BehaviorType, "GetHandbookInfo", OkusDetail.InfoArgs);
    private static readonly MethodInfo Init = AccessTools.DeclaredMethod(DialogType, "initDetailGui", []);
    private static readonly MethodInfo Overview = AccessTools.DeclaredMethod(DialogType, nameof(GuiDialogHandbook.initOverviewGui), []);
    private static readonly MethodInfo Filter = AccessTools.DeclaredMethod(DialogType, nameof(GuiDialogHandbook.FilterItems), []);
    private static readonly MethodInfo Opened = AccessTools.DeclaredMethod(DialogType, nameof(GuiDialogHandbook.OnGuiOpened), []);
    private static readonly FieldInfo OverviewComposer = AccessTools.Field(DialogType, "overviewGui");
    private static readonly MethodInfo OnCompose = AccessTools.DeclaredMethod(typeof(ModSystemSurvivalHandbook), "onComposePage");
    private static readonly FieldInfo History = AccessTools.Field(DialogType, "browseHistory");
    private static readonly MethodInfo General = Section("addGeneralInfo");
    private static readonly MethodInfo Drops = Section("addDropsInfo");
    private static readonly MethodInfo Obtained = Section("addObtainedThroughInfo");
    private static readonly MethodInfo Found = Section("addFoundInInfo");
    private static readonly MethodInfo AlloyFor = Section("addAlloyForInfo");
    private static readonly MethodInfo AlloyFrom = Section("addAlloyedFromInfo");
    private static readonly MethodInfo Processes = Section("addProcessesIntoInfo");
    private static readonly MethodInfo Processor = Section("addProcessorForInfo");
    private static readonly MethodInfo Ingredient = Section("addIngredientForInfo");
    private static readonly MethodInfo Created = Section("addCreatedByInfo");
    private static readonly MethodInfo Extra = Section("addExtraSections");
    private static readonly MethodInfo Eaten = Section("addEatenByInfo");
    private static readonly MethodInfo Storable = Section("addStorableInfo");
    private static readonly MethodInfo Stored = Section("addStoredInInfo");

    private GuiDialogHandbook? composing;
    private GuiDialogHandbook? deferredOverview;
    private Pending? pending;
    private bool itemHotkey;
    private bool synchronousFallback;
    private bool enabled;
    private long started, completed, bypassed;
    private readonly Dictionary<string, double> peakSteps = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> expanded = new(StringComparer.Ordinal);

    private sealed class Pending(GuiDialogHandbook dialog, GuiHandbookPage page, ItemSlot slot,
        CollectibleBehaviorHandbookTextAndExtraInfo behavior, ICoreClientAPI api, ItemStack[] stacks,
        ActionConsumable<string> open)
    {
        public readonly GuiDialogHandbook Dialog = dialog;
        public readonly GuiHandbookPage Page = page;
        public readonly ItemSlot Slot = slot;
        public readonly ItemStack Target = slot.Itemstack!;
        public readonly CollectibleBehaviorHandbookTextAndExtraInfo Behavior = behavior;
        public readonly ICoreClientAPI Api = api;
        public readonly IWorldAccessor World = api.World;
        public readonly ItemStack[] Stacks = stacks;
        public readonly ActionConsumable<string> Open = open;
        public Task<OkusDetail.Prepared>? Candidates;
        public readonly List<RichTextComponentBase> Components = [];
        public readonly List<ItemStack> Containers = [];
        public readonly List<ItemStack> Fuels = [];
        public readonly List<ItemStack> Molds = [];
        public readonly List<ItemStack> Anvils = [];
        public readonly List<ItemStack> BreakBlocks = [];
        public IEnumerator<string>? Steps;
        public RichTextComponentBase[]? Result;
        public Task<Bulk>? Bulk;
    }

    private sealed record Bulk(List<RichTextComponentBase> Ingredient, List<RichTextComponentBase> Created, bool HaveText);
    private static MethodInfo Section(string name) => AccessTools.DeclaredMethod(BehaviorType, name);
    private static OkusDetailLoading? Owner => OkusHandbookSystem.Current?.DetailLoading;
    private bool OnMainThread => mod.OnMainThread;
    private bool IsHoveringItem => mod.Api.World.Player?.InventoryManager.CurrentHoveredSlot?.Itemstack != null;
    private static bool Safe(params MethodInfo[] methods) =>
        methods.All(method => method != null && !OkusHandbookSystem.HasForeignPatches(method));

    public void Install()
    {
        MethodInfo[] sections = [General, Drops, Obtained, Found, AlloyFor, AlloyFrom,
            Processes, Processor, Ingredient, Created, Extra, Eaten, Storable, Stored];
        if (History == null || sections.Any(method => method == null)) return;
        var hooks = typeof(OkusDetailLoading);
        enabled = mod.Patch(DialogType, "initDetailGui", [], hooks, nameof(EnterComposition), finalizer: nameof(ExitComposition))
            && mod.Patch(DialogType, nameof(GuiDialogHandbook.OnRenderGUI), [typeof(float)], hooks, postfix: nameof(Rendered))
            && mod.Patch(DialogType, nameof(GuiDialogHandbook.OnGuiClosed), [], hooks, nameof(DialogChanged))
            && mod.Patch(DialogType, nameof(GuiDialogHandbook.Dispose), [], hooks, nameof(DialogChanged))
            && mod.Patch(DialogType, "loadEntries", [], hooks, nameof(DialogChanged))
            && mod.Patch(BehaviorType, nameof(CollectibleBehaviorHandbookTextAndExtraInfo.GetHandbookInfo),
                OkusDetail.InfoArgs, hooks, nameof(HandbookInfoPrefix), priority: Priority.First);
        if (enabled && OverviewComposer != null &&
            mod.Patch(typeof(ModSystemSurvivalHandbook), "OnSurvivalHandbookHotkey", [typeof(KeyCombination)], hooks,
                nameof(EnterHotkey), finalizer: nameof(ExitHotkey)))
            mod.Patch(DialogType, nameof(GuiDialogHandbook.OnGuiOpened), [], hooks, transpiler: nameof(DeferOverview));
        if (enabled && mod.Config.AsyncDetailSections)
        {
            mod.Patch(typeof(CairoFont), nameof(CairoFont.GetTextExtents), [typeof(string)],
                typeof(OkusCairoGate), nameof(OkusCairoGate.Begin), finalizer: nameof(OkusCairoGate.End));
            mod.Patch(typeof(FrameProfilerUtil), nameof(FrameProfilerUtil.Mark), [typeof(string)],
                typeof(OkusThreadSafety), nameof(OkusThreadSafety.MainThreadMark));
            mod.Patch(typeof(FrameProfilerUtil), nameof(FrameProfilerUtil.Mark), [typeof(string), typeof(object)],
                typeof(OkusThreadSafety), nameof(OkusThreadSafety.MainThreadMark));
            mod.Patch(typeof(SlideshowGridRecipeTextComponent), "GenerateHover", [],
                typeof(OkusThreadSafety), nameof(OkusThreadSafety.MainThreadHover));
            foreach (var args in new[]
            {
                new[] { typeof(string), typeof(CairoFont), typeof(int), typeof(int), typeof(TextBackground), typeof(EnumTextOrientation), typeof(bool) },
                new[] { typeof(string), typeof(CairoFont), typeof(int), typeof(int), typeof(TextBackground) },
                new[] { typeof(string), typeof(CairoFont), typeof(TextBackground) },
                new[] { typeof(string), typeof(CairoFont), typeof(int), typeof(TextBackground), typeof(EnumTextOrientation) }
            })
                mod.Patch(typeof(TextTextureUtil), nameof(TextTextureUtil.GenTextTexture), args,
                    typeof(OkusTextureDeferral), nameof(OkusTextureDeferral.Defer));
        }
    }

    private static void EnterHotkey(out bool __state)
    {
        __state = false;
        if (Owner is not { enabled: true, OnMainThread: true } owner) return;
        __state = owner.itemHotkey;
        owner.itemHotkey = owner.IsHoveringItem;
    }

    private static void ExitHotkey(bool __state)
    {
        if (Owner is { OnMainThread: true } owner) owner.itemHotkey = __state;
    }

    private static IEnumerable<CodeInstruction> DeferOverview(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        if (code.Count(instruction => instruction.Calls(Overview)) != 1 ||
            code.Count(instruction => instruction.Calls(Filter)) != 1) return code;
        foreach (var instruction in code)
        {
            if (instruction.Calls(Overview))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = AccessTools.DeclaredMethod(typeof(OkusDetailLoading), nameof(OpenOverview));
            }
            else if (instruction.Calls(Filter))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = AccessTools.DeclaredMethod(typeof(OkusDetailLoading), nameof(FilterOverview));
            }
        }
        return code;
    }

    private static void OpenOverview(GuiDialogHandbook dialog)
    {
        if (Owner is { itemHotkey: true } owner && dialog is GuiDialogSurvivalHandbook &&
            Safe(Opened, Overview) && OverviewComposer.GetValue(dialog) is GuiComposer)
            owner.deferredOverview = dialog;
        else dialog.initOverviewGui();
    }

    private static void FilterOverview(GuiDialogHandbook dialog)
    {
        if (Owner?.deferredOverview != dialog) dialog.FilterItems();
    }

    private static void EnterComposition(GuiDialogHandbook __instance, out GuiDialogHandbook? __state)
    {
        __state = null;
        if (Owner is not { enabled: true, OnMainThread: true } owner) return;
        __state = owner.composing;
        owner.composing = __instance;
        OkusHandbookSystem.Current?.Progressive?.CancelAll();
        if (owner.pending is { } request && request.Dialog == __instance && request.Result == null &&
            ActivePage(__instance) != request.Page)
            owner.Cancel();
    }

    private static void ExitComposition(GuiDialogHandbook? __state)
    {
        if (Owner is { OnMainThread: true } owner) owner.composing = __state;
    }

    private static GuiHandbookPage? ActivePage(GuiDialogHandbook dialog) =>
        History.GetValue(dialog) is Stack<BrowseHistoryElement> history && history.TryPeek(out var entry) ? entry.Page : null;

    private static bool HandbookInfoPrefix(CollectibleBehaviorHandbookTextAndExtraInfo __instance, ItemSlot inSlot,
        ICoreClientAPI capi, ItemStack[] allStacks,
        ActionConsumable<string> openDetailPageFor, ref RichTextComponentBase[] __result)
    {
        var owner = Owner;
        if (owner is not { enabled: true, synchronousFallback: false, composing: GuiDialogSurvivalHandbook dialog }
            || ActivePage(dialog) is not { } page) return true;

        if (!IsItemPage(page) || __instance.GetType() != BehaviorType || !Safe(Init, OnCompose)
            || allStacks == null || inSlot.Itemstack == null)
        {
            owner.bypassed++;
            return true;
        }

        if (owner.pending is { } request && request.Dialog == dialog && request.Page == page &&
            ReferenceEquals(request.Target, inSlot.Itemstack) && ReferenceEquals(request.Stacks, allStacks))
        {
            __result = request.Result ?? Loading(capi);
            if (request.Result != null)
            {
                owner.completed++;
                request.Components.Clear();
                owner.Cancel();
            }
            return false;
        }

        owner.Cancel();
        owner.pending = new Pending(dialog, page, inSlot, __instance, capi, allStacks, openDetailPageFor);
        owner.started++;
        __result = Loading(capi);
        return false;
    }

    private static bool IsItemPage(GuiHandbookPage page)
    {
        var type = page.GetType();
        return page is GuiHandbookItemStackPage ||
            type.FullName == "CombatOverhaul.Integration.HandbookGroupedWeaponPatches+CyclingWeaponHandbookPage" &&
            type.Assembly.GetName().Name == "OverhaullibLegacyCompat";
    }

    private static RichTextComponentBase[] Loading(ICoreClientAPI api) =>
        [new RichTextComponent(api, Lang.Get("Loading..."), CairoFont.WhiteSmallText())];

    private static void Rendered(GuiDialogHandbook __instance)
    {
        if (Owner is not { } owner) return;
        var active = ActivePage(__instance);
        if (owner.deferredOverview == __instance && active == null)
        {
            owner.deferredOverview = null;
            if (History.GetValue(__instance) is Stack<BrowseHistoryElement> { Count: 0 })
                __instance.initOverviewGui();
            __instance.FilterItems();
        }
        if (owner.pending is { } request && request.Dialog == __instance) owner.Advance(request);
    }

    private static void DialogChanged(GuiDialogHandbook __instance)
    {
        if (Owner is not { } owner) return;
        if (owner.deferredOverview == __instance) owner.deferredOverview = null;
        if (owner.pending?.Dialog == __instance) owner.Cancel();
    }

    private void Advance(Pending request)
    {
        if (!request.Dialog.IsOpened() || ActivePage(request.Dialog) != request.Page ||
            !ReferenceEquals(request.World, mod.Api.World))
        {
            Cancel();
            return;
        }
        if (!ReferenceEquals(request.Target, request.Slot.Itemstack))
        {
            Cancel();
            request.Dialog.ReloadPage();
            return;
        }
        try
        {
            if (request.Candidates == null)
            {
                if (mod.Detail?.WaitForIndex(request.Stacks) == true) return;
                request.Candidates = mod.Detail?.PrepareDetail(request.Stacks, request.Target) ??
                    Task.FromResult(new OkusDetail.Prepared(request.Stacks));
            }
            if (!request.Candidates.IsCompleted) return;

            var data = request.Candidates.GetAwaiter().GetResult();
            request.Steps ??= Generate(request, data.Overview).GetEnumerator();
            long frameStart = Stopwatch.GetTimestamp();
            while (true)
            {
                long start = Stopwatch.GetTimestamp();
                if (!(mod.Detail?.RunStep(data, request.Steps) ?? request.Steps.MoveNext())) break;
                string step = request.Steps.Current;
                peakSteps[step] = Math.Max(peakSteps.GetValueOrDefault(step), Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                if (Stopwatch.GetElapsedTime(frameStart).TotalMilliseconds >= 4) return;
            }
        }
        catch (Exception ex)
        {
            Cancel();
            mod.Api.Logger.Error("[Okus Handbook] incremental detail loading failed; using vanilla: " + ex);
            synchronousFallback = true;
            try { request.Dialog.ReloadPage(); }
            finally { synchronousFallback = false; }
            return;
        }

        if (pending != request) return;
        long composeStart = Stopwatch.GetTimestamp();
        request.Result = request.Components.ToArray();
        try { request.Dialog.ReloadPage(); }
        finally { if (pending == request) Cancel(); }
        peakSteps["compose GUI"] = Math.Max(peakSteps.GetValueOrDefault("compose GUI"),
            Stopwatch.GetElapsedTime(composeStart).TotalMilliseconds);
    }

    private Task<Bulk> StartBulk(Pending job, ICoreClientAPI api, ItemStack[] stacks,
        ActionConsumable<string> open, ItemStack stack, float top, List<ItemStack> containers,
        List<ItemStack> fuels, List<ItemStack> molds, List<ItemStack> anvils, bool haveText)
    {
        return Task.Run(() =>
        {
            var ingredient = new List<RichTextComponentBase>();
            bool afterIngredient = (bool)Ingredient.Invoke(job.Behavior,
                [api, stacks, open, stack, ingredient, top, containers, fuels, molds, haveText])!;
            var created = new List<RichTextComponentBase>();
            bool afterCreated = (bool)Created.Invoke(job.Behavior,
                [api, stacks, open, stack, created, top, containers, fuels, molds, anvils, afterIngredient])!;
            return new Bulk(Cap(ingredient, api, job), Cap(created, api, job), afterCreated);
        });
    }

    private List<RichTextComponentBase> Cap(List<RichTextComponentBase> components, ICoreClientAPI api, Pending job)
    {
        int baseLimit = mod.Config.DetailSectionLimit;
        if (baseLimit <= 0) return components;
        string code = job.Page.PageCode ?? "";
        int limit = baseLimit;
        if (expanded.TryGetValue(code, out int extra))
            limit = (int)Math.Min(int.MaxValue, (long)baseLimit * (extra + 1L));
        if (components.Count <= limit) return components;
        int hidden = components.Count - limit;
        components.RemoveRange(limit, hidden);
        components.Add(new LinkTextComponent(api, $"+{hidden} more entries (click to expand)\n", CairoFont.WhiteSmallText(),
            _ => Expand(job)));
        return components;
    }

    private static void Expand(Pending job)
    {
        if (Owner is not { } owner || job.Page.PageCode is not { } code) return;
        owner.expanded.AddOrUpdate(code, 1, (_, value) => value + 1);
        job.Dialog.ReloadPage();
    }

    private IEnumerable<string> Generate(Pending job, ItemStack[] candidates)
    {
        var api = job.Api;
        var stack = job.Target;
        var components = job.Components;
        var stacks = job.Stacks;
        var open = job.Open;
        var containers = job.Containers;
        var fuels = job.Fuels;
        var molds = job.Molds;
        var anvils = job.Anvils;
        var breaks = job.BreakBlocks;

        object?[] args = [job.Slot, api, stack, components, 0f, 0f];
        General.Invoke(job.Behavior, args);
        float top = (float)args[4]!, bottom = (float)args[5]!;
        yield return "general";

        int position = 0;
        while (position < candidates.Length)
        {
            long start = Stopwatch.GetTimestamp();
            int end = Math.Min(position + mod.Config.DetailBatchSize, candidates.Length);
            do
            {
                var source = candidates[position++];
                var collectible = source.Collectible;
                if (source.ItemAttributes?.KeyExists("cookingContainerSlots") == true) containers.Add(source);
                if (collectible.GetCombustibleProperties(job.World, source, null) != null) fuels.Add(source);
                if (collectible is BlockToolMold or BlockIngotMold) molds.Add(source);
                if (collectible is BlockAnvil) anvils.Add(source);
                var drops = source.Block?.GetDropsForHandbook(source, api.World.Player);
                if (drops != null)
                    foreach (var drop in drops)
                        if (drop.ResolvedItemstack!.Equals(job.World, stack, GlobalConstants.IgnoredStackAttributes))
                            breaks.Add(source);
            }
            while (position < end && Stopwatch.GetElapsedTime(start).TotalMilliseconds < 2);
            yield return "drops and processing scan";
        }

        Drops.Invoke(job.Behavior, [api, open, stack, components, top, breaks]);
        yield return "drops";
        bool haveText = Test(Obtained, api, stacks, open, stack, components, top, breaks);
        yield return "harvest";
        haveText = Test(Found, api, open, stack, components, top, haveText);
        haveText = Test(AlloyFor, api, open, stack, components, top, containers, fuels, haveText);
        yield return "sources and alloys";
        haveText = Test(AlloyFrom, api, stacks, open, stack, components, top, containers, fuels, haveText);
        yield return "alloy ingredients";
        haveText = Test(Processes, api, open, stack, components, top, bottom, containers, fuels, haveText);
        yield return "processing";
        haveText = Test(Processor, api, stacks, open, stack, components, top, bottom, containers, fuels, molds, anvils, haveText);
        yield return "processors";
        if (mod.Config.AsyncDetailSections)
        {
            job.Bulk ??= StartBulk(job, api, stacks, open, stack, top, containers, fuels, molds, anvils, haveText);
            while (!job.Bulk.IsCompleted) yield return "ingredient recipes";
            var bulk = job.Bulk.GetAwaiter().GetResult();
            OkusTextureDeferral.Flush();
            components.AddRange(bulk.Ingredient);
            components.AddRange(bulk.Created);
            haveText = bulk.HaveText;
            yield return "creation recipes";
        }
        else
        {
            haveText = Test(Ingredient, api, stacks, open, stack, components, top, containers, fuels, molds, haveText);
            yield return "ingredient recipes";
            Test(Created, api, stacks, open, stack, components, top, containers, fuels, molds, anvils, haveText);
            yield return "creation recipes";
        }
        Extra.Invoke(job.Behavior, [api, stack, components, top]);
        Eaten.Invoke(job.Behavior, [api, stack, components, top]);
        yield return "extra sections";
        Storable.Invoke(job.Behavior, [api, stacks, open, stack, components, top]);
        yield return "storable in";
        Stored.Invoke(job.Behavior, [api, stacks, open, stack, components, top]);
        yield return "stored in";
        stack.Collectible.GetCollectibleInterface<ICustomHandbookPageContent>()?.OnHandbookPageComposed(components, job.Slot, api, stacks, open);
        yield return "custom content";

        bool Test(MethodInfo method, params object?[] values) => (bool)method.Invoke(job.Behavior, values)!;
    }

    public void Cancel()
    {
        OkusTextureDeferral.Clear();
        var request = pending;
        pending = null;
        if (request == null) return;
        request.Steps?.Dispose();
        foreach (var component in request.Components) component.Dispose();
    }

    public void ResetStats()
    {
        started = completed = bypassed = 0;
        peakSteps.Clear();
    }

    public void LeaveWorld()
    {
        deferredOverview = null;
        expanded.Clear();
        Cancel();
    }

    public string Stats() =>
        $"Staged details {(enabled ? "enabled" : "unavailable")}, {started} started, {completed} completed, {bypassed} fell back\n" +
        (peakSteps.Count == 0 ? "No staged detail timings" :
            "Peak detail steps (ms): " + string.Join(", ", peakSteps.OrderByDescending(step => step.Value)
                .Select(step => $"{step.Key} {step.Value:F2}")));
}
