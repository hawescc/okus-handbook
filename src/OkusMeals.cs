using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace OkusHandbook;

internal sealed class OkusMeals(OkusHandbookSystem mod)
{
    internal sealed class Store(OkusHandbookSystem mod, ItemStack[] stacks)
    {
        private const int MaxRecipes = 1024;
        private readonly ConcurrentDictionary<CookingRecipe, Lazy<Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>?>> maps =
            new(ReferenceEqualityComparer.Instance);
        private long built, buildTicks;
        private readonly ConcurrentDictionary<string, Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>> published =
            new(StringComparer.Ordinal);
        private Dictionary<string, List<ItemStack>>? index;
        private readonly object indexLock = new();
        private int disabled;
        private List<CookingRecipe>? resolveRecipes;
        private int resolvePosition;
        private volatile bool resolved;
        private int expected;
        private volatile bool prepared;
        private OkusMealSnapshot? snapshot;
        private volatile bool snapshotFailed;

        public bool Ready => resolved && prepared && Volatile.Read(ref disabled) == 0;

        public ItemStack[] Stacks { get; } = stacks;
        public int Count => maps.Count;
        public long Built => Interlocked.Read(ref built);
        public double BuildMs => Interlocked.Read(ref buildTicks) / (double)Stopwatch.Frequency * 1000;

        public Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>? TryGet(CookingRecipe recipe)
        {
            if (!OkusDetail.MealCacheAllowed) return null;
            if (maps.TryGetValue(recipe, out var lazy) && lazy.IsValueCreated) return lazy.Value;
            return Game(recipe);
        }

        public void Prepare(IEnumerable<CookingRecipe> recipes, CancellationToken token = default)
        {
            if (!OkusDetail.MealCacheAllowed)
            {
                Disable();
                return;
            }
            if (!resolved || Volatile.Read(ref disabled) != 0 || !ReferenceEquals(mod.Detail?.Meals.Current, this)) return;
            var unique = new HashSet<CookingRecipe>(ReferenceEqualityComparer.Instance);
            foreach (var recipe in recipes) if (recipe != null) unique.Add(recipe);
            foreach (var recipe in unique)
            {
                token.ThrowIfCancellationRequested();
                Get(recipe);
            }
        }

        public void PrepareAll(IEnumerable<CookingRecipe> recipes, CancellationToken token = default)
        {
            var unique = new HashSet<CookingRecipe>(ReferenceEqualityComparer.Instance);
            foreach (var recipe in recipes) if (recipe != null) unique.Add(recipe);
            expected = unique.Count;
            prepared = false;
            snapshot = null;
            snapshotFailed = false;
            Prepare(unique, token);
            prepared = resolved && ReadyCount(unique) == expected && ReferenceEquals(mod.Detail?.Meals.Current, this);
        }

        private int ReadyCount(IEnumerable<CookingRecipe> recipes)
        {
            int count = 0;
            foreach (var recipe in recipes)
            {
                if (Game(recipe) != null) count++;
                else if (maps.TryGetValue(recipe, out var lazy) && lazy.IsValueCreated && lazy.Value != null) count++;
            }
            return count;
        }

        public OkusMealSnapshot? Snapshot()
        {
            if (!Ready || mod.Api == null || snapshotFailed) return null;
            if (snapshot != null) return snapshot;
            try
            {
                var recipes = new HashSet<CookingRecipe>(ReferenceEqualityComparer.Instance);
                foreach (var recipe in mod.Api.GetCookingRecipes()) if (recipe != null) recipes.Add(recipe);
                if (ObjectCacheUtil.TryGet<CookingRecipe[]>(mod.Api, "handbookpierecipes") is { } pies)
                    foreach (var pie in pies) if (pie != null) recipes.Add(pie);
                var tables = new Dictionary<CookingRecipe, Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>>(
                    ReferenceEqualityComparer.Instance);
                foreach (var recipe in recipes)
                {
                    var table = Game(recipe);
                    if (table == null && maps.TryGetValue(recipe, out var lazy) && lazy.IsValueCreated) table = lazy.Value;
                    if (table == null)
                    {
                        snapshotFailed = true;
                        return null;
                    }
                    tables[recipe] = table;
                }
                return snapshot = new OkusMealSnapshot(tables);
            }
            catch (Exception ex)
            {
                snapshotFailed = true;
                mod.Debug($"meal snapshot unavailable: {ex.Message}");
                return null;
            }
        }

        public bool ResolveStep(List<CookingRecipe> recipes, double budgetMs)
        {
            if (!OkusDetail.MealCacheAllowed)
            {
                Disable();
                return true;
            }
            if (Volatile.Read(ref disabled) != 0)
            {
                resolved = true;
                return true;
            }
            if (!ReferenceEquals(resolveRecipes, recipes))
            {
                resolveRecipes = recipes;
                resolvePosition = 0;
                resolved = false;
            }
            if (resolved) return true;

            long start = Stopwatch.GetTimestamp();
            while (resolvePosition < recipes.Count)
            {
                if (recipes[resolvePosition++]?.Ingredients is { } ingredients)
                    foreach (var ingredient in ingredients)
                        if (ingredient != null && ingredient.world == null) Resolve(ingredient);
                if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= budgetMs) return false;
            }
            resolved = true;
            return true;
        }

