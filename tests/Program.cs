using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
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
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAIL " + ex.Message);
            return 1;
        }
    }
}
