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
    internal OkusCorpus? Corpus { get; private set; }
    internal OkusDrops? Drops { get; private set; }
    internal OkusDetail? Detail { get; private set; }
    internal OkusDetailProfile? DetailProfile { get; private set; }
    internal OkusDetailLoading? DetailLoading { get; private set; }
    internal OkusProgressive? Progressive { get; private set; }
    internal OkusCulling? Culling { get; private set; }
    internal bool OnMainThread => Environment.CurrentManagedThreadId == RuntimeEnv.MainThreadId;

    public override bool ShouldLoad(EnumAppSide forSide) => forSide == EnumAppSide.Client;

    public override void StartClientSide(ICoreClientAPI api)
    {
        Api = api;
        Current = this;
        LoadConfig();
        api.Event.LeaveWorld += LeaveWorld;
        if (Config.PersistentCaching) TrySetup("static guide cache", () => (Corpus = new(this)).Install());
        if (Config.AsyncFiltering) TrySetup("async search", () => (Filter = new(this)).Install());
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
        cmd.BeginSubCommand("detail").WithDescription("Show main-thread detail timings and index status").HandleWith(_ =>
        {
            string report = $"{DetailProfile?.Stats() ?? "detail timings unavailable"}\n" +
                $"{Detail?.Stats() ?? "detail indexing off"}\n{DetailLoading?.Stats() ?? "staged details off"}\n" +
                $"{Progressive?.Stats() ?? "progressive compose off"}\n" +
                $"{Culling?.Stats() ?? "render culling off"}";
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
        catch (Exception ex) { Warn($"could not initialize {feature}", ex); }
    }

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
