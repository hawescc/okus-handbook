using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace HandbookPerf;

internal sealed class HandbookDrops(HandbookPerfSystem mod)
{
    private const int MaxDrops = 8192;
    private const int MaxDetails = 128;
    private const int MaxStacks = 65536;
    private const int MaxLinks = 65536;
    private static readonly Type[] InfoArgs = [typeof(ItemSlot), typeof(ICoreClientAPI), typeof(ItemStack[]), typeof(ActionConsumable<string>)];
    private static readonly Type[] HarvestArgs = [typeof(ICoreClientAPI), typeof(ItemStack[]), typeof(ActionConsumable<string>), typeof(ItemStack), typeof(List<RichTextComponentBase>), typeof(float), typeof(List<ItemStack>)];
    private static readonly Type[] DropsArgs = [typeof(ItemStack), typeof(IPlayer)];
    private static readonly Type[] EqualsArgs = [typeof(ItemStack), typeof(ItemStack), typeof(string[])];
    private static readonly Type[] PageTextArgs = [typeof(ICoreClientAPI), typeof(ItemStack[]), typeof(ActionConsumable<string>)];
    private static readonly MethodInfo DropMethod = AccessTools.DeclaredMethod(typeof(Block), nameof(Block.GetDropsForHandbook), DropsArgs);
    private static readonly MethodInfo HarvestMethod = AccessTools.DeclaredMethod(typeof(CollectibleBehaviorHandbookTextAndExtraInfo), "addObtainedThroughInfo", HarvestArgs);
    private static readonly MethodInfo InfoMethod = AccessTools.DeclaredMethod(typeof(CollectibleBehaviorHandbookTextAndExtraInfo), nameof(CollectibleBehaviorHandbookTextAndExtraInfo.GetHandbookInfo), InfoArgs);
    private static readonly MethodInfo ItemEquals = AccessTools.DeclaredMethod(typeof(ItemStack), nameof(ItemStack.Equals), [typeof(IWorldAccessor), typeof(ItemStack), typeof(string[])]);
    private static readonly MethodInfo CollectibleEquals = AccessTools.DeclaredMethod(typeof(CollectibleObject), nameof(CollectibleObject.Equals), EqualsArgs);
    private static readonly MethodInfo BehaviorLookup = AccessTools.DeclaredMethod(typeof(CollectibleObject), "GetBehavior", [typeof(CollectibleBehavior[]), typeof(Type), typeof(bool)]);
    private static readonly MethodInfo HasBehavior = AccessTools.DeclaredMethod(typeof(Block), nameof(Block.HasBehavior), [typeof(string), typeof(IClassRegistryAPI)]);
    private static readonly MethodInfo ItemPageText = AccessTools.DeclaredMethod(typeof(GuiHandbookItemStackPage), "GetPageText", PageTextArgs);
    private static readonly MethodInfo GroupedPageText = AccessTools.DeclaredMethod(typeof(GuiHandbookGroupedItemstackPage), "GetPageText", PageTextArgs);
    [ThreadStatic] private static int scanDepth;

    private sealed record HarvestIndex(Dictionary<(EnumItemClass, int), List<int>> ByDrop, List<int> Uncertain, ItemStack[] DefaultCandidates);
    private readonly HandbookPerfSystem system = mod;
    private readonly record struct Drops(ITreeAttribute Attributes, BlockDropItemStack[] Values);
    private readonly Dictionary<ItemStack, Drops> drops = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<GuiHandbookItemStackPage, Detail> details = new(ReferenceEqualityComparer.Instance);
    private readonly Queue<GuiHandbookItemStackPage> detailOrder = new();
    private readonly record struct Detail(ItemStack Stack, ItemStack[] AllStacks, IWorldAccessor World, IPlayer? Player, RichTextComponentBase[] Result);
    private ItemStack[]? indexed;
    private HarvestIndex? harvest;
    private IWorldAccessor? world;
    private IPlayer? player;
    private bool harvestFailed, dropsFailed, detailsFailed;
    private long harvestQueries, harvestPruned, dropHits, dropMisses, detailHits, detailMisses;

