using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.GameContent;

namespace OkusHandbook;

internal sealed class OkusCulling(OkusHandbookSystem mod)
{
    private const double Margin = 96;
    [ThreadStatic] private static Clip? clip;
    private long culled;

    private readonly record struct Clip(double Top, double Bottom);
    private struct ClipState
    {
        public bool Entered;
        public Clip? Previous;
    }

    public void Install()
    {
        var hooks = typeof(OkusCulling);
        Type[] args = [typeof(float), typeof(double), typeof(double), typeof(double)];
        mod.Patch(typeof(GuiElementRichtext), nameof(GuiElementRichtext.RenderInteractiveElements), [typeof(float)],
            hooks, nameof(EnterClip), finalizer: nameof(ExitClip), priority: Priority.First);
        Hook(typeof(SlideshowItemstackTextComponent));
        Hook(typeof(ItemstackTextComponent));
        Hook(typeof(MealstackTextComponent));

        void Hook(Type type) =>
            mod.Patch(type, nameof(RichTextComponentBase.RenderInteractiveElements), args, hooks, nameof(Visible));
    }

    private static void EnterClip(GuiElementRichtext __instance, out ClipState __state)
    {
        __state = new ClipState { Entered = true, Previous = clip };
        var inside = __instance.InsideClipBounds;
        clip = inside == null || inside.OuterHeight <= 0
            ? null
            : new Clip(inside.renderY, inside.renderY + inside.OuterHeight);
    }

    private static void ExitClip(ClipState __state)
    {
        if (__state.Entered) clip = __state.Previous;
    }

    private static bool Visible(RichTextComponentBase __instance, double renderY)
    {
        var api = OkusHandbookSystem.Current?.Api;
        if (api == null || __instance.BoundsPerLine is not { Length: > 0 } lines) return true;
        double top = double.MaxValue, bottom = double.MinValue;
        foreach (var line in lines)
        {
            double lineTop = renderY + line.Y;
            top = Math.Min(top, lineTop);
            bottom = Math.Max(bottom, lineTop + Math.Max(line.Height, 1));
        }
        double viewTop = 0, viewBottom = api.Render.FrameHeight;
        if (clip is { } bounds)
        {
            viewTop = Math.Max(viewTop, bounds.Top);
            viewBottom = Math.Min(viewBottom, bounds.Bottom);
        }
        if (InView(top, bottom, viewTop, viewBottom)) return true;
        OkusHandbookSystem.Current?.Culling?.Skip();
        return false;
    }

    private static bool InView(double top, double bottom, double viewTop, double viewBottom) =>
        top <= viewBottom + Margin && bottom >= viewTop - Margin;

    private void Skip() => culled++;
    public void ResetStats() => culled = 0;
    public string Stats() => $"render culling: {culled:N0} skipped";
}
