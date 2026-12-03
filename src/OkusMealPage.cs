using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace OkusHandbook;

// Cap the ingredient icon list on meal recipe pages. The nutrition facts are
// computed before addIngredientLists from the full stacks, so only display is
// shortened here.
internal sealed class OkusMealPage(OkusHandbookSystem mod)
{
    private static readonly Type[] Args = [typeof(List<RichTextComponentBase>), typeof(ICoreClientAPI),
        typeof(CookingRecipeIngredient), typeof(string), typeof(List<ItemStack>), typeof(ActionConsumable<string>)];

    public void Install()
    {
        if (mod.Config.MealIngredientDisplayLimit <= 0) return;
        mod.Patch(typeof(GuiHandbookMealRecipePage), "addIngredientHeading", Args, typeof(OkusMealPage),
            prefix: nameof(Cap), postfix: nameof(Note));
    }

    private static void Cap(List<ItemStack> ingredientStacks, out int __state)
    {
        __state = ingredientStacks.Count;
        int limit = OkusHandbookSystem.Current?.Config.MealIngredientDisplayLimit ?? 0;
        if (limit > 0 && __state > limit) ingredientStacks.RemoveRange(limit, __state - limit);
    }

    private static void Note(List<RichTextComponentBase> components, ICoreClientAPI capi, int __state)
    {
        int limit = OkusHandbookSystem.Current?.Config.MealIngredientDisplayLimit ?? 0;
        if (limit <= 0 || __state <= limit) return;
        components.Add(new RichTextComponent(capi, $"+{__state - limit} more variants\n", CairoFont.WhiteSmallText()));
    }
}
