using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.GameContent;

static class Program
{
    [ModuleInitializer]
    internal static void ResolveGameAssemblies()
    {
        string root = Environment.GetEnvironmentVariable("VINTAGESTORY_PATH")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RiftLauncherGameVersions", "1.22.7-optimum");
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            foreach (string dir in new[] { root, Path.Combine(root, "Mods"), Path.Combine(root, "Lib") })
            {
                string candidate = Path.Combine(dir, name.Name + ".dll");
                if (File.Exists(candidate)) return AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate);
            }
            return null;
        };
    }

    static void Dummy() { }
    static bool DummyPrefix() => true;
    static bool SkipPrefix() => false;
    class NullProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.ReturnType.IsValueType == true ? Activator.CreateInstance(targetMethod.ReturnType) : null;
    }
    class CachePathProxy : DispatchProxy
    {
        public string? DataPath { get; set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "GetOrCreateDataPath" && DataPath is { } root &&
                args is { Length: 1 } && args[0] is string folder)
                return Path.Combine(root, folder);
            return targetMethod?.ReturnType.IsValueType == true ? Activator.CreateInstance(targetMethod.ReturnType) : null;
        }
    }
    static int phaseFilterCalls;
    static bool CountPhaseFilter() { phaseFilterCalls++; return false; }
    static int textureGenerations;
    static int mealResolveCalls;
    static bool CountMealResolve() { mealResolveCalls++; return false; }
    static LoadedTexture FakeTexture()
    {
        Interlocked.Increment(ref textureGenerations);
        return (LoadedTexture)RuntimeHelpers.GetUninitializedObject(typeof(LoadedTexture));
    }

    static int Main()
    {
        try
        {
            var mod = typeof(OkusHandbook.OkusHandbookSystem).Assembly;
            Type corpusType = mod.GetType("OkusHandbook.OkusCorpus", true)!;
            Type guideType = corpusType.GetNestedType("Guide", BindingFlags.NonPublic)!;
            var system = new OkusHandbook.OkusHandbookSystem();
            object corpus = Activator.CreateInstance(corpusType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, new object[] { system }, null)!;

            var guides = (System.Collections.IDictionary)Activator.CreateInstance(
                typeof(Dictionary<,>).MakeGenericType(typeof(string), guideType))!;
            guides.Add("guide-test", Activator.CreateInstance(guideType, new object[] { "guide", "Title", "original body" })!);
            corpusType.GetField("guides", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(corpus, guides);
            corpusType.GetField("loadedLocale", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(corpus, Lang.CurrentLocale);

            var page = new GuiHandbookTextPage
            {
                pageCode = "guide-test",
                categoryCode = "guide",
                Title = "Title",
                Text = "patched body"
            };
            MethodInfo reuse = corpusType.GetMethod("Reuse", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;

            var patched = (PageText)reuse.Invoke(corpus, new object[] { page, new PageText { Title = "Title", Text = "patched body" } })!;
            if (patched.Text != "patched body")
                throw new Exception($"cache overrode patched text with '{patched.Text}'");

            page.Text = "original body";
            var same = (PageText)reuse.Invoke(corpus, new object[] { page, new PageText { Title = "Title", Text = "original body" } })!;
            if (same.Text != "original body")
                throw new Exception($"cache rejected matching text, got '{same.Text}'");

            Console.WriteLine("PASS same-code guide text modification stays live; matching cached text is reused");

            MethodInfo hasForeign = typeof(OkusHandbook.OkusHandbookSystem).GetMethod("HasForeignPatches",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
            MethodInfo dummy = typeof(Program).GetMethod(nameof(Dummy), BindingFlags.Static | BindingFlags.NonPublic)!;
            MethodInfo prefix = typeof(Program).GetMethod(nameof(DummyPrefix), BindingFlags.Static | BindingFlags.NonPublic)!;
            new Harmony("okushandbook").Patch(dummy, new HarmonyMethod(prefix));
            if ((bool)hasForeign.Invoke(null, new object[] { dummy })!)
                throw new Exception("own Harmony patch was treated as foreign");
            new Harmony("otherhandbookmod").Patch(dummy, new HarmonyMethod(prefix));
            if (!(bool)hasForeign.Invoke(null, new object[] { dummy })!)
                throw new Exception("foreign Harmony patch was not detected");
            Console.WriteLine("PASS foreign Harmony patch is detected; own patch is not");

            Type filterType = mod.GetType("OkusHandbook.OkusFilter", true)!;
            object filter = Activator.CreateInstance(filterType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, new object[] { new OkusHandbook.OkusHandbookSystem() }, null)!;
            foreach (string field in new[] { "arlInitialized", "arlActive", "arlLogged" })
                filterType.GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(filter, true);
            filterType.GetMethod("LeaveWorld", BindingFlags.Instance | BindingFlags.Public)!.Invoke(filter, null);
            foreach (string field in new[] { "arlInitialized", "arlActive", "arlLogged" })
                if ((bool)filterType.GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(filter)!)
                    throw new Exception($"ARL field {field} was not reset on LeaveWorld");
            Console.WriteLine("PASS ARL adapter lifecycle reset");
            VerifyAstroCompatibility(mod);
            VerifyModuleReport(mod);
            if (Environment.GetEnvironmentVariable("OKUS_TEST_MODS") is { } modsPath)
                VerifyInstalledKeyedPatches(mod, modsPath);
            VerifyDetailDiskCachePolicy(mod);
            VerifyRepeatedComposeGuard(mod);
            VerifyDetailPatches(mod);
            VerifyDetailIndexValidation(mod);
            VerifyMealWorkerSafety(mod);
            VerifyMealCoverageGate(mod);
            VerifyMealWorkerMissAborts(mod);
            VerifyMealSnapshotIsolation(mod);
            VerifyMealCache(mod);
            VerifyCulling(mod);
            VerifyMealPageCap(mod);
            VerifyDetailSectionCap(mod);
            VerifyDetailSyncRetry(mod);
            VerifyWorkerRecipeResolution(mod);
            VerifyRecipeRegistry(mod);
            VerifySearchOwnership(mod);
            VerifySnapshotCapture(mod);
            VerifyTextureFlushBudget(mod);
            VerifyPageStagingState(mod);
            VerifyLateDisposal(mod);
            VerifyDetailOpenGuard(mod);
            VerifyWorkerCancellation(mod);
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAIL " + ex);
            return 1;
        }
    }

    static void VerifyInstalledKeyedPatches(Assembly mod, string modsPath)
    {
        var toolsmith = Assembly.LoadFrom(Path.Combine(modsPath, "toolsmith-1.2.20", "Toolsmith.dll"));
        var overhaul = Assembly.LoadFrom(Path.Combine(modsPath, "overhaulliblegacycompat-1.2.17", "OverhaullibLegacyCompat.dll"));
        var equals = AccessTools.DeclaredMethod(typeof(CollectibleObject), nameof(CollectibleObject.Equals),
            [typeof(ItemStack), typeof(ItemStack), typeof(string[])]);
        var transition = AccessTools.DeclaredMethod(typeof(CollectibleObject), nameof(CollectibleObject.GetTransitionableProperties),
            [typeof(IWorldAccessor), typeof(ItemStack), typeof(Vintagestory.API.Common.Entities.Entity)]);
        var overhaulPrefix = AccessTools.DeclaredMethod(overhaul.GetType("CombatOverhaul.Integration.ChainQuenchStackMatchPatch", true), "Prefix");
        var toolsmithEquals = AccessTools.DeclaredMethod(toolsmith.GetType("Toolsmith.ToolTinkering.ToolTinkeringCraftingPatches", true),
            "EqualsModularPartPrefix");
        var toolsmithTransition = AccessTools.DeclaredMethod(toolsmith.GetType("Toolsmith.ToolTinkering.ToolTinkeringTransitionalPropsPatches", true),
            "ToolPartTransitionalOverridePostfix");
        var first = new Harmony("OverhaulLib:Transpilers");
        var second = new Harmony("toolsmith");
        try
        {
            first.Patch(equals, prefix: new HarmonyMethod(overhaulPrefix));
            second.Patch(equals, prefix: new HarmonyMethod(toolsmithEquals));
            second.Patch(transition, postfix: new HarmonyMethod(toolsmithTransition));
            var detail = mod.GetType("OkusHandbook.OkusDetail", true)!;
            var check = AccessTools.DeclaredMethod(detail, "IncompatibleDependency");
            object?[] args = [null, null, null, null];
            var result = check.Invoke(null, args);
            if (result != null || args[1] is not true || args[2] is not true || args[3] is not false)
                throw new Exception($"Installed Toolsmith/Overhaul patch set still disables the index: {result}");
            Console.WriteLine("PASS installed Toolsmith/Overhaul patches keep index enabled with live transitions");
        }
        finally
        {
            first.UnpatchAll("OverhaulLib:Transpilers");
            second.UnpatchAll("toolsmith");
        }
    }

    static void VerifyAstroCompatibility(Assembly mod)
    {
        var target = AccessTools.DeclaredMethod(typeof(GuiDialog), nameof(GuiDialog.CountMatches),
            [typeof(string), typeof(System.Text.RegularExpressions.Regex)]);
        var prefix = AccessTools.DeclaredMethod(typeof(AstrosHandbookLoadingFix.HandbookEmptySearchPatch), "Prefix");
        var harmony = new Harmony("astroshandbookloadingfix");
        try
        {
            harmony.Patch(target, new HarmonyMethod(prefix));
            var filterType = mod.GetType("OkusHandbook.OkusFilter", true)!;
            var filter = Activator.CreateInstance(filterType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, new object[] { new OkusHandbook.OkusHandbookSystem() }, null)!;
            var useVanilla = (bool)AccessTools.DeclaredMethod(filterType, "UseVanilla")!.Invoke(filter, null)!;
            if (useVanilla)
                throw new Exception("Astro's empty-search patch disabled Okus async filtering.");
            Console.WriteLine("PASS Astro empty-search patch leaves Okus async filtering enabled");
        }
        finally { harmony.UnpatchAll("astroshandbookloadingfix"); }
    }

    static void VerifyRepeatedComposeGuard(Assembly mod)
    {
        var systemType = typeof(OkusHandbook.OkusHandbookSystem);
        var current = systemType.GetProperty("Current", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        var progressive = systemType.GetProperty("Progressive", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        var progressiveType = mod.GetType("OkusHandbook.OkusProgressive", true)!;
        object? oldCurrent = current.GetValue(null);
        int oldMainThread = RuntimeEnv.MainThreadId;
        var system = new OkusHandbook.OkusHandbookSystem();
        var instance = Activator.CreateInstance(progressiveType, [system])!;
        progressiveType.GetField("enabled", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, true);
        current.SetValue(null, system);
        progressive.SetValue(system, instance);
        RuntimeEnv.MainThreadId = Environment.CurrentManagedThreadId;
        try
        {
            var prefix = AccessTools.DeclaredMethod(progressiveType, "ComposePrefix");
            var postfix = AccessTools.DeclaredMethod(progressiveType, "ComposePostfix");
            var composer = RuntimeHelpers.GetUninitializedObject(typeof(GuiComposer));
            AccessTools.Field(typeof(GuiComposer), "DialogName")!.SetValue(composer, "handbook-detail");
            AccessTools.Field(typeof(GuiComposer), "Composed")!.SetValue(composer, true);
            object?[] args = [composer, null];
            prefix.Invoke(null, args);
            if ((bool)args[1]!)
                throw new Exception("A repeated Compose() was allowed to stage and cancel progressive work.");

            AccessTools.Field(typeof(GuiComposer), "Composed")!.SetValue(composer, false);
            args[1] = null;
            prefix.Invoke(null, args);
            if (!(bool)args[1]!)
                throw new Exception("A first Compose() was not allowed to stage progressive work.");
            postfix.Invoke(null, [true]);
            Console.WriteLine("PASS repeated Compose() leaves queued progressive work intact");
        }
        finally
        {
            RuntimeEnv.MainThreadId = oldMainThread;
            current.SetValue(null, oldCurrent);
        }
    }

    static void VerifyMealPageCap(Assembly mod)
    {
        var systemType = typeof(OkusHandbook.OkusHandbookSystem);
        var system = new OkusHandbook.OkusHandbookSystem();
        systemType.GetProperty("Current", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(null, system);
        try
        {
            var type = mod.GetType("OkusHandbook.OkusMealPage", true)!;
            var capFeature = Activator.CreateInstance(type, [system])!;
            AccessTools.DeclaredMethod(type, "Install")!.Invoke(capFeature, null);
            Type[] args = [typeof(List<RichTextComponentBase>), typeof(ICoreClientAPI), typeof(CookingRecipeIngredient),
                typeof(string), typeof(List<ItemStack>), typeof(ActionConsumable<string>)];
            var target = AccessTools.DeclaredMethod(typeof(GuiHandbookMealRecipePage), "addIngredientHeading", args);
            if (target == null || !(Harmony.GetPatchInfo(target)?.Prefixes.Any(patch => patch.owner == "okushandbook") ?? false))
                throw new Exception("meal ingredient display cap did not attach to addIngredientHeading");

            var cap = AccessTools.DeclaredMethod(type, "Cap")!;
            var recipePage = (GuiHandbookMealRecipePage)RuntimeHelpers.GetUninitializedObject(typeof(GuiHandbookMealRecipePage));
            recipePage.pageCode = "meal-test-page";
            var ingredient = new CookingRecipeIngredient { Code = "meal-test", ValidStacks = [] };
            var stacks = Enumerable.Repeat<ItemStack?>(null, 30).Cast<ItemStack>().ToList();
            object?[] capArgs = [recipePage, ingredient, stacks, null];
            cap.Invoke(null, capArgs);
            if (stacks.Count != 24 || capArgs[3] is null)
                throw new Exception($"meal ingredient cap truncated {stacks.Count} of 30 entries");
            var state = capArgs[3]!;
            string key = (string)state.GetType().GetProperty("Key")!.GetValue(state)!;
            AccessTools.DeclaredMethod(type, "Expand")!.Invoke(null, [key, recipePage]);
            var expandedStacks = Enumerable.Repeat<ItemStack?>(null, 30).Cast<ItemStack>().ToList();
            cap.Invoke(null, [recipePage, ingredient, expandedStacks, null]);
            if (expandedStacks.Count != 30)
                throw new Exception("meal ingredient expansion did not raise the display cap");
            Console.WriteLine("PASS meal ingredient display cap attaches, truncates, and expands display lists");
        }
        finally
        {
            new Harmony("okushandbook").UnpatchAll("okushandbook");
            systemType.GetProperty("Current", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(null, null);
        }
    }

    static void VerifyDetailSectionCap(Assembly mod)
    {
        string? previousLocale = Lang.CurrentLocale;
        var setLocale = typeof(Lang).GetProperty("CurrentLocale", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .GetSetMethod(true)!;
        bool addedLocale = !Lang.AvailableLanguages.ContainsKey("en");
        if (addedLocale)
            Lang.AvailableLanguages["en"] =
                (ITranslationService)RuntimeHelpers.GetUninitializedObject(typeof(TranslationService));
        setLocale.Invoke(null, ["en"]);
        try
        {
            var type = mod.GetType("OkusHandbook.OkusDetailLoading", true)!;
            var cap = type.GetMethod("CapCore", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
            var page = (GuiHandbookPage)RuntimeHelpers.GetUninitializedObject(typeof(GuiHandbookTextPage));
            typeof(GuiHandbookTextPage).GetField("pageCode", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                .SetValue(page, "board");
            var expanded = new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.Ordinal);
            var components = new List<RichTextComponentBase>();
            for (int i = 0; i < 5; i++)
                components.Add((RichTextComponentBase)RuntimeHelpers.GetUninitializedObject(typeof(ItemstackTextComponent)));
            var hidden = new List<RichTextComponentBase>();
            var visible = (List<RichTextComponentBase>)cap.Invoke(null,
                [components, null!, null!, page, 3, expanded, hidden])!;
            if (visible.Count != 4 || hidden.Count != 2)
                throw new Exception($"detail cap kept {visible.Count} visible and {hidden.Count} hidden components");
            expanded["board"] = 1;
            var second = new List<RichTextComponentBase>();
            for (int i = 0; i < 5; i++)
                second.Add((RichTextComponentBase)RuntimeHelpers.GetUninitializedObject(typeof(ItemstackTextComponent)));
            var secondHidden = new List<RichTextComponentBase>();
            var expandedVisible = (List<RichTextComponentBase>)cap.Invoke(null,
                [second, null!, null!, page, 3, expanded, secondHidden])!;
            if (expandedVisible.Count != 5 || secondHidden.Count != 0)
                throw new Exception("detail cap expansion did not raise the display limit");
        }
        finally
        {
            setLocale.Invoke(null, [previousLocale]);
            if (addedLocale) Lang.AvailableLanguages.Remove("en");
        }
        Console.WriteLine("PASS board ingredient sections share the display cap and expansion limit");
    }

    static void VerifyDetailSyncRetry(Assembly mod)
    {
        var systemType = typeof(OkusHandbook.OkusHandbookSystem);
        var current = systemType.GetProperty("Current", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        object? previous = current.GetValue(null);
        int mainThread = RuntimeEnv.MainThreadId;
        RuntimeEnv.MainThreadId = Environment.CurrentManagedThreadId;
        var harmony = new Harmony("okushandbook-sync-retry-test");
        try
        {
            var system = new OkusHandbook.OkusHandbookSystem();
            current.SetValue(null, system);
            Type loadingType = mod.GetType("OkusHandbook.OkusDetailLoading", true)!;
            object loading = Activator.CreateInstance(loadingType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, new object[] { system }, null)!;
            systemType.GetProperty("DetailLoading", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                .SetValue(system, loading);

            var reload = AccessTools.DeclaredMethod(typeof(GuiDialogHandbook), "ReloadPage", Type.EmptyTypes);
            harmony.Patch(reload, prefix: new HarmonyMethod(typeof(Program).GetMethod(
                nameof(SkipPrefix), BindingFlags.Static | BindingFlags.NonPublic)!));

            Type pendingType = loadingType.GetNestedType("Pending", BindingFlags.NonPublic)!;
            var dialog = (GuiDialogHandbook)RuntimeHelpers.GetUninitializedObject(typeof(GuiDialogHandbook));
            var slot = (ItemSlot)RuntimeHelpers.GetUninitializedObject(typeof(DummySlot));
            var api = DispatchProxy.Create<ICoreClientAPI, NullProxy>();
            object pending = Activator.CreateInstance(pendingType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
                [dialog, null, slot, null, api, Array.Empty<ItemStack>(), null], null)!;

            var retry = loadingType.GetMethod("RetrySync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            if (!(bool)retry.Invoke(loading, [pending])!)
                throw new Exception("worker detail failure did not retry synchronously");
            if (!(bool)pendingType.GetField("ForceSync", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                    .GetValue(pending)!)
                throw new Exception("synchronous retry did not force sync section generation");
            if (!ReferenceEquals(loadingType.GetField("pending", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                    .GetValue(loading), pending))
                throw new Exception("synchronous retry lost the pending detail request");
            if ((bool)loadingType.GetField("synchronousFallback", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(loading)!)
                throw new Exception("synchronous retry enabled the uncapped vanilla fallback");
            Console.WriteLine("PASS worker detail failure retries synchronously without vanilla fallback");
        }
        finally
        {
            harmony.UnpatchAll("okushandbook-sync-retry-test");
            current.SetValue(null, previous);
            RuntimeEnv.MainThreadId = mainThread;
        }
    }

    static void VerifyCulling(Assembly mod)
    {
        var type = mod.GetType("OkusHandbook.OkusCulling", true)!;
        var culling = Activator.CreateInstance(type, [new OkusHandbook.OkusHandbookSystem()])!;
        AccessTools.DeclaredMethod(type, "Install")!.Invoke(culling, null);
        try
        {
            Type[] args = [typeof(float), typeof(double), typeof(double), typeof(double)];
            foreach (var component in new[] { typeof(SlideshowItemstackTextComponent), typeof(ItemstackTextComponent),
                typeof(MealstackTextComponent) })
            {
                var method = AccessTools.DeclaredMethod(component, nameof(RichTextComponentBase.RenderInteractiveElements), args);
                if (method == null || !(Harmony.GetPatchInfo(method)?.Prefixes.Any(patch => patch.owner == "okushandbook") ?? false))
                    throw new Exception($"offscreen culling did not attach to {component.Name}");
            }
            var parent = AccessTools.DeclaredMethod(typeof(GuiElementRichtext),
                nameof(GuiElementRichtext.RenderInteractiveElements), [typeof(float)]);
            var enter = AccessTools.DeclaredMethod(type, "EnterClip");
            if (parent == null || enter == null || !(Harmony.GetPatchInfo(parent)?.Prefixes.Any(patch =>
                    patch.PatchMethod == enter && patch.owner == "okushandbook") ?? false))
                throw new Exception("viewport culling did not attach to GuiElementRichtext");
            var inView = AccessTools.DeclaredMethod(type, "InView");
            bool View(double top, double bottom, double viewTop, double viewBottom) =>
                (bool)inView.Invoke(null, [top, bottom, viewTop, viewBottom])!;
            if (!View(100, 150, 100, 600))
                throw new Exception("a row inside the clip was culled");
            if (View(700, 750, 100, 600))
                throw new Exception("a row outside the clip and margin was kept");
            if (View(1100, 1150, 0, 1000))
                throw new Exception("an off-screen row was kept");
            if (!View(50, 90, 100, 600))
                throw new Exception("a row within the culling margin was culled");
            Console.WriteLine("PASS viewport and rich-text culling hooks attach and intersect screen bounds");
        }
        finally { new Harmony("okushandbook").UnpatchAll("okushandbook"); }
    }

    static void VerifyMealWorkerSafety(Assembly mod)
    {
        var mealsType = mod.GetType("OkusHandbook.OkusMeals", true)!;
        var storeType = mealsType.GetNestedType("Store", BindingFlags.NonPublic)!;
        var store = Activator.CreateInstance(storeType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [new OkusHandbook.OkusHandbookSystem(), Array.Empty<ItemStack>()], null)!;
        var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var recipe = new CookingRecipe();
        void Set(object target, Type type, string name, object value)
        {
            if (type.GetProperty(name, flags) is { CanWrite: true } property)
            {
                property.SetValue(target, value);
                return;
            }
            if (type.GetField(name, flags) is { } field)
            {
                field.SetValue(target, value);
                return;
            }
            throw new MissingMemberException(type.FullName, name);
        }
        Set(recipe, typeof(CookingRecipe), "Code", "meal-worker-test");
        var ingredient = new CookingRecipeIngredient { Code = "meal-test", ValidStacks = [] };
        Set(recipe, typeof(CookingRecipe), "Ingredients", new[] { ingredient });
        var world = typeof(CookingRecipeIngredient).GetField("world", flags)
            ?? throw new Exception("meal ingredient world field missing");
        var build = storeType.GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var harmony = new Harmony("okushandbook-meal-worker-test");
        try
        {
            var resolve = AccessTools.DeclaredMethod(storeType, "Resolve", [typeof(CookingRecipeIngredient)]);
            harmony.Patch(resolve, prefix: new HarmonyMethod(typeof(Program).GetMethod(
                nameof(CountMealResolve), BindingFlags.Static | BindingFlags.NonPublic)!));
            mealResolveCalls = 0;
            var result = Task.Run(() => build.Invoke(store, [recipe])).GetAwaiter().GetResult();
            if (result != null || mealResolveCalls != 0 || world.GetValue(ingredient) != null)
                throw new Exception("meal build resolved an ingredient on a worker");
            var step = storeType.GetMethod("ResolveStep", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
            var done = (bool)step.Invoke(store, [new List<CookingRecipe> { recipe }, 1.0])!;
            if (!done || mealResolveCalls != 1)
                throw new Exception($"meal resolution did not run on the caller thread: done={done}, calls={mealResolveCalls}, ingredients={recipe.Ingredients?.Length}, world={world.GetValue(ingredient)}");
        }
        finally { harmony.UnpatchAll("okushandbook-meal-worker-test"); }
        Console.WriteLine("PASS meal builds do not resolve on workers and resolution runs on the caller thread");
    }

    static void VerifyMealCoverageGate(Assembly mod)
    {
        var system = new OkusHandbook.OkusHandbookSystem();
        var systemType = typeof(OkusHandbook.OkusHandbookSystem);
        var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var config = systemType.GetProperty("Config", flags)!.GetValue(system)!;
        config.GetType().GetProperty("AsyncDetailSections")!.SetValue(config, true);
        var detailType = mod.GetType("OkusHandbook.OkusDetail", true)!;
        var detail = Activator.CreateInstance(detailType, [system])!;
        systemType.GetProperty("Detail", flags)!.SetValue(system, detail);
        var meals = detailType.GetProperty("Meals", flags)!.GetValue(detail)!;
        var stacks = Array.Empty<ItemStack>();
        var store = meals.GetType().GetMethod("Start")!.Invoke(meals, [stacks])!;
        var storeType = store.GetType();
        void Set(string name, object value) => storeType.GetField(name, flags)!.SetValue(store, value);
        Set("resolved", true);
        Set("prepared", false);
        Set("disabled", 0);
        detailType.GetField("MealHooksInstalled", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(null, true);

        var gate = mod.GetType("OkusHandbook.OkusDetailLoading", true)!
            .GetMethod("AsyncSections", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool Async(ItemStack[] value) => (bool)gate.Invoke(null, [system, value, false])!;
        bool AsyncForced(ItemStack[] value) => (bool)gate.Invoke(null, [system, value, true])!;
        if (!Async(stacks)) throw new Exception("installed meal hooks did not permit worker sections");
        if (AsyncForced(stacks)) throw new Exception("forced synchronous retry still permitted worker sections");
        if (!Async(new ItemStack[1])) throw new Exception("worker routing was wrongly tied to cache readiness");
        var hooksField = detailType.GetField("MealHooksInstalled", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        hooksField.SetValue(null, false);
        if (Async(stacks)) throw new Exception("missing meal guards still permitted worker sections");
        hooksField.SetValue(null, true);
        var pieArgs = (Type[])detailType.GetField("PieArgs", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var pie = AccessTools.DeclaredMethod(typeof(BlockPie), "GenerateRandomPie", pieArgs);
        var foreign = new Harmony("okushandbook-pie-gate");
        try
        {
            foreign.Patch(pie, prefix: new HarmonyMethod(typeof(Program).GetMethod(
                nameof(DummyPrefix), BindingFlags.Static | BindingFlags.NonPublic)!));
            if (!Async(stacks))
                throw new Exception("foreign pie generator patch disabled worker routing");
        }
        finally { foreign.UnpatchAll("okushandbook-pie-gate"); }

        var prepareAll = storeType.GetMethod("PrepareAll", flags)!;
        prepareAll.Invoke(store, [new List<CookingRecipe> { new() }, CancellationToken.None]);
        if ((bool)storeType.GetProperty("Ready")!.GetValue(store)!)
            throw new Exception("meal cache became ready without a table");
        if (!Async(stacks)) throw new Exception("cache readiness still disabled worker sections");
        Console.WriteLine("PASS meal workers stay enabled without cache readiness and with foreign pie patches");
    }

    static void VerifyMealWorkerMissAborts(Assembly mod)
    {
        var detailType = mod.GetType("OkusHandbook.OkusDetail", true)!;
        var snapshotType = mod.GetType("OkusHandbook.OkusMealSnapshot", true)!;
        var meal = detailType.GetMethod("MealCachePrefix", BindingFlags.Static | BindingFlags.NonPublic)!;
        var pie = detailType.GetMethod("PieCachePrefix", BindingFlags.Static | BindingFlags.NonPublic)!;
        var systemType = typeof(OkusHandbook.OkusHandbookSystem);
        var current = systemType.GetProperty("Current", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        object? previous = current.GetValue(null);
        int mainThread = RuntimeEnv.MainThreadId;
        RuntimeEnv.MainThreadId = -1;
        current.SetValue(null, new OkusHandbook.OkusHandbookSystem());
        IDisposable? scope = null;
        try
        {
            object?[] mealArgs = [new CookingRecipe(), Array.Empty<ItemStack>(), null];
            meal.Invoke(null, mealArgs);
            if (mealArgs[2] != null) throw new Exception("foreign worker was given a missing meal table");
            object?[] pieArgs = [new CookingRecipe(), null];
            pie.Invoke(null, pieArgs);
            if (pieArgs[1] != null) throw new Exception("foreign worker was given a missing pie table");

            scope = (IDisposable)snapshotType.GetMethod("EnterWorker", BindingFlags.Static | BindingFlags.Public)!
                .Invoke(null, null)!;
            try
            {
                meal.Invoke(null, [new CookingRecipe(), Array.Empty<ItemStack>(), null]);
                throw new Exception("Okus worker meal miss did not abort");
            }
            catch (TargetInvocationException ex) when (ex.InnerException?.GetType().Name == "OkusMealMissException")
            {
            }
            try
            {
                pie.Invoke(null, [new CookingRecipe(), null]);
                throw new Exception("Okus worker pie miss did not abort");
            }
            catch (TargetInvocationException ex) when (ex.InnerException?.GetType().Name == "OkusMealMissException")
            {
            }
            Console.WriteLine("PASS foreign workers pass through and Okus workers abort meal and pie misses");
        }
        finally
        {
            scope?.Dispose();
            current.SetValue(null, previous);
            RuntimeEnv.MainThreadId = mainThread;
        }
    }

    static void VerifyMealSnapshotIsolation(Assembly mod)
    {
        var snapshotType = mod.GetType("OkusHandbook.OkusMealSnapshot", true)!;
        var detailType = mod.GetType("OkusHandbook.OkusDetail", true)!;
        var recipe = new CookingRecipe();
        var ingredient = new CookingRecipeIngredient { Code = "meal-snapshot", ValidStacks = [] };
        var table = new Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>> { [ingredient] = new() };
        var tables = new Dictionary<CookingRecipe, Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>>(
            ReferenceEqualityComparer.Instance) { [recipe] = table };
        var snapshot = Activator.CreateInstance(snapshotType, [tables])!;
        var use = (IDisposable)snapshotType.GetMethod("Use", BindingFlags.Static | BindingFlags.Public)!
            .Invoke(null, [snapshot])!;
        var prefix = detailType.GetMethod("MealCachePrefix", BindingFlags.Static | BindingFlags.NonPublic)!;
        try
        {
            object?[] args = [recipe, Array.Empty<ItemStack>(), null];
            prefix.Invoke(null, args);
            if (!ReferenceEquals(args[2], table))
                throw new Exception("worker meal prefix ignored the immutable snapshot");
            var pie = detailType.GetMethod("PieCachePrefix", BindingFlags.Static | BindingFlags.NonPublic)!;
            object?[] pieArgs = [recipe, null];
            pie.Invoke(null, pieArgs);
            if (!ReferenceEquals(pieArgs[1], table))
                throw new Exception("worker pie prefix ignored the immutable snapshot");
            object?[] missing = [new CookingRecipe(), Array.Empty<ItemStack>(), null];
            try
            {
                prefix.Invoke(null, missing);
                throw new Exception("missing snapshot table was allowed through");
            }
            catch (TargetInvocationException ex) when (ex.InnerException?.GetType().Name == "OkusMealMissException")
            {
            }
            object?[] pieMissing = [new CookingRecipe(), null];
            try
            {
                pie.Invoke(null, pieMissing);
                throw new Exception("missing pie snapshot table was allowed through");
            }
            catch (TargetInvocationException ex) when (ex.InnerException?.GetType().Name == "OkusMealMissException")
            {
            }
            Console.WriteLine("PASS meal and pie snapshots isolate worker sections from live cache changes");
        }
        finally { use.Dispose(); }
    }

    static void VerifyMealCache(Assembly mod)
    {
        var detailType = mod.GetType("OkusHandbook.OkusDetail", true)!;
        var mealsType = mod.GetType("OkusHandbook.OkusMeals", true)!;
        var systemType = typeof(OkusHandbook.OkusHandbookSystem);
        var recipe = new CookingRecipe();
        var ingredient = new CookingRecipeIngredient { Code = "meal-test", ValidStacks = [] };
        var map = new Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>> { [ingredient] = [] };
        ItemStack[] stacks = [];

        var system = new OkusHandbook.OkusHandbookSystem();
        var detail = Activator.CreateInstance(detailType, [system])!;
        var meals = detailType.GetProperty("Meals", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(detail)!;
        var store = mealsType.GetMethod("Start")!.Invoke(meals, [stacks])!;
        var maps = store.GetType().GetField("maps", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
        var mapType = map.GetType();
        var lazy = Activator.CreateInstance(typeof(Lazy<>).MakeGenericType(mapType),
            Delegate.CreateDelegate(typeof(Func<>).MakeGenericType(mapType), map,
                typeof(Program).GetMethod(nameof(Return), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(mapType)))!;
        lazy.GetType().GetProperty("Value")!.GetValue(lazy);
        if (!(bool)maps.GetType().GetMethod("TryAdd", [typeof(CookingRecipe), lazy.GetType()])!.Invoke(maps, [recipe, lazy])!)
            throw new Exception("meal table could not be published");

        systemType.GetProperty("Current", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(null, system);
        systemType.GetProperty("Detail", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(system, detail);
        int mainThread = RuntimeEnv.MainThreadId;
        RuntimeEnv.MainThreadId = Environment.CurrentManagedThreadId;
        try
        {
            if (mealsType.GetProperty("Current")!.GetValue(meals) != store)
                throw new Exception("meal store was not retained");

            var owner = (object?)detailType.GetProperty("Owner", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);
            if (!ReferenceEquals(owner, detail))
                throw new Exception("detail owner was not published for the meal prefix");
            var current = mealsType.GetProperty("Current")!.GetValue(meals);
            if (!ReferenceEquals(current, store))
                throw new Exception("meal store was not current");
            if (mealsType.GetNestedType("Store", BindingFlags.NonPublic)!.GetMethod("TryGet")!.Invoke(store, [recipe]) is not { } resolved || !ReferenceEquals(resolved, map))
                throw new Exception("meal store did not return the prepared table");
            var prefix = AccessTools.DeclaredMethod(detailType, "MealCachePrefix")!;
            object?[] args = [recipe, stacks, null];
            prefix.Invoke(null, args);
            if (!ReferenceEquals(args[2], map))
                throw new Exception("meal prefix did not supply the prepared table");

            var existing = new Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>();
            args[2] = existing;
            prefix.Invoke(null, args);
            if (!ReferenceEquals(args[2], existing))
                throw new Exception("meal prefix replaced a table supplied by the game");

            var generator = AccessTools.DeclaredMethod(typeof(CookingRecipe), "GenerateRandomMeal")!;
            var allowed = detailType.GetProperty("MealCacheAllowed", BindingFlags.Static | BindingFlags.NonPublic)!;
            if (allowed.GetValue(null) is not true)
                throw new Exception("meal cache was not eligible with no foreign generator patch");
            var foreign = new Harmony("okushandbook-foreign-meal");
            try
            {
                foreign.Patch(generator, prefix: new HarmonyMethod(prefix));
                if (allowed.GetValue(null) is not false)
                    throw new Exception("a foreign generator patch did not disable the meal cache");
                args[2] = null;
                prefix.Invoke(null, args);
                if (args[2] != null)
                    throw new Exception("meal prefix supplied a table under a foreign generator patch");
            }
            finally { foreign.UnpatchAll("okushandbook-foreign-meal"); }
            var argsField = detailType.GetField("MealArgs", BindingFlags.Static | BindingFlags.NonPublic)!;
            var mealArgs = (Type[])argsField.GetValue(null)!;
            if (AccessTools.DeclaredMethod(typeof(CookingRecipe), "GenerateRandomMeal", mealArgs) == null)
                throw new Exception("meal generator signature no longer matches the patch arguments");
            var harmony = new Harmony("okushandbook-meal-test");
            try
            {
                var piePrefix = AccessTools.DeclaredMethod(detailType, "PieCachePrefix")!;
                var pieArgs = (Type[])detailType.GetField("PieArgs", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                var pieGenerator = AccessTools.DeclaredMethod(typeof(BlockPie), "GenerateRandomPie", pieArgs);
                if (pieGenerator == null)
                    throw new Exception("pie generator signature no longer matches the patch arguments");
                harmony.Patch(generator, prefix: new HarmonyMethod(prefix));
                harmony.Patch(pieGenerator, prefix: new HarmonyMethod(piePrefix));
                if (!Harmony.GetPatchInfo(generator).Prefixes.Any(patch => patch.PatchMethod == prefix))
                    throw new Exception("meal cache prefix did not attach to GenerateRandomMeal");
                if (!(Harmony.GetPatchInfo(pieGenerator)?.Prefixes.Any(patch => patch.PatchMethod == piePrefix) ?? false))
                    throw new Exception("pie cache prefix did not attach to GenerateRandomPie");
            }
            finally { harmony.UnpatchAll("okushandbook-meal-test"); }
            Console.WriteLine("PASS meal tables are reusable and never block the client thread");
        }
        finally
        {
            systemType.GetProperty("Current", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(null, null);
            RuntimeEnv.MainThreadId = mainThread;
        }
    }

    static T Return<T>(T value) => value;

    static void VerifyDetailIndexValidation(Assembly mod)
    {
        var detailType = mod.GetType("OkusHandbook.OkusDetail", true)!;
        var indexType = detailType.GetNestedType("Index", BindingFlags.NonPublic)!;
        var buildType = detailType.GetNestedType("Build", BindingFlags.NonPublic)!;
        var linkType = detailType.GetNestedType("Link", BindingFlags.NonPublic)!;
        var sectionType = detailType.GetNestedType("Section", BindingFlags.NonPublic)!;
        var valid = detailType.GetMethod("Valid", BindingFlags.Static | BindingFlags.NonPublic)!;
        Dictionary<long, int[]> None() => new();

        object Index(Dictionary<long, int[]> overview) => Activator.CreateInstance(indexType,
            [overview, None(), None(), None(), None(), None(), None()])!;
        var clean = Index(new Dictionary<long, int[]> { [-1L] = [0] });
        var extra = Index(new Dictionary<long, int[]> { [-1L] = [0, int.MaxValue] });

        var ingredientsType = typeof(System.Collections.Generic.OrderedDictionary<,>).MakeGenericType(
            typeof(IRecipeIngredientBase), typeof(List<IRecipeBase>));
        var build = Activator.CreateInstance(buildType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [Array.Empty<ItemStack>(), new List<GridRecipe>(), Activator.CreateInstance(ingredientsType)!, null, false], null)!;
        var links = (System.Collections.IList)buildType.GetField("Links",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(build)!;
        links.Add(Activator.CreateInstance(linkType, [Enum.Parse(sectionType, "Overview"), -1L, 0])!);

        if (valid.Invoke(null, [clean, build]) is not true)
            throw new Exception("A matching detail index was rejected.");
        if (valid.Invoke(null, [extra, build]) is not false)
            throw new Exception("A detail index with an extra position was accepted.");
        Console.WriteLine("PASS detail index rejects extra positions");
    }

    static void VerifyDetailDiskCachePolicy(Assembly mod)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var system = new OkusHandbook.OkusHandbookSystem();
        var config = (OkusHandbook.OkusHandbookConfig)typeof(OkusHandbook.OkusHandbookSystem)
            .GetProperty("Config", flags)!.GetValue(system)!;
        string root = Path.Combine(Path.GetTempPath(), "okus-cache-policy-" + Guid.NewGuid().ToString("N"));
        var api = DispatchProxy.Create<ICoreClientAPI, CachePathProxy>();
        ((CachePathProxy)(object)api).DataPath = root;
        typeof(OkusHandbook.OkusHandbookSystem).GetProperty("Api", flags)!.SetValue(system, api);
        if (api.IsSinglePlayer) throw new Exception("The cache policy test proxy must represent a multiplayer client.");

        var detailType = mod.GetType("OkusHandbook.OkusDetail", true)!;
        var detail = Activator.CreateInstance(detailType, [system])!;
        var path = detailType.GetMethod("DetailIndexPath", flags)!;

        config.CacheDetailData = false;
        config.PersistentCaching = true;
        if (path.Invoke(detail, null) != null) throw new Exception("CacheDetailData=false still resolved a detail index path.");
        config.CacheDetailData = true;
        config.PersistentCaching = false;
        if (path.Invoke(detail, null) != null) throw new Exception("PersistentCaching=false still resolved a detail index path.");

        config.PersistentCaching = true;
        string expected = Path.GetFullPath(Path.Combine(root, "ModData", "OkusHandbook", "detail-index.json"));
        string? actual = (string?)path.Invoke(detail, null);
        if (actual == null || Path.GetFullPath(actual) != expected)
            throw new Exception($"Multiplayer detail index path was '{actual}', expected '{expected}'.");
        Console.WriteLine("PASS detail disk cache works in multiplayer and honors both cache flags");
    }

    static void VerifyDetailPatches(Assembly mod)
    {
        var type = mod.GetType("OkusHandbook.OkusDetail", true)!;
        var behavior = typeof(CollectibleBehaviorHandbookTextAndExtraInfo);
        var harmony = new Harmony("okushandbook-detail-test");
        try
        {
            foreach (var (methodName, hookName, argumentField, selectors) in new[]
            {
                ("GetHandbookInfo", "OverviewScan", "InfoArgs", new[] { "OverviewCandidates" }),
                ("addCreatedByInfo", "CreatedScans", "CreatedArgs", new[] { "ProcessingCandidates", "GridCandidates", "IsWorkerGridMatch", "CountClayVoxels", "KnappingRecipes", "ClayRecipes", "SmithingRecipes", "CookingRecipes" }),
                ("addIngredientForInfo", "IngredientScan", "IngredientArgs", new[] { "IngredientCandidates", "KnappingRecipes", "ClayRecipes", "SmithingRecipes", "CookingRecipes", "BarrelRecipes" }),
                ("BuildBarrelRecipesText", "BarrelScan", "BarrelArgs", new[] { "BarrelRecipes" })
            })
            {
                var args = (Type[])type.GetField(argumentField, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                var method = AccessTools.DeclaredMethod(behavior, methodName, args);
                var hook = AccessTools.DeclaredMethod(type, hookName);
                harmony.Patch(method, transpiler: new HarmonyMethod(hook));
                var rewritten = PatchProcessor.GetCurrentInstructions(method);
                foreach (string selector in selectors)
                    if (rewritten.Count(instruction => instruction.Calls(AccessTools.DeclaredMethod(type, selector))) != 1)
                        throw new Exception($"{methodName} did not install exactly one call to {selector}");
            }

            var positions = AccessTools.DeclaredMethod(type, "Positions");
            var groups = new Dictionary<long, int[]> { [-1] = [1, 4, 8], [5] = [0, 4, 10] };
            var matched = (IEnumerable<int>)positions.Invoke(null, [groups, 5L])!;
            var fallback = (IEnumerable<int>)positions.Invoke(null, [groups, 6L])!;
            if (!matched.SequenceEqual(new[] { 0, 1, 4, 8, 10 }) || !fallback.SequenceEqual(groups[-1]))
                throw new Exception("Detail candidates did not preserve vanilla order and uncertain candidates");

            var dependencies = (MethodInfo[])type.GetField("Dependencies", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            if (dependencies.Any(method => method == null))
                throw new Exception("A detail compatibility guard could not resolve its game method.");

            var slideshowArgs = (Type[])type.GetField("SlideshowArgs", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            harmony.Patch(AccessTools.DeclaredMethod(typeof(SlideshowGridRecipeTextComponent), "MatchIngredients", slideshowArgs),
                prefix: new HarmonyMethod(AccessTools.DeclaredMethod(type, "SlideshowPrefix")));

            var profileType = mod.GetType("OkusHandbook.OkusDetailProfile", true)!;
            var profile = Activator.CreateInstance(profileType, [new OkusHandbook.OkusHandbookSystem()])!;
            var installProfile = AccessTools.DeclaredMethod(profileType, "Install");
            try
            {
                installProfile.Invoke(profile, null);
                var hotkey = AccessTools.DeclaredMethod(typeof(ModSystemSurvivalHandbook), "OnSurvivalHandbookHotkey", [typeof(KeyCombination)]);
                if (!Harmony.GetPatchInfo(hotkey).Owners.Contains("okushandbook"))
                    throw new Exception("The actual handbook hotkey did not receive a timing hook.");

                var loadingType = mod.GetType("OkusHandbook.OkusDetailLoading", true)!;
                var loading = Activator.CreateInstance(loadingType, [new OkusHandbook.OkusHandbookSystem()])!;
                harmony.UnpatchAll("okushandbook-detail-test");
                if (Environment.GetEnvironmentVariable("OKUS_TEST_ARL") is { } arlPath)
                    VerifyArlDetail(arlPath, type, dependencies);
                if (Environment.GetEnvironmentVariable("OKUS_TEST_OVERHAUL") is { } path)
                    VerifyOverhaulDetail(path, type, loading, behavior);
                else AccessTools.DeclaredMethod(loadingType, "Install").Invoke(loading, null);

                var mainThread = AccessTools.DeclaredMethod(loadingType, "MainThread");
                var threadTargets = new[]
                {
                    AccessTools.DeclaredMethod(typeof(FrameProfilerUtil), nameof(FrameProfilerUtil.Mark), [typeof(string)]),
                    AccessTools.DeclaredMethod(typeof(FrameProfilerUtil), nameof(FrameProfilerUtil.Mark), [typeof(string), typeof(object)]),
                    AccessTools.DeclaredMethod(typeof(SlideshowGridRecipeTextComponent), "GenerateHover", Type.EmptyTypes)
                };
                foreach (var threadTarget in threadTargets)
                {
                    if (threadTarget == null) throw new Exception("A thread-safety patch target could not be resolved.");
                    if (mainThread == null) throw new Exception("OkusDetailLoading.MainThread could not be resolved.");
                    if (!(Harmony.GetPatchInfo(threadTarget)?.Prefixes.Any(patch =>
                            patch.PatchMethod == mainThread && patch.owner == "okushandbook") ?? false))
                        throw new Exception($"Thread-safety hook missing on {threadTarget.DeclaringType!.Name}.{threadTarget.Name}.");
                }
                Console.WriteLine("PASS thread-safety prefixes attach to both Mark overloads and GenerateHover");

                var opened = AccessTools.DeclaredMethod(typeof(GuiDialogHandbook), nameof(GuiDialogHandbook.OnGuiOpened), []);
                var rewritten = PatchProcessor.GetCurrentInstructions(opened);
                foreach (string selector in new[] { "OpenOverview", "FilterOverview" })
                    if (rewritten.Count(instruction => instruction.Calls(AccessTools.DeclaredMethod(loadingType, selector))) != 1)
                        throw new Exception($"OnGuiOpened did not install exactly one call to {selector}.");
                var infoArgs = (Type[])type.GetField("InfoArgs", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                var info = AccessTools.DeclaredMethod(behavior, "GetHandbookInfo", infoArgs);
                if (!Harmony.GetPatchInfo(info).Prefixes.Any(patch => patch.PatchMethod.Name == "HandbookInfoPrefix"))
                    throw new Exception("The shared handbook detail method did not receive the staged loading hook.");
                var mealCompose = AccessTools.DeclaredMethod(typeof(GuiHandbookMealRecipePage), nameof(GuiHandbookMealRecipePage.ComposePage));
                if (mealCompose == null || !(Harmony.GetPatchInfo(mealCompose)?.Prefixes.Any(patch => patch.PatchMethod.Name == "MealPagePrefix") ?? false))
                    throw new Exception("The meal recipe page did not receive the staged loading hook.");

                var progressiveType = mod.GetType("OkusHandbook.OkusProgressive", true)!;
                var progressive = Activator.CreateInstance(progressiveType, [new OkusHandbook.OkusHandbookSystem()])!;
                AccessTools.DeclaredMethod(progressiveType, "Install").Invoke(progressive, null);
                var composer = AccessTools.DeclaredMethod(typeof(GuiComposer), "Compose", [typeof(bool)]);
                var richCompose = AccessTools.DeclaredMethod(typeof(GuiElementRichtext), "ComposeElements");
                var richRender = AccessTools.DeclaredMethod(typeof(GuiElementRichtext), "RenderInteractiveElements");
                if (!Harmony.GetPatchInfo(composer).Owners.Contains("okushandbook") ||
                    !Harmony.GetPatchInfo(richCompose).Owners.Contains("okushandbook") ||
                    !Harmony.GetPatchInfo(richRender).Owners.Contains("okushandbook"))
                    throw new Exception("The progressive compose hooks did not attach to the installed composer.");
                Console.WriteLine("PASS progressive compose hooks attach without replacing the composer");
            }
            finally { new Harmony("okushandbook").UnpatchAll("okushandbook"); }
            Console.WriteLine("PASS detail patches and profiling hooks apply to the installed game and candidate selection preserves vanilla order");
        }
        finally { harmony.UnpatchAll("okushandbook-detail-test"); }
    }

    static void VerifyOverhaulDetail(string path, Type detail, object loader, Type behavior)
    {
        var assembly = Assembly.LoadFrom(path);
        var integration = assembly.GetType("CombatOverhaul.Integration.HandbookGroupedWeaponPatches", true)!;
        var args = (Type[])detail.GetField("CreatedArgs", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var method = AccessTools.DeclaredMethod(behavior, "addCreatedByInfo", args);
        var overhaul = new Harmony("OverhaulLib:Handbook");
        try
        {
            overhaul.Patch(method, transpiler: new HarmonyMethod(AccessTools.DeclaredMethod(integration, "AddCreatedByInfoTranspiler")));
            new Harmony("okushandbook").Patch(method, transpiler: new HarmonyMethod(AccessTools.DeclaredMethod(detail, "CreatedScans")));
            var loading = loader.GetType();
            AccessTools.DeclaredMethod(loading, "Install").Invoke(loader, null);
            object?[] grouping = [null];
            if (AccessTools.DeclaredMethod(detail, "SupportsCreatedBy").Invoke(null, grouping) is not true || !ReferenceEquals(grouping[0], assembly))
                throw new Exception("The installed Overhaul recipe transpiler was not recognized.");
            var groupedRecipes = detail.GetNestedType("GroupedRecipes", BindingFlags.NonPublic)!;
            if (AccessTools.DeclaredMethod(groupedRecipes, "Resolve").Invoke(null, grouping) == null)
                throw new Exception("Overhaul grouping methods could not be resolved.");
            var pageType = integration.GetNestedType("CyclingWeaponHandbookPage", BindingFlags.NonPublic)!;
            var page = RuntimeHelpers.GetUninitializedObject(pageType);
            if (AccessTools.DeclaredMethod(loading, "IsItemPage").Invoke(null, [page]) is not true)
                throw new Exception("The installed Overhaul item page was not recognized.");
            var rewritten = PatchProcessor.GetCurrentInstructions(method);
            foreach (var selector in new[] { "ProcessingCandidates", "GridCandidates", "IsWorkerGridMatch", "CountClayVoxels" })
                if (rewritten.Count(instruction => instruction.Calls(AccessTools.DeclaredMethod(detail, selector))) != 1)
                    throw new Exception($"{selector} did not survive the Overhaul transpiler.");
            if (!rewritten.Any(instruction => instruction.Calls(AccessTools.DeclaredMethod(integration, "SatisfiesForGroupedHandbookPage"))))
                throw new Exception("Overhaul's grouped matching was lost.");
            Console.WriteLine("PASS installed Overhaul item pages and grouped matching work with Okus hooks");
        }
        finally { overhaul.UnpatchAll("OverhaulLib:Handbook"); }
    }

    static void VerifyArlDetail(string path, Type detail, MethodInfo[] dependencies)
    {
        var assembly = Assembly.LoadFrom(path);
        var arl = new Harmony("attributerenderinglibrary");
        MethodInfo? first = null;
        try
        {
            foreach (var name in new[] { "GetCombustibleProperties", "GetGrindingProperties", "GetCrushingProperties", "GetTransitionableProperties", "GetTags" })
            {
                var target = dependencies.Single(method => method.Name == name);
                first ??= target;
                var type = assembly.GetType($"AttributeRenderingLibrary.HarmonyPatches.Properties.CollectibleObject_{name}_Patch", true)!;
                arl.Patch(target, postfix: new HarmonyMethod(AccessTools.DeclaredMethod(type, "Postfix")));
            }
            var createdArgs = (Type[])detail.GetField("CreatedArgs", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            var created = AccessTools.DeclaredMethod(typeof(CollectibleBehaviorHandbookTextAndExtraInfo), "addCreatedByInfo", createdArgs);
            var createdPatch = assembly.GetType(
                "AttributeRenderingLibrary.HarmonyPatches.Handbook.CollectibleBehaviorHandbookTextAndExtraInfo_addCreatedByInfo_Patch", true)!;
            arl.Patch(created, postfix: new HarmonyMethod(AccessTools.DeclaredMethod(createdPatch, "Postfix")));
            object?[] grouping = [null];
            if (AccessTools.DeclaredMethod(detail, "SupportsCreatedBy")!.Invoke(null, grouping) is not true)
                throw new Exception("The recognized ARL created-by postfix still disabled grid candidate pruning.");
            var drops = AccessTools.DeclaredMethod(typeof(Block), "GetDropsForHandbook", [typeof(ItemStack), typeof(IPlayer)])!;
            var dropsPatch = assembly.GetType(
                "AttributeRenderingLibrary.HarmonyPatches.Handbook.Block_GetDropsForHandbook_Patch", true)!;
            arl.Patch(drops, postfix: new HarmonyMethod(AccessTools.DeclaredMethod(dropsPatch, "Postfix")));
            var redirection = new Harmony("ARL (Ignore this, look at stacktrace instead! in 99.9% cases the crash is not related to ARL)");
            try
            {
                var attributes = AccessTools.PropertyGetter(typeof(ItemStack), nameof(ItemStack.ItemAttributes));
                var redirectionPatch = assembly.GetType(
                    "AttributeRenderingLibrary.HarmonyPatches.AttributeRedirectionPatch", true)!;
                redirection.Patch(attributes, transpiler: new HarmonyMethod(AccessTools.DeclaredMethod(redirectionPatch, "Transpiler")));
            }
            catch { redirection.UnpatchAll("ARL (Ignore this, look at stacktrace instead! in 99.9% cases the crash is not related to ARL)"); throw; }
            var check = AccessTools.DeclaredMethod(detail, "IncompatibleDependency");
            object?[] supplier = [null, null, null, null];
            if (check.Invoke(null, supplier) != null || supplier[3] is not true ||
                !ReferenceEquals(supplier[0], assembly.GetType("AttributeRenderingLibrary.IPropertiesSupplier")))
                throw new Exception("The installed ARL drops/property hooks still disabled the detail indexes.");
            var unknown = new Harmony("unrecognized-property-mod");
            try
            {
                unknown.Patch(first!, prefix: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(Program), nameof(DummyPrefix))));
                if (!ReferenceEquals(check.Invoke(null, supplier), first))
                    throw new Exception("An unrecognized property hook was allowed through the compatibility check.");
            }
            finally { unknown.UnpatchAll("unrecognized-property-mod"); }
            Console.WriteLine("PASS installed ARL property patches leave detail indexes enabled");
        }
        finally
        {
            new Harmony("ARL (Ignore this, look at stacktrace instead! in 99.9% cases the crash is not related to ARL)")
                .UnpatchAll("ARL (Ignore this, look at stacktrace instead! in 99.9% cases the crash is not related to ARL)");
            arl.UnpatchAll("attributerenderinglibrary");
        }
    }


    static void VerifyModuleReport(Assembly mod)
    {
        var system = new OkusHandbook.OkusHandbookSystem();
        var systemType = typeof(OkusHandbook.OkusHandbookSystem);
        var config = (OkusHandbook.OkusHandbookConfig)systemType.GetProperty("Config",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(system)!;
        config.AsyncFiltering = false;
        config.CullHandbookRendering = false;
        string report = (string)systemType.GetMethod("ModuleReport",
            BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(system, null)!;
        foreach (string expected in new[] { "async search: off - AsyncFiltering=false", "render culling: off - CullHandbookRendering=false" })
            if (!report.Contains(expected, StringComparison.Ordinal))
                throw new Exception($"Module report missed '{expected}':\n{report}");

        var filterTarget = AccessTools.DeclaredMethod(typeof(GuiDialogHandbook), nameof(GuiDialogHandbook.FilterItems), Type.EmptyTypes)!;
        var openedTarget = AccessTools.DeclaredMethod(typeof(GuiDialogHandbook), nameof(GuiDialogHandbook.OnGuiOpened), Type.EmptyTypes)!;
        var harmony = new Harmony("hor.performanceoptimizer");
        try
        {
            var prefix = new HarmonyMethod(typeof(Program).GetMethod(nameof(DummyPrefix),
                BindingFlags.Static | BindingFlags.NonPublic)!);
            harmony.Patch(filterTarget, prefix: prefix);
            harmony.Patch(openedTarget, prefix: prefix);
            var dropTarget = AccessTools.DeclaredMethod(typeof(Block), nameof(Block.GetDropsForHandbook), [typeof(ItemStack), typeof(IPlayer)])!;
            harmony.Patch(dropTarget, prefix: prefix);
            Type filterType = mod.GetType("OkusHandbook.OkusFilter", true)!;
            object filter = Activator.CreateInstance(filterType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, new object[] { new OkusHandbook.OkusHandbookSystem() }, null)!;
            string status = (string)filterType.GetMethod("Status", BindingFlags.Instance | BindingFlags.Public)!.Invoke(filter, null)!;
            if (!status.Contains("HoR Performance Optimizer patches GuiDialogHandbook.FilterItems", StringComparison.Ordinal))
                throw new Exception($"Filter status missed the foreign owner: {status}");

            Type loadingType = mod.GetType("OkusHandbook.OkusDetailLoading", true)!;
            object loading = Activator.CreateInstance(loadingType, [new OkusHandbook.OkusHandbookSystem()])!;
            foreach (string field in new[] { "enabled", "overviewEnabled" })
                loadingType.GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(loading, true);
            string staged = (string)loadingType.GetMethod("Status", BindingFlags.Instance | BindingFlags.Public)!.Invoke(loading, null)!;
            string overview = (string)loadingType.GetMethod("OverviewStatus", BindingFlags.Instance | BindingFlags.Public)!.Invoke(loading, null)!;
            if (staged != "on" || !overview.Contains("HoR Performance Optimizer patches OnGuiOpened", StringComparison.Ordinal))
                throw new Exception($"Overview deferral status leaked into staged details: staged={staged}, overview={overview}");
            systemType.GetProperty("DetailLoading", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(system, loading);
            string withOverview = (string)systemType.GetMethod("ModuleReport",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(system, null)!;
            if (!withOverview.Contains("staged details: on", StringComparison.Ordinal) ||
                !withOverview.Contains("hover-H overview: off - HoR Performance Optimizer patches OnGuiOpened", StringComparison.Ordinal))
                throw new Exception($"Module report did not separate staged details from overview deferral:\n{withOverview}");

            Type dropsType = mod.GetType("OkusHandbook.OkusDrops", true)!;
            object harvestGate = dropsType.GetMethod("HarvestGate", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null)!;
            object dropGate = dropsType.GetMethod("DropGate", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null)!;
            bool harvestBlocked = (bool)harvestGate.GetType().GetProperty("Blocked")!.GetValue(harvestGate)!;
            bool dropBlocked = (bool)dropGate.GetType().GetProperty("Blocked")!.GetValue(dropGate)!;
            object? blockedDrop = dropGate.GetType().GetProperty("Method")!.GetValue(dropGate);
            if (harvestBlocked || !dropBlocked || !ReferenceEquals(blockedDrop, dropTarget))
                throw new Exception($"GetDropsForHandbook-only patch blocked harvest: harvest={harvestBlocked}, drop={dropBlocked}");
        }
        finally { harmony.UnpatchAll("hor.performanceoptimizer"); }
        Console.WriteLine("PASS module report separates staged details from hover-H overview");
    }

    static void VerifyWorkerRecipeResolution(Assembly assembly)
    {
        var type = assembly.GetType("OkusHandbook.OkusGridMatch", true)!;
        var stack = type.GetNestedType("StackFacts", BindingFlags.NonPublic)!;
        var returned = type.GetNestedType("Returned", BindingFlags.NonPublic)!;
        var recipe = type.GetNestedType("RecipeFacts", BindingFlags.NonPublic)!;
        var target = Stack(7, 1, group: "item-group");
        var plain = new GridRecipe();
        var grouped = new GridRecipe();
        var byproduct = new GridRecipe();
        var uncertain = new GridRecipe();
        var needsAttributes = new GridRecipe();
        var rows = Array.CreateInstance(recipe, 6);
        rows.SetValue(Row(plain, Stack(7, 0)), 0);
        rows.SetValue(Row(new GridRecipe(), Stack(7, 2)), 1);
        rows.SetValue(Row(uncertain, Stack(8, 0, vanilla: false)), 2);
        rows.SetValue(Row(grouped, Stack(8, 0, group: "item-group")), 3);
        rows.SetValue(Row(byproduct, null, Activator.CreateInstance(returned, [Stack(7, 0), Stack(8, 0)])!), 4);
        rows.SetValue(Row(needsAttributes, Stack(7, 1)), 5);

        var resolve = AccessTools.DeclaredMethod(type, "Resolve");
        var result = Task.Run(() => resolve.Invoke(null, [rows, Enumerable.Range(0, rows.Length), target])!).GetAwaiter().GetResult();
        var confirmed = (HashSet<GridRecipe>)result.GetType().GetProperty("Confirmed")!.GetValue(result)!;
        var candidates = (int[])result.GetType().GetProperty("Candidates")!.GetValue(result)!;
        if (!confirmed.SetEquals([plain, grouped, byproduct]) || !candidates.SequenceEqual(new[] { 0, 2, 3, 4, 5 }))
            throw new Exception("Worker recipe matching lost a match, altered recipe order, or discarded a live match.");
        Console.WriteLine("PASS worker resolves definite grid matches and retains live comparisons");

        object Stack(long key, int? count, bool vanilla = true, string? group = null) =>
            Activator.CreateInstance(stack, [key, count, vanilla, group])!;

        object Row(GridRecipe value, object? output, params object[] byproducts)
        {
            var returns = Array.CreateInstance(returned, byproducts.Length);
            for (int i = 0; i < byproducts.Length; i++) returns.SetValue(byproducts[i], i);
            return Activator.CreateInstance(recipe, [value, output, returns])!;
        }
    }

    static void VerifySearchOwnership(Assembly mod)
    {
        var systemType = typeof(OkusHandbook.OkusHandbookSystem);
        var current = systemType.GetProperty("Current", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        object? previous = current.GetValue(null);
        int mainThread = RuntimeEnv.MainThreadId;
        RuntimeEnv.MainThreadId = Environment.CurrentManagedThreadId;
        try
        {
            var system = new OkusHandbook.OkusHandbookSystem();
            current.SetValue(null, system);
            Type filterType = mod.GetType("OkusHandbook.OkusFilter", true)!;
            object filter = Activator.CreateInstance(filterType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, new object[] { system }, null)!;
            var dialog = (GuiDialogHandbook)RuntimeHelpers.GetUninitializedObject(typeof(GuiDialogHandbook));
            object table = filterType.GetField("states", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(filter)!;
            object state = table.GetType().GetMethod("GetOrCreateValue")!.Invoke(table, new object[] { dialog })!;
            Type stateType = state.GetType();
            void Set(string name, object value) =>
                stateType.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(state, value);
            object Get(string name) =>
                stateType.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(state)!;

            Set("Running", true);
            Set("RunningGeneration", 7L);
            Set("Pending", true);
            filterType.GetField("worldEpoch", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(filter, 0);

            filterType.GetMethod("Invalidate", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(filter, [dialog, false]);
            if (!(bool)Get("Running"))
                throw new Exception("invalidate released search ownership before the worker completed");

            filterType.GetMethod("Abandon", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(filter, [dialog, state, 6L, 0, null]);
            if (!(bool)Get("Running"))
                throw new Exception("stale completion released a newer search");

            Set("Pending", false);
            filterType.GetMethod("Abandon", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(filter, [dialog, state, 7L, 0, null]);
            if ((bool)Get("Running"))
                throw new Exception("completed search never released ownership");

            Console.WriteLine("PASS search ownership survives invalidation and rejects stale completion");
        }
        finally
        {
            current.SetValue(null, previous);
            RuntimeEnv.MainThreadId = mainThread;
        }
    }

    static void VerifySnapshotCapture(Assembly mod)
    {
        var filterType = mod.GetType("OkusHandbook.OkusFilter", true)!;
        var filter = Activator.CreateInstance(filterType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [new OkusHandbook.OkusHandbookSystem()], null)!;
        var dialog = (GuiDialogHandbook)RuntimeHelpers.GetUninitializedObject(typeof(GuiDialogHandbook));
        var pages = new List<GuiHandbookPage>();
        typeof(GuiDialogHandbook).GetField("allHandbookPages", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(dialog, pages);
        object table = filterType.GetField("states", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(filter)!;
        object state = table.GetType().GetMethod("GetOrCreateValue")!.Invoke(table, [dialog])!;
        var stateType = state.GetType();
        var input = (System.Collections.IList)stateType.GetField("Input",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(state)!;
        var snapshot = filterType.GetMethod("Snapshot", BindingFlags.Instance | BindingFlags.NonPublic)!;
        string TextAt(int index) =>
            (string)input[index]!.GetType().GetProperty("Text")!.GetValue(input[index])!;

        GuiHandbookTextPage Page(string code, string text)
        {
            var page = (GuiHandbookTextPage)RuntimeHelpers.GetUninitializedObject(typeof(GuiHandbookTextPage));
            page.pageCode = code;
            page.categoryCode = "guide";
            page.Title = text;
            page.Text = text;
            return page;
        }

        var one = Page("one", "one");
        var two = Page("two", "two");
        pages.Add(one);
        pages.Add(two);
        snapshot.Invoke(filter, [dialog, null, state]);
        if (input.Count != 2 || TextAt(0) != "one" || TextAt(1) != "two")
            throw new Exception("initial search snapshot did not capture both pages");

        one.Text = "changed-one";
        pages.Add(Page("three", "three"));
        snapshot.Invoke(filter, [dialog, null, state]);
        if (input.Count != 3 || TextAt(0) != "changed-one" || TextAt(2) != "three")
            throw new Exception("search snapshot kept a stale page after the list grew");

        pages.RemoveAt(0);
        two.Text = "changed-two";
        snapshot.Invoke(filter, [dialog, null, state]);
        if (input.Count != 2 || TextAt(0) != "changed-two" || TextAt(1) != "three")
            throw new Exception("search snapshot did not recapture after a removal");
        Console.WriteLine("PASS search snapshots recapture changed pages and removals");
    }

    static void VerifyTextureFlushBudget(Assembly mod)
    {
        var deferralType = mod.GetType("OkusHandbook.OkusTextureDeferral", true)!;
        var ownerType = deferralType.GetNestedType("Owner", BindingFlags.NonPublic)!;
        var deferredType = deferralType.GetNestedType("Deferred", BindingFlags.NonPublic)!;
        var systemType = typeof(OkusHandbook.OkusHandbookSystem);
        var current = systemType.GetProperty("Current", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        object? previous = current.GetValue(null);
        int mainThread = RuntimeEnv.MainThreadId;
        RuntimeEnv.MainThreadId = Environment.CurrentManagedThreadId;
        current.SetValue(null, new OkusHandbook.OkusHandbookSystem());
        var discard = deferralType.GetMethod("Discard", BindingFlags.Static | BindingFlags.Public)!;
        object? owner = null;
        try
        {
            owner = Activator.CreateInstance(ownerType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, null, null)!;
            var enqueue = ownerType.GetMethod("Enqueue", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
            var count = ownerType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
            var flush = deferralType.GetMethod("Flush", BindingFlags.Static | BindingFlags.Public)!;
            var fake = typeof(Program).GetMethod(nameof(FakeTexture), BindingFlags.Static | BindingFlags.NonPublic)!;
            for (int i = 0; i < 20; i++)
            {
                var placeholder = (LoadedTexture)RuntimeHelpers.GetUninitializedObject(typeof(LoadedTexture));
                var deferred = Activator.CreateInstance(deferredType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null, [null, fake, Array.Empty<object>(), placeholder], null)!;
                if (!(bool)enqueue.Invoke(owner, [deferred])!)
                    throw new Exception("deferred texture owner rejected an upload");
            }
            if ((int)count.GetValue(owner)! != 20)
                throw new Exception("deferred texture owner lost queued uploads");
            textureGenerations = 0;
            if ((int)flush.Invoke(null, [owner, 8])! != 12 || textureGenerations != 8)
                throw new Exception("first bounded texture flush did not stop at eight uploads");
            if ((int)flush.Invoke(null, [owner, 8])! != 4 || textureGenerations != 16)
                throw new Exception("second bounded texture flush did not stop at eight uploads");
            if ((int)flush.Invoke(null, [owner, 8])! != 0 || textureGenerations != 20)
                throw new Exception("final bounded texture flush did not drain the queue");
            Console.WriteLine("PASS deferred texture flushes advance in bounded batches");
        }
        finally
        {
            if (owner != null) discard.Invoke(null, [owner]);
            current.SetValue(null, previous);
            RuntimeEnv.MainThreadId = mainThread;
        }
    }

    static void VerifyPageStagingState(Assembly mod)
    {
        Type batchType = mod.GetType("OkusHandbook.OkusPageBatch", true)!;
        object batch = Activator.CreateInstance(batchType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, new object[] { new OkusHandbook.OkusHandbookSystem() }, null)!;
        var dialog = (GuiDialogHandbook)RuntimeHelpers.GetUninitializedObject(typeof(GuiDialogHandbook));
        object table = batchType.GetField("states", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(batch)!;
        object state = table.GetType().GetMethod("GetOrCreateValue")!.Invoke(table, new object[] { dialog })!;
        Type stateType = state.GetType();
        void Set(string name, bool value) =>
            stateType.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(state, value);
        MethodInfo isStaging = batchType.GetMethod("IsStaging", BindingFlags.Instance | BindingFlags.NonPublic)!;

        Set("StagingDone", true);
        Set("Finished", false);
        Set("Aborted", false);
        if (!(bool)isStaging.Invoke(batch, new object[] { dialog })!)
            throw new Exception("queued chunks after the producer finished were not treated as staging");

        Set("Finished", true);
        if ((bool)isStaging.Invoke(batch, new object[] { dialog })!)
            throw new Exception("finished batch still reported staging");

        Set("Finished", false);
        Set("Aborted", true);
        if ((bool)isStaging.Invoke(batch, new object[] { dialog })!)
            throw new Exception("aborted batch still reported staging");

        Set("Aborted", false);
        Set("StagingDone", false);
        Set("LoadingCleared", true);
        batchType.GetField("worldGeneration", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, 0L);
        stateType.GetField("LastFilter", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(
            state, System.Diagnostics.Stopwatch.GetTimestamp());
        var chunks = stateType.GetField("Chunks", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(state)!;
        chunks.GetType().GetMethod("Enqueue")!.Invoke(chunks, new object?[] { null });

        var harmony = new Harmony("okushandbook-phase-test");
        try
        {
            var filter = AccessTools.DeclaredMethod(typeof(GuiDialogHandbook), nameof(GuiDialogHandbook.FilterItems), Type.EmptyTypes);
            harmony.Patch(filter, prefix: new HarmonyMethod(typeof(Program).GetMethod(
                nameof(CountPhaseFilter), BindingFlags.Static | BindingFlags.NonPublic)!));
            phaseFilterCalls = 0;
            batchType.GetMethod("Pump", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(batch, new object?[] { dialog, state, 0L });
            if (phaseFilterCalls != 1)
                throw new Exception($"a page phase marker produced {phaseFilterCalls} filters, expected 1");
        }
        finally { harmony.UnpatchAll("okushandbook-phase-test"); }

        Console.WriteLine("PASS page staging covers queued chunks until finish and phase markers filter");
    }

    static void VerifyLateDisposal(Assembly mod)
    {
        Type type = mod.GetType("OkusHandbook.OkusDetailLoading", true)!;
        MethodInfo later = type.GetMethod("DisposeLater", BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(typeof(int));
        int value = 0, calls = 0;
        Action<Action> dispatch = action => action();
        Action<int> dispose = v => { value = v; Interlocked.Increment(ref calls); };

        var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        later.Invoke(null, [pending.Task, dispatch, dispose]);
        if (calls != 0) throw new Exception("late disposal ran before the task completed");
        pending.SetResult(7);
        if (!SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 1, 2000))
            throw new Exception("late successful result was not disposed");
        if (value != 7) throw new Exception("late disposal used the wrong result");

        calls = 0;
        later.Invoke(null, [Task.FromResult(9), dispatch, dispose]);
        if (calls != 1 || value != 9)
            throw new Exception("already-completed result was not disposed once");

        Console.WriteLine("PASS late disposal handles completions at any point");
    }

    static void VerifyDetailOpenGuard(Assembly mod)
    {
        var systemType = typeof(OkusHandbook.OkusHandbookSystem);
        var current = systemType.GetProperty("Current", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        object? previous = current.GetValue(null);
        int mainThread = RuntimeEnv.MainThreadId;
        RuntimeEnv.MainThreadId = Environment.CurrentManagedThreadId;
        try
        {
            var system = new OkusHandbook.OkusHandbookSystem();
            current.SetValue(null, system);
            Type loadingType = mod.GetType("OkusHandbook.OkusDetailLoading", true)!;
            object loading = Activator.CreateInstance(loadingType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, new object[] { system }, null)!;
            systemType.GetProperty("DetailLoading", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                .SetValue(system, loading);
            loadingType.GetField("itemHotkey", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(loading, true);
            loadingType.GetField("enabled", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(loading, true);

            var dialog = (GuiDialogHandbook)RuntimeHelpers.GetUninitializedObject(typeof(GuiDialogHandbook));
            typeof(GuiDialogHandbook).GetField("pageNumberByPageCode", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                .SetValue(dialog, new Dictionary<string, int> { ["published"] = 0 });
            typeof(GuiDialogHandbook).GetField("loadingPagesAsync", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                .SetValue(dialog, true);

            MethodInfo prefix = loadingType.GetMethod("OpenDetailPrefix", BindingFlags.Static | BindingFlags.NonPublic)!;
            if ((bool)prefix.Invoke(null, [dialog, "published"])! == false)
                throw new Exception("loading guard blocked an already published page");
            if ((bool)prefix.Invoke(null, [dialog, "missing"])!)
                throw new Exception("loading guard allowed an unpublished page during loading");
            Console.WriteLine("PASS loading guard only blocks unpublished pages");
        }
        finally
        {
            current.SetValue(null, previous);
            RuntimeEnv.MainThreadId = mainThread;
        }
    }

    static void VerifyWorkerCancellation(Assembly mod)
    {
        Type workType = mod.GetType("OkusHandbook.OkusWork", true)!;
        Type laneType = mod.GetType("OkusHandbook.OkusLane", true)!;
        object search = Enum.Parse(laneType, "Search");
        MethodInfo run = workType.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .First(m => m.Name == "Run" && m.IsGenericMethodDefinition && m.GetParameters().Length == 3
                && m.GetParameters()[1].ParameterType.IsGenericType
                && m.GetParameters()[1].ParameterType.GetGenericTypeDefinition() == typeof(System.Func<,>))
            .MakeGenericMethod(typeof(int));
        var queue = workType.GetProperty("QueueDepth", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        long before = (long)queue.GetValue(null)!;
        System.Func<CancellationToken, int> body = _ => 1;

        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            var task = (Task<int>)run.Invoke(null, [search, body, canceled.Token])!;
            try { task.GetAwaiter().GetResult(); throw new Exception("pre-canceled work completed"); }
            catch (OperationCanceledException) { }
            if ((long)queue.GetValue(null)! != before)
                throw new Exception("pre-canceled work changed the queue count");
        }

        var normal = (Task<int>)run.Invoke(null, [search, body, CancellationToken.None])!;
        if (normal.GetAwaiter().GetResult() != 1)
            throw new Exception("worker did not run after a pre-canceled job");
        Console.WriteLine("PASS pre-canceled work leaves the queue intact");
    }

    static void VerifyRecipeRegistry(Assembly assembly)
    {
        var type = assembly.GetType("OkusHandbook.OkusRecipeLookup", true)!;
        var facts = type.GetNestedType("Facts", BindingFlags.NonPublic)!;
        var source = type.GetNestedType("Source`1", BindingFlags.NonPublic)!.MakeGenericType(typeof(CookingRecipe));
        var row = type.GetNestedType("SourceFacts`1", BindingFlags.NonPublic)!.MakeGenericType(typeof(CookingRecipe));
        List<CookingRecipe> recipes = [new(), new(), new()];
        var capture = Activator.CreateInstance(source, [recipes, null])!;
        var data = (Array)source.GetField("facts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(capture)!;
        data.SetValue(Activator.CreateInstance(row, [recipes[0], Activator.CreateInstance(facts, [3L, false, new long[] { 3 }])]), 0);
        data.SetValue(Activator.CreateInstance(row, [recipes[1], Activator.CreateInstance(facts, [4L, false, new long[] { -2 }])]), 1);
        data.SetValue(Activator.CreateInstance(row, [recipes[2], Activator.CreateInstance(facts, [null, true, null])]), 2);

        var (matches, customMatches) = Task.Run(() =>
        {
            AccessTools.DeclaredMethod(source, "Index").Invoke(capture, null);
            var resolve = AccessTools.DeclaredMethod(source, "Resolve");
            return (resolve.Invoke(capture, [4L, -2L, false])!, resolve.Invoke(capture, [4L, -2L, true])!);
        }).GetAwaiter().GetResult();
        var select = AccessTools.DeclaredMethod(matches.GetType(), "Select");
        var outputs = (List<CookingRecipe>)select.Invoke(matches, [recipes, false])!;
        var inputs = (List<CookingRecipe>)select.Invoke(matches, [recipes, true])!;
        var customInputs = (List<CookingRecipe>)select.Invoke(customMatches, [recipes, true])!;
        if (!outputs.SequenceEqual(new[] { recipes[1], recipes[2] }) || !inputs.SequenceEqual(outputs) || !customInputs.SequenceEqual(recipes))
            throw new Exception("Recipe registry lost eligible recipes or changed their order.");
        recipes.Add(new CookingRecipe());
        if (!ReferenceEquals(select.Invoke(matches, [recipes, false]), recipes))
            throw new Exception("A modified recipe registry did not fall back to the live list.");
        Console.WriteLine("PASS worker recipe registry preserves exact, wildcard, and live candidates");
    }
}
