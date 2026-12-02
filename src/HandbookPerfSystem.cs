using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace HandbookPerf;

public sealed class HandbookPerfConfig
{
    public bool AsyncFiltering { get; set; } = true;
    public bool BatchFiltering { get; set; } = true;
    public int BatchSize { get; set; } = 512;
    public bool PersistentCaching { get; set; } = true;
    public bool ReverseIndexing { get; set; } = true;
    public bool DebugLogging { get; set; } = false;
}

public sealed class HandbookPerfSystem : ModSystem
{
    internal const string Id = "handbookperf";
    private const string ConfigFile = Id + ".json";
    private readonly Harmony harmony = new(Id);
    internal static HandbookPerfSystem? Current { get; private set; }
    internal ICoreClientAPI Api { get; private set; } = null!;
    internal HandbookPerfConfig Config { get; private set; } = new();
    internal HandbookFilter? Filter { get; private set; }
    internal StaticCorpus? Corpus { get; private set; }
    internal HandbookDrops? Drops { get; private set; }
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
        TrySetup("chat command", RegisterCommand);
    }

    private void LoadConfig()
    {
        try
        {
            var config = Api.LoadModConfig<HandbookPerfConfig>(ConfigFile);
            if (config == null) Api.StoreModConfig(Config, ConfigFile);
            else Config = config;
        }
        catch (Exception ex)
        {
            Warn("could not read or write the config; using defaults", ex);
        }
        Config.BatchSize = Math.Clamp(Config.BatchSize, 1, 8192);
    }

    private void RegisterCommand()
    {
        var cmd = Api.ChatCommands.Create(Id).WithDescription("Handbook Perf timings and cache statistics")
            .HandleWith(_ => TextCommandResult.Success($"{Filter?.Stats() ?? "async filtering off"}; {Corpus?.Stats() ?? "persistent cache off"}; {Drops?.Stats() ?? "reverse lookups off"}"));
        cmd.BeginSubCommand("reset").WithDescription("Clear Handbook Perf caches").HandleWith(_ =>
        {
            Corpus?.Reset();
            Drops?.Reset();
            return TextCommandResult.Success("Handbook Perf caches cleared.");
        }).EndSubCommand();
        cmd.BeginSubCommand("rebuild-cache").WithDescription("Rebuild the static cache and refresh session indexes on next use").HandleWith(_ =>
        {
            Corpus?.Reset();
            Corpus?.Load();
            Drops?.Reset();
            return TextCommandResult.Success(Corpus?.Stats() ?? "Persistent caching is off; session indexes cleared.");
        }).EndSubCommand();
        cmd.BeginSubCommand("benchmark").WithDescription("Compare vanilla and optimized search on up to 4,000 live pages").HandleWith(_ =>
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
        Corpus?.Forget();
    }

    internal bool Patch(Type targetType, string method, Type[] args, Type hooks, string? prefix = null, string? postfix = null, string? finalizer = null, int priority = Priority.Last)
    {
        try
        {
            var target = AccessTools.DeclaredMethod(targetType, method, args) ?? throw new MissingMethodException(targetType.FullName, method);
            harmony.Patch(target, Hook(prefix), Hook(postfix), finalizer: Hook(finalizer));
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
        if (Config.DebugLogging) Api.Logger.Notification($"[Handbook Perf] {message}");
    }

    internal void Warn(string message, Exception error) => Api.Logger.Warning($"[Handbook Perf] {message}: {(Config.DebugLogging ? error.ToString() : error.Message)}");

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
