using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace OkusHandbook;

public sealed class OkusHandbookConfig
{
    public bool AsyncFiltering { get; set; } = true;
    public bool BatchFiltering { get; set; } = true;
    public int BatchSize { get; set; } = 512;
    public bool BatchPageLoading { get; set; } = true;
    public int PageBatchSize { get; set; } = 512;
    public int WorkerBudget { get; set; }
    public int DetailFrameBudgetMs { get; set; } = 4;
    public int InlineDetailBudgetMs { get; set; } = 8;
    public int ProgressiveFrameBudgetMs { get; set; } = 2;
    public bool PersistentCaching { get; set; } = true;
    public bool ReverseIndexing { get; set; } = true;
    public bool AsyncDetailGeneration { get; set; } = true;
    public bool BatchDetailGeneration { get; set; } = true;
    public int DetailBatchSize { get; set; } = 512;
    public bool CacheDetailData { get; set; } = true;
    public bool MealRecipeCache { get; set; } = true;
    public bool CullHandbookRendering { get; set; } = true;
    public int MealIngredientDisplayLimit { get; set; } = 24;
    public bool AsyncDetailSections { get; set; } = true;
    public int DetailSectionLimit { get; set; } = 200;
    public bool ExperimentalProgressiveCompose { get; set; } = false;
    public int ProgressiveComposeBatchSize { get; set; } = 64;
    public bool DebugLogging { get; set; } = false;
    public string DetailOptimizer { get; set; } = "okus";
}

public sealed class OkusHandbookSystem : ModSystem
{
    internal const string Id = "okushandbook";
    private const string CommandName = "okus";
    private const string ConfigFile = Id + ".json";
    private readonly Harmony harmony = new(Id);
    internal static OkusHandbookSystem? Current { get; private set; }
    internal ICoreClientAPI Api { get; private set; } = null!;
    internal OkusHandbookConfig Config { get; private set; } = new();
    internal OkusFilter? Filter { get; private set; }
    internal OkusPageBatch? PageBatch { get; private set; }
    internal OkusCorpus? Corpus { get; private set; }
    internal OkusDrops? Drops { get; private set; }
    internal OkusDetail? Detail { get; private set; }
    internal OkusDetailProfile? DetailProfile { get; private set; }
    internal OkusDetailLoading? DetailLoading { get; private set; }
    internal OkusProgressive? Progressive { get; private set; }
    internal OkusCulling? Culling { get; private set; }
    internal bool OnMainThread => Environment.CurrentManagedThreadId == RuntimeEnv.MainThreadId;
    private readonly Dictionary<string, string> setupFailures = new(StringComparer.OrdinalIgnoreCase);

    public override bool ShouldLoad(EnumAppSide forSide) => forSide == EnumAppSide.Client;

    public override void StartClientSide(ICoreClientAPI api)
    {
        Api = api;
        Current = this;
        LoadConfig();
        OkusWork.Configure(Config.WorkerBudget);
        api.Event.LeaveWorld += LeaveWorld;
        if (Config.PersistentCaching) TrySetup("static guide cache", () => (Corpus = new(this)).Install());
        if (Config.AsyncFiltering) TrySetup("async search", () => (Filter = new(this)).Install());
        TrySetup("batch page loading", () => (PageBatch = new(this)).Install());
        if (Config.ReverseIndexing) TrySetup("reverse lookups", () => (Drops = new(this)).Install());
        TrySetup("detail timings", () => (DetailProfile = new(this)).Install());
        if (Config.ReverseIndexing && Config.DetailOptimizer == "okus")
            TrySetup("detail indexes", () => (Detail = new(this)).Install());
        if (Config.AsyncDetailGeneration && Config.DetailOptimizer == "okus")
            TrySetup("staged detail loading", () => (DetailLoading = new(this)).Install());
        if (Config.ExperimentalProgressiveCompose)
            TrySetup("progressive detail compose", () => (Progressive = new(this)).Install());
        if (Config.CullHandbookRendering)
            TrySetup("handbook render culling", () => (Culling = new(this)).Install());
        TrySetup("meal ingredient display cap", () => new OkusMealPage(this).Install());
        TrySetup("chat command", RegisterCommand);
    }

