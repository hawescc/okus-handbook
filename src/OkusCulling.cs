using Vintagestory.API.Client;
using Vintagestory.GameContent;

namespace OkusHandbook;

// Rich-text components render every entry, including entries scrolled far out of
// view. Skip the per-frame icon/tooltip pass for components outside the frame.
internal sealed class OkusCulling(OkusHandbookSystem mod)
{
    private const double Margin = 96;
    private long culled;

    public void Install()
    {
        var hooks = typeof(OkusCulling);
        Type[] args = [typeof(float), typeof(double), typeof(double), typeof(double)];
        Hook(typeof(SlideshowItemstackTextComponent));
        Hook(typeof(ItemstackTextComponent));
        Hook(typeof(MealstackTextComponent));

        void Hook(Type type) =>
            mod.Patch(type, nameof(RichTextComponentBase.RenderInteractiveElements), args, hooks, nameof(Visible));
    }

    private static bool Visible(RichTextComponentBase __instance, double renderY)
    {
        var api = OkusHandbookSystem.Current?.Api;
        if (api == null || __instance.BoundsPerLine is not { Length: > 0 } lines) return true;
        var line = lines[0];
        double top = renderY + line.Y;
        double bottom = top + Math.Max(line.Height, 1);
        double height = api.Render.FrameHeight;
        if (top <= height + Margin && bottom >= -Margin) return true;
        OkusHandbookSystem.Current?.Culling?.Skip();
        return false;
    }

    private void Skip() => culled++;
    public void ResetStats() => culled = 0;
    public string Stats() => $"render culling: {culled:N0} skipped";
}
