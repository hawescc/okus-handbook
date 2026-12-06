using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace OkusHandbook;

// The handbook asks every displayed cooking recipe for a random meal. Without a
// prepared valid-stack table that means scanning every handbook stack for every
// ingredient, which is the main-thread spike when a food item is opened.
internal sealed class OkusMeals(OkusHandbookSystem mod)
{
    private readonly OkusHandbookSystem mod = mod;

    internal sealed class Store(OkusHandbookSystem mod, ItemStack[] stacks)
    {
        private const int MaxRecipes = 1024;
        private readonly OkusHandbookSystem mod = mod;
        private readonly ConcurrentDictionary<CookingRecipe, Lazy<Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>?>> maps =
            new(ReferenceEqualityComparer.Instance);
        private long hits, misses, built, failed, buildTicks;
        private readonly ConcurrentDictionary<string, Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>> published =
            new(StringComparer.Ordinal);
        private Dictionary<string, List<ItemStack>>? index;
        private readonly object indexLock = new();
        private int disabled;

        public ItemStack[] Stacks { get; } = stacks;
        public int Count => maps.Count;
        public long Hits => Interlocked.Read(ref hits);
        public long Misses => Interlocked.Read(ref misses);
        public long Built => Interlocked.Read(ref built);
        public long Failed => Interlocked.Read(ref failed);
        public double BuildMs => Interlocked.Read(ref buildTicks) / (double)Stopwatch.Frequency * 1000;
        public void Hit() => Interlocked.Increment(ref hits);
        public void Miss() => Interlocked.Increment(ref misses);

        // Called on the client thread; must never block.
        public Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>? TryGet(CookingRecipe recipe)
        {
            if (!OkusDetail.MealCacheAllowed) return null;
            if (maps.TryGetValue(recipe, out var lazy) && lazy.IsValueCreated) return lazy.Value;
            return Game(recipe);
        }

        // Called on a worker; builds and publishes the table for both this store
        // and the game's own ObjectCache key.
        public void Prepare(IEnumerable<CookingRecipe> recipes)
        {
            if (!OkusDetail.MealCacheAllowed)
            {
                Disable();
                return;
            }
            var unique = new HashSet<CookingRecipe>(ReferenceEqualityComparer.Instance);
            foreach (var recipe in recipes) if (recipe != null) unique.Add(recipe);
            foreach (var recipe in unique) Get(recipe);
        }

        public void Disable()
        {
            Volatile.Write(ref disabled, 1);
            foreach (var pair in published)
                if (mod.Api != null && ObjectCacheUtil.TryGet<Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>>(mod.Api, pair.Key) is { } current &&
                    ReferenceEquals(current, pair.Value))
                    ObjectCacheUtil.Delete(mod.Api, pair.Key);
            published.Clear();
            maps.Clear();
        }

        public Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>? Get(CookingRecipe recipe)
        {
            if (Game(recipe) is { } cached) return cached;
            if (maps.Count >= MaxRecipes && !maps.ContainsKey(recipe)) return null;
            var lazy = maps.GetOrAdd(recipe, r => new Lazy<Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>?>(
                () => Build(r), LazyThreadSafetyMode.ExecutionAndPublication));
            return lazy.Value;
        }

        private Dictionary<string, List<ItemStack>> ByCode()
        {
            if (index != null) return index;
            lock (indexLock)
            {
                if (index != null) return index;
                var map = new Dictionary<string, List<ItemStack>>(StringComparer.Ordinal);
                foreach (var stack in Stacks)
                {
                    if (stack?.Collectible?.Code?.ToString() is not { } code) continue;
                    if (!map.TryGetValue(code, out var list)) map[code] = list = [];
                    list.Add(stack);
                }
                return index = map;
            }
        }

        private Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>? Game(CookingRecipe recipe) =>
            recipe.Code == null ? null :
                ObjectCacheUtil.TryGet<Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>>(mod.Api, "valstacksbying-" + recipe.Code);

