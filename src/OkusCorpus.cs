using System.Security.Cryptography;
using System.Text.Json;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace OkusHandbook;

internal sealed class OkusCorpus(OkusHandbookSystem mod)
{
    private const int Schema = 1;
    private const int MaxEntries = 512;
    private const int MaxFile = 2 * 1024 * 1024;
    private const int MaxText = 64 * 1024;
    private string? path;
    private string? loadedLocale;
    private Dictionary<string, Guide>? guides;
    private bool disabled;
    private long hits, misses;

    private sealed record Guide(string Category, string Title, string Text);
    private sealed record FileData(string Fingerprint, Dictionary<string, Guide> Guides);

    internal static string CacheDirectory(ICoreClientAPI api) => api.GetOrCreateDataPath("ModData/OkusHandbook");

    public void Install() => mod.Patch(typeof(GuiDialogSurvivalHandbook), "initCustomPages", Type.EmptyTypes,
        typeof(OkusCorpus), postfix: nameof(OnGuidesLoaded));

    private static void OnGuidesLoaded()
    {
        var mod = OkusHandbookSystem.Current;
        if (mod?.OnMainThread == true) mod.Corpus?.Load();
    }

    public void Load()
    {
        if (disabled || (guides != null && loadedLocale == Lang.CurrentLocale)) return;
        try
        {
            string locale = Lang.CurrentLocale;
            if (string.IsNullOrEmpty(locale) || !locale.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return;
            string assets = Path.Combine(Path.GetDirectoryName(typeof(ICoreClientAPI).Assembly.Location)!, "assets");
            string directory = Path.Combine(assets, "survival", "config", "handbook");
            if (!Directory.Exists(directory)) return;
            string[] files = Directory.EnumerateFiles(directory, "*.json").Take(MaxEntries + 1).Order(StringComparer.Ordinal).ToArray();
            if (files.Length is 0 or > MaxEntries) return;
            string en = Path.Combine(assets, "game", "lang", "en.json");
            string translated = Path.Combine(assets, "game", "lang", locale + ".json");
            string fingerprint = Fingerprint(locale, files, en, translated);
            loadedLocale = locale;
            path ??= Path.Combine(CacheDirectory(mod.Api), "guide-corpus.json");
            guides = Read(fingerprint);
            if (guides != null)
            {
                mod.Debug($"loaded {guides.Count} static guide entries");
                return;
            }

            guides = Build(files, en, translated);
            Write(new FileData(fingerprint, guides));
        }
        catch (Exception ex)
        {
            Disable(ex);
        }
    }

    private string Fingerprint(string locale, string[] files, string english, string translated)
    {
        var inputs = files.Append(english).Append(translated).Select(name =>
        {
            var file = new FileInfo(name);
            return file.Exists ? $"{file.Name}:{file.Length}:{file.LastWriteTimeUtc.Ticks}" : file.Name;
        });
        var data = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Schema,
            Game = GameVersion.OverallVersion,
            Runtime = typeof(ICoreClientAPI).Assembly.GetName().Version,
            Mods = mod.Api.ModLoader.Mods.Select(m => $"{m.Info.ModID}@{m.Info.Version}").Order(StringComparer.Ordinal).ToArray(),
            Locale = locale,
            Inputs = inputs.ToArray()
        });
        return Convert.ToHexString(SHA256.HashData(data));
    }

    private Dictionary<string, Guide>? Read(string fingerprint)
    {
        try
        {
            using var stream = File.OpenRead(path!);
            if (stream.Length is 0 or > MaxFile) return null;
            var data = JsonSerializer.Deserialize<FileData>(stream);
            if (data?.Fingerprint != fingerprint || data.Guides == null || data.Guides.Count > MaxEntries) return null;
            foreach (var (code, entry) in data.Guides)
            {
                if (code.Length > 256 || !Valid(entry)) return null;
            }
            return data.Guides;
        }
        catch (FileNotFoundException) { return null; }
        catch (JsonException) { return null; }
    }

    private static Dictionary<string, Guide> Build(string[] files, string english, string translated)
    {
        // Read shipped files, not the live asset manager: server assets and modified pages must never reach disk.
        JsonObject fallback = JsonObject.FromJson(File.ReadAllText(english));
        JsonObject primary = translated == english || !File.Exists(translated) ? fallback : JsonObject.FromJson(File.ReadAllText(translated));
        Dictionary<string, Guide> result = new(StringComparer.Ordinal);
        foreach (string file in files)
        {
            if (new FileInfo(file).Length > MaxText) continue;
            JsonObject raw = JsonObject.FromJson(File.ReadAllText(file));
            string? code = raw["pageCode"].AsString();
            if (string.IsNullOrEmpty(code) || code.Length > 256) continue;
            string title = raw["title"].AsString("");
            string body = raw["text"].AsString("");
            string category = raw["categoryCode"].AsString("guide");
            var guide = new Guide(category, StringUtil.ToSearchFriendly(Translate(title)), body.Length < 255 ? Translate(body) : body);
            if (Valid(guide)) result[code] = guide;
        }
        return result;

        string Translate(string key) => primary[key].AsString(fallback[key].AsString(key));
    }

    private static bool Valid(Guide? entry) => entry is { Category.Length: <= 256, Title.Length: <= MaxText, Text.Length: <= MaxText };

    private void Write(FileData data)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(data);
        if (json.Length > MaxFile) return;
        WriteAtomic(path!, json);
    }

    internal static void WriteAtomic(string path, byte[] json)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public PageText Reuse(GuiHandbookTextPage page, PageText live)
    {
        string code = page.PageCode;
        if (guides == null || loadedLocale != Lang.CurrentLocale || string.IsNullOrEmpty(code)
            || !guides.TryGetValue(code, out var cached) || cached.Category != page.CategoryCode
            || cached.Title != live.Title || cached.Text != live.Text)
        {
            misses++;
            return live;
        }
        hits++;
        return new PageText { Title = cached.Title, Text = cached.Text };
    }

    private void Disable(Exception ex)
    {
        disabled = true;
        Forget();
        mod.Warn("persistent cache disabled for this session", ex);
    }

    public void Forget()
    {
        guides = null;
        loadedLocale = null;
    }

    public void Reset()
    {
        Forget();
        hits = misses = 0;
        if (disabled) return;
        try
        {
            path ??= Path.Combine(CacheDirectory(mod.Api), "guide-corpus.json");
            File.Delete(path);
        }
        catch (Exception ex) { Disable(ex); }
    }

    public string Stats() => disabled ? "persistent cache disabled after error" :
        $"guides: {guides?.Count ?? 0} entries, {hits:N0}/{hits + misses:N0} hits ({(hits + misses == 0 ? 0 : (double)hits / (hits + misses)):P0})";
}
