using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace OkusHandbook;

internal sealed class OkusRecipeLookup(ICoreAPI api)
{
    private const long Any = long.MinValue;
    internal sealed record Facts(long? Output, bool DynamicOutput, long[]? Inputs);
    private sealed record SourceFacts<T>(T Recipe, Facts Facts);

    internal sealed class Matches<T>(List<T> source, int version, List<T> created, List<T> ingredient)
    {
        public List<T> Select(List<T> live, bool asIngredient) =>
            ReferenceEquals(live, source) && Source<T>.Stamp(live) == version
                ? (asIngredient ? ingredient : created) : live;
    }

    private abstract class Source
    {
        public abstract int Count { get; }
        public abstract void Capture(int index);
        public abstract void Index();
    }

    private sealed class Source<T>(List<T> recipes, System.Func<T, Facts> capture) : Source
    {
        private static readonly AccessTools.FieldRef<List<T>, int>? Version = AccessTools.FieldRefAccess<List<T>, int>("_version");
        private readonly int version = Stamp(recipes);
        private readonly SourceFacts<T>?[] facts = new SourceFacts<T>[recipes.Count];
        private readonly Dictionary<long, List<int>> outputs = [];
        private readonly Dictionary<long, List<int>> inputs = [];
        private List<T> all = [];

        public static int Stamp(List<T> list) => Version?.Invoke(list) ?? list.Count;
        public override int Count => facts.Length;

        public override void Capture(int index)
        {
            if (Stamp(recipes) != version) return;
            var recipe = recipes[index];
            var row = recipe?.GetType() == typeof(T) ? capture(recipe) : new Facts(null, true, null);
            facts[index] = new SourceFacts<T>(recipe, row);
        }

        public override void Index()
        {
            for (int i = 0; i < facts.Length; i++)
            {
                if (facts[i] is not { } row) continue;
                all.Add(row.Recipe);
                if (row.Facts.DynamicOutput) Add(outputs, Any, i);
                else if (row.Facts.Output is { } output) Add(outputs, output, i);
                if (row.Facts.Inputs is not { } keys) Add(inputs, Any, i);
                else foreach (long input in keys) Add(inputs, input, i);
            }

            static void Add(Dictionary<long, List<int>> index, long key, int position)
            {
                if (!index.TryGetValue(key, out var positions)) index[key] = positions = [];
                positions.Add(position);
            }
        }

        public Matches<T> Resolve(long item, long itemClass, bool includeAllInputs = false)
        {
            return new Matches<T>(recipes, version, Find(outputs, item, Any),
                includeAllInputs ? all : Find(inputs, item, itemClass, Any));
        }

        private List<T> Find(Dictionary<long, List<int>> index, params long[] keys)
        {
            List<int> positions = [];
            foreach (long key in keys)
                if (index.TryGetValue(key, out var matches)) positions.AddRange(matches);
            if (positions.Count == 0) return [];
            positions.Sort();
            var result = new List<T>(positions.Count);
            int previous = -1;
            foreach (int position in positions)
            {
                if (position == previous) continue;
                result.Add(facts[position]!.Recipe);
                previous = position;
            }
            return result;
        }
    }

    internal sealed record Result(Matches<KnappingRecipe> Knapping, Matches<ClayFormingRecipe> Clay,
        Matches<SmithingRecipe> Smithing, Matches<CookingRecipe> Cooking, Matches<BarrelRecipe> Barrel);

    private Source<KnappingRecipe> knapping = null!;
    private Source<ClayFormingRecipe> clay = null!;
    private Source<SmithingRecipe> smithing = null!;
    private Source<CookingRecipe> cooking = null!;
    private Source<BarrelRecipe> barrel = null!;
    private Source[] sources = [];

    public int Count => sources.Sum(source => source.Count);

    public void Initialize(System.Func<ItemStack?, bool, (long? Key, bool Dynamic)> outputFacts,
        System.Func<IEnumerable<CraftingRecipeIngredient>, long[]?> ingredientFacts, bool allowCookingInputs)
    {
        knapping = new(api.GetKnappingRecipes(), Voxel);
        clay = new(api.GetClayformingRecipes(), Voxel);
        smithing = new(api.GetSmithingRecipes(), Voxel);
        barrel = new(api.GetBarrelRecipes(), recipe =>
            Make(recipe.RecipeOutput?.ResolvedItemStack, false, recipe.Ingredients is { } ingredients ? ingredientFacts(ingredients) : null));
        cooking = new(api.GetCookingRecipes(), recipe =>
            Make(recipe.CooksInto?.ResolvedItemStack, true, allowCookingInputs ? CookingInputs(recipe) : null));
        sources = [knapping, clay, smithing, barrel, cooking];

        Facts Voxel(LayeredVoxelRecipe recipe)
        {
            var output = recipe.Output?.ResolvedItemStack;
            var facts = Make(output, false, recipe.Ingredient == null ? null : ingredientFacts([recipe.Ingredient]));
            return output == null ? facts with { DynamicOutput = true } : facts;
        }

        Facts Make(ItemStack? output, bool satisfies, long[]? inputs)
        {
            var (key, dynamicOutput) = outputFacts(output, satisfies);
            return new Facts(key, dynamicOutput, inputs);
        }

        long[]? CookingInputs(CookingRecipe recipe)
        {
            HashSet<long> keys = [];
            if (recipe.Ingredients == null) return null;
            foreach (var ingredient in recipe.Ingredients)
            {
                if (ingredient?.ValidStacks == null) return null;
                foreach (var candidate in ingredient.ValidStacks)
                {
                    if (candidate?.Code?.Path is not { } path || path.Contains('*') || candidate.ResolvedItemstack is not { } raw)
                        return null;
                    if (outputFacts(raw, false).Key is { } rawKey) keys.Add(rawKey);
                    if (outputFacts(candidate.CookedStack?.ResolvedItemstack, false).Key is { } cookedKey) keys.Add(cookedKey);
                }
            }
            return keys.ToArray();
        }
    }

    public void Capture(int position)
    {
        foreach (var source in sources)
        {
            if (position < source.Count)
            {
                source.Capture(position);
                return;
            }
            position -= source.Count;
        }
    }

    public void Index()
    {
        foreach (var source in sources) source.Index();
    }

    public Result Resolve(long key, long itemClass, bool defaultEquality) =>
        new(knapping.Resolve(key, itemClass), clay.Resolve(key, itemClass), smithing.Resolve(key, itemClass),
            cooking.Resolve(key, itemClass, includeAllInputs: !defaultEquality), barrel.Resolve(key, itemClass));
}