    private void LoadConfig()
    {
        try
        {
            var config = Api.LoadModConfig<OkusHandbookConfig>(ConfigFile);
            if (config == null) Api.StoreModConfig(Config, ConfigFile);
            else Config = config;
        }
        catch (Exception ex)
        {
            Warn("could not read or write the config; using defaults", ex);
        }
        Config.BatchSize = Math.Clamp(Config.BatchSize, 1, 8192);
        Config.PageBatchSize = Math.Clamp(Config.PageBatchSize, 64, 4096);
        Config.WorkerBudget = Math.Clamp(Config.WorkerBudget, 0, 8);
        Config.DetailFrameBudgetMs = Math.Clamp(Config.DetailFrameBudgetMs, 1, 16);
        Config.InlineDetailBudgetMs = Math.Clamp(Config.InlineDetailBudgetMs, 2, 32);
        Config.ProgressiveFrameBudgetMs = Math.Clamp(Config.ProgressiveFrameBudgetMs, 1, 16);
        Config.DetailBatchSize = Math.Clamp(Config.DetailBatchSize, 1, 8192);
        Config.ProgressiveComposeBatchSize = Math.Clamp(Config.ProgressiveComposeBatchSize, 1, 4096);
        Config.MealIngredientDisplayLimit = Math.Clamp(Config.MealIngredientDisplayLimit, 0, 4096);
        Config.DetailSectionLimit = Math.Clamp(Config.DetailSectionLimit, 0, 4096);
        Config.DetailOptimizer = string.Equals(Config.DetailOptimizer, "optitime", StringComparison.OrdinalIgnoreCase) ? "optitime" : "okus";
    }

    private void RegisterCommand()
    {
        var cmd = Api.ChatCommands.Create(CommandName).WithDescription("Okus Handbook timings and cache statistics")
            .HandleWith(_ => TextCommandResult.Success($"{Filter?.Stats() ?? "async filtering off"}; {Corpus?.Stats() ?? "persistent cache off"}; {Drops?.Stats() ?? "reverse lookups off"}"));
        cmd.BeginSubCommand("reset").WithDescription("Clear Okus Handbook caches").HandleWith(_ =>
        {
            Corpus?.Reset();
            Drops?.Reset();
            Detail?.Reset(rebuild: true, clearDisk: true);
            return TextCommandResult.Success("Okus Handbook caches cleared.");
        }).EndSubCommand();
        cmd.BeginSubCommand("rebuild-cache").WithDescription("Rebuild the static cache and refresh session indexes on next use").HandleWith(_ =>
        {
            Corpus?.Reset();
            Corpus?.Load();
            Drops?.Reset();
            Detail?.Reset(rebuild: true, clearDisk: true);
            return TextCommandResult.Success(Corpus?.Stats() ?? "Persistent caching is off; session indexes cleared.");
        }).EndSubCommand();
        cmd.BeginSubCommand("modules").WithDescription("Show enabled modules and why any are off").HandleWith(_ =>
        {
            string report = ModuleReport();
            Api.Logger.Notification($"[Okus Handbook] {report}");
            return TextCommandResult.Success(report);
        }).EndSubCommand();
        cmd.BeginSubCommand("detail").WithDescription("Show main-thread detail timings and index status").HandleWith(_ =>
        {
            string report = $"{DetailProfile?.Stats() ?? "detail timings unavailable"}\n" +
                $"{Detail?.Stats() ?? "detail indexing off"}\n{DetailLoading?.Stats() ?? "staged details off"}\n" +
                $"{Progressive?.Stats() ?? "progressive compose off"}\n" +
                $"{Culling?.Stats() ?? "render culling off"}\n{OkusWork.Stats()}";
            Api.Logger.Notification($"[Okus Handbook] {report}");
            return TextCommandResult.Success(report);
        }).EndSubCommand();
        cmd.BeginSubCommand("reset-stats").WithDescription("Reset search and detail timing counters").HandleWith(_ =>
        {
            Filter?.ResetStats();
            DetailProfile?.Reset();
            DetailLoading?.ResetStats();
            Progressive?.ResetStats();
            Culling?.ResetStats();
            return TextCommandResult.Success("Handbook timing counters reset.");
        }).EndSubCommand();
        cmd.BeginSubCommand("benchmark").WithDescription("Compare vanilla and Okus search on up to 4,000 live pages").HandleWith(_ =>
        {
            try { return TextCommandResult.Success(Filter?.Benchmark() ?? "Enable async filtering to use the benchmark."); }
            catch (Exception ex)
            {
                Warn("benchmark could not run", ex);
                return TextCommandResult.Error("Benchmark could not run; see the client log.");
            }
        }).EndSubCommand();
    }