        public void Disable()
        {
            prepared = false;
            snapshot = null;
            snapshotFailed = false;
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
            if (!OkusDetail.MealCacheAllowed || Volatile.Read(ref disabled) != 0) return null;
            long start = Stopwatch.GetTimestamp();
            try
            {
                var ingredients = recipe.Ingredients;
                if (ingredients == null || recipe.Code == null) return null;
                var rows = new (CookingRecipeIngredient Key, HashSet<ItemStack?> Set)?[ingredients.Length];
                var byCode = ByCode();
                void Row(int index)
                {
                    var ingredient = ingredients[index];
                    if (ingredient?.ValidStacks == null || ingredient.world == null) return;
                    var valid = new HashSet<ItemStack?>();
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
                }
                if (ingredients.Length == 1 || OkusWork.BackgroundBudget == 1)
                    for (int index = 0; index < ingredients.Length; index++) Row(index);
                else
                    Parallel.For(0, ingredients.Length, new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Math.Clamp(OkusWork.BackgroundBudget, 1, 4)
                    }, Row);
                var map = new Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>(ingredients.Length);
                foreach (var row in rows)
                {
                    if (row is not { } value) return null;
                    map.Add(value.Key, value.Set);
                }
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
    private long listener;
    public Store? Current => Volatile.Read(ref store);
    public bool CacheReady => Current is { } store && store.Ready;
    public OkusMealSnapshot? Snapshot() => Current?.Snapshot();

    public Store Start(ItemStack[] stacks)
    {
        StopResolution();
        var value = new Store(mod, stacks);
        Volatile.Write(ref store, value);
        if (mod.Api != null && mod.Config.MealRecipeCache && OkusDetail.MealCacheAllowed)
        {
            try { listener = mod.Api.Event.RegisterGameTickListener(_ => ResolveTick(value), 1); }
            catch (Exception ex) { mod.Debug("meal resolution scheduling skipped: " + ex.Message); }
        }
        return value;
    }

    private void ResolveTick(Store store)
    {
        if (!ReferenceEquals(Current, store) || !mod.OnMainThread)
        {
            StopResolution();
            return;
        }
        var recipes = mod.Api.GetCookingRecipes();
        if (!store.ResolveStep(recipes, 1.0)) return;
        StopResolution();
        if (mod.Config.MealRecipeCache && OkusDetail.MealCacheAllowed)
            _ = OkusWork.Run(OkusLane.Background, ct =>
            {
                try { store.PrepareAll(recipes, ct); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { mod.Debug($"meal prewarm skipped: {ex.Message}"); }
            });
    }

    private void StopResolution()
    {
        long id = listener;
        listener = 0;
        if (id == 0) return;
        if (mod.OnMainThread) UnregisterResolution(id);
        else
        {
            try { mod.Api.Event.EnqueueMainThreadTask(() => UnregisterResolution(id), "okushandbook-meal-resolve"); }
            catch { }
        }
    }

    private void UnregisterResolution(long id)
    {
        try { mod.Api.Event.UnregisterGameTickListener(id); } catch { }
    }

    public void Reset()
    {
        StopResolution();
        Current?.Disable();
        Volatile.Write(ref store, null);
    }
    public void Disable()
    {
        StopResolution();
        Current?.Disable();
    }

    public string Stats() => Current is { } current
        ? $"meal tables {current.Count:N0} prepared, {current.Built:N0} builds ({current.BuildMs:F1} ms)"
        : "meal tables off";
}

internal sealed class OkusMealMissException(string message) : Exception(message);

internal sealed class OkusMealSnapshot
{
    [ThreadStatic] private static OkusMealSnapshot? current;
    [ThreadStatic] private static bool ownedWorker;

    private readonly Dictionary<CookingRecipe, Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>> tables;

    public OkusMealSnapshot(Dictionary<CookingRecipe, Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>> tables) =>
        this.tables = tables;

    public static OkusMealSnapshot? Current => current;
    public static bool OwnedWorker => ownedWorker;

    public Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>? TryGet(CookingRecipe recipe) =>
        tables.TryGetValue(recipe, out var table) ? table : null;

    public static IDisposable EnterWorker()
    {
        bool previous = ownedWorker;
        ownedWorker = true;
        return new WorkerScope(previous);
    }

    private sealed class WorkerScope(bool previous) : IDisposable
    {
        public void Dispose() => ownedWorker = previous;
    }

    public static IDisposable Use(OkusMealSnapshot snapshot)
    {
        var previous = current;
        current = snapshot;
        return new Scope(previous);
    }

    private sealed class Scope(OkusMealSnapshot? previous) : IDisposable
    {
        public void Dispose() => current = previous;
    }
}
