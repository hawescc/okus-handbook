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
    private const int MaxStacks = 65536;
    private const int MaxLinks = 65536;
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

    private sealed record HarvestIndex(Dictionary<(EnumItemClass, int), List<int>> ByDrop, List<int> Uncertain, ItemStack[] DefaultCandidates);
    private readonly OkusHandbookSystem system = mod;
    private readonly record struct Drops(ITreeAttribute Attributes, BlockDropItemStack[] Values);
    private readonly Dictionary<ItemStack, Drops> drops = new(ReferenceEqualityComparer.Instance);
    private ItemStack[]? indexed;
    private HarvestIndex? harvest;
    private IWorldAccessor? world;
    private IPlayer? player;
    private bool harvestFailed, dropsFailed;
    private long harvestQueries, harvestPruned, dropHits, dropMisses;

    public void Install()
    {
        if (string.Equals(system.Config.DetailOptimizer, "optitime", StringComparison.OrdinalIgnoreCase))
        {
            if (!OptiTimeHandbookEnabled(system.Api))
                system.Debug("OptiTime detail optimizer selected, but its HandbookOptimizations setting is disabled");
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
        system.Patch(behavior, "addObtainedThroughInfo", HarvestArgs, hooks, nameof(HarvestPrefix));
        if (system.Patch(behavior, nameof(CollectibleBehaviorHandbookTextAndExtraInfo.GetHandbookInfo), InfoArgs, hooks, nameof(ScanPrefix), finalizer: nameof(ScanFinalizer)))
            system.Patch(typeof(Block), nameof(Block.GetDropsForHandbook), DropsArgs, hooks, nameof(DropsPrefix), nameof(DropsPostfix));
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
        if (owner == null || !owner.system.OnMainThread || owner.harvestFailed) return;
        try
        {
            if (HarvestMethod == null || InfoMethod == null || ItemEquals == null || CollectibleEquals == null || BehaviorLookup == null
                || OkusHandbookSystem.HasForeignPatches(HarvestMethod) || OkusHandbookSystem.HasForeignPatches(InfoMethod)
                || OkusHandbookSystem.HasForeignPatches(ItemEquals) || OkusHandbookSystem.HasForeignPatches(CollectibleEquals)
                || OkusHandbookSystem.HasForeignPatches(BehaviorLookup) || !IsHandbookSnapshot(capi, allStacks)) return;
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
        var owner = OkusHandbookSystem.Current?.Drops;
        if (owner == null || !owner.system.OnMainThread || owner.dropsFailed) return;
        try
        {
            if (DropMethod == null || InfoMethod == null || HasBehavior == null
                || OkusHandbookSystem.HasForeignPatches(InfoMethod) || OkusHandbookSystem.HasForeignPatches(DropMethod)
                || OkusHandbookSystem.HasForeignPatches(HasBehavior) || !IsHandbookSnapshot(capi, allStacks)) return;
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
        indexed = null;
        harvest = null;
        world = null;
        player = null;
        drops.Clear();
        harvestQueries = harvestPruned = dropHits = dropMisses = 0;
    }

    public string Stats() => $"harvest: {harvest?.ByDrop.Count ?? 0} keys, {harvestQueries:N0} queries, {harvestPruned:N0} scan candidates skipped; " +
        $"block drops: {drops.Count} entries, {dropHits:N0}/{dropHits + dropMisses:N0} hits ({(dropHits + dropMisses == 0 ? 0 : (double)dropHits / (dropHits + dropMisses)):P0})";
}
