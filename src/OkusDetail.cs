using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text.Json;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using Vintagestory.GameContent;
using IngredientLookup = System.Collections.Generic.OrderedDictionary<Vintagestory.API.Common.IRecipeIngredientBase, System.Collections.Generic.List<Vintagestory.API.Common.IRecipeBase>>;

namespace OkusHandbook;

internal sealed class OkusDetail(OkusHandbookSystem mod)
{
    internal static readonly Type[] InfoArgs = [typeof(ItemSlot), typeof(ICoreClientAPI), typeof(ItemStack[]), typeof(ActionConsumable<string>)];
    internal static readonly Type[] StorageArgs = [typeof(ICoreClientAPI), typeof(ItemStack[]), typeof(ActionConsumable<string>),
        typeof(ItemStack), typeof(List<RichTextComponentBase>), typeof(float)];
    internal static readonly Type[] CreatedArgs = [.. StorageArgs,
        typeof(List<ItemStack>), typeof(List<ItemStack>), typeof(List<ItemStack>), typeof(List<ItemStack>), typeof(bool)];
    internal static readonly Type[] IngredientArgs = [.. StorageArgs,
        typeof(List<ItemStack>), typeof(List<ItemStack>), typeof(List<ItemStack>), typeof(bool)];

    private const long All = -1;
    private const int MaxSources = 262144;
    private const int MaxLinks = 1048576;
    private const int MaxCachedQueries = 256;
    private const int MaxCachedCandidates = 8192;
    private const int DiskSchema = 3;
    private static readonly Type Behavior = typeof(CollectibleBehaviorHandbookTextAndExtraInfo);
    private static readonly MethodInfo Info = AccessTools.DeclaredMethod(Behavior, "GetHandbookInfo", InfoArgs);
    private static readonly MethodInfo Created = AccessTools.DeclaredMethod(Behavior, "addCreatedByInfo", CreatedArgs);
    private static readonly MethodInfo Grid = AccessTools.PropertyGetter(typeof(IWorldAccessor), nameof(IWorldAccessor.GridRecipes));
    private static readonly MethodInfo TreeSubset = AccessTools.DeclaredMethod(typeof(TreeAttribute), nameof(TreeAttribute.IsSubSetOf),
        [typeof(IWorldAccessor), typeof(IAttribute)]);
    private static readonly MethodInfo IngredientLookupGetter =
        AccessTools.PropertyGetter(typeof(IWorldAccessor), nameof(IWorldAccessor.FastSearchRecipesByIngredient));
    private static readonly MethodInfo IngredientSection = AccessTools.DeclaredMethod(Behavior, "addIngredientForInfo", IngredientArgs);
    internal static readonly Type[] BarrelArgs = [typeof(ICoreClientAPI), typeof(ItemStack), typeof(ActionConsumable<string>)];
    private static readonly MethodInfo BarrelSection = AccessTools.DeclaredMethod(Behavior, "BuildBarrelRecipesText", BarrelArgs);
    private static readonly MethodInfo CookingMatch = AccessTools.DeclaredMethod(typeof(CookingRecipeIngredient),
        nameof(CookingRecipeIngredient.GetMatchingStack), [typeof(ItemStack)]);
    private static readonly MethodInfo IngredientMatch = AccessTools.DeclaredMethod(typeof(CraftingRecipeIngredient),
        nameof(CraftingRecipeIngredient.SatisfiesAsIngredient), [typeof(ItemStack), typeof(bool)]);
    private static readonly Type[] SlideshowArgs = [typeof(IWorldAccessor), typeof(IRecipeIngredient), typeof(ItemStack[])];
    private static readonly Type[] MealArgs = [typeof(ICoreAPI),
        typeof(Dictionary<CookingRecipeIngredient, HashSet<ItemStack>>).MakeByRefType(), typeof(ItemStack[]), typeof(int), typeof(ItemStack)];
    private static readonly Type[] PieArgs = [typeof(ICoreAPI),
        typeof(Dictionary<CookingRecipeIngredient, HashSet<ItemStack>>).MakeByRefType(), typeof(CookingRecipe), typeof(ItemStack)];
    private static readonly MethodInfo? MealGenerator = AccessTools.DeclaredMethod(typeof(CookingRecipe), "GenerateRandomMeal");
    private static readonly MethodInfo? PieGenerator = AccessTools.DeclaredMethod(typeof(BlockPie), "GenerateRandomPie", PieArgs);
    internal static bool MealCacheAllowed => MealGenerator != null && !OkusHandbookSystem.HasForeignPatches(MealGenerator);
    internal static bool PieCacheAllowed => PieGenerator != null && !OkusHandbookSystem.HasForeignPatches(PieGenerator);
    internal static bool MealHooksInstalled;
    internal static bool MealWorkersAllowed => MealHooksInstalled && MealCacheAllowed && PieCacheAllowed;
    internal static string MealStatus()
    {
        if (MealGenerator == null) return "off - game method missing";
        if (!MealCacheAllowed) return $"off - {OkusHandbookSystem.ForeignOwners(MealGenerator)} patches GenerateRandomMeal";
        if (PieGenerator == null) return "on (pie cache off - game method missing)";
        if (!PieCacheAllowed) return $"on (pie cache off - {OkusHandbookSystem.ForeignOwners(PieGenerator)} patches GenerateRandomPie)";
        if (!MealHooksInstalled) return "on (workers off - patch install failed)";
        return "on";
    }
    private static readonly MethodInfo Satisfies = AccessTools.DeclaredMethod(typeof(CollectibleObject), nameof(CollectibleObject.Satisfies), [typeof(ItemStack), typeof(ItemStack)]);
    private static readonly MethodInfo EqualsStack = AccessTools.DeclaredMethod(typeof(CollectibleObject), nameof(CollectibleObject.Equals), [typeof(ItemStack), typeof(ItemStack), typeof(string[])]);
    private static readonly MethodInfo Drops = AccessTools.DeclaredMethod(typeof(Block), nameof(Block.GetDropsForHandbook), [typeof(ItemStack), typeof(IPlayer)]);
    private static readonly MethodInfo Combustible = Base(nameof(CollectibleObject.GetCombustibleProperties), typeof(IWorldAccessor), typeof(ItemStack), typeof(BlockPos));
    private static readonly MethodInfo Grinding = Base(nameof(CollectibleObject.GetGrindingProperties), typeof(IWorldAccessor), typeof(ItemStack));
    private static readonly MethodInfo Crushing = Base(nameof(CollectibleObject.GetCrushingProperties), typeof(IWorldAccessor), typeof(ItemStack));
    private static readonly MethodInfo Transition = Base(nameof(CollectibleObject.GetTransitionableProperties), typeof(IWorldAccessor), typeof(ItemStack), typeof(Entity));
    private static readonly MethodInfo Tags = Base(nameof(CollectibleObject.GetTags), typeof(ItemStack));
    private static readonly MethodInfo InterfaceLookup = Base(nameof(CollectibleObject.GetCollectibleInterface));
    private static readonly MethodInfo BehaviorLookup = Base("GetBehavior", typeof(CollectibleBehavior[]), typeof(Type), typeof(bool));
    private static readonly FieldInfo FluxTag = AccessTools.Field(Behavior, "fluxTag");
    private static readonly MethodInfo ItemAttributes = AccessTools.PropertyGetter(typeof(ItemStack), nameof(ItemStack.ItemAttributes));
    private static readonly MethodInfo[] Dependencies = [
        EqualsStack, Satisfies, Drops, Combustible, Grinding, Crushing, Transition, Tags, IngredientMatch,
        InterfaceLookup, BehaviorLookup, ItemAttributes,
        AccessTools.Method(typeof(ItemStack), nameof(ItemStack.Equals), [typeof(IWorldAccessor), typeof(ItemStack), typeof(string[])]),
        AccessTools.Method(typeof(ItemStack), nameof(ItemStack.Satisfies), [typeof(ItemStack)])
    ];

    private enum Section { Overview, Harvest, Processing, Storage, Grid, Ingredient, Slideshow }
    private readonly record struct Link(Section Section, long Key, int Position);
    private sealed record Index(Dictionary<long, int[]> Overview, Dictionary<long, int[]> Harvest,
        Dictionary<long, int[]> Processing, Dictionary<long, int[]> Storage, Dictionary<long, int[]> Grid,
        Dictionary<long, int[]> Ingredient, Dictionary<long, int[]> Slideshow);
    private sealed record DiskIndex(string Fingerprint, Index Data);
    internal sealed record Prepared(ItemStack[] Overview, object? Index = null, long Key = 0,
        ItemStack[]? Harvest = null, ItemStack[]? Processing = null, ItemStack[]? Storage = null,
        OkusGridMatch.Result? Grid = null, int[]? Ingredients = null, OkusGridMatch.StackFacts? Target = null,
        IReadOnlyDictionary<bool[,,], int>? ClayVoxelCounts = null, OkusRecipeLookup.Result? Registry = null);
    private sealed record GroupedRecipes(Assembly Assembly, System.Func<ItemStack, bool> UsesGroup, System.Func<ItemStack, string> PageCode)
    {
        public string? Code(ItemStack stack) => UsesGroup(stack) ? PageCode(stack) : null;