    public void Install()
    {
        var behavior = typeof(CollectibleBehaviorHandbookTextAndExtraInfo);
        var hooks = typeof(HandbookDrops);
        system.Patch(behavior, "addObtainedThroughInfo", HarvestArgs, hooks, nameof(HarvestPrefix));
        if (system.Patch(behavior, nameof(CollectibleBehaviorHandbookTextAndExtraInfo.GetHandbookInfo), InfoArgs, hooks, nameof(ScanPrefix), finalizer: nameof(ScanFinalizer)))
            system.Patch(typeof(Block), nameof(Block.GetDropsForHandbook), DropsArgs, hooks, nameof(DropsPrefix), nameof(DropsPostfix));
        system.Patch(typeof(GuiHandbookItemStackPage), "GetPageText", PageTextArgs, hooks, nameof(DetailPrefix), nameof(DetailPostfix));
        system.Patch(typeof(GuiHandbookGroupedItemstackPage), "GetPageText", PageTextArgs, hooks, nameof(DetailPrefix), nameof(DetailPostfix));
    }

    private static void HarvestPrefix(ICoreClientAPI capi, ref ItemStack[] allStacks, ItemStack stack)
    {
        var owner = HandbookPerfSystem.Current?.Drops;
        if (owner == null || !owner.system.OnMainThread || owner.harvestFailed) return;
        try
        {
            if (HarvestMethod == null || InfoMethod == null || ItemEquals == null || CollectibleEquals == null || BehaviorLookup == null
                || HandbookPerfSystem.HasForeignPatches(HarvestMethod) || HandbookPerfSystem.HasForeignPatches(InfoMethod)
                || HandbookPerfSystem.HasForeignPatches(ItemEquals) || HandbookPerfSystem.HasForeignPatches(CollectibleEquals)
                || HandbookPerfSystem.HasForeignPatches(BehaviorLookup) || !IsHandbookSnapshot(capi, allStacks)) return;
            owner.SetContext(capi);
            if (!ReferenceEquals(owner.indexed, allStacks))
            {
                owner.indexed = allStacks;
                owner.harvest = allStacks.Length <= MaxStacks ? BuildIndex(allStacks) : null;
            }
            if (owner.harvest is not { } index) return;
            ItemStack[] selected = Candidates(allStacks, index, (stack.Class, stack.Id));
            owner.harvestQueries++;
            owner.harvestPruned += allStacks.Length - selected.Length;
            allStacks = selected;
        }
        catch (Exception ex)
        {
            owner.harvestFailed = true;
            owner.system.Warn("harvest index disabled; using vanilla", ex);
        }
    }


    private static bool DetailPrefix(GuiHandbookItemStackPage __instance, ICoreClientAPI capi, ItemStack[] allStacks,
        ActionConsumable<string> openDetailPageFor, ref RichTextComponentBase[] __result)
    {
        var owner = HandbookPerfSystem.Current?.Drops;
        if (owner == null || !owner.system.OnMainThread || owner.detailsFailed) return true;
        try
        {
            if (ItemPageText == null || GroupedPageText == null
                || HandbookPerfSystem.HasForeignPatches(ItemPageText) || HandbookPerfSystem.HasForeignPatches(GroupedPageText)
                || __instance.Stack == null) return true;
            if (owner.details.TryGetValue(__instance, out var detail)
                && ReferenceEquals(detail.Stack, __instance.Stack) && ReferenceEquals(detail.AllStacks, allStacks)
                && ReferenceEquals(detail.World, capi.World) && ReferenceEquals(detail.Player, capi.World.Player))
            {
                owner.detailHits++;
                __result = detail.Result;
                return false;
            }
            owner.detailMisses++;
        }
        catch (Exception ex) { owner.DisableDetails(ex); }
        return true;
    }

    private static void DetailPostfix(GuiHandbookItemStackPage __instance, ICoreClientAPI capi, ItemStack[] allStacks,
        ActionConsumable<string> openDetailPageFor, RichTextComponentBase[] __result)
    {
        var owner = HandbookPerfSystem.Current?.Drops;
        if (owner == null || owner.detailsFailed || __result == null || __instance.Stack == null) return;
        try
        {
            if (owner.details.TryGetValue(__instance, out _))
            {
                owner.details[__instance] = new Detail(__instance.Stack, allStacks, capi.World, capi.World.Player, __result);
                return;
            }
            while (owner.details.Count >= MaxDetails && owner.detailOrder.Count > 0)
                owner.details.Remove(owner.detailOrder.Dequeue());
            owner.details[__instance] = new Detail(__instance.Stack, allStacks, capi.World, capi.World.Player, __result);
            owner.detailOrder.Enqueue(__instance);
        }
        catch (Exception ex) { owner.DisableDetails(ex); }
    }

