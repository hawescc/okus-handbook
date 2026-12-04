using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace OkusHandbook;

internal sealed class OkusDrops(OkusHandbookSystem mod)
{
    private const int MaxDrops = 8192;
    private static readonly Type[] InfoArgs = [typeof(ItemSlot), typeof(ICoreClientAPI), typeof(ItemStack[]), typeof(ActionConsumable<string>)];
    private static readonly Type[] HarvestArgs = [typeof(ICoreClientAPI), typeof(ItemStack[]), typeof(ActionConsumable<string>), typeof(ItemStack), typeof(List<RichTextComponentBase>), typeof(float), typeof(List<ItemStack>)];
    private static readonly Type[] DropsArgs = [typeof(ItemStack), typeof(IPlayer)];
    private static readonly Type[] EqualsArgs = [typeof(ItemStack), typeof(ItemStack), typeof(string[])];
    private static readonly MethodInfo DropMethod = AccessTools.DeclaredMethod(typeof(Block), nameof(Block.GetDropsForHandbook), DropsArgs);
    private static readonly MethodInfo HarvestMethod = AccessTools.DeclaredMethod(typeof(CollectibleBehaviorHandbookTextAndExtraInfo), "addObtainedThroughInfo", HarvestArgs);
    private static readonly MethodInfo InfoMethod = AccessTools.DeclaredMethod(typeof(CollectibleBehaviorHandbookTextAndExtraInfo), nameof(CollectibleBehaviorHandbookTextAndExtraInfo.GetHandbookInfo), InfoArgs);
    private static readonly MethodInfo ItemEquals = AccessTools.DeclaredMethod(typeof(ItemStack), nameof(ItemStack.Equals), [typeof(IWorldAccessor), typeof(ItemStack), typeof(string[])]);
    private static readonly MethodInfo CollectibleEquals = AccessTools.DeclaredMethod(typeof(CollectibleObject), nameof(CollectibleObject.Equals), EqualsArgs);
    private static readonly MethodInfo BehaviorLookup = AccessTools.DeclaredMethod(typeof(CollectibleObject), "GetBehavior", [typeof(CollectibleBehavior[]), typeof(Type), typeof(bool)]);
    private static readonly MethodInfo HasBehavior = AccessTools.DeclaredMethod(typeof(Block), nameof(Block.HasBehavior), [typeof(string), typeof(IClassRegistryAPI)]);
    [ThreadStatic] private static int scanDepth;

    private readonly OkusHandbookSystem system = mod;
    private readonly record struct Drops(ITreeAttribute Attributes, BlockDropItemStack[] Values);
    private readonly Dictionary<ItemStack, Drops> drops = new(ReferenceEqualityComparer.Instance);
    private IWorldAccessor? world;
    private IPlayer? player;
    private bool enabled, dropsFailed;
    private string? disabledReason, partialReason;
    private long harvestQueries, harvestPruned, dropHits, dropMisses;

    public void Install()
    {
        if (string.Equals(system.Config.DetailOptimizer, "optitime", StringComparison.OrdinalIgnoreCase))
        {
            if (!OptiTimeHandbookEnabled(system.Api))
            {
                disabledReason = "OptiTime handbook optimizations disabled";
                system.Debug("OptiTime detail optimizer selected, but its HandbookOptimizations setting is disabled");
            }
            else disabledReason = "OptiTime handles detail pages";
            return;
        }
        var behavior = typeof(CollectibleBehaviorHandbookTextAndExtraInfo);
        var hooks = typeof(OkusDrops);
        try
        {
            if (InfoMethod != null)
                new Harmony(OkusHandbookSystem.Id).Unpatch(InfoMethod, HarmonyPatchType.Prefix, "com.zaldaryon.optitime");
        }
        catch (Exception ex) { system.Debug("no OptiTime handbook prefix to remove: " + ex.Message); }
        bool harvest = system.Patch(behavior, "addObtainedThroughInfo", HarvestArgs, hooks, nameof(HarvestPrefix));
        bool info = system.Patch(behavior, nameof(CollectibleBehaviorHandbookTextAndExtraInfo.GetHandbookInfo), InfoArgs, hooks, nameof(ScanPrefix), finalizer: nameof(ScanFinalizer));
        bool blockDrops = info && system.Patch(typeof(Block), nameof(Block.GetDropsForHandbook), DropsArgs, hooks, nameof(DropsPrefix), nameof(DropsPostfix));
        enabled = harvest && info;
        if (!enabled) disabledReason = "patch install failed";
        else if (!blockDrops) partialReason = "block drop patch unavailable";
    }

    internal bool IsEnabled => enabled;
    internal string? DisabledReason => disabledReason;
    internal bool DropCacheFailed => dropsFailed;
    internal string? PartialReason => partialReason;

    internal readonly record struct Gate(MethodInfo? Method, string? Reason)
    {
        public bool Blocked => Method != null || Reason != null;
    }