    private void LeaveWorld()
    {
        OkusWork.Reset();
        OkusTextureDeferral.Clear();
        PageBatch?.LeaveWorld();
        Filter?.LeaveWorld();
        Drops?.Reset();
        DetailLoading?.LeaveWorld();
        Progressive?.LeaveWorld();
        Detail?.Reset();
        Corpus?.Forget();
        OkusMealPage.ResetExpansion();
    }

    internal bool Patch(Type targetType, string method, Type[] args, Type hooks, string? prefix = null, string? postfix = null, string? finalizer = null, int priority = Priority.Last, string? transpiler = null)
    {
        try
        {
            var target = AccessTools.DeclaredMethod(targetType, method, args) ?? throw new MissingMethodException(targetType.FullName, method);
            harmony.Patch(target, Hook(prefix), Hook(postfix), Hook(transpiler), Hook(finalizer));
            Debug($"patched {targetType.Name}.{method}");
            return true;
        }
        catch (Exception ex)
        {
            Warn($"skipped patch {targetType.Name}.{method}", ex);
            return false;
        }

        HarmonyMethod? Hook(string? name) => name == null ? null : new HarmonyMethod(
            AccessTools.DeclaredMethod(hooks, name) ?? throw new MissingMethodException(hooks.FullName, name), priority);
    }

    internal static bool HasForeignPatches(MethodBase method)
    {
        var patches = Harmony.GetPatchInfo(method);
        if (patches == null) return false;
        foreach (string owner in patches.Owners)
        {
            if (owner != Id) return true;
        }
        return false;
    }

    private void TrySetup(string feature, Action start)
    {
        try { start(); }
        catch (Exception ex)
        {
            setupFailures[feature] = ex.Message;
            Warn($"could not initialize {feature}", ex);
        }
    }

