using Vintagestory.API.Common;

namespace OkusHandbook;

internal static class OkusGridMatch
{
    internal sealed record StackFacts(long Key, int? AttributeCount, bool Vanilla, string? Group);
    internal sealed record Returned(StackFacts Output, StackFacts? Input);
    internal sealed record RecipeFacts(GridRecipe Recipe, StackFacts? Output, Returned[]? Returns);
    internal sealed record Result(int[] Candidates, HashSet<GridRecipe> Confirmed);

    internal static Result Resolve(RecipeFacts?[] recipes, IEnumerable<int> positions, StackFacts target)
    {
        List<int> remaining = [];
        HashSet<GridRecipe> confirmed = new(ReferenceEqualityComparer.Instance);
        foreach (int position in positions)
        {
            var recipe = recipes[position];
            bool? matches = recipe == null ? null : Matches(recipe, target);
            if (matches == false) continue;
            remaining.Add(position);
            if (matches == true) confirmed.Add(recipe!.Recipe);
        }
        return new Result(remaining.ToArray(), confirmed);
    }

    private static bool? Matches(RecipeFacts recipe, StackFacts target)
    {
        var output = Satisfies(recipe.Output, target);
        if (output != false) return output;
        if (recipe.Returns == null) return null;
        foreach (var returned in recipe.Returns)
        {
            var match = Satisfies(returned.Output, target);
            if (match == null) return null;
            if (match != true || returned.Input == null) continue;
            var input = Satisfies(returned.Input, target);
            if (input != true) return input == false ? true : null;
        }
        return false;
    }

    private static bool? Satisfies(StackFacts? output, StackFacts target)
    {
        if (output == null) return false;
        if (!output.Vanilla) return null;
        if (output.Key == target.Key)
        {
            if (output.AttributeCount == null || target.AttributeCount == null) return null;
            if (output.AttributeCount == 0) return true;
            if (output.AttributeCount <= target.AttributeCount) return null;
        }
        return output.Group != null && output.Group == target.Group;
    }
}
