using System.Diagnostics;
using System.Reflection;
using Cairo;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.GameContent;

namespace OkusHandbook;

// Experimental: keeps the final detail composer on the client thread, but draws
// its large rich-text element in small component batches across rendered frames.
internal sealed class OkusProgressive(OkusHandbookSystem mod)
{
    private const double FrameBudgetMs = 2.5;
    private readonly OkusHandbookSystem system = mod;
    private static readonly Type ComposerType = typeof(GuiComposer);
    private static readonly Type RichType = typeof(GuiElementRichtext);
    private static readonly Type DialogType = typeof(GuiDialogHandbook);
    private static readonly FieldInfo SurfaceField = AccessTools.Field(RichType, "surface");
    private static readonly FieldInfo ContextField = AccessTools.Field(RichType, "ctx");
    private static readonly MethodInfo ComposerCompose = AccessTools.DeclaredMethod(ComposerType, nameof(GuiComposer.Compose), [typeof(bool)]);
    private static readonly MethodInfo RichCompose = AccessTools.DeclaredMethod(RichType, nameof(GuiElementRichtext.ComposeElements));

    private readonly List<Pending> pending = [];
    private static bool composingDetail;
    private bool enabled;
    private long completed, failed;

    private sealed class Pending(GuiElementRichtext element, ImageSurface surface, Context context, int total)
    {
        public readonly GuiElementRichtext Element = element;
        public readonly ImageSurface Surface = surface;
        public readonly Context Context = context;
        public readonly int Total = total;
        public int Position;
        public bool Drawing;

        public void Begin()
        {
            ElementBounds bounds = Element.Bounds.CopyOnlySize();
            bounds.fixedPaddingX = 0.0;
            bounds.fixedPaddingY = 0.0;
            bounds.CalcWorldBounds();
            Context.Save();
            var matrix = Context.Matrix;
            matrix.Translate(bounds.drawX, bounds.drawY);
            Context.Matrix = matrix;
            Drawing = true;
        }

        public void End()
        {
            if (!Drawing) return;
            Drawing = false;
            try { Context.Restore(); } catch { }
        }

        public void Cancel()
        {
            End();
            try { Context.Dispose(); } catch { }
            try { Surface.Dispose(); } catch { }
        }
    }

    private static OkusProgressive? Owner => OkusHandbookSystem.Current?.Progressive;
    private static bool OnMainThread => OkusHandbookSystem.Current?.OnMainThread == true;

    public void Install()
    {
        if (SurfaceField == null || ContextField == null) return;
        var hooks = typeof(OkusProgressive);
        enabled = system.Patch(ComposerType, nameof(GuiComposer.Compose), [typeof(bool)], hooks,
                nameof(ComposePrefix), nameof(ComposePostfix), nameof(ComposeFinalizer))
            && system.Patch(RichType, nameof(GuiElementRichtext.ComposeElements), [typeof(Context), typeof(ImageSurface)],
                hooks, nameof(RichPrefix))
            && system.Patch(RichType, nameof(GuiElementRichtext.RenderInteractiveElements), [typeof(float)], hooks,
                nameof(RenderPrefix))
            && system.Patch(DialogType, nameof(GuiDialogHandbook.OnRenderGUI), [typeof(float)], hooks,
                postfix: nameof(Rendered))
            && system.Patch(DialogType, nameof(GuiDialogHandbook.OnGuiClosed), [], hooks,
                postfix: nameof(DialogClosed))
            && system.Patch(DialogType, nameof(GuiDialogHandbook.Dispose), [], hooks,
                postfix: nameof(DialogClosed));
    }

    private static void ComposePrefix(GuiComposer __instance, out bool __state)
    {
        __state = false;
        if (Owner is not { enabled: true } || !OnMainThread) return;
        if (__instance.Composed) return;
        if (__instance.DialogName != "handbook-detail") return;
        Owner?.CancelAll();
        __state = true;
        composingDetail = true;
    }

    private static void ComposePostfix(bool __state)
    {
        if (__state) composingDetail = false;
    }

    private static void ComposeFinalizer(bool __state)
    {
        if (__state) composingDetail = false;
    }

    private static bool RichPrefix(GuiElementRichtext __instance)
    {
        if (!composingDetail || Owner is not { enabled: true } owner || !OnMainThread) return true;
        var components = __instance.Components;
        if (components == null || components.Length < 8 ||
            (__instance.HalfComposed && owner.pending.Any(state => ReferenceEquals(state.Element, __instance))))
            return true;

        try
        {
            __instance.Compose(genTextureLater: true);
            if (SurfaceField.GetValue(__instance) is not ImageSurface surface ||
                ContextField.GetValue(__instance) is not Context context)
                return true;
            owner.pending.Add(new Pending(__instance, surface, context, components.Length));
            return false;
        }
        catch (Exception ex)
        {
            owner.failed++;
            owner.system.Warn("progressive rich-text compose could not start; using synchronous compose", ex);
            return true;
        }
    }

    private static bool RenderPrefix(GuiElementRichtext __instance) =>
        Owner is not { enabled: true } ||
        !(__instance.HalfComposed && __instance.richtTextTexture?.TextureId is null or 0);

    private static void Rendered(GuiDialogHandbook __instance) => Owner?.Progress();
    private static void DialogClosed() => Owner?.CancelAll();

    internal void Progress()
    {
        if (pending.Count == 0 || !OnMainThread) return;
        long start = Stopwatch.GetTimestamp();
        for (int index = 0; index < pending.Count;)
        {
            var state = pending[index];
            try
            {
                if (!state.Drawing) state.Begin();
                int end = Math.Min(state.Total, state.Position + system.Config.ProgressiveComposeBatchSize);
                while (state.Position < end)
                {
                    state.Element.Components[state.Position].ComposeElements(state.Context, state.Surface);
                    state.Position++;
                    if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= FrameBudgetMs)
                    {
                        if (state.Position >= state.Total) Complete(index, state);
                        else index++;
                        return;
                    }
                }

                if (state.Position < state.Total) index++;
                else Complete(index, state);
            }
            catch (Exception ex)
            {
                pending.RemoveAt(index);
                state.Cancel();
                failed++;
                system.Warn("progressive rich-text compose failed; finishing synchronously", ex);
                try { state.Element.Compose(); } catch { }
            }

            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= FrameBudgetMs) return;
        }
    }

    private void Complete(int index, Pending state)
    {
        state.End();
        state.Element.genTexture();
        pending.RemoveAt(index);
        completed++;
    }

    internal void CancelAll()
    {
        if (pending.Count == 0) return;
        foreach (var state in pending) state.Cancel();
        pending.Clear();
    }

    public void LeaveWorld() => CancelAll();

    public void ResetStats() => completed = failed = 0;

    public string Stats()
    {
        string foreign = string.Join(", ", new[] { ComposerCompose, RichCompose }
            .Where(method => method != null)
            .SelectMany(method => Harmony.GetPatchInfo(method)?.Owners ?? [])
            .Where(owner => owner != OkusHandbookSystem.Id)
            .Distinct());
        return $"Progressive compose {(enabled ? "enabled" : "unavailable")}, {pending.Count} queued, " +
            $"{completed} completed, {failed} failed, other GUI patches: {(foreign.Length == 0 ? "none" : foreign)}";
    }

}