    internal string ModuleReport()
    {
        var lines = new List<string> { "Okus modules:" };
        Add("async search", Config.AsyncFiltering ? null : "AsyncFiltering=false", "async search", () => Filter?.Status());
        Add("batch page loading", Config.BatchPageLoading ? null : "BatchPageLoading=false", "batch page loading", () => PageBatch?.Status());
        Add("static guide cache", Config.PersistentCaching ? null : "PersistentCaching=false", "static guide cache", () => Corpus == null ? null : "on");
        Add("reverse lookups", Config.ReverseIndexing ? null : "ReverseIndexing=false", "reverse lookups", DropsStatus);
        Add("detail index", DetailOff(), "detail indexes", () => Detail?.Status());
        Add("staged details", StagedOff(), "staged detail loading", () => DetailLoading?.Status());
        Add("hover-H overview", StagedOff(), "staged detail loading", () => DetailLoading?.OverviewStatus());
        Add("progressive compose", Config.ExperimentalProgressiveCompose ? null : "ExperimentalProgressiveCompose=false",
            "progressive detail compose", () => Progressive == null ? null : "on");
        Add("render culling", Config.CullHandbookRendering ? null : "CullHandbookRendering=false",
            "handbook render culling", () => Culling == null ? null : "on");
        Add("meal ingredient cap", Config.MealIngredientDisplayLimit > 0 ? null : "MealIngredientDisplayLimit=0",
            "meal ingredient display cap", () => $"on (limit {Config.MealIngredientDisplayLimit})");
        Add("meal recipe cache", MealCacheOff(), "detail indexes", () => OkusDetail.MealStatus());
        return string.Join("\n", lines);

        void Add(string name, string? off, string feature, Func<string?> status)
        {
            if (off != null)
            {
                lines.Add($"  {name}: off - {off}");
                return;
            }
            if (setupFailures.TryGetValue(feature, out string? error))
            {
                lines.Add($"  {name}: off - install failed: {error}");
                return;
            }
            lines.Add($"  {name}: {status() ?? "off - not installed"}");
        }

        string? DetailOff()
        {
            if (!Config.ReverseIndexing) return "ReverseIndexing=false";
            return Config.DetailOptimizer == "okus" ? null : "DetailOptimizer=optitime";
        }

        string? StagedOff()
        {
            if (Config.DetailOptimizer != "okus") return "DetailOptimizer=optitime";
            return Config.AsyncDetailGeneration ? null : "AsyncDetailGeneration=false";
        }

        string? MealCacheOff()
        {
            if (!Config.MealRecipeCache) return "MealRecipeCache=false";
            return Detail == null ? "detail index off" : null;
        }

        string? DropsStatus()
        {
            if (Drops == null) return null;
            if (!Drops.IsEnabled) return "off - " + (Drops.DisabledReason ?? "not installed");
            var harvest = OkusDrops.HarvestGate();
            if (harvest.Method is { } method) return $"off - {ForeignOwners(method)} patches {harvest.Reason}";
            if (harvest.Reason is { } reason) return "off - " + reason;
            var drop = OkusDrops.DropGate();
            if (drop.Method is { } dropMethod) return $"on (drop cache off - {ForeignOwners(dropMethod)} patches {drop.Reason})";
            if (drop.Reason is { } dropReason) return "on (drop cache off - " + dropReason + ")";
            if (Drops.DropCacheFailed) return "on (drop cache off after error)";
            return Drops.PartialReason is { } partial ? "on (" + partial + ")" : "on";
        }
    }

    internal static string ForeignOwners(MethodBase? method)
    {
        var patches = method == null ? null : Harmony.GetPatchInfo(method);
        if (patches == null) return "unknown";
        string[] owners = patches.Owners.Where(owner => owner != Id).Distinct().Select(OwnerName).ToArray();
        return owners.Length == 0 ? "unknown" : string.Join(", ", owners);
    }

    private static string OwnerName(string owner) => owner switch
    {
        "hor.performanceoptimizer" => "HoR Performance Optimizer",
        "attributerenderinglibrary" => "Attribute Rendering Library",
        "com.jakecool19.efrecipes.cookingoverhaul" => "A Culinary Artillery",
        "astroshandbookloadingfix" => "Astro's Handbook Loading Fix",
        "com.zaldaryon.optitime" => "OptiTime",
        _ => owner
    };

    internal void Debug(string message)
    {
        if (Config.DebugLogging) Api.Logger.Notification($"[Okus Handbook] {message}");
    }

    internal void Warn(string message, Exception error) => Api.Logger.Warning($"[Okus Handbook] {message}: {(Config.DebugLogging ? error.ToString() : error.Message)}");

    public override void Dispose()
    {
        if (ReferenceEquals(Current, this)) Current = null;
        if (Api != null)
        {
            Api.Event.LeaveWorld -= LeaveWorld;
            LeaveWorld();
            TrySetup("unpatch", () => harmony.UnpatchAll(Id));
        }
        base.Dispose();
    }
}