    private void DisableDetails(Exception ex)
    {
        detailsFailed = true;
        details.Clear();
        detailOrder.Clear();
        system.Warn("detail-page cache disabled; using vanilla", ex);
    }

    public void ClearDetails()
    {
        details.Clear();
        detailOrder.Clear();
        detailsFailed = false;
        detailHits = detailMisses = 0;
    }

    private static bool IsHandbookSnapshot(ICoreClientAPI capi, ItemStack[] stacks) =>
        ReferenceEquals(stacks, ObjectCacheUtil.TryGet<ItemStack[]>(capi, "handbookallstacks"));

    private static HarvestIndex? BuildIndex(ItemStack[] stacks)
    {
        Dictionary<(EnumItemClass, int), List<int>> byDrop = [];
        List<int> uncertain = [];
        Dictionary<Type, bool> defaultEquals = [];
        HashSet<(EnumItemClass, int)> keys = [];
        int links = 0;
        for (int i = 0; i < stacks.Length; i++)
        {
            ItemStack source = stacks[i];
            if (source.Block is not { } block) continue;
            Type type = block.GetType();
            if ((type.Assembly != typeof(Block).Assembly && type.Assembly != typeof(BlockFruitTreeBranch).Assembly)
                || block.Code.Domain is not ("game" or "survival"))
            {
                uncertain.Add(i);
                continue;
            }
            var harvest = block.GetBehavior<BlockBehaviorHarvestable>()?.harvestedStacks
                ?? block.GetBehavior<BlockBehaviorFruitingBush>()?.harvestedStacks;
            if (harvest == null && block is BlockFruitTreeBranch branch
                && branch.TypeProps.TryGetValue(source.Attributes.GetString("type", "unknown"), out var props))
                harvest = props.FruitStacks;
            if (harvest == null) continue;

            keys.Clear();
            bool unknown = false;
            foreach (var drop in harvest)
            {
                if (drop?.ResolvedItemstack is not { } stack) continue;
                if (stack.Collectible == null || !HasDefaultEquals(stack.Collectible.GetType()))
                {
                    unknown = true;
                    break;
                }
                keys.Add((stack.Class, stack.Id));
            }
            if (unknown)
            {
                uncertain.Add(i);
                continue;
            }
            links += keys.Count;
            if (links > MaxLinks) return null;
            foreach (var key in keys)
            {
                if (!byDrop.TryGetValue(key, out var positions)) byDrop[key] = positions = [];
                positions.Add(i);
            }
        }
        var defaults = new ItemStack[uncertain.Count];
        for (int i = 0; i < defaults.Length; i++) defaults[i] = stacks[uncertain[i]];
        return new HarvestIndex(byDrop, uncertain, defaults);

        bool HasDefaultEquals(Type type)
        {
            if (!defaultEquals.TryGetValue(type, out bool result))
            {
                result = AccessTools.Method(type, nameof(CollectibleObject.Equals), EqualsArgs)?.DeclaringType == typeof(CollectibleObject);
                defaultEquals.Add(type, result);
            }
            return result;
        }
    }

    private static ItemStack[] Candidates(ItemStack[] stacks, HarvestIndex index, (EnumItemClass, int) key)
    {
        if (!index.ByDrop.TryGetValue(key, out var certain)) return index.DefaultCandidates;
        var result = new ItemStack[certain.Count + index.Uncertain.Count];
        int a = 0, b = 0;
        for (int i = 0; i < result.Length; i++)
        {
            bool takeCertain = b == index.Uncertain.Count || (a < certain.Count && certain[a] < index.Uncertain[b]);
            result[i] = stacks[takeCertain ? certain[a++] : index.Uncertain[b++]];
        }
        return result;
    }

