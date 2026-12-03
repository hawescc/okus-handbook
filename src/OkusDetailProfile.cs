using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace OkusHandbook;

internal sealed class OkusDetailProfile(OkusHandbookSystem mod)
{
    private readonly Dictionary<MethodBase, Timing> timings = [];
    private Sample? active;

    internal sealed class Sample(Timing timing, Sample? parent)
    {
        public readonly Timing Timing = timing;
        public readonly Sample? Parent = parent;
        public readonly long Start = Stopwatch.GetTimestamp();
        public long Children;
    }

    internal sealed class Timing
    {
        public long Count, Total, Self, Peak;
    }

    public void Install()
    {
        Add(typeof(ModSystemSurvivalHandbook), "OnSurvivalHandbookHotkey", [typeof(KeyCombination)]);
        Add(typeof(GuiDialogHandbook), "OpenDetailPageFor", [typeof(string)]);
        Add(typeof(GuiDialogHandbook), nameof(GuiDialogHandbook.OnGuiOpened), []);
        Add(typeof(GuiDialogHandbook), nameof(GuiDialogHandbook.initOverviewGui), []);
        Add(typeof(GuiDialogHandbook), "initDetailGui", []);
        Add(typeof(GuiHandbookItemStackPage), "ComposePage",
            [typeof(GuiComposer), typeof(ElementBounds), typeof(ItemStack[]), typeof(ActionConsumable<string>)]);
        Add(typeof(CollectibleBehaviorHandbookTextAndExtraInfo), "GetHandbookInfo", OkusDetail.InfoArgs);
        Add(typeof(CollectibleBehaviorHandbookTextAndExtraInfo), "addCreatedByInfo", OkusDetail.CreatedArgs);
        Add(typeof(CollectibleBehaviorHandbookTextAndExtraInfo), "addIngredientForInfo", OkusDetail.IngredientArgs);
        Add(typeof(CollectibleBehaviorHandbookTextAndExtraInfo), "addStorableInfo", OkusDetail.StorageArgs);
        Add(typeof(CollectibleBehaviorHandbookTextAndExtraInfo), "addStoredInInfo", OkusDetail.StorageArgs);
        Add(typeof(SlideshowGridRecipeTextComponent), "MatchIngredients",
            [typeof(IWorldAccessor), typeof(IRecipeIngredient), typeof(ItemStack[])]);
        Add(typeof(RecipeBase), nameof(RecipeBase.GenerateOutputStack), [typeof(ItemSlot[]), typeof(ItemSlot)]);
        Add(typeof(CraftingRecipeIngredient), nameof(CraftingRecipeIngredient.SatisfiesAsIngredient),
            [typeof(ItemStack), typeof(bool)]);
        Add(typeof(CairoFont), nameof(CairoFont.GetTextExtents), [typeof(string)]);
        Add(typeof(GuiElementRichtext), nameof(GuiElementRichtext.CalcHeightAndPositions), []);
        Add(typeof(GuiElementRichtext), nameof(GuiElementRichtext.genTexture), []);
        Add(typeof(GuiElementRichtext), nameof(GuiElementRichtext.Compose), [typeof(bool)]);
        Add(typeof(GuiComposer), nameof(GuiComposer.Compose), [typeof(bool)]);
    }

    private void Add(Type type, string name, Type[] args)
    {
        if (AccessTools.DeclaredMethod(type, name, args) is { } method &&
            mod.Patch(type, name, args, typeof(OkusDetailProfile), nameof(Begin), finalizer: nameof(End), priority: Priority.First))
            timings.Add(method, new Timing());
    }

    private static void Begin(MethodBase __originalMethod, out Sample? __state)
    {
        __state = null;
        var mod = OkusHandbookSystem.Current;
        if (mod?.OnMainThread == true && mod.DetailProfile is { } profile &&
            profile.timings.TryGetValue(__originalMethod, out var timing))
            profile.active = __state = new Sample(timing, profile.active);
    }

    private static void End(Sample? __state)
    {
        if (__state == null || OkusHandbookSystem.Current?.DetailProfile is not { } profile) return;
        long elapsed = Stopwatch.GetTimestamp() - __state.Start;
        profile.active = __state.Parent;
        if (__state.Parent != null) __state.Parent.Children += elapsed;
        var timing = __state.Timing;
        timing.Count++;
        timing.Total += elapsed;
        timing.Self += elapsed - __state.Children;
        timing.Peak = Math.Max(timing.Peak, elapsed);
    }

    public void Reset()
    {
        foreach (var timing in timings.Values) timing.Count = timing.Total = timing.Self = timing.Peak = 0;
    }

    public string Stats() => string.Join("\n", timings.Select(entry =>
    {
        var (method, t) = entry;
        if (t.Count == 0) return $"{method.Name}: 0 calls";
        const double ms = 1000;
        double scale = ms / Stopwatch.Frequency;
        return $"{method.Name}: {t.Count} calls, {t.Total * scale / t.Count:F2} ms avg, " +
            $"{t.Self * scale / t.Count:F2} ms avg outside timed children, {t.Peak * scale:F2} ms max";
    }));
}
