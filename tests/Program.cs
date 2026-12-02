using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using HarmonyLib;
using Vintagestory.API.Client;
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

    static int Main()
    {
        try
        {
            var mod = typeof(HandbookPerf.HandbookPerfSystem).Assembly;
            Type corpusType = mod.GetType("HandbookPerf.StaticCorpus", true)!;
            Type guideType = corpusType.GetNestedType("Guide", BindingFlags.NonPublic)!;
            var system = new HandbookPerf.HandbookPerfSystem();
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

            MethodInfo hasForeign = typeof(HandbookPerf.HandbookPerfSystem).GetMethod("HasForeignPatches",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
            MethodInfo dummy = typeof(Program).GetMethod(nameof(Dummy), BindingFlags.Static | BindingFlags.NonPublic)!;
            MethodInfo prefix = typeof(Program).GetMethod(nameof(DummyPrefix), BindingFlags.Static | BindingFlags.NonPublic)!;
            new Harmony("handbookperf").Patch(dummy, new HarmonyMethod(prefix));
            if ((bool)hasForeign.Invoke(null, new object[] { dummy })!)
                throw new Exception("own Harmony patch was treated as foreign");
            new Harmony("otherhandbookmod").Patch(dummy, new HarmonyMethod(prefix));
            if (!(bool)hasForeign.Invoke(null, new object[] { dummy })!)
                throw new Exception("foreign Harmony patch was not detected");
            Console.WriteLine("PASS foreign Harmony patch is detected; own patch is not");

            Type filterType = mod.GetType("HandbookPerf.HandbookFilter", true)!;
            object filter = Activator.CreateInstance(filterType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, new object[] { new HandbookPerf.HandbookPerfSystem() }, null)!;
            foreach (string field in new[] { "arlInitialized", "arlActive", "arlLogged" })
                filterType.GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(filter, true);
            filterType.GetMethod("LeaveWorld", BindingFlags.Instance | BindingFlags.Public)!.Invoke(filter, null);
            foreach (string field in new[] { "arlInitialized", "arlActive", "arlLogged" })
                if ((bool)filterType.GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(filter)!)
                    throw new Exception($"ARL field {field} was not reset on LeaveWorld");
            Console.WriteLine("PASS ARL adapter lifecycle reset");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAIL " + ex.Message);
            return 1;
        }
    }
}
