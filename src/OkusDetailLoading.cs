using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace OkusHandbook;

internal sealed class OkusDetailLoading(OkusHandbookSystem mod)
{
    private const int DisposeBatchSize = 64;
    private static readonly object CairoGate = new();
    private static readonly Type DialogType = typeof(GuiDialogHandbook);
    private static readonly Type BehaviorType = typeof(CollectibleBehaviorHandbookTextAndExtraInfo);
    private static readonly MethodInfo Info = AccessTools.DeclaredMethod(BehaviorType, "GetHandbookInfo", OkusDetail.InfoArgs);
    private static readonly MethodInfo Init = AccessTools.DeclaredMethod(DialogType, "initDetailGui", []);
    private static readonly MethodInfo Overview = AccessTools.DeclaredMethod(DialogType, nameof(GuiDialogHandbook.initOverviewGui), []);
    private static readonly MethodInfo Filter = AccessTools.DeclaredMethod(DialogType, nameof(GuiDialogHandbook.FilterItems), []);
    private static readonly MethodInfo Opened = AccessTools.DeclaredMethod(DialogType, nameof(GuiDialogHandbook.OnGuiOpened), []);
    private static readonly FieldInfo OverviewComposer = AccessTools.Field(DialogType, "overviewGui");
    private static readonly AccessTools.FieldRef<GuiDialogHandbook, Dictionary<string, int>> PageNumbers =
        AccessTools.FieldRefAccess<GuiDialogHandbook, Dictionary<string, int>>("pageNumberByPageCode");
    private static readonly AccessTools.FieldRef<GuiDialogHandbook, bool> LoadingPages =
        AccessTools.FieldRefAccess<GuiDialogHandbook, bool>("loadingPagesAsync");
    private static readonly MethodInfo OnCompose = AccessTools.DeclaredMethod(typeof(ModSystemSurvivalHandbook), "onComposePage");
    private static readonly FieldInfo History = AccessTools.Field(DialogType, "browseHistory");
    private static readonly FieldInfo DetailViewGui = AccessTools.Field(DialogType, "detailViewGui");
    private static readonly MethodInfo DetailScroll = AccessTools.DeclaredMethod(DialogType, "OnNewScrollbarvalueDetailPage", [typeof(float)]);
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
    private static readonly Type MealPage = typeof(GuiHandbookMealRecipePage);
    private static readonly Type[] MealComposeArgs = [typeof(GuiComposer), typeof(ElementBounds),
        typeof(ItemStack[]), typeof(ActionConsumable<string>)];
    private static readonly MethodInfo MealText = AccessTools.DeclaredMethod(MealPage, "GetPageText",
        [typeof(ICoreClientAPI), typeof(ItemStack[]), typeof(ActionConsumable<string>)]);
    private static readonly MethodInfo MealIngredients = AccessTools.DeclaredMethod(MealPage, "getIngredientStacks",
        [typeof(ICoreClientAPI), typeof(CookingRecipeIngredient), typeof(ItemStack[])]);
    private static readonly MethodInfo MealNutrition = AccessTools.DeclaredMethod(MealPage, "getNutritionFacts",
        [typeof(ICoreClientAPI), typeof(ItemStack[]), typeof(int)]);
    private static readonly MethodInfo MealHeading = AccessTools.DeclaredMethod(MealPage, "addIngredientHeading",
        [typeof(List<RichTextComponentBase>), typeof(ICoreClientAPI), typeof(CookingRecipeIngredient),
            typeof(string), typeof(List<ItemStack>), typeof(ActionConsumable<string>)]);

