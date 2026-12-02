# Handbook Perf

Client-only mod for Vintage Story **1.22.7**. No server install or changes to game files. Copy `dist/handbookperf_1.0.0.zip` into the instance's `Mods` folder without extracting it.

## Build

Run `./.dotnet/dotnet.exe build -c Release` from the repository root, or run `powershell -ExecutionPolicy Bypass -File build.ps1` to build and package. Run the headless cache and compatibility regression with `./.dotnet/dotnet.exe run --project tests -c Release`. If the game is installed elsewhere, pass `-VintageStoryPath "C:\path\to\game"` to the script or `-p:VintageStoryPath=...` to `dotnet build`. The script prefers the local SDK if present; otherwise it uses the .NET 10 SDK on `PATH`. The ZIP contains only `modinfo.json` and `HandbookPerf.dll`; Harmony is provided by the game.

## Config

The mod creates `<game data>/ModConfig/handbookperf.json` on first run. Restart the client after editing it.

```json
{
  "AsyncFiltering": true,
  "BatchFiltering": true,
  "BatchSize": 512,
  "PersistentCaching": true,
  "ReverseIndexing": true,
  "DebugLogging": false
}
```

- `AsyncFiltering`: runs search matching and sorting off the client thread. It reuses the built-in page snapshot across searches and refreshes custom page data on the client thread. Only the latest search can update the list. Disable it for vanilla synchronous search.
- `BatchFiltering`: checks for a newer request between chunks when async filtering is enabled. Off scans in one pass. `BatchSize` is clamped to 1–8,192.
- `PersistentCaching`: caches shipped, localized guide search text by page code and category under `<game data>/ModData/HandbookPerf/guide-corpus.json`. Every cache hit is checked against the live page text, so asset patches and `TriggerOnInitCustomPages` changes are never overridden. Item, command, meal, and tutorial pages are read live when the snapshot is built and are never persisted; patched or modded page types are refreshed on every search. The cache is bounded and rebuilt when its fingerprint changes; it does not store generated item descriptions, command text, entity data, or rich text. It does not replace vanilla page construction.
- `ReverseIndexing`: narrows harvest-source candidates and caches eligible plain block drops in memory. Keeps vanilla matching, eligibility, and rendering. Off skips both detail-page optimizations.
- `DebugLogging`: enables verbose patch/cache and exception details. Basic timing and hit counters remain available either way.

## Evaluate

- `.handbookperf`: accumulated snapshot, worker and UI apply timings; coalesced requests; harvest and cache counts and hit rates.
- `.handbookperf benchmark`: compares the vanilla and optimized matching/scoring/sorting paths on up to 4,000 loaded pages with the current query (or `clay` when empty). It reports the snapshot separately and checks that result ordering matches. It does not benchmark GUI layout, rendering, scheduling, or page construction.
- `.handbookperf reset`: clears the caches. `.handbookperf rebuild-cache` also regenerates the static guide file. Session indexes rebuild lazily on the next detail page.

To verify GUI behavior in-game, rapidly type, erase, and switch categories; verify that the final rows, order, and scrollbar match an `AsyncFiltering: false` run. Verify closing/reopening and changing GUI scale, and check a harvested item and a block drop against `ReverseIndexing: false`. These GUI checks require the game client.

## Compatibility

All patches are additive and applied at Harmony `Priority.Last`; the filter prefix runs at `Priority.First` so it can take over a known ARL replacement. The mod never transpiles or rewrites vanilla method bodies. If another Harmony owner patches `FilterItems`, `RegexFromSearchText`, `CountMatches`, `GetHandbookInfo`, `addObtainedThroughInfo`, or `Block.GetDropsForHandbook`, the affected optimization bypasses to vanilla for that call. Guide cache hits are checked against live page text, so asset patches and `TriggerOnInitCustomPages` changes are never overridden. Attribute Rendering Library 3.2.0 is integrated: its `IHandbookARL.ExcludeFromHandbookSearch` check is applied when the snapshot is built, preserving its variant filtering while running the search off-thread. Other ARL versions defer to ARL. Mods that mutate handbook pages without Harmony patches or `loadEntries` cannot be detected live; run `/debug reloadhandbook` or restart the client to rebuild the search snapshot. Closing and reopening reuses the cached snapshot for speed.

## Limits

The mod defers to vanilla/ARL if another Harmony owner patches the filter or its matching helpers, except for the supported ARL 3.2.0 filter replacement. The harvest index keeps unknown mod blocks and custom equality implementations as candidates; it does not persist live world stack IDs. The drop cache skips world/player-dependent overrides and resolvable drops. Full rich-text results are not cached: vanilla composes live, clickable content and invokes other mods. Guide cache invalidation tracks game/API version, loaded mod id+version, locale, and shipped guide/lang file metadata; a runtime asset patch that changes guide text without changing any of those only causes cache misses, because hits are validated against live text. Vanilla already indexes page links by code, performs fast recipe lookups, and loads pages asynchronously; the mod does not duplicate those paths or rewrite the other recipe/collectible scans.