    private static void ScanPrefix(ICoreClientAPI capi, ItemStack[] allStacks, out bool __state)
    {
        __state = false;
        var owner = HandbookPerfSystem.Current?.Drops;
        if (owner == null || !owner.system.OnMainThread || owner.dropsFailed) return;
        try
        {
            if (DropMethod == null || InfoMethod == null || HasBehavior == null
                || HandbookPerfSystem.HasForeignPatches(InfoMethod) || HandbookPerfSystem.HasForeignPatches(DropMethod)
                || HandbookPerfSystem.HasForeignPatches(HasBehavior) || !IsHandbookSnapshot(capi, allStacks)) return;
            owner.SetContext(capi);
            scanDepth++;
            __state = true;
        }
        catch (Exception ex) { owner.DisableDrops(ex); }
    }

    private static void ScanFinalizer(bool __state)
    {
        if (__state) scanDepth--;
    }

    private static bool DropsPrefix(Block __instance, ItemStack handbookStack, IPlayer forPlayer, ref BlockDropItemStack[]? __result, out bool __state)
    {
        __state = false;
        if (scanDepth == 0) return true;
        var owner = HandbookPerfSystem.Current?.Drops;
        if (owner == null || owner.dropsFailed) return true;
        try
        {
            // Overrides, behavior-based eligibility and resolvable drops can be player/world-dependent.
            if (__instance.GetType() != typeof(Block) || !ReferenceEquals(forPlayer, owner.player)
                || !ReferenceEquals(handbookStack.Block, __instance) || __instance.BlockBehaviors.Length != 0
                || __instance.CollectibleBehaviors.Length != 0 || __instance.Drops is not { Length: > 0 } source) return true;
            if (owner.drops.TryGetValue(handbookStack, out var hit) && ReferenceEquals(hit.Attributes, handbookStack.Attributes) && SameDrops(source, hit.Values))
            {
                owner.dropHits++;
                __result = hit.Values;
                return false;
            }
            owner.dropMisses++;
            __state = true;
        }
        catch (Exception ex) { owner.DisableDrops(ex); }
        return true;
    }

    private static void DropsPostfix(Block __instance, ItemStack handbookStack, BlockDropItemStack[]? __result, bool __state, bool __runOriginal)
    {
        if (!__state || !__runOriginal || __result == null) return;
        var owner = HandbookPerfSystem.Current?.Drops;
        if (owner == null || owner.dropsFailed) return;
        try
        {
            if (owner.drops.Count < MaxDrops && SameDrops(__instance.Drops, __result))
                owner.drops[handbookStack] = new Drops(handbookStack.Attributes, __result);
        }
        catch (Exception ex) { owner.DisableDrops(ex); }
    }

    private static bool SameDrops(BlockDropItemStack[] source, BlockDropItemStack[] result)
    {
        if (source.Length != result.Length) return false;
        for (int i = 0; i < source.Length; i++)
        {
            if (!ReferenceEquals(source[i], result[i]) || source[i]?.ResolvedItemstack?.Collectible is not { } collectible
                || collectible is IResolvableCollectible) return false;
        }
        return true;
    }

    private void DisableDrops(Exception ex)
    {
        dropsFailed = true;
        drops.Clear();
        system.Warn("block drop cache disabled; using vanilla", ex);
    }

    private void SetContext(ICoreClientAPI capi)
    {
        if (!ReferenceEquals(capi.World, world))
        {
            Reset();
            world = capi.World;
        }
        if (!ReferenceEquals(capi.World.Player, player))
        {
            drops.Clear();
            player = capi.World.Player;
        }
    }

    public void Reset()
    {
        indexed = null;
        harvest = null;
        world = null;
        player = null;
        drops.Clear();
        ClearDetails();
        harvestQueries = harvestPruned = dropHits = dropMisses = 0;
    }

    public string Stats() => $"harvest: {harvest?.ByDrop.Count ?? 0} keys, {harvestQueries:N0} queries, {harvestPruned:N0} scan candidates skipped; " +
        $"block drops: {drops.Count} entries, {dropHits:N0}/{dropHits + dropMisses:N0} hits ({(dropHits + dropMisses == 0 ? 0 : (double)dropHits / (dropHits + dropMisses)):P0}); " +
        $"detail pages: {details.Count} entries, {detailHits:N0}/{detailHits + detailMisses:N0} hits ({(detailHits + detailMisses == 0 ? 0 : (double)detailHits / (detailHits + detailMisses)):P0})";
}