        private Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>? Build(CookingRecipe recipe)
        {
            if (!OkusDetail.MealCacheAllowed) return null;
            long start = Stopwatch.GetTimestamp();
            try
            {
                var ingredients = recipe.Ingredients;
                if (ingredients == null || recipe.Code == null) return null;
                var rows = new (CookingRecipeIngredient Key, HashSet<ItemStack?> Set)?[ingredients.Length];
                Parallel.For(0, ingredients.Length, new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1)
                }, index =>
                {
                    var ingredient = ingredients[index];
                    if (ingredient?.ValidStacks == null) return;
                    Resolve(ingredient);
                    var valid = new HashSet<ItemStack?>();
                    var byCode = ByCode();
                    var candidates = new HashSet<ItemStack>(ReferenceEqualityComparer.Instance);
                    foreach (var entry in ingredient.ValidStacks)
                    {
                        if (entry?.Code == null)
                        {
                            candidates.UnionWith(Stacks);
                            break;
                        }
                        string pattern = entry.Code.ToString();
                        if (pattern.IndexOf('*') >= 0)
                        {
                            foreach (var pair in byCode)
                                if (WildcardUtil.Match(pattern, pair.Key)) candidates.UnionWith(pair.Value);
                        }
                        else if (byCode.TryGetValue(pattern, out var exact)) candidates.UnionWith(exact);

                        var cooked = entry.CookedStack?.ResolvedItemstack?.Collectible?.Code?.ToString();
                        if (cooked == null) continue;
                        if (cooked.IndexOf('*') >= 0)
                        {
                            foreach (var pair in byCode)
                                if (WildcardUtil.Match(cooked, pair.Key)) candidates.UnionWith(pair.Value);
                        }
                        else if (byCode.TryGetValue(cooked, out var cookedStacks)) candidates.UnionWith(cookedStacks);
                    }
                    foreach (var stack in candidates)
                    {
                        if (ingredient.GetMatchingStack(stack) is not { } matching) continue;
                        var clone = stack.Clone();
                        clone.StackSize = ((JsonItemStack)matching).StackSize;
                        var containable = BlockLiquidContainerBase.GetContainableProps(clone);
                        if (containable != null)
                            clone.StackSize *= (int)(containable.ItemsPerLitre * ingredient.PortionSizeLitres);
                        valid.Add(clone);
                    }
                    if (ingredient.MinQuantity <= 0) valid.Add(null);
                    rows[index] = (ingredient.Clone(), valid);
                });
                var map = new Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>(ingredients.Length);
                foreach (var row in rows)
                {
                    if (row is not { } value) return null;
                    map.Add(value.Key, value.Set);
                }
                // the vanilla page loader uses the same key; publishing here lets
                // its background prewarm skip an identical scan. Never publish when
                // another mod owns GenerateRandomMeal, including a late patch.
                if (!OkusDetail.MealCacheAllowed || Volatile.Read(ref disabled) != 0) return map;
                string key = "valstacksbying-" + recipe.Code;
                var result = mod.Detail?.Meals.Current == this
                    ? ObjectCacheUtil.GetOrCreate(mod.Api, key, () => map)
                    : map;
                if (ReferenceEquals(result, map))
                {
                    published[key] = map;
                    if (Volatile.Read(ref disabled) != 0) Disable();
                }
                return result;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref failed);
                mod.Debug($"meal table for {recipe.Code} skipped: {ex.Message}");
                return null;
            }
            finally
            {
                Interlocked.Increment(ref built);
                Interlocked.Add(ref buildTicks, Stopwatch.GetTimestamp() - start);
            }
        }

        private void Resolve(CookingRecipeIngredient ingredient)
        {
            if (ingredient.world != null) return;
            try { ResolveIngredient?.Invoke(ingredient, [mod.Api.World, "okushandbook"]); }
            catch (Exception ex) { mod.Debug($"meal ingredient resolve skipped: {ex.Message}"); }
        }
    }

    private static readonly MethodInfo? ResolveIngredient = AccessTools.DeclaredMethod(
        typeof(CookingRecipeIngredient), "Resolve", [typeof(IWorldAccessor), typeof(string)]);

    private Store? store;
    public Store? Current => Volatile.Read(ref store);

    public Store Start(ItemStack[] stacks)
    {
        var value = new Store(mod, stacks);
        Volatile.Write(ref store, value);
        if (mod.Api != null && mod.Config.MealRecipeCache && OkusDetail.MealCacheAllowed)
            _ = OkusWork.Run(OkusLane.Background, () =>
            {
                try { value.Prepare(mod.Api.GetCookingRecipes()); }
                catch (Exception ex) { mod.Debug($"meal prewarm skipped: {ex.Message}"); }
            });
        return value;
    }

    public void Reset()
    {
        Current?.Disable();
        Volatile.Write(ref store, null);
    }
    public void Disable() => Current?.Disable();

    public string Stats() => Current is { } current
        ? $"meal tables {current.Count:N0} prepared, {current.Hits:N0} hits, {current.Misses:N0} misses, " +
          $"{current.Built:N0} builds ({current.BuildMs:F1} ms)"
        : "meal tables off";
}