    private GuiDialogHandbook? composing;
    private GuiDialogHandbook? deferredOverview;
    private Pending? pending;
    private PendingMeal? mealPending;
    private bool itemHotkey;
    private bool synchronousFallback;
    private bool enabled;
    private string? disabledReason;
    private bool overviewEnabled;
    private string? overviewDisabledReason;
    private bool scrollArmed, scrollReady;
    private GuiHandbookPage? scrollPage;
    private GuiDialogHandbook? scrollDialog;
    private float scrollValue;
    private long started, completed, bypassed, recipesStarted, recipesCompleted, lastNotLoaded, lastDetailNotLoaded;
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
        public Task<IngredientBulk>? IngredientWork;
        public Task<CreatedBulk>? CreatedWork;
        public bool IngredientConsumed;
        public bool CreatedConsumed;
        public bool ForceSync;
        public CancellationTokenSource Cancellation = new();
        public readonly OkusTextureDeferral.Owner Textures = new();
    }

    private sealed class PendingMeal(GuiHandbookMealRecipePage page, GuiDialogHandbook dialog,
        ICoreClientAPI api, ItemStack[] stacks, ActionConsumable<string> open, OkusMealSnapshot snapshot)
    {
        public readonly GuiHandbookMealRecipePage Page = page;
        public readonly GuiDialogHandbook Dialog = dialog;
        public readonly ICoreClientAPI Api = api;
        public readonly ItemStack[] Stacks = stacks;
        public readonly ActionConsumable<string> Open = open;
        public readonly OkusMealSnapshot Snapshot = snapshot;
        public Task<RichTextComponentBase[]>? Work;
        public RichTextComponentBase[]? Result;
        public bool Reloaded;
        public readonly CancellationTokenSource Cancellation = new();
        public readonly OkusTextureDeferral.Owner Textures = new();

        public void Start()
        {
            if (MealText == null) return;
            Work = OkusWork.Run(OkusLane.Interactive, _ =>
            {
                using var meal = OkusMealSnapshot.Use(Snapshot);
                using var worker = OkusMealSnapshot.EnterWorker();
                using var own = OkusTextureDeferral.Own(Textures);
                try { return (RichTextComponentBase[])MealText.Invoke(Page, [Api, Stacks, Open])!; }
                catch (TargetInvocationException ex) { throw ex.InnerException ?? ex; }
            }, Cancellation.Token);
        }

        public void Discard()
        {
            bool consumed = Result != null;
            if (Result is { } result) Dispose(result);
            Result = null;
            if (consumed) return;
            if (Work == null) return;
            DisposeLater(Work, action => Api.Event.EnqueueMainThreadTask(action, "okushandbook-discard"), Dispose);
        }
    }

    private sealed record IngredientBulk(List<RichTextComponentBase> Components, List<RichTextComponentBase> Hidden, bool HaveText);
    private sealed record CreatedBulk(List<RichTextComponentBase> Components, List<RichTextComponentBase> Hidden, bool HaveText);
    private static MethodInfo Section(string name) => AccessTools.DeclaredMethod(BehaviorType, name);
    private static OkusDetailLoading? Owner => OkusHandbookSystem.Current?.DetailLoading;
    private bool OnMainThread => mod.OnMainThread;
    private static bool MainThread() => OkusHandbookSystem.Current?.OnMainThread ?? true;
    private static void CairoBegin(out bool __state)
    {
        Monitor.Enter(CairoGate);
        __state = true;
    }
    private static void CairoEnd(bool __state)
    {
        if (__state) Monitor.Exit(CairoGate);
    }
    private bool IsHoveringItem => mod.Api.World.Player?.InventoryManager.CurrentHoveredSlot?.Itemstack != null;

    private bool HoveredPageReady(GuiDialogHandbook dialog)
    {
        var stack = mod.Api.World.Player?.InventoryManager.CurrentHoveredSlot?.Itemstack;
        if (stack?.Collectible == null) return false;
        string? code = stack.Collectible.GetCollectibleInterface<IHandBookPageCodeProvider>()?
            .HandbookPageCodeForStack(mod.Api.World, stack) ?? GuiHandbookItemStackPage.PageCodeForStack(stack);
        var numbers = PageNumbers(dialog);
        if (code != null && numbers.ContainsKey(code)) return true;
        return numbers.ContainsKey(GuiHandbookItemStackPage.PageCodeForStack(new ItemStack(stack.Collectible, 1)));
    }

    private bool HandbookLoading(GuiDialogHandbook dialog) =>
        LoadingPages(dialog) || mod.PageBatch?.IsStaging(dialog) == true;

    private static bool OpenDetailPrefix(GuiDialogHandbook __instance, string pageCode)
    {
        var owner = Owner;
        if (owner is not { enabled: true, itemHotkey: true, OnMainThread: true }) return true;
        if (PageNumbers(__instance).ContainsKey(pageCode)) return true;
        if (!owner.HandbookLoading(__instance)) return true;
        owner.NotifyNotLoaded();
        return false;
    }

    private void NotifyNotLoaded()
    {
        long now = Stopwatch.GetTimestamp();
        if (lastNotLoaded != 0 && Stopwatch.GetElapsedTime(lastNotLoaded, now).TotalSeconds < 2) return;
        lastNotLoaded = now;
        mod.Api?.ShowChatMessage("Handbook is still loading; this item page is not ready yet.");
    }

    private void NotifyDetailNotLoaded()
    {
        long now = Stopwatch.GetTimestamp();
        if (lastDetailNotLoaded != 0 && Stopwatch.GetElapsedTime(lastDetailNotLoaded, now).TotalSeconds < 3) return;
        lastDetailNotLoaded = now;
        mod.Api?.ShowChatMessage("Handbook recipes are still loading; recipe and ingredient lists are not ready yet.");
    }
    private static bool Safe(params MethodInfo[] methods) =>
        methods.All(method => method != null && !OkusHandbookSystem.HasForeignPatches(method));

    public void Install()
    {
        MethodInfo[] sections = [General, Drops, Obtained, Found, AlloyFor, AlloyFrom,
            Processes, Processor, Ingredient, Created, Extra, Eaten, Storable, Stored];
        if (History == null || sections.Any(method => method == null))
        {
            disabledReason = "game methods missing";
            return;
        }
        var hooks = typeof(OkusDetailLoading);
        enabled = mod.Patch(DialogType, "initDetailGui", [], hooks, nameof(EnterComposition), postfix: nameof(Composed),
                finalizer: nameof(ExitComposition))
            && mod.Patch(DialogType, nameof(GuiDialogHandbook.OpenDetailPageFor), [typeof(string)], hooks, nameof(OpenDetailPrefix))
            && mod.Patch(DialogType, nameof(GuiDialogHandbook.OnRenderGUI), [typeof(float)], hooks, postfix: nameof(Rendered))
            && mod.Patch(DialogType, nameof(GuiDialogHandbook.OnGuiClosed), [], hooks, nameof(DialogChanged))
            && mod.Patch(DialogType, nameof(GuiDialogHandbook.Dispose), [], hooks, nameof(DialogChanged))
            && mod.Patch(DialogType, "loadEntries", [], hooks, nameof(DialogChanged))
            && mod.Patch(BehaviorType, nameof(CollectibleBehaviorHandbookTextAndExtraInfo.GetHandbookInfo),
                OkusDetail.InfoArgs, hooks, nameof(HandbookInfoPrefix), priority: Priority.First);
        if (!enabled) disabledReason = "patch install failed";
        if (!enabled)
            overviewDisabledReason = "staged details off";
        else if (OverviewComposer == null)
            overviewDisabledReason = "game methods missing";
        else if (!mod.Patch(typeof(ModSystemSurvivalHandbook), "OnSurvivalHandbookHotkey", [typeof(KeyCombination)], hooks,
                     nameof(EnterHotkey), finalizer: nameof(ExitHotkey)))
            overviewDisabledReason = "patch install failed";
        else
        {
            overviewEnabled = mod.Patch(DialogType, nameof(GuiDialogHandbook.OnGuiOpened), [], hooks, transpiler: nameof(DeferOverview));
            if (!overviewEnabled) overviewDisabledReason = "patch install failed";
        }
        if (enabled && mod.Config.AsyncDetailSections)
        {
            mod.Patch(MealPage, nameof(GuiHandbookMealRecipePage.ComposePage), MealComposeArgs, hooks,
                prefix: nameof(MealPagePrefix));
            mod.Patch(typeof(CairoFont), nameof(CairoFont.GetTextExtents), [typeof(string)],
                hooks, nameof(CairoBegin), finalizer: nameof(CairoEnd));
            mod.Patch(typeof(FrameProfilerUtil), nameof(FrameProfilerUtil.Mark), [typeof(string)],
                hooks, nameof(MainThread));
            mod.Patch(typeof(FrameProfilerUtil), nameof(FrameProfilerUtil.Mark), [typeof(string), typeof(object)],
                hooks, nameof(MainThread));
            mod.Patch(typeof(SlideshowGridRecipeTextComponent), "GenerateHover", [],
                hooks, nameof(MainThread));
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
        {
            if (owner.HoveredPageReady(dialog))
            {
                owner.deferredOverview = dialog;
                return;
            }
            if (owner.HandbookLoading(dialog)) owner.NotifyNotLoaded();
        }
        dialog.initOverviewGui();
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
        if (owner.mealPending is { Result: null } meal && meal.Dialog == __instance &&
            ActivePage(__instance) != meal.Page)
            owner.CancelMeal();
        if (owner.scrollArmed && (owner.scrollDialog != __instance ||
            !ReferenceEquals(ActivePage(__instance), owner.scrollPage)))
            owner.ClearScroll();
    }

    private static void ExitComposition(GuiDialogHandbook? __state)
    {
        if (Owner is { OnMainThread: true } owner) owner.composing = __state;
    }

    private static void Composed(GuiDialogHandbook __instance)
    {
        if (Owner is not { scrollReady: true } owner) return;
        try
        {
            if (owner.scrollPage == null || !ReferenceEquals(ActivePage(__instance), owner.scrollPage) ||
                DetailViewGui.GetValue(__instance) is not GuiComposer gui ||
                Vintagestory.API.Client.GuiComposerHelpers.GetScrollbar(gui, "scrollbar") is not { } scrollbar ||
                DetailScroll == null || History.GetValue(__instance) is not Stack<BrowseHistoryElement> { Count: > 0 })
                return;
            scrollbar.CurrentYPosition = owner.scrollValue;
            DetailScroll.Invoke(__instance, [owner.scrollValue]);
        }
        catch (Exception ex) { OkusHandbookSystem.Current?.Debug("scroll restore skipped: " + ex.Message); }
        finally { owner.ClearScroll(); }
    }

    internal void BeginLoadingScroll(GuiDialogHandbook dialog, GuiHandbookPage page)
    {
        if (History.GetValue(dialog) is not Stack<BrowseHistoryElement> history || !history.TryPeek(out var entry) ||
            !ReferenceEquals(entry.Page, page)) return;
        scrollPage = page;
        scrollDialog = dialog;
        scrollValue = entry.PosY;
        scrollArmed = true;
        scrollReady = false;
        entry.PosY = 0;
    }

    internal void MarkScrollReady(GuiHandbookPage page)
    {
        if (scrollArmed && ReferenceEquals(scrollPage, page)) scrollReady = true;
    }

    private void ClearScroll()
    {
        scrollArmed = false;
        scrollReady = false;
        scrollPage = null;
        scrollDialog = null;
        scrollValue = 0;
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
                owner.MarkScrollReady(page);
                request.Components.Clear();
                owner.Cancel();
            }
            return false;
        }

        owner.Cancel();
        owner.CancelMeal();
        owner.pending = new Pending(dialog, page, inSlot, __instance, capi, allStacks, openDetailPageFor);
        owner.started++;
        var inline = owner.TryCompleteNow(owner.pending);
        if (inline == InlineResult.Done)
        {
            var done = owner.pending;
            owner.pending = null;
            done.Steps?.Dispose();
            OkusTextureDeferral.Discard(done.Textures);
            done.Components.Clear();
            owner.completed++;
            owner.MarkScrollReady(page);
            __result = done.Result!;
            return false;
        }
        if (inline == InlineResult.Failed)
        {
            if (owner.ResetForSync(owner.pending))
            {
                var retry = owner.TryCompleteNow(owner.pending);
                if (retry == InlineResult.Done)
                {
                    var done = owner.pending;
                    owner.pending = null;
                    done.Steps?.Dispose();
                    OkusTextureDeferral.Discard(done.Textures);
                    done.Components.Clear();
                    owner.completed++;
                    owner.MarkScrollReady(page);
                    __result = done.Result!;
                    return false;
                }
                if (retry == InlineResult.Pending)
                {
                    __result = Loading(capi);
                    return false;
                }
            }
            owner.Cancel();
            return true;
        }
        __result = Loading(capi);
        return false;
    }

    private enum InlineResult { Done, Pending, Failed }

    private InlineResult TryCompleteNow(Pending request)
    {
        try
        {
            if (mod.Detail?.WaitForIndex(request.Stacks) == true)
            {
                NotifyDetailNotLoaded();
                return InlineResult.Pending;
            }
            request.Candidates ??= mod.Detail?.PrepareDetail(request.Stacks, request.Target, request.Cancellation.Token)
                ?? Task.FromResult(new OkusDetail.Prepared(request.Stacks));
            if (!request.Candidates.IsCompletedSuccessfully) return InlineResult.Pending;
            var data = request.Candidates.GetAwaiter().GetResult();
            if (!TryStep(request, data, mod.Config.InlineDetailBudgetMs)) return InlineResult.Pending;
            request.Result = request.Components.ToArray();
            return InlineResult.Done;
        }
        catch (Exception ex)
        {
            mod.Debug("inline detail compose skipped: " + ex.Message);
            return InlineResult.Failed;
        }
    }

    private bool TryStep(Pending request, OkusDetail.Prepared data, double budgetMs)
    {
        request.Steps ??= Generate(request, data.Overview).GetEnumerator();
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            long stepStart = Stopwatch.GetTimestamp();
            if (!(mod.Detail?.RunStep(data, request.Steps) ?? request.Steps.MoveNext())) return true;
            string step = request.Steps.Current;
            peakSteps[step] = Math.Max(peakSteps.GetValueOrDefault(step), Stopwatch.GetElapsedTime(stepStart).TotalMilliseconds);
            if (request.IngredientWork is { IsCompleted: false } || request.CreatedWork is { IsCompleted: false }) return false;
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= budgetMs) return false;
        }
    }

    private static bool MealPagePrefix(GuiHandbookMealRecipePage __instance, GuiComposer detailViewGui,
        ElementBounds textBounds, ItemStack[] allstacks, ActionConsumable<string> openDetailPageFor)
    {
        var owner = Owner;
        var detail = OkusHandbookSystem.Current?.Detail;
        if (owner is not { enabled: true, synchronousFallback: false, composing: GuiDialogSurvivalHandbook dialog }
            || !ReferenceEquals(ActivePage(dialog), __instance) || __instance.GetType() != MealPage
            || allstacks == null || detail == null
            || detail.Meals.Current?.Stacks is not { } cached || !ReferenceEquals(cached, allstacks)
            || !detail.Meals.CacheReady || !OkusDetail.MealWorkersAllowed
            || MealText == null || !Safe(MealText, MealIngredients, MealNutrition, MealHeading))
            return true;
        if (detail.Meals.Snapshot() is not { } mealSnapshot) return true;

        if (owner.mealPending is { } pending && ReferenceEquals(pending.Page, __instance) &&
            ReferenceEquals(pending.Stacks, allstacks))
        {
            if (pending.Result is { } result)
            {
                try
                {
                    OkusTextureDeferral.Flush(pending.Textures);
                    OkusTextureDeferral.Discard(pending.Textures);
                    Vintagestory.API.Client.GuiComposerHelpers.AddRichtext(detailViewGui, result, textBounds, "richtext");
                    owner.MarkScrollReady(__instance);
                    owner.mealPending = null;
                    owner.recipesCompleted++;
                    return false;
                }
                catch (Exception ex)
                {
                    owner.CancelMeal();
                    owner.ClearScroll();
                    OkusHandbookSystem.Current?.Warn("staged meal recipe compose failed; using vanilla", ex);
                    return true;
                }
            }
            Vintagestory.API.Client.GuiComposerHelpers.AddRichtext(detailViewGui, Loading(detailViewGui.Api), textBounds, "richtext");
            return false;
        }

        owner.Cancel();
        owner.CancelMeal();
        owner.mealPending = new PendingMeal(__instance, dialog, detailViewGui.Api, allstacks, openDetailPageFor, mealSnapshot);
        owner.mealPending.Start();
        owner.recipesStarted++;
        Vintagestory.API.Client.GuiComposerHelpers.AddRichtext(detailViewGui, Loading(detailViewGui.Api), textBounds, "richtext");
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
        if (owner.mealPending is { } meal && meal.Dialog == __instance) owner.AdvanceMeal(meal);
    }

    private void AdvanceMeal(PendingMeal meal)
    {
        if (!ReferenceEquals(mealPending, meal)) return;
        if (!meal.Dialog.IsOpened() || ActivePage(meal.Dialog) != meal.Page)
        {
            CancelMeal();
            return;
        }
        if (meal.Reloaded || meal.Work == null || !meal.Work.IsCompleted) return;
        if (meal.Result == null)
        {
            try
            {
                meal.Result = meal.Work.GetAwaiter().GetResult() ??
                    throw new InvalidOperationException("meal recipe page produced no components");
            }
            catch (Exception ex)
            {
                MealFallback(meal, "staged meal recipe failed", ex);
                return;
            }
        }
        if (OkusTextureDeferral.Flush(meal.Textures, 16) > 0) return;
        meal.Reloaded = true;
        try
        {
            meal.Dialog.ReloadPage();
        }
        catch (Exception ex)
        {
            MealFallback(meal, "staged meal recipe compose failed", ex);
        }
    }

    private void MealFallback(PendingMeal meal, string stage, Exception error)
    {
        CancelMeal();
        if (error is OkusMealMissException) mod.Debug($"{stage}; using vanilla");
        else mod.Api.Logger.Error($"[Okus Handbook] {stage}; using vanilla: " + error);
        synchronousFallback = true;
        try { meal.Dialog.ReloadPage(); }
        catch (Exception reload) { mod.Api.Logger.Error("[Okus Handbook] meal recipe fallback failed: " + reload); }
        finally { synchronousFallback = false; }
    }

    private void CancelMeal()
    {
        var meal = mealPending;
        mealPending = null;
        if (meal == null) return;
        meal.Cancellation.Cancel();
        OkusTextureDeferral.Discard(meal.Textures);
        meal.Discard();
    }

    private static void DialogChanged(GuiDialogHandbook __instance)
    {
        if (Owner is not { } owner) return;
        if (owner.deferredOverview == __instance) owner.deferredOverview = null;
        if (owner.pending?.Dialog == __instance) owner.Cancel();
        if (owner.mealPending?.Dialog == __instance) owner.CancelMeal();
        if (owner.scrollDialog == __instance) owner.ClearScroll();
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
                if (mod.Detail?.WaitForIndex(request.Stacks) == true)
                {
                    mod.Detail.PumpIndex(request.Stacks);
                    NotifyDetailNotLoaded();
                    return;
                }
                request.Candidates = mod.Detail?.PrepareDetail(request.Stacks, request.Target, request.Cancellation.Token) ??
                    Task.FromResult(new OkusDetail.Prepared(request.Stacks));
            }
            if (!request.Candidates.IsCompleted) return;

            var data = request.Candidates.GetAwaiter().GetResult();
            if (!TryStep(request, data, mod.Config.DetailFrameBudgetMs)) return;
        }
        catch (OperationCanceledException) when (
            request.Cancellation.IsCancellationRequested || pending != request ||
            !request.Dialog.IsOpened() || ActivePage(request.Dialog) != request.Page)
        {
            Cancel();
            return;
        }
        catch (Exception ex)
        {
            if (pending == request && !request.ForceSync && RetrySync(request))
            {
                if (ex is OkusMealMissException) mod.Debug("detail section retrying synchronously: " + ex.Message);
                else mod.Warn("incremental detail loading failed; retrying synchronously", ex);
                return;
            }
            Cancel();
            if (ex is OkusMealMissException) mod.Debug("detail section aborted to the client thread: " + ex.Message);
            else mod.Api.Logger.Error("[Okus Handbook] incremental detail loading failed; using vanilla: " + ex);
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

    private Task<IngredientBulk> StartIngredient(Pending job, ICoreClientAPI api, ItemStack[] stacks,
        ActionConsumable<string> open, ItemStack stack, float top, List<ItemStack> containers,
        List<ItemStack> fuels, List<ItemStack> molds, bool haveText)
    {
        IngredientBulk Build()
        {
            var components = new List<RichTextComponentBase>();
            var hidden = new List<RichTextComponentBase>();
            bool after = (bool)Ingredient.Invoke(job.Behavior,
                [api, stacks, open, stack, components, top, containers, fuels, molds, haveText])!;
            return new IngredientBulk(Cap(components, api, job, hidden), hidden, after);
        }
        var snapshot = mod.Detail?.Meals.Snapshot();
        return OkusWork.Run(OkusLane.Interactive, _ =>
        {
            using var meal = snapshot is { } known ? OkusMealSnapshot.Use(known) : null;
            using var worker = OkusMealSnapshot.EnterWorker();
            using var own = OkusTextureDeferral.Own(job.Textures);
            return Build();
        }, job.Cancellation.Token);
    }

    private Task<CreatedBulk> StartCreated(Pending job, ICoreClientAPI api, ItemStack[] stacks,
        ActionConsumable<string> open, ItemStack stack, float top, List<ItemStack> containers,
        List<ItemStack> fuels, List<ItemStack> molds, List<ItemStack> anvils, bool haveText)
    {
        CreatedBulk Build()
        {
            var components = new List<RichTextComponentBase>();
            var hidden = new List<RichTextComponentBase>();
            bool after = (bool)Created.Invoke(job.Behavior,
                [api, stacks, open, stack, components, top, containers, fuels, molds, anvils, haveText])!;
            return new CreatedBulk(Cap(components, api, job, hidden), hidden, after);
        }
        var snapshot = mod.Detail?.Meals.Snapshot();
        return OkusWork.Run(OkusLane.Interactive, _ =>
        {
            using var meal = snapshot is { } known ? OkusMealSnapshot.Use(known) : null;
            using var worker = OkusMealSnapshot.EnterWorker();
            using var own = OkusTextureDeferral.Own(job.Textures);
            return Build();
        }, job.Cancellation.Token);
    }

    private List<RichTextComponentBase> Cap(List<RichTextComponentBase> components, ICoreClientAPI api, Pending job,
        List<RichTextComponentBase> hidden) =>
        CapCore(components, api, job.Dialog, job.Page, mod.Config.DetailSectionLimit, expanded, hidden);

    internal static List<RichTextComponentBase> CapCore(List<RichTextComponentBase> components, ICoreClientAPI api,
        GuiDialogHandbook dialog, GuiHandbookPage page, int baseLimit,
        System.Collections.Concurrent.ConcurrentDictionary<string, int> expanded,
        List<RichTextComponentBase> hidden)
    {
        if (baseLimit <= 0) return components;
        string code = page.PageCode ?? "";
        int limit = baseLimit;
        if (expanded.TryGetValue(code, out int extra))
            limit = (int)Math.Min(int.MaxValue, (long)baseLimit * (extra + 1L));
        if (components.Count <= limit) return components;
        int hiddenCount = components.Count - limit;
        for (int i = limit; i < components.Count; i++) hidden.Add(components[i]);
        components.RemoveRange(limit, hiddenCount);
        components.Add(new LinkTextComponent(api, $"+{hiddenCount} more entries (click to expand)\n", CairoFont.WhiteSmallText(),
            _ => Expand(dialog, page)));
        return components;
    }

    private IEnumerable<string> AppendCapped(Pending job, List<RichTextComponentBase> section, string step)
    {
        var hidden = new List<RichTextComponentBase>();
        try
        {
            job.Components.AddRange(Cap(section, job.Api, job, hidden));
            while (DisposeBatch(hidden, DisposeBatchSize)) yield return step;
        }
        finally
        {
            if (hidden.Count > 0)
                foreach (var component in hidden) component.Dispose();
        }
    }

    private static void Expand(GuiDialogHandbook dialog, GuiHandbookPage page)
    {
        if (Owner is not { } owner || page.PageCode is not { } code) return;
        owner.expanded.AddOrUpdate(code, 1, (_, value) => value + 1);
        owner.BeginLoadingScroll(dialog, page);
        owner.Cancel();
        dialog.ReloadPage();
    }

    private static bool AsyncSections(OkusHandbookSystem mod, ItemStack[] stacks, bool forceSync) =>
        !forceSync && mod.Config.AsyncDetailSections && OkusDetail.MealWorkersAllowed && mod.Detail is { };

    private IEnumerable<string> Generate(Pending job, ItemStack[] candidates)
    {
        var api = job.Api;
        var stack = job.Target;
        var components = job.Components;
        var stacks = job.Stacks;
        bool asyncSections = AsyncSections(mod, stacks, job.ForceSync);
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
        if (asyncSections)
        {
            job.IngredientWork ??= StartIngredient(job, api, stacks, open, stack, top, containers, fuels, molds, haveText);
            while (!job.IngredientWork.IsCompleted) yield return "ingredient recipes";
            var ingredient = job.IngredientWork.GetAwaiter().GetResult();
            while (OkusTextureDeferral.Flush(job.Textures, 16) > 0) yield return "texture upload";
            components.AddRange(ingredient.Components);
            ingredient.Components.Clear();
            while (DisposeBatch(ingredient.Hidden, DisposeBatchSize)) yield return "dispose ingredient extras";
            job.IngredientConsumed = true;
            haveText = ingredient.HaveText;
        }
        else
        {
            var section = new List<RichTextComponentBase>();
            haveText = Test(Ingredient, api, stacks, open, stack, section, top, containers, fuels, molds, haveText);
            foreach (var step in AppendCapped(job, section, "dispose ingredient extras")) yield return step;
        }
        yield return "ingredient recipes";

        if (asyncSections)
        {
            job.CreatedWork ??= StartCreated(job, api, stacks, open, stack, top, containers, fuels, molds, anvils, haveText);
            while (!job.CreatedWork.IsCompleted) yield return "creation recipes";
            var created = job.CreatedWork.GetAwaiter().GetResult();
            while (OkusTextureDeferral.Flush(job.Textures, 16) > 0) yield return "texture upload";
            components.AddRange(created.Components);
            created.Components.Clear();
            while (DisposeBatch(created.Hidden, DisposeBatchSize)) yield return "dispose creation extras";
            job.CreatedConsumed = true;
            haveText = created.HaveText;
        }
        else
        {
            var section = new List<RichTextComponentBase>();
            Test(Created, api, stacks, open, stack, section, top, containers, fuels, molds, anvils, haveText);
            foreach (var step in AppendCapped(job, section, "dispose creation extras")) yield return step;
        }
        yield return "creation recipes";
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

    private bool ResetForSync(Pending request)
    {
        try
        {
            request.Cancellation.Cancel();
            request.Cancellation = new();
            request.Steps?.Dispose();
            request.Steps = null;
            DisposeLateBulk(request);
            request.IngredientWork = null;
            request.CreatedWork = null;
            request.IngredientConsumed = request.CreatedConsumed = false;
            OkusTextureDeferral.Discard(request.Textures);
            foreach (var component in request.Components) component.Dispose();
            request.Components.Clear();
            request.Result = null;
            request.ForceSync = true;
            return true;
        }
        catch (Exception ex)
        {
            mod.Debug("detail sync retry setup failed: " + ex.Message);
            return false;
        }
    }

    private bool RetrySync(Pending request)
    {
        if (!ResetForSync(request)) return false;
        try
        {
            pending = request;
            request.Dialog.ReloadPage();
            return true;
        }
        catch (Exception ex)
        {
            mod.Debug("detail sync retry reload failed: " + ex.Message);
            return false;
        }
    }

    public void Cancel()
    {
        var request = pending;
        pending = null;
        if (request == null) return;
        request.Cancellation.Cancel();
        OkusTextureDeferral.Discard(request.Textures);
        DisposeLateBulk(request);
        request.Steps?.Dispose();
        foreach (var component in request.Components) component.Dispose();
    }

    private void DisposeLateBulk(Pending request)
    {
        if (!request.IngredientConsumed)
            DisposeLater(request.IngredientWork, action => mod.Api.Event.EnqueueMainThreadTask(action, "okushandbook-discard"),
                bulk => { Dispose(bulk.Components); bulk.Components.Clear(); Dispose(bulk.Hidden); bulk.Hidden.Clear(); });
        if (!request.CreatedConsumed)
            DisposeLater(request.CreatedWork, action => mod.Api.Event.EnqueueMainThreadTask(action, "okushandbook-discard"),
                bulk => { Dispose(bulk.Components); bulk.Components.Clear(); Dispose(bulk.Hidden); bulk.Hidden.Clear(); });
    }

    private static void DisposeLater<T>(Task<T>? task, Action<Action> dispatch, Action<T> dispose)
    {
        if (task == null) return;
        if (task.IsCompletedSuccessfully)
        {
            dispose(task.Result);
            return;
        }
        _ = task.ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully) return;
            var late = t.Result;
            dispatch(() => dispose(late));
        }, TaskScheduler.Default);
    }

    private static void Dispose(IEnumerable<RichTextComponentBase> components)
    {
        foreach (var component in components) component.Dispose();
    }

    private static bool DisposeBatch(List<RichTextComponentBase> components, int max)
    {
        int count = Math.Min(max, components.Count);
        int start = components.Count - count;
        for (int i = start; i < components.Count; i++) components[i].Dispose();
        components.RemoveRange(start, count);
        return components.Count != 0;
    }

    public void ResetStats()
    {
        started = completed = bypassed = recipesStarted = recipesCompleted = 0;
        peakSteps.Clear();
    }

    public void LeaveWorld()
    {
        deferredOverview = null;
        expanded.Clear();
        Cancel();
        CancelMeal();
        ClearScroll();
    }

    public string Stats() =>
        $"Staged details {(enabled ? "enabled" : "unavailable")}, {started} started, {completed} completed, {bypassed} fell back; " +
        $"recipe pages {recipesStarted} started, {recipesCompleted} completed\n" +
        (peakSteps.Count == 0 ? "No staged detail timings" :
            "Peak detail steps (ms): " + string.Join(", ", peakSteps.OrderByDescending(step => step.Value)
                .Select(step => $"{step.Key} {step.Value:F2}")));

    public string Status() => enabled ? "on" : "off - " + (disabledReason ?? "not installed");

    public string OverviewStatus()
    {
        if (!overviewEnabled) return "off - " + (overviewDisabledReason ?? "not installed");
        if (Opened == null || Overview == null) return "off - game methods missing";
        if (OkusHandbookSystem.HasForeignPatches(Opened))
            return $"off - {OkusHandbookSystem.ForeignOwners(Opened)} patches OnGuiOpened";
        if (OkusHandbookSystem.HasForeignPatches(Overview))
            return $"off - {OkusHandbookSystem.ForeignOwners(Overview)} patches initOverviewGui";
        return "on";
    }
}