        public static long? Key(string? code)
        {
            if (code == null) return null;
            ulong hash = 14695981039346656037;
            foreach (char character in code) hash = unchecked((hash ^ character) * 1099511628211);
            return (long)(hash | (1UL << 63));
        }

        public static GroupedRecipes? Resolve(Assembly? assembly)
        {
            var type = assembly?.GetType("CombatOverhaul.Utils.TextureAttributeHandbook");
            if (type == null) return null;
            var usesGroup = AccessTools.DeclaredMethod(type, "ShouldUseGroupedHandbookPage", [typeof(ItemStack)]);
            var pageCode = AccessTools.DeclaredMethod(type, "VisualAttributePageCodeForStack", [typeof(ItemStack)]);
            return usesGroup == null || pageCode == null ? null : new GroupedRecipes(assembly!,
                usesGroup.CreateDelegate<System.Func<ItemStack, bool>>(), pageCode.CreateDelegate<System.Func<ItemStack, string>>());
        }
    }

    private sealed class Build(ItemStack[] stacks, List<GridRecipe> recipes, IngredientLookup ingredients, IWorldAccessor world, bool workerFacts)
    {
        public readonly ItemStack[] Stacks = stacks;
        public readonly List<GridRecipe> Recipes = recipes;
        public readonly IngredientLookup Ingredients = ingredients;
        public readonly int RecipeVersion = RecipeStamp(recipes);
        public readonly int IngredientVersion = IngredientStamp(ingredients);
        public readonly IWorldAccessor World = world;
        public readonly OkusGridMatch.RecipeFacts?[] GridFacts = workerFacts ? new OkusGridMatch.RecipeFacts?[recipes.Count] : [];
        public OkusRecipeLookup? Registry;
        public readonly Dictionary<bool[,,], bool[,,]> ClayVoxels = new(ReferenceEqualityComparer.Instance);
        public readonly Dictionary<bool[,,], int> ClayVoxelCounts = new(ReferenceEqualityComparer.Instance);
        public readonly List<Link> Links = [];
        public readonly Dictionary<Type, bool> DefaultProcessing = [];
        public readonly Dictionary<MethodInfo, Dictionary<Type, bool>> Implementations = [];
        public int Position;
        public bool Active = true;
        public bool AllProcessing;
        public GroupedRecipes? Groups;
        public Type? ArlSupplier;
        public bool KeyedEquality;
        public bool LiveTransitions;
        public bool LiveDrops;
        public readonly Dictionary<long, HashSet<long>> VoxelInputsByOutput = [];
        public Index? Index;
        public volatile bool CalculationFailed;
        public double BuildMs;
    }

    internal OkusMeals Meals { get; } = new(mod);
    private Build? build;
    private Prepared? prepared;
    private HashSet<GridRecipe>? confirmedGrid;
    private long listener;
    private bool failed;
    private string? unavailable;
    private readonly Dictionary<(Section, long), ItemStack[]> candidates = [];
    private readonly Dictionary<(long Key, long? Group), List<GridRecipe>> gridCandidates = [];
    private readonly Dictionary<long, IngredientLookup> ingredientCandidates = [];
    private string? cachePath;
    private readonly object diskLock = new();
    private long queries, skipped, hits;
    private long workerGridMatches;
    private long lastCapture;
    private double captureMs, maxCaptureMs;
    private static readonly AccessTools.FieldRef<List<GridRecipe>, int>? RecipeVersion =
        AccessTools.FieldRefAccess<List<GridRecipe>, int>("_version");
    private static readonly AccessTools.FieldRef<IngredientLookup, int>? IngredientVersion =
        AccessTools.FieldRefAccess<IngredientLookup, int>("_version");

    private static int RecipeStamp(List<GridRecipe> recipes) => RecipeVersion?.Invoke(recipes) ?? recipes.Count;
    private static int IngredientStamp(IngredientLookup ingredients) => IngredientVersion?.Invoke(ingredients) ?? ingredients.Count;
    private static MethodInfo Base(string name, params Type[] args) => AccessTools.DeclaredMethod(typeof(CollectibleObject), name, args);
    private static long Key(ItemStack stack) => ((long)stack.Id << 32) | (uint)stack.Class;
    private static long ClassKey(EnumItemClass type) => -2 - (long)type;
    private bool CacheQueries => mod.Config.CacheDetailData;
    private static OkusDetail? Owner => OkusHandbookSystem.Current?.Detail;

    public void Install()
    {
        var hooks = typeof(OkusDetail);
        try
        {
            if (Info != null)
                new Harmony(OkusHandbookSystem.Id).Unpatch(Info, HarmonyPatchType.Prefix, "com.zaldaryon.optitime");
        }
        catch (Exception ex) { mod.Debug("no OptiTime handbook prefix to remove: " + ex.Message); }
        mod.Patch(Behavior, "GetHandbookInfo", InfoArgs, hooks, transpiler: nameof(OverviewScan));
        mod.Patch(Behavior, "addCreatedByInfo", CreatedArgs, hooks, transpiler: nameof(CreatedScans));
        mod.Patch(Behavior, "addIngredientForInfo", IngredientArgs, hooks, transpiler: nameof(IngredientScan));
        mod.Patch(Behavior, "BuildBarrelRecipesText", BarrelArgs, hooks, transpiler: nameof(BarrelScan));
        mod.Patch(Behavior, "addStorableInfo", StorageArgs, hooks, nameof(StoragePrefix));
        mod.Patch(Behavior, "addStoredInInfo", StorageArgs, hooks, nameof(StoredPrefix));
        mod.Patch(typeof(SlideshowGridRecipeTextComponent), "MatchIngredients", SlideshowArgs, hooks, nameof(SlideshowPrefix));
        bool mealHook = false, pieHook = false;
        if (mod.Config.MealRecipeCache && MealCacheAllowed)
            mealHook = mod.Patch(typeof(CookingRecipe), "GenerateRandomMeal", MealArgs, hooks, nameof(MealCachePrefix), priority: Priority.First);
        if (mod.Config.MealRecipeCache && PieCacheAllowed)
            pieHook = mod.Patch(typeof(BlockPie), "GenerateRandomPie", PieArgs, hooks, nameof(PieCachePrefix), priority: Priority.First);
        MealHooksInstalled = mealHook && pieHook;
        mod.Patch(typeof(ModSystemSurvivalHandbook), "Event_LevelFinalize", [], hooks, postfix: nameof(Warmup));
        mod.Patch(typeof(GuiDialogHandbook), "loadEntries", [], hooks, postfix: nameof(Reload));
    }

    private static void Warmup() => Owner?.Start();
    private static void Reload(GuiDialogHandbook __instance)
    {
        if (__instance is GuiDialogSurvivalHandbook && Owner is { } owner)
            owner.Reset(rebuild: true);
    }

    private void Start()
    {
        if (!mod.OnMainThread || failed || unavailable != null || listener != 0 || build != null) return;
        listener = mod.Api.Event.RegisterGameTickListener(Tick, 1);
    }

    private void Stop()
    {
        if (listener == 0) return;
        mod.Api.Event.UnregisterGameTickListener(listener);
        listener = 0;
    }

    public void Reset(bool rebuild = false, bool clearDisk = false)
    {
        Stop();
        if (build != null) Volatile.Write(ref build.Active, false);
        build = null;
        Meals.Reset();
        unavailable = null;
        candidates.Clear();
        gridCandidates.Clear();
        ingredientCandidates.Clear();
        if (clearDisk && cachePath != null)
        {
            try { lock (diskLock) File.Delete(cachePath); }
            catch (Exception ex) { mod.Warn("could not clear the detail index on disk", ex); }
        }
        if (rebuild) Start();
    }

    private void Tick(float dt) => Capture(forceBatch: false);

