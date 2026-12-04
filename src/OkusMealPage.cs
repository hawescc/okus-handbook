using System.Collections.Concurrent;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace OkusHandbook;

// Cap the ingredient icon list on meal recipe pages. The nutrition facts are
// computed before addIngredientLists from the full stacks, so only display is
// shortened here. The hidden count is clickable and raises this page's cap.
internal sealed class OkusMealPage(OkusHandbookSystem mod)
{
    private static readonly Type[] Args = [typeof(List<RichTextComponentBase>), typeof(ICoreClientAPI),
        typeof(CookingRecipeIngredient), typeof(string), typeof(List<ItemStack>), typeof(ActionConsumable<string>)];
    private static readonly ConcurrentDictionary<string, int> expanded = new(StringComparer.Ordinal);
    private readonly record struct State(int Original, int Limit, string Key, GuiHandbookMealRecipePage Page);

    public void Install()
    {
        if (mod.Config.MealIngredientDisplayLimit <= 0) return;
        mod.Patch(typeof(GuiHandbookMealRecipePage), "addIngredientHeading", Args, typeof(OkusMealPage),
            prefix: nameof(Cap), postfix: nameof(Note));
    }

    internal static void ResetExpansion() => expanded.Clear();

    private static void Cap(GuiHandbookMealRecipePage __instance, CookingRecipeIngredient ingredient,
        List<ItemStack> ingredientStacks, out State __state)
    {
        int original = ingredientStacks.Count;
        string key = Key(__instance.PageCode, ingredient.Code);
        int baseLimit = OkusHandbookSystem.Current?.Config.MealIngredientDisplayLimit ?? 0;
        int extra = baseLimit > 0 && expanded.TryGetValue(key, out int count) ? count : 0;
        int limit = baseLimit <= 0 ? 0 : (int)Math.Min(int.MaxValue, (long)baseLimit * (extra + 1L));
        __state = new State(original, limit, key, __instance);
        if (limit > 0 && original > limit) ingredientStacks.RemoveRange(limit, original - limit);
    }

    private static void Note(List<RichTextComponentBase> components, ICoreClientAPI capi, State __state)
    {
        if (__state.Limit <= 0 || __state.Original <= __state.Limit) return;
        int hidden = __state.Original - __state.Limit;
        components.Add(new LinkTextComponent(capi, $"+{hidden} more variants\n", CairoFont.WhiteSmallText(),
            _ => Expand(__state.Key, __state.Page)));
    }

    private static string Key(string? pageCode, string? ingredientCode) =>
        (pageCode ?? "") + "\u001f" + (ingredientCode ?? "");

    private static void Expand(string key, GuiHandbookMealRecipePage page)
    {
        expanded.AddOrUpdate(key, 1, (_, count) => count + 1);
        var dialog = OkusHandbookSystem.Current?.Api?.OpenedGuis
            .OfType<GuiDialogHandbook>()
            .FirstOrDefault(opened => opened.IsOpened());
        if (dialog == null) return;
        OkusHandbookSystem.Current?.DetailLoading?.BeginLoadingScroll(dialog, page);
        dialog.ReloadPage();
    }
}