    internal static Gate HarvestGate()
    {
        if (HarvestMethod == null || InfoMethod == null || ItemEquals == null || CollectibleEquals == null || BehaviorLookup == null)
            return new(null, "game methods missing");
        if (OkusHandbookSystem.HasForeignPatches(HarvestMethod)) return new(HarvestMethod, "addObtainedThroughInfo");
        if (OkusHandbookSystem.HasForeignPatches(InfoMethod)) return new(InfoMethod, "GetHandbookInfo");
        if (OkusHandbookSystem.HasForeignPatches(ItemEquals)) return new(ItemEquals, "ItemStack.Equals");
        if (OkusHandbookSystem.HasForeignPatches(CollectibleEquals)) return new(CollectibleEquals, "CollectibleObject.Equals");
        if (OkusHandbookSystem.HasForeignPatches(BehaviorLookup)) return new(BehaviorLookup, "GetBehavior");
        return new(null, null);
    }

    internal static Gate DropGate()
    {
        if (DropMethod == null || InfoMethod == null || HasBehavior == null)
            return new(null, "game methods missing");
        if (OkusHandbookSystem.HasForeignPatches(InfoMethod)) return new(InfoMethod, "GetHandbookInfo");
        if (OkusHandbookSystem.HasForeignPatches(DropMethod)) return new(DropMethod, "GetDropsForHandbook");
        if (OkusHandbookSystem.HasForeignPatches(HasBehavior)) return new(HasBehavior, "Block.HasBehavior");
        return new(null, null);
    }


    private static bool OptiTimeHandbookEnabled(ICoreClientAPI api)
    {
        try
        {
            if (!api.ModLoader.IsModEnabled("optitime")) return false;
            string path = Path.Combine(api.GetOrCreateDataPath("ModConfig"), "OptiTime.json");
            return File.Exists(path) && JsonObject.FromJson(File.ReadAllText(path))["HandbookOptimizations"].AsBool(false);
        }
        catch { return false; }
    }

    private static void HarvestPrefix(ICoreClientAPI capi, ref ItemStack[] allStacks, ItemStack stack)
    {
        var owner = OkusHandbookSystem.Current?.Drops;
        if (owner == null || !owner.system.OnMainThread) return;
        try
        {
            if (HarvestGate().Blocked || !IsHandbookSnapshot(capi, allStacks)) return;
            ItemStack[] selected = owner.system.Detail?.Harvest(allStacks, stack) ?? allStacks;
            owner.harvestQueries++;
            owner.harvestPruned += allStacks.Length - selected.Length;
            allStacks = selected;
        }
        catch (Exception ex)
        {
            owner.system.Warn("harvest index lookup failed; using vanilla for this page", ex);
        }
    }


    private static bool IsHandbookSnapshot(ICoreClientAPI capi, ItemStack[] stacks) =>
        ReferenceEquals(stacks, ObjectCacheUtil.TryGet<ItemStack[]>(capi, "handbookallstacks"));

    internal static bool IsStaticHarvestBlock(Block block) =>
        (block.GetType().Assembly == typeof(Block).Assembly || block.GetType().Assembly == typeof(BlockFruitTreeBranch).Assembly)
        && block.Code.Domain is "game" or "survival";

    internal static BlockDropItemStack[]? StaticHarvest(ItemStack source, Block block)
    {
        var harvest = block.GetBehavior<BlockBehaviorHarvestable>()?.harvestedStacks
            ?? block.GetBehavior<BlockBehaviorFruitingBush>()?.harvestedStacks;
        if (harvest == null && block is BlockFruitTreeBranch branch
            && branch.TypeProps.TryGetValue(source.Attributes.GetString("type", "unknown"), out var props))
            return props.FruitStacks;
        return harvest;
    }

    private static void ScanPrefix(ICoreClientAPI capi, ItemStack[] allStacks, out bool __state)
    {
        __state = false;
        var owner = OkusHandbookSystem.Current?.Drops;
        if (owner == null || !owner.system.OnMainThread || owner.dropsFailed) return;
        try
        {
            if (DropGate().Blocked || !IsHandbookSnapshot(capi, allStacks)) return;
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
        var owner = OkusHandbookSystem.Current?.Drops;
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
        var owner = OkusHandbookSystem.Current?.Drops;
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
        world = null;
        player = null;
        drops.Clear();
        harvestQueries = harvestPruned = dropHits = dropMisses = 0;
    }

    public string Stats() => $"harvest: {harvestQueries:N0} queries, {harvestPruned:N0} scan candidates skipped; " +
        $"block drops: {drops.Count} entries, {dropHits:N0}/{dropHits + dropMisses:N0} hits ({(dropHits + dropMisses == 0 ? 0 : (double)dropHits / (dropHits + dropMisses)):P0})";
}