    private void Capture(bool forceBatch)
    {
        try
        {
            var start = Stopwatch.GetTimestamp();
            lastCapture = start;
            if (build == null)
            {
                var stacks = Snapshot(mod.Api);
                if (stacks == null) return;
                if (Meals.Current?.Stacks != stacks) Meals.Start(stacks);
                var world = mod.Api.World;
                var recipes = world.GridRecipes;
                var ingredients = world.FastSearchRecipesByIngredient;
                if (stacks.Length > MaxSources || recipes.Count > MaxSources || ingredients.Count > MaxSources)
                    unavailable = "too many sources";
                Type? arlSupplier = null;
                bool keyedEquality = false;
                bool liveTransitions = false;
                bool liveDrops = false;
                if (unavailable == null && IncompatibleDependency(out arlSupplier, out keyedEquality, out liveTransitions, out liveDrops) is { } patched)
                    unavailable = $"foreign patch on {patched.DeclaringType?.Name}.{patched.Name} ({string.Join(", ", Harmony.GetPatchInfo(patched)?.Owners ?? [])})";
                else if (Dependencies.Any(method => method == null))
                    unavailable = "game method missing";
                if (unavailable != null)
                {
                    Stop();
                    return;
                }
                build = new Build(stacks, recipes, ingredients, world, mod.Config.AsyncDetailGeneration)
                {
                    ArlSupplier = arlSupplier,
                    KeyedEquality = keyedEquality,
                    LiveTransitions = liveTransitions,
                    LiveDrops = liveDrops
                };
                if (SupportsCreatedBy(out var groupingAssembly)) build.Groups = GroupedRecipes.Resolve(groupingAssembly);
                if (mod.Config.AsyncDetailGeneration)
                {
                    var snapshot = build;
                    build.Registry = new OkusRecipeLookup(mod.Api);
                    build.Registry.Initialize((output, satisfies) => RecipeOutput(snapshot, output, satisfies),
                        inputs => RecipeInputs(snapshot, inputs), CookingMatch != null && !OkusHandbookSystem.HasForeignPatches(CookingMatch));
                }
                var clayRecipes = mod.Api.GetClayformingRecipes();
                if (mod.Config.AsyncDetailGeneration)
                    foreach (var recipe in clayRecipes)
                        if (recipe.Voxels is { } voxels && !build.ClayVoxels.ContainsKey(voxels))
                            build.ClayVoxels.Add(voxels, (bool[,,])voxels.Clone());
                foreach (var recipe in mod.Api.GetKnappingRecipes().Cast<LayeredVoxelRecipe>().Concat(clayRecipes))
                {
                    var output = recipe.Output?.ResolvedItemStack;
                    if (output == null || !Uses(build, output.Collectible, EqualsStack))
                    {
                        build.AllProcessing = true;
                        break;
                    }
                    long key = Key(output);
                    if (!build.VoxelInputsByOutput.TryGetValue(key, out var inputs))
                        build.VoxelInputsByOutput[key] = inputs = [];
                    inputs.Add(IngredientKey(build, recipe.Ingredient));
                }
                if (mod.Config.CacheDetailData && mod.Config.PersistentCaching && mod.Api.IsSinglePlayer)
                {
                    try { cachePath ??= Path.Combine(OkusCorpus.CacheDirectory(mod.Api), "detail-index.json"); }
                    catch (Exception ex) { mod.Debug($"detail disk cache unavailable: {ex.Message}"); }
                }
            }

            var job = build;
            if (!Current(job))
            {
                Reset(rebuild: true);
                return;
            }

            int stackCount = job.Stacks.Length;
            int recipeEnd = stackCount + job.Recipes.Count;
            int ingredientEnd = recipeEnd + job.Ingredients.Count;
            int total = ingredientEnd + (job.Registry?.Count ?? 0);
            bool batch = forceBatch || mod.Config.BatchDetailGeneration;
            int limit = batch ? mod.Config.DetailBatchSize : total;
            int end = Math.Min(job.Position + limit, total);
            while (job.Position < end)
            {
                int position = job.Position++;
                if (position < stackCount) CaptureStack(job, position);
                else if (position < recipeEnd) CaptureRecipe(job, position - stackCount);
                else if (position < ingredientEnd) CaptureIngredient(job, position - recipeEnd);
                else job.Registry!.Capture(position - ingredientEnd);
                if (job.Links.Count > MaxLinks)
                {
                    Reset();
                    unavailable = "too many relationships";
                    return;
                }
                if (batch && Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 2) break;
            }
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            captureMs += elapsed;
            maxCaptureMs = Math.Max(maxCaptureMs, elapsed);
            if (job.Position != total) return;

            Stop();
            string? path = mod.Config.CacheDetailData && mod.Config.PersistentCaching && mod.Api.IsSinglePlayer ? cachePath : null;
            if (mod.Config.AsyncDetailGeneration) _ = OkusWork.Run(OkusLane.Background, ct => Calculate(job, path, ct), CancellationToken.None);
            else Calculate(job, path, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Disable(ex);
        }
    }

    private void Disable(Exception ex)
    {
        Reset();
        failed = true;
        mod.Warn("detail indexing failed; using vanilla scans", ex);
    }

    private bool Current(Build job)
    {
        var world = mod.Api.World;
        var recipes = world.GridRecipes;
        return ReferenceEquals(job.World, world) && ReferenceEquals(job.Stacks, Snapshot(mod.Api)) &&
            ReferenceEquals(job.Recipes, recipes) && job.RecipeVersion == RecipeStamp(recipes) &&
            ReferenceEquals(job.Ingredients, world.FastSearchRecipesByIngredient) &&
            job.IngredientVersion == IngredientStamp(job.Ingredients);
    }

    private static ItemStack[]? Snapshot(ICoreClientAPI api) => ObjectCacheUtil.TryGet<ItemStack[]>(api, "handbookallstacks");

    private static bool Uses(Build job, CollectibleObject collectible, MethodInfo method)
    {
        if (!job.Implementations.TryGetValue(method, out var types)) job.Implementations[method] = types = [];
        var type = collectible.GetType();
        if (!types.TryGetValue(type, out bool same))
            types[type] = same = AccessTools.Method(type, method.Name, method.GetParameters().Select(p => p.ParameterType).ToArray())?.DeclaringType == method.DeclaringType;
        return same;
    }

    private static void CaptureStack(Build job, int position)
    {
        var source = job.Stacks[position];
        var collectible = source.Collectible;
        var attributes = source.ItemAttributes;
        var block = source.Block;
        var combustible = collectible.CombustibleProps;
        Add(Section.Slideshow, Key(source));
        Add(Section.Slideshow, ClassKey(source.Class));
        bool vanillaCombustible = Uses(job, collectible, Combustible);
        bool vanillaBehaviors = Uses(job, collectible, BehaviorLookup);
        bool vanillaInterfaces = Uses(job, collectible, InterfaceLookup);
        bool arlProperties = job.ArlSupplier is { } supplier &&
            (!vanillaBehaviors || !vanillaInterfaces || supplier.IsInstanceOfType(collectible) ||
                collectible.CollectibleBehaviors.Any(supplier.IsInstanceOfType) ||
                block?.BlockBehaviors.Any(supplier.IsInstanceOfType) == true);
        bool liveTransition = job.LiveTransitions && collectible.CollectibleBehaviors.Any(behavior =>
            behavior.GetType().FullName == "Toolsmith.Client.Behaviors.ModularPartRenderingFromAttributes");
        bool overview = arlProperties || !vanillaCombustible || combustible != null ||
            attributes?.KeyExists("cookingContainerSlots") == true || collectible is BlockToolMold or BlockIngotMold or BlockAnvil;

        if (block != null)
        {
            if (job.LiveDrops)
            {
                Add(Section.Harvest, All);
                overview = true;
            }
            else if (!Uses(job, block, Drops) || block.Drops?.Any(drop =>
                drop?.ResolvedItemstack?.Collectible is not { } output || output is IResolvableCollectible || !Uses(job, output, EqualsStack)) == true)
                overview = true;
            else if (!overview && block.Drops != null)
            {
                foreach (var drop in block.Drops) LinkTo(Section.Overview, drop.ResolvedItemstack);
            }

            if (!job.LiveDrops && (!vanillaBehaviors || !OkusDrops.IsStaticHarvestBlock(block)))
                Add(Section.Harvest, All);
            else if (!job.LiveDrops && OkusDrops.StaticHarvest(source, block) is { } harvest)
            {
                foreach (var drop in harvest) LinkTo(Section.Harvest, drop?.ResolvedItemstack);
            }
        }
        if (overview) Add(Section.Overview, All);

        if (!job.DefaultProcessing.TryGetValue(collectible.GetType(), out bool staticProcessing))
            job.DefaultProcessing[collectible.GetType()] = staticProcessing =
                vanillaCombustible && Uses(job, collectible, Grinding) && Uses(job, collectible, Crushing)
                && Uses(job, collectible, Transition) && Uses(job, collectible, Tags)
                && vanillaBehaviors && vanillaInterfaces;
        if (arlProperties || liveTransition || !staticProcessing || !Uses(job, collectible, EqualsStack)
            || collectible is BlockFruitPress or BlockQuern or ItemOre or IAnvilWorkable
            || combustible?.SmeltedStack?.ResolvedItemStack?.Collectible is ItemIngot
            || collectible.CollectibleBehaviors.Any(b => b is IAnvilWorkable or CollectibleBehaviorSqueezable or CollectibleBehaviorGroundStoredProcessable)
            || attributes?.Exists == true && (attributes["beehivekiln"].Exists || attributes["carburizableProps"].Exists
                || attributes["juiceableProperties"].Exists || attributes["distillationProps"].Exists || attributes.IsTrue("isFlux"))
            || IsFlux(collectible))
            Add(Section.Processing, All);
        else
        {
            LinkTo(Section.Processing, combustible?.SmeltedStack?.ResolvedItemStack);
            LinkTo(Section.Processing, collectible.GrindingProps?.GroundStack?.ResolvedItemStack);
            LinkTo(Section.Processing, collectible.CrushingProps?.CrushedStack?.ResolvedItemStack);
            if (collectible.TransitionableProps != null)
                foreach (var transition in collectible.TransitionableProps)
                    LinkTo(Section.Processing, transition.TransitionedStack?.ResolvedItemStack);
        }

        if (!vanillaBehaviors || !vanillaInterfaces || block?.GetBehavior<BlockBehaviorDisplay>() != null ||
            collectible is BlockShelf or BlockToolRack or BlockTroughBase or BlockAnimalTrap or BlockMoldRack
                or BlockBookshelf or BlockScrollRack or BlockDisplayCase or BlockAntlerMount or BlockOmokTable
                or BlockCrock or BlockPlantContainer or ILiquidInterface
            || collectible.CollectibleBehaviors.Any(b => b is ILiquidInterface)
            || attributes?["allowedDresstypes"].Exists == true)
            Add(Section.Storage, All);

        void LinkTo(Section section, ItemStack? output)
        {
            if (output != null) Add(section, Uses(job, output.Collectible, EqualsStack) ? Key(output) : All);
        }

        void Add(Section section, long key) => job.Links.Add(new Link(section, key, position));
    }

    private static bool IsFlux(CollectibleObject collectible)
    {
        if (FluxTag?.GetValue(null) is not TagSet flux) return true;
        return collectible.Tags.Overlaps(in flux);
    }

    private static void CaptureRecipe(Build job, int position)
    {
        var recipe = job.Recipes[position];
        if (recipe.GetType() != typeof(GridRecipe))
        {
            job.Links.Add(new Link(Section.Grid, All, position));
            return;
        }
        var output = Add(recipe.RecipeOutput?.ResolvedItemStack);
        var ingredients = recipe.ResolvedIngredients;
        if (ingredients == null)
            job.Links.Add(new Link(Section.Grid, All, position));
        else
        {
            List<OkusGridMatch.Returned>? returned = null;
            foreach (var ingredient in ingredients)
                if (Add(ingredient?.ReturnedStack?.ResolvedItemStack) is { } result && job.GridFacts.Length != 0)
                    (returned ??= []).Add(new OkusGridMatch.Returned(result, Facts(ingredient?.ResolvedItemStack)));
            if (job.GridFacts.Length != 0)
                job.GridFacts[position] = new OkusGridMatch.RecipeFacts(recipe, output, returned?.ToArray() ?? []);
        }

        OkusGridMatch.StackFacts? Add(ItemStack? stack)
        {
            if (Facts(stack) is not { } facts) return null;
            job.Links.Add(new Link(Section.Grid, facts.Vanilla ? facts.Key : All, position));
            if (GroupedRecipes.Key(facts.Group) is { } group) job.Links.Add(new Link(Section.Grid, group, position));
            return facts;
        }

        OkusGridMatch.StackFacts? Facts(ItemStack? stack) => stack == null ? null :
            new OkusGridMatch.StackFacts(Key(stack), NativeAttributeCount(stack),
                Uses(job, stack.Collectible, Satisfies), job.Groups?.Code(stack));
    }

    private static int? NativeAttributeCount(ItemStack stack) =>
        stack.Attributes is TreeAttribute tree && tree.GetType() == typeof(TreeAttribute) ? tree.Count : null;

    private static (long? Key, bool Dynamic) RecipeOutput(Build job, ItemStack? output, bool satisfies) =>
        output == null ? (null, false) : (Key(output), !Uses(job, output.Collectible, satisfies ? Satisfies : EqualsStack) ||
            satisfies && job.Groups?.Code(output) != null);

    private static long[]? RecipeInputs(Build job, IEnumerable<CraftingRecipeIngredient> inputs)
    {
        HashSet<long> keys = [];
        foreach (var ingredient in inputs)
        {
            if (ingredient == null ||
                AccessTools.Method(ingredient.GetType(), nameof(CraftingRecipeIngredient.SatisfiesAsIngredient),
                    [typeof(ItemStack), typeof(bool)])?.DeclaringType != typeof(CraftingRecipeIngredient)) return null;
            if (ingredient.MatchingType != EnumRecipeMatchType.Exact)
            {
                keys.Add(ClassKey(ingredient.Type));
                continue;
            }
            if (ingredient.ResolvedItemStack is not { } stack || !Uses(job, stack.Collectible, Satisfies)) return null;
            keys.Add(Key(stack));
        }
        return keys.ToArray();
    }

    private static void CaptureIngredient(Build job, int position)
    {
        var (ingredient, _) = job.Ingredients.GetAt(position);
        long key = All;
        if (ingredient.GetType() == typeof(CraftingRecipeIngredient) &&
            ingredient is CraftingRecipeIngredient { MatchingType: EnumRecipeMatchType.Exact, ResolvedItemStack: { } stack }
            && Uses(job, stack.Collectible, Satisfies))
            key = Key(stack);
        job.Links.Add(new Link(Section.Ingredient, key, position));
    }

    private static long IngredientKey(Build job, IRecipeIngredientBase? ingredient)
    {
        if (ingredient is not CraftingRecipeIngredient crafting || crafting.GetType() != typeof(CraftingRecipeIngredient))
            return All;
        if (crafting.MatchingType != EnumRecipeMatchType.Exact) return ClassKey(crafting.Type);
        return crafting.ResolvedItemStack is { Collectible: { } collectible } stack && Uses(job, collectible, Satisfies)
            ? Key(stack) : All;
    }

    private void Calculate(Build job, string? path, CancellationToken token)
    {
        var start = Stopwatch.GetTimestamp();
        try
        {
            token.ThrowIfCancellationRequested();
            if (!Volatile.Read(ref job.Active)) return;
            string? fingerprint = path == null ? null : Fingerprint(job.Links);
            Index? index = null;
            if (path != null && File.Exists(path))
            {
                try
                {
                    if (new FileInfo(path).Length <= 16 * 1024 * 1024 &&
                        JsonSerializer.Deserialize<DiskIndex>(File.ReadAllBytes(path)) is { } disk &&
                        disk.Fingerprint == fingerprint && Valid(disk.Data, job))
                        index = disk.Data;
                }
                catch (Exception ex) { mod.Debug($"detail disk cache read skipped: {ex.Message}"); }
            }

            token.ThrowIfCancellationRequested();
            if (index == null)
            {
                var sections = job.Links.GroupBy(link => link.Section).ToDictionary(section => section.Key,
                    section => section.GroupBy(link => link.Key).ToDictionary(group => group.Key,
                        group => group.Select(link => link.Position).Distinct().Order().ToArray()));
                index = new Index(Get(Section.Overview), Get(Section.Harvest), Get(Section.Processing), Get(Section.Storage),
                    Get(Section.Grid), Get(Section.Ingredient), Get(Section.Slideshow));
                Dictionary<long, int[]> Get(Section section) => sections.GetValueOrDefault(section) ?? [];
                token.ThrowIfCancellationRequested();
                if (path != null)
                {
                    try
                    {
                        byte[] json = JsonSerializer.SerializeToUtf8Bytes(new DiskIndex(fingerprint!, index));
                        lock (diskLock)
                        {
                            if (Volatile.Read(ref job.Active) && json.Length <= 16 * 1024 * 1024)
                                OkusCorpus.WriteAtomic(path, json);
                        }
                    }
                    catch (Exception ex) { mod.Debug($"detail disk cache write skipped: {ex.Message}"); }
                }
            }
            foreach (var (original, copy) in job.ClayVoxels)
            {
                int count = 0;
                foreach (bool voxel in copy)
                    if (voxel) count++;
                job.ClayVoxelCounts.Add(original, count);
            }
            token.ThrowIfCancellationRequested();
            job.Registry?.Index();
            job.BuildMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (Volatile.Read(ref job.Active)) Volatile.Write(ref job.Index, index);
            try
            {
                if (mod.Config.MealRecipeCache && MealCacheAllowed && CookingMatch != null &&
                    !OkusHandbookSystem.HasForeignPatches(CookingMatch) &&
                    Meals.Current is { } store && ReferenceEquals(store.Stacks, job.Stacks))
                    store.Prepare(mod.Api.GetCookingRecipes(), token);
            }
            catch (Exception ex) { mod.Debug($"meal prewarm skipped: {ex.Message}"); }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            job.CalculationFailed = true;
            mod.Warn("detail index build failed; using vanilla scans", ex);
        }
        finally
        {
            job.ClayVoxels.Clear();
            job.Links.Clear();
        }
    }

    private static string Fingerprint(List<Link> links)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, DiskSchema);
        hash.AppendData(buffer[..4]);
        foreach (var link in links)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer, (int)link.Section);
            BinaryPrimitives.WriteInt64LittleEndian(buffer[4..], link.Key);
            BinaryPrimitives.WriteInt32LittleEndian(buffer[12..], link.Position);
            hash.AppendData(buffer);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static bool Valid(Index? index, Build job)
    {
        if (index == null) return false;
        int count = 0;
        foreach (Section section in Enum.GetValues<Section>())
        {
            var group = Group(index, section);
            if (group == null) return false;
            foreach (var positions in group.Values)
            {
                if (positions == null || positions.Length == 0) return false;
                for (int i = 1; i < positions.Length; i++)
                    if (positions[i] <= positions[i - 1]) return false;
                count += positions.Length;
            }
        }
        var unique = job.Links.ToHashSet();
        return count == unique.Count && unique.All(link =>
            Group(index, link.Section).TryGetValue(link.Key, out var positions) && Array.BinarySearch(positions, link.Position) >= 0);
    }

    private static Dictionary<long, int[]> Group(Index index, Section section) => section switch
    {
        Section.Overview => index.Overview,
        Section.Harvest => index.Harvest,
        Section.Processing => index.Processing,
        Section.Storage => index.Storage,
        Section.Grid => index.Grid,
        Section.Ingredient => index.Ingredient,
        _ => index.Slideshow
    };

    private static bool KeyPreservingEqualsPatches(MethodInfo method)
    {
        var info = Harmony.GetPatchInfo(method);
        if (info == null) return false;
        bool saw = false;
        foreach (var patch in info.Prefixes)
        {
            if (patch.owner == OkusHandbookSystem.Id) continue;
            var hook = patch.PatchMethod;
            var type = hook.DeclaringType;
            bool overhaul = patch.owner == "OverhaulLib:Transpilers" && hook.Name == "Prefix" &&
                type?.FullName == "CombatOverhaul.Integration.ChainQuenchStackMatchPatch" &&
                type.Assembly.GetName().Name == "OverhaullibLegacyCompat";
            bool toolsmith = string.Equals(patch.owner, "toolsmith", StringComparison.OrdinalIgnoreCase) &&
                hook.Name == "EqualsModularPartPrefix" &&
                type?.FullName == "Toolsmith.ToolTinkering.ToolTinkeringCraftingPatches" &&
                type.Assembly.GetName().Name == "Toolsmith";
            if (!overhaul && !toolsmith) return false;
            saw = true;
        }
        foreach (var patch in info.Postfixes.Concat(info.Transpilers).Concat(info.Finalizers))
            if (patch.owner != OkusHandbookSystem.Id) return false;
        return saw;
    }

    private static bool IsToolsmithTransitionPatch(HarmonyLib.Patch patch)
    {
        var hook = patch.PatchMethod;
        var type = hook.DeclaringType;
        return string.Equals(patch.owner, "toolsmith", StringComparison.OrdinalIgnoreCase) &&
            hook.Name == "ToolPartTransitionalOverridePostfix" &&
            type?.FullName == "Toolsmith.ToolTinkering.ToolTinkeringTransitionalPropsPatches" &&
            type.Assembly.GetName().Name == "Toolsmith";
    }

    private static MethodInfo? IncompatibleDependency(out Type? arlSupplier, out bool keyedEquality,
        out bool liveTransitions, out bool liveDrops)
    {
        arlSupplier = null;
        keyedEquality = false;
        liveTransitions = false;
        liveDrops = false;
        foreach (var method in Dependencies)
        {
            if (method == null) continue;
            if (!OkusHandbookSystem.HasForeignPatches(method)) continue;
            if (method == EqualsStack && KeyPreservingEqualsPatches(method))
            {
                keyedEquality = true;
                continue;
            }
            if (method == Drops)
            {
                if (!ArlDropsPatches(method)) return method;
                liveDrops = true;
                continue;
            }
            if (method == ItemAttributes && ArlAttributeRedirection(method)) continue;
            if (method != Combustible && method != Grinding && method != Crushing && method != Transition && method != Tags)
                return method;

            var patches = Harmony.GetPatchInfo(method);
            if (patches.Prefixes.Concat(patches.Transpilers).Concat(patches.Finalizers)
                .Any(patch => patch.owner != OkusHandbookSystem.Id)) return method;
            foreach (var patch in patches.Postfixes)
            {
                if (patch.owner == OkusHandbookSystem.Id) continue;
                var hook = patch.PatchMethod;
                var type = hook.DeclaringType;
                if (method == Transition && IsToolsmithTransitionPatch(patch))
                {
                    liveTransitions = true;
                    continue;
                }
                if (patch.owner != "attributerenderinglibrary" || hook.Name != "Postfix" ||
                    type?.FullName != $"AttributeRenderingLibrary.HarmonyPatches.Properties.CollectibleObject_{method.Name}_Patch" ||
                    type.Assembly.GetName().Name != "AttributeRenderingLibrary") return method;
                var supplier = type.Assembly.GetType("AttributeRenderingLibrary.IPropertiesSupplier");
                if (supplier == null || arlSupplier != null && arlSupplier != supplier) return method;
                arlSupplier = supplier;
            }
        }
        return null;
    }

    private static bool ArlAttributeRedirection(MethodInfo method)
    {
        var patches = Harmony.GetPatchInfo(method);
        if (patches == null) return false;
        if (patches.Prefixes.Concat(patches.Postfixes).Concat(patches.Finalizers)
            .Any(patch => patch.owner != OkusHandbookSystem.Id)) return false;
        bool saw = false;
        foreach (var patch in patches.Transpilers)
        {
            if (patch.owner == OkusHandbookSystem.Id) continue;
            var hook = patch.PatchMethod;
            if (!patch.owner.StartsWith("ARL", StringComparison.Ordinal) || hook.Name != "Transpiler" ||
                hook.DeclaringType?.FullName != "AttributeRenderingLibrary.HarmonyPatches.AttributeRedirectionPatch" ||
                hook.DeclaringType.Assembly.GetName().Name != "AttributeRenderingLibrary") return false;
            saw = true;
        }
        return saw;
    }

    private static bool ArlDropsPatches(MethodInfo method)
    {
        var patches = Harmony.GetPatchInfo(method);
        if (patches == null) return false;
        if (patches.Prefixes.Concat(patches.Transpilers).Concat(patches.Finalizers)
            .Any(patch => patch.owner != OkusHandbookSystem.Id)) return false;
        bool saw = false;
        foreach (var patch in patches.Postfixes)
        {
            if (patch.owner == OkusHandbookSystem.Id) continue;
            var hook = patch.PatchMethod;
            if (patch.owner != "attributerenderinglibrary" || hook.Name != "Postfix" ||
                hook.DeclaringType?.FullName != "AttributeRenderingLibrary.HarmonyPatches.Handbook.Block_GetDropsForHandbook_Patch" ||
                hook.DeclaringType.Assembly.GetName().Name != "AttributeRenderingLibrary") return false;
            saw = true;
        }
        return saw;
    }

    private static bool SupportsCreatedBy(out Assembly? groupingAssembly)
    {
        groupingAssembly = null;
        var patches = Harmony.GetPatchInfo(Created);
        if (patches == null) return true;
        if (patches.Prefixes.Concat(patches.Finalizers)
            .Any(patch => patch.owner != OkusHandbookSystem.Id)) return false;
        if (patches.Postfixes.Any(patch => patch.owner != OkusHandbookSystem.Id && !IsArlCreatedByPostfix(patch)))
            return false;
        foreach (var patch in patches.Transpilers)
        {
            if (patch.owner == OkusHandbookSystem.Id) continue;
            var method = patch.PatchMethod;
            if (patch.owner != "OverhaulLib:Handbook" || method.Name != "AddCreatedByInfoTranspiler"
                || method.DeclaringType?.FullName != "CombatOverhaul.Integration.HandbookGroupedWeaponPatches"
                || method.DeclaringType.Assembly.GetName().Name != "OverhaullibLegacyCompat") return false;
            groupingAssembly = method.DeclaringType.Assembly;
        }
        return true;
    }

    private static bool IsArlCreatedByPostfix(HarmonyLib.Patch patch)
    {
        var hook = patch.PatchMethod;
        return patch.owner == "attributerenderinglibrary" && hook.Name == "Postfix" &&
            hook.DeclaringType?.FullName ==
            "AttributeRenderingLibrary.HarmonyPatches.Handbook.CollectibleBehaviorHandbookTextAndExtraInfo_addCreatedByInfo_Patch" &&
            hook.DeclaringType.Assembly.GetName().Name == "AttributeRenderingLibrary";
    }

    private Build? Ready(ItemStack[]? stacks = null)
    {
        if (!mod.OnMainThread || failed) return null;
        try
        {
            if (build == null)
            {
                Start();
                return null;
            }
            if (!Current(build))
            {
                Reset(rebuild: true);
                return null;
            }
            if (stacks != null && !ReferenceEquals(stacks, build.Stacks)) return null;
            return Volatile.Read(ref build.Index) != null &&
                IncompatibleDependency(out var supplier, out var keyedEquality, out var liveTransitions, out var liveDrops) == null &&
                supplier == build.ArlSupplier && keyedEquality == build.KeyedEquality &&
                liveTransitions == build.LiveTransitions && liveDrops == build.LiveDrops ? build : null;
        }
        catch (Exception ex)
        {
            Disable(ex);
            return null;
        }
    }

    private ItemStack[] Select(Section section, ItemStack[] stacks, ItemStack target)
    {
        var job = Ready(stacks);
        if (job == null || section == Section.Processing && job.AllProcessing) return stacks;

        return Select(job, section, section == Section.Storage ? All : Key(target));
    }

    private ItemStack[] Select(Build job, Section section, long key)
    {
        var stacks = job.Stacks;
        queries++;
        if (!candidates.TryGetValue((section, key), out var result))
        {
            var ready = PreparedFor(job, key);
            result = section switch
            {
                Section.Overview => ready?.Overview,
                Section.Harvest => ready?.Harvest,
                Section.Processing => ready?.Processing,
                Section.Storage => ready?.Storage,
                _ => null
            };
            result ??= StackCandidates(job, job.Index!, section, key);
            if (CacheQueries && result.Length <= MaxCachedCandidates && candidates.Count < MaxCachedQueries)
                candidates[(section, key)] = result;
        }
        else hits++;
        skipped += stacks.Length - result.Length;
        return result;
    }

    private static ItemStack[] StackCandidates(Build job, Index index, Section section, long key)
    {
        var positions = Positions(Group(index, section), key);
        if (section == Section.Processing && job.VoxelInputsByOutput.TryGetValue(key, out var inputs))
        {
            if (inputs.Contains(All)) return job.Stacks;
            positions = positions.Concat(inputs.SelectMany(input => Positions(index.Slideshow, input))).Distinct().Order();
        }
        return positions.Select(i => job.Stacks[i]).ToArray();
    }

    private Prepared? PreparedFor(Build job, long key) =>
        prepared is { } data && ReferenceEquals(data.Index, job.Index) && (key == All || key == data.Key) ? data : null;

    private static IEnumerable<int> Positions(Dictionary<long, int[]> group, long key)
    {
        var always = group.GetValueOrDefault(All) ?? [];
        if (key == All || !group.TryGetValue(key, out var matching)) return always;
        return Merge(always, matching);

        static IEnumerable<int> Merge(int[] a, int[] b)
        {
            int i = 0, j = 0;
            while (i < a.Length && j < b.Length)
            {
                if (a[i] < b[j]) yield return a[i++];
                else
                {
                    if (a[i] == b[j]) i++;
                    yield return b[j++];
                }
            }
            while (i < a.Length) yield return a[i++];
            while (j < b.Length) yield return b[j++];
        }
    }

    internal ItemStack[] Harvest(ItemStack[] stacks, ItemStack target) => Select(Section.Harvest, stacks, target);

    internal bool WaitForIndex(ItemStack[] stacks)
    {
        if (Ready(stacks) != null || failed || unavailable != null || !ReferenceEquals(Snapshot(mod.Api), stacks)) return false;
        if (listener != 0 && Stopwatch.GetElapsedTime(lastCapture).TotalMilliseconds >= 16)
            Capture(forceBatch: true);
        return listener != 0 || build is { CalculationFailed: false } job && Volatile.Read(ref job.Index) == null;
    }

    internal Task<Prepared> PrepareDetail(ItemStack[] stacks, ItemStack target, CancellationToken token = default)
    {
        var job = Ready(stacks);
        if (job?.Index is not { } index) return Task.FromResult(new Prepared(stacks));

        long key = Key(target);
        string? group = job.Groups?.Code(target);
        var targetFacts = new OkusGridMatch.StackFacts(key, NativeAttributeCount(target), true, group);
        bool resolveGrid = job.GridFacts.Length != 0 && !job.KeyedEquality && TreeSubset != null
            && !OkusHandbookSystem.HasForeignPatches(TreeSubset);
        bool defaultEquality = Uses(job, target.Collectible, EqualsStack);
        long itemClass = ClassKey(target.Class);
        return OkusWork.Run(OkusLane.Interactive, ct =>
        {
            ct.ThrowIfCancellationRequested();
            var registry = job.Registry?.Resolve(key, itemClass, defaultEquality);
            ct.ThrowIfCancellationRequested();
            if (registry != null && mod.Config.MealRecipeCache && MealCacheAllowed && Meals.Current is { } store &&
                CookingMatch != null && !OkusHandbookSystem.HasForeignPatches(CookingMatch))
            {
                var live = mod.Api.GetCookingRecipes();
                store.Prepare(registry.Cooking.Select(live, true).Concat(registry.Cooking.Select(live, false)), ct);
            }
            ct.ThrowIfCancellationRequested();
            return new Prepared(StackCandidates(job, index, Section.Overview, key), index, key,
                StackCandidates(job, index, Section.Harvest, key),
                job.AllProcessing ? stacks : StackCandidates(job, index, Section.Processing, key),
                StackCandidates(job, index, Section.Storage, All),
                resolveGrid ? OkusGridMatch.Resolve(job.GridFacts, GridPositions(index, key, GroupedRecipes.Key(group)), targetFacts) : null,
                Positions(index.Ingredient, key).ToArray(), targetFacts, job.ClayVoxelCounts, registry);
        }, token);
    }

    internal bool RunStep(Prepared data, IEnumerator<string> steps)
    {
        var previous = prepared;
        var previousGrid = confirmedGrid;
        prepared = data;
        confirmedGrid = null;
        try { return steps.MoveNext(); }
        finally
        {
            prepared = previous;
            confirmedGrid = previousGrid;
        }
    }

    private static void StoragePrefix(MethodBase __originalMethod, ref ItemStack[] allStacks, ItemStack stack)
    {
        if (Owner is { } owner && !OkusHandbookSystem.HasForeignPatches(__originalMethod))
            allStacks = owner.Select(Section.Storage, allStacks, stack);
    }

    private static void StoredPrefix(MethodBase __originalMethod, ref ItemStack[] allStacks, ItemStack stack)
    {
        if (Owner?.Ready(allStacks) is not { } job || OkusHandbookSystem.HasForeignPatches(__originalMethod)) return;
        var collectible = stack.Collectible;
        if (!Uses(job, collectible, InterfaceLookup) || !Uses(job, collectible, BehaviorLookup)
            || collectible is BlockAnimalTrap or BlockShelf or BlockToolRack or BlockPlantContainer or BlockTroughBase
            or BlockMoldRack or BlockBookshelf or BlockScrollRack or BlockDisplayCase or BlockAntlerMount or BlockOmokTable or BlockCrock
            or ILiquidInterface || collectible.CollectibleBehaviors.Any(b => b is ILiquidInterface)
            || stack.Block?.GetBehavior<BlockBehaviorDisplay>() != null || stack.ItemAttributes?["allowedDresstypes"].Exists == true)
            return;

        allStacks = [];
    }

    private static void MealCachePrefix(CookingRecipe __instance, ItemStack[] allstacks,
        ref Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>? cachedValidStacksByIngredient)
    {
        if (OkusMealSnapshot.Current is { } snapshot)
        {
            if (!MealCacheAllowed)
                throw new OkusMealMissException("meal cache became incompatible during a worker section");
            if (snapshot.TryGet(__instance) is { } known)
            {
                cachedValidStacksByIngredient = known;
                return;
            }
            throw new OkusMealMissException("meal cache coverage was lost during a worker section");
        }
        bool onMain = OkusHandbookSystem.Current?.OnMainThread == true;
        if (!MealCacheAllowed)
        {
            if (!onMain) throw new OkusMealMissException("meal cache unavailable on a worker");
            Owner?.Meals.Disable();
            return;
        }
        if (cachedValidStacksByIngredient != null) return;
        var store = Owner?.Meals.Current;
        if (!onMain)
        {
            if (store == null || !ReferenceEquals(store.Stacks, allstacks))
                throw new OkusMealMissException("meal cache miss on a worker");
            if (store.TryGet(__instance) is { } workerTable)
            {
                cachedValidStacksByIngredient = workerTable;
                return;
            }
            throw new OkusMealMissException("meal cache miss on a worker");
        }
        if (store == null || !ReferenceEquals(store.Stacks, allstacks)) return;
        if (store.TryGet(__instance) is { } table) cachedValidStacksByIngredient = table;
    }

    private static void PieCachePrefix(CookingRecipe recipe,
        ref Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>? cachedValidStacksByIngredient)
    {
        if (OkusMealSnapshot.Current is { } snapshot)
        {
            if (!PieCacheAllowed)
                throw new OkusMealMissException("pie cache became incompatible during a worker section");
            if (snapshot.TryGet(recipe) is { } known)
            {
                cachedValidStacksByIngredient = known;
                return;
            }
            throw new OkusMealMissException("pie cache coverage was lost during a worker section");
        }
        bool onMain = OkusHandbookSystem.Current?.OnMainThread == true;
        if (!PieCacheAllowed)
        {
            if (!onMain) throw new OkusMealMissException("pie cache unavailable on a worker");
            Owner?.Meals.Disable();
            return;
        }
        if (cachedValidStacksByIngredient != null) return;
        var store = Owner?.Meals.Current;
        var api = OkusHandbookSystem.Current?.Api;
        if (!onMain)
        {
            if (store == null || api == null)
                throw new OkusMealMissException("pie cache miss on a worker");
            var handbook = ObjectCacheUtil.TryGet<ItemStack[]>(api, "handbookallstacks");
            if (handbook == null || !ReferenceEquals(store.Stacks, handbook))
                throw new OkusMealMissException("pie cache miss on a worker");
            if (store.TryGet(recipe) is { } workerTable)
            {
                cachedValidStacksByIngredient = workerTable;
                return;
            }
            throw new OkusMealMissException("pie cache miss on a worker");
        }
        if (store == null || api == null) return;
        var stacks = ObjectCacheUtil.TryGet<ItemStack[]>(api, "handbookallstacks");
        if (stacks == null || !ReferenceEquals(store.Stacks, stacks)) return;
        if (store.TryGet(recipe) is { } table) cachedValidStacksByIngredient = table;
    }

    private static void SlideshowPrefix(MethodBase __originalMethod, IRecipeIngredient ingredient, ref ItemStack[]? allStacks)
    {
        var owner = Owner;
        if (allStacks == null || owner?.Ready(allStacks) is not { } job
            || OkusHandbookSystem.HasForeignPatches(__originalMethod)) return;

        long key = IngredientKey(job, ingredient);
        if (key != All) allStacks = owner.Select(job, Section.Slideshow, key);
    }

    private static ItemStack[] OverviewCandidates(ItemStack[] stacks, ItemSlot slot) =>
        slot.Itemstack is { } target ? Owner?.Select(Section.Overview, stacks, target) ?? stacks : stacks;

    private static ItemStack[] ProcessingCandidates(ItemStack[] stacks, ItemStack target) =>
        SupportsCreatedBy(out _) ? Owner?.Select(Section.Processing, stacks, target) ?? stacks : stacks;

    private static IEnumerable<int> GridPositions(Index index, long key, long? group)
    {
        var positions = Positions(index.Grid, key);
        return group is { } groupKey && index.Grid.TryGetValue(groupKey, out var variants)
            ? positions.Concat(variants).Distinct().Order() : positions;
    }

    private static List<GridRecipe> GridCandidates(IWorldAccessor world, ItemStack target)
    {
        var owner = Owner;
        if (owner != null) owner.confirmedGrid = null;
        if (owner?.Ready() is not { } job || !ReferenceEquals(world, job.World)
            || !SupportsCreatedBy(out var assembly) || !ReferenceEquals(job.Groups?.Assembly, assembly)) return world.GridRecipes;
        long key = Key(target);
        string? groupCode = job.Groups?.Code(target);
        long? group = GroupedRecipes.Key(groupCode);
        owner.queries++;
        if (owner.PreparedFor(job, key) is { Grid: { } resolved, Target: { } facts } &&
            facts.Group == groupCode && facts.AttributeCount == NativeAttributeCount(target) &&
            !OkusHandbookSystem.HasForeignPatches(TreeSubset))
        {
            owner.confirmedGrid = resolved.Confirmed;
            owner.workerGridMatches += resolved.Confirmed.Count;
            owner.skipped += job.Recipes.Count - resolved.Candidates.Length;
            return resolved.Candidates.Select(i => job.Recipes[i]).ToList();
        }
        if (!owner.gridCandidates.TryGetValue((key, group), out var result))
        {
            result = GridPositions(job.Index!, key, group).Select(i => job.Recipes[i]).ToList();
            if (owner.CacheQueries && result.Count <= MaxCachedCandidates && owner.gridCandidates.Count < MaxCachedQueries)
                owner.gridCandidates[(key, group)] = result;
        }
        else owner.hits++;
        owner.skipped += job.Recipes.Count - result.Count;
        return result;
    }

    private static bool IsWorkerGridMatch(GridRecipe recipe) => Owner?.confirmedGrid?.Contains(recipe) == true;

    private static OkusRecipeLookup.Result? PreparedRecipes(ICoreAPI api, ItemStack target, bool ingredient)
    {
        var owner = Owner;
        if (owner?.prepared is not { Registry: { } result } data || owner.build is not { } job ||
            !ReferenceEquals(api.World, job.World) || !ReferenceEquals(data.Index, job.Index) || data.Key != Key(target))
            return null;
        if (ingredient ? OkusHandbookSystem.HasForeignPatches(IngredientSection)
            : !SupportsCreatedBy(out var assembly) || !ReferenceEquals(job.Groups?.Assembly, assembly))
            return null;
        return result;
    }

    private static List<KnappingRecipe> KnappingRecipes(ICoreAPI api, ItemStack target, bool ingredient)
    {
        var live = api.GetKnappingRecipes();
        return PreparedRecipes(api, target, ingredient)?.Knapping.Select(live, ingredient) ?? live;
    }

    private static List<ClayFormingRecipe> ClayRecipes(ICoreAPI api, ItemStack target, bool ingredient)
    {
        var live = api.GetClayformingRecipes();
        return PreparedRecipes(api, target, ingredient)?.Clay.Select(live, ingredient) ?? live;
    }

    private static List<SmithingRecipe> SmithingRecipes(ICoreAPI api, ItemStack target, bool ingredient)
    {
        var live = api.GetSmithingRecipes();
        return PreparedRecipes(api, target, ingredient)?.Smithing.Select(live, ingredient) ?? live;
    }

    private static List<CookingRecipe> CookingRecipes(ICoreAPI api, ItemStack target, bool ingredient)
    {
        var live = api.GetCookingRecipes();
        if (ingredient && (CookingMatch == null || OkusHandbookSystem.HasForeignPatches(CookingMatch))) return live;
        return PreparedRecipes(api, target, ingredient)?.Cooking.Select(live, ingredient) ?? live;
    }

    private static List<BarrelRecipe> BarrelRecipes(ICoreAPI api, ItemStack target, bool ingredient)
    {
        var live = api.GetBarrelRecipes();
        if (!ingredient && OkusHandbookSystem.HasForeignPatches(BarrelSection)) return live;
        return PreparedRecipes(api, target, ingredient)?.Barrel.Select(live, ingredient) ?? live;
    }

    private static int CountClayVoxels(bool[,,] voxels, IEnumerable<bool> original, System.Func<bool, bool> predicate) =>
        Owner?.prepared?.ClayVoxelCounts is { } counts && counts.TryGetValue(voxels, out int count) && SupportsCreatedBy(out _)
            ? count : original.Count(predicate);

    private static IngredientLookup IngredientCandidates(IWorldAccessor world, ItemStack target)
    {
        var owner = Owner;
        if (owner?.Ready() is not { } job || !ReferenceEquals(world, job.World)
            || OkusHandbookSystem.HasForeignPatches(IngredientSection)) return world.FastSearchRecipesByIngredient;
        long key = Key(target);
        owner.queries++;
        if (!owner.ingredientCandidates.TryGetValue(key, out var result))
        {
            try
            {
                result = new IngredientLookup(job.Ingredients.Comparer);
                var positions = owner.PreparedFor(job, key)?.Ingredients ?? Positions(job.Index!.Ingredient, key);
                foreach (int i in positions)
                {
                    var (ingredient, recipes) = job.Ingredients.GetAt(i);
                    result.Add(ingredient, recipes);
                }
            }
            catch (Exception ex)
            {
                owner.Disable(ex);
                return world.FastSearchRecipesByIngredient;
            }
            if (owner.CacheQueries && result.Count <= MaxCachedCandidates && owner.ingredientCandidates.Count < MaxCachedQueries)
                owner.ingredientCandidates[key] = result;
        }
        else owner.hits++;
        owner.skipped += job.Ingredients.Count - result.Count;
        return result;
    }

    private static IEnumerable<CodeInstruction> OverviewScan(IEnumerable<CodeInstruction> instructions) =>
        Rewrite(instructions, OpCodes.Ldarg_3, OpCodes.Ldarg_1, nameof(OverviewCandidates), grid: false);

    private static IEnumerable<CodeInstruction> CreatedScans(IEnumerable<CodeInstruction> instructions, ILGenerator generator) =>
        ReplaceRecipeGetters(Rewrite(instructions, OpCodes.Ldarg_2, OpCodes.Ldarg_S, nameof(ProcessingCandidates),
            grid: true, generator), 4, ingredient: false);

    private static IEnumerable<CodeInstruction> IngredientScan(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        ReplaceGetter(code, IngredientLookupGetter, nameof(IngredientCandidates));
        return ReplaceRecipeGetters(code, 4, ingredient: true);
    }

    private static IEnumerable<CodeInstruction> BarrelScan(IEnumerable<CodeInstruction> instructions) =>
        ReplaceRecipeGetters(instructions, 2, ingredient: false);

    private static IEnumerable<CodeInstruction> ReplaceRecipeGetters(IEnumerable<CodeInstruction> instructions, byte targetArg, bool ingredient)
    {
        foreach (var instruction in instructions)
        {
            string? wrapper = instruction.operand is MethodInfo method && method.DeclaringType == typeof(ApiAdditions)
                ? method.Name switch
                {
                    nameof(ApiAdditions.GetKnappingRecipes) => nameof(KnappingRecipes),
                    nameof(ApiAdditions.GetClayformingRecipes) => nameof(ClayRecipes),
                    nameof(ApiAdditions.GetSmithingRecipes) => nameof(SmithingRecipes),
                    nameof(ApiAdditions.GetCookingRecipes) => nameof(CookingRecipes),
                    nameof(ApiAdditions.GetBarrelRecipes) => nameof(BarrelRecipes),
                    _ => null
                } : null;
            if (wrapper == null)
            {
                yield return instruction;
                continue;
            }

            var target = new CodeInstruction(OpCodes.Ldarg_S, targetArg);
            target.labels.AddRange(instruction.labels);
            target.blocks.AddRange(instruction.blocks);
            yield return target;
            yield return new CodeInstruction(ingredient ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            yield return new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(OkusDetail), wrapper));
        }
    }

    private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, OpCode arrayArg,
        OpCode targetArg, string selector, bool grid, ILGenerator? generator = null)
    {
        var code = instructions.ToList();
        var arrays = Enumerable.Range(0, Math.Max(0, code.Count - 3)).Where(i =>
            code[i].opcode == arrayArg && code[i + 1].IsStloc() && code[i + 2].opcode == OpCodes.Ldc_I4_0
            && code[i + 3].IsStloc()).ToArray();
        if (arrays.Length != 1)
        {
            OkusHandbookSystem.Current?.Debug($"using the original scan because the handbook IL changed for {selector}");
            return code;
        }

        int array = arrays[0];
        if (grid)
        {
            if (InsertGridMatch(code, generator!) is int insertedBefore && insertedBefore <= array) array += 3;
            int getter = ReplaceGetter(code, Grid, nameof(GridCandidates));
            if (getter < 0) return code;
            if (getter < array) array++;
            if (InsertClayCount(code) is int voxelStart && voxelStart <= array) array++;
        }
        code.InsertRange(array + 1, [
            grid ? new CodeInstruction(targetArg, (byte)4) : new CodeInstruction(targetArg),
            new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(OkusDetail), selector))
        ]);
        return code;
    }

    private static int? InsertGridMatch(List<CodeInstruction> code, ILGenerator generator)
    {
        var show = AccessTools.PropertyGetter(typeof(RecipeBase), nameof(RecipeBase.ShowInCreatedBy));
        var add = AccessTools.DeclaredMethod(typeof(List<GridRecipe>), nameof(List<GridRecipe>.Add), [typeof(GridRecipe)]);
        if (show == null || add == null) return null;
        int getter = code.FindIndex(instruction => instruction.Calls(Grid));
        int check = getter < 0 ? -1 : code.FindIndex(getter + 1, instruction => instruction.Calls(show));
        if (check < 1 || !code[check - 1].IsLdloc()) return null;
        var branch = code[check + 1];
        if ((branch.opcode != OpCodes.Brfalse && branch.opcode != OpCodes.Brfalse_S) ||
            branch.operand is not Label next) return null;

        int append = code.FindIndex(check + 2, instruction => instruction.Calls(add));
        if (append < check + 4 || !code[append - 2].IsLdloc() || !code[append - 1].IsLdloc() ||
            code[append + 1].operand is not Label loop ||
            !code.Any(instruction => instruction.labels.Contains(next) && instruction.labels.Contains(loop))) return null;
        var match = generator.DefineLabel();
        code[append - 2].labels.Add(match);
        var local = new CodeInstruction(code[check - 1].opcode, code[check - 1].operand);
        code.InsertRange(check + 2, [
            local,
            new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(OkusDetail), nameof(IsWorkerGridMatch))),
            new CodeInstruction(OpCodes.Brtrue, match)
        ]);
        return check + 2;
    }

    private static int? InsertClayCount(List<CodeInstruction> code)
    {
        var voxels = AccessTools.Field(typeof(LayeredVoxelRecipe), nameof(LayeredVoxelRecipe.Voxels));
        var cast = AccessTools.Method(typeof(Enumerable), nameof(Enumerable.Cast), [typeof(System.Collections.IEnumerable)], [typeof(bool)]);
        if (voxels == null || cast == null) return null;
        int field = code.FindIndex(instruction => instruction.LoadsField(voxels));
        if (field < 0 || code[field + 1].labels.Count != 0 || code[field + 1].blocks.Count != 0 ||
            !code[field + 1].Calls(cast)) return null;

        int count = code.FindIndex(field + 2, instruction => instruction.operand is MethodInfo method &&
            method.DeclaringType == typeof(Enumerable) && method.Name == nameof(Enumerable.Count) &&
            method.IsGenericMethod && method.GetGenericArguments()[0] == typeof(bool) && method.GetParameters().Length == 2);
        if (count < 0 || count - field > 15) return null;

        code.Insert(field + 1, new CodeInstruction(OpCodes.Dup));
        code[count + 1].operand = AccessTools.DeclaredMethod(typeof(OkusDetail), nameof(CountClayVoxels));
        return field + 1;
    }

    private static int ReplaceGetter(List<CodeInstruction> code, MethodInfo getter, string selector)
    {
        var matches = Enumerable.Range(0, code.Count).Where(i => code[i].Calls(getter)).ToArray();
        if (matches.Length != 1)
        {
            OkusHandbookSystem.Current?.Debug($"using the original recipe lookup because the handbook IL changed for {selector}");
            return -1;
        }
        int position = matches[0];
        var load = new CodeInstruction(OpCodes.Ldarg_S, (byte)4);
        load.labels.AddRange(code[position].labels);
        load.blocks.AddRange(code[position].blocks);
        code[position] = new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(OkusDetail), selector));
        code.Insert(position, load);
        return position;
    }

    public string Stats() => $"Detail index: {IndexStatus()}, " +
        $"{queries:N0} queries, {hits:N0} candidate cache hits, {skipped:N0} candidates skipped; " +
        $"{captureMs:F1} ms captured ({maxCaptureMs:F2} ms peak batch), {build?.BuildMs ?? 0:F1} ms index build, " +
        $"{workerGridMatches:N0} grid matches resolved by worker" +
        (build?.KeyedEquality == true ? ", keyed equality patches" : "") + "\n" + Meals.Stats();

    private string IndexStatus() => unavailable ?? (failed || build?.CalculationFailed == true ? "unavailable after error" :
        build?.Index != null ? "ready" : "warming up");

    internal string Status() => IndexStatus() switch
    {
        "ready" => "on (ready)",
        "warming up" => "on (warming up)",
        var reason => "off - " + reason
    };
}
