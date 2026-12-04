# Okus Handbook

Client-side handbook performance mod for Vintage Story **1.22.7**

## What it does

- Search matching and sorting off the client thread
- Reuses the page snapshot between searches, newest search wins
- Batches cancellation checks, configurable `BatchSize`
- Caches static guide text across sessions
- Prepares reverse indexes for item details, including drops, harvests, processing, storage, and grid recipe inputs and outputs
- Shows a loading page for item details and meal recipe pages, prepares candidates on a worker, and runs client-thread sections across frames
- Resolves definite grid recipe matches and counts clay recipe voxels on a worker, custom matching and page composition run on the client thread
- Looks up knapping, clay forming, smithing, cooking, and barrel recipe candidates on the worker for both recipe directions
- Prepares cooking-recipe valid-stack tables for meal pages on a worker and, when no foreign meal generator owns the method, shares them with the game's handbook cache so food pages do not rescan every stack for every ingredient
- Skips per-frame rendering of handbook item/tooltip components that are scrolled outside the frame
- Caps the ingredient icon list on meal recipe pages and reports how many variants were hidden
- Builds the creation and ingredient-for sections on a worker, with shared Cairo text measurement and worker text textures handed back to the client thread
- Caps oversized recipe lists and makes the cap expandable in clickable chunks
- Defers overview setup on hover-H until the overview is shown

## Install

Drop `dist/okushandbook_1.0.0.zip` into `Mods`

## Config

`<game data>/ModConfig/okushandbook.json`:

```json
{
  "AsyncFiltering": true,
  "BatchFiltering": true,
  "BatchSize": 512,
  "PersistentCaching": true,
  "ReverseIndexing": true,
  "AsyncDetailGeneration": true,
  "BatchDetailGeneration": true,
  "DetailBatchSize": 512,
  "CacheDetailData": true,
  "MealRecipeCache": true,
  "CullHandbookRendering": true,
  "MealIngredientDisplayLimit": 24,
  "AsyncDetailSections": true,
  "DetailSectionLimit": 200,
  "ExperimentalProgressiveCompose": false,
  "ProgressiveComposeBatchSize": 64,
  "DebugLogging": false,
  "DetailOptimizer": "okus"
}
```

- `AsyncFiltering`: search work off the client thread
- `BatchFiltering` / `BatchSize`: how often newer searches cancel older work
- `PersistentCaching` controls disk caches for guide text and single-player detail indexes
- `ReverseIndexing`: detail-page indexes, enables `DetailOptimizer`
- `AsyncDetailGeneration` builds detail indexes and prepares page candidates on a worker, enables staged detail loading
- `BatchDetailGeneration` spreads client-thread capture over ticks
- `DetailBatchSize` caps the number of sources read per tick when batching is enabled, capture yields after roughly 2 ms
- `CacheDetailData` reuses candidate lists across page opens and allows disk reuse with `PersistentCaching` in single player
- `MealRecipeCache` prepares cooking-recipe valid-stack tables on a worker and publishes them under the game's own `valstacksbying-*` keys; skips preparation and publication when another mod owns `GenerateRandomMeal`, and removes tables it published if a foreign patch appears later
- `CullHandbookRendering` skips the per-frame render/tooltip pass for rich-text item components outside the frame, keeping large meal pages responsive while scrolling
- `MealIngredientDisplayLimit` caps how many ingredient variants are drawn per required/optional ingredient on meal recipe pages; hidden variants show a clickable `+N more variants` link that raises the cap. `0` keeps every variant. Nutrition facts still use the full list
- `AsyncDetailSections` builds `creation recipes`, `ingredient recipes`, and meal recipe page text on a worker while the loading page is shown; Cairo text measurement is serialized with the client renderer, and worker text textures are filled on the client thread before compose. Set `false` to keep both item sections synchronous and meal recipe pages on the vanilla path
- `DetailSectionLimit` caps each of those two worker-built section lists before the final GUI compose and appends a clickable `+N more entries (click to expand)` link; each click raises that page's cap by one chunk instead of rebuilding the full list; `0` keeps every entry
- `ExperimentalProgressiveCompose`: experimental option, default off, composes large detail rich-text in client-thread batches across rendered frames, falls back to synchronous composition on error
- `ProgressiveComposeBatchSize`: components drawn per frame while progressive compose is active
- `DebugLogging`: extra patch/cache details in the client log
- `DetailOptimizer`: `okus` or `optitime` detail handling

## Compatibility

All compatibility checks are optional and runtime-only. `modinfo.json` depends only on the game; Okus has no hard dependency on any compatibility mod.

- Harmony patches limit selected vanilla scans to candidate data and keep vanilla matching and page composition
- Defers to other Harmony owners on shared handbook methods
- Unknown or changed foreign patches disable the affected index optimization and fall back to vanilla behavior
- Stages grouped weapon pages from OverhaulLib Legacy Compat and preserves its grouped recipe matching when detected
- Attribute Rendering Library 3.2.0 supported through its public handbook and property interfaces, including its `Block.GetDropsForHandbook` postfix and `ItemStack.ItemAttributes` redirection, with variant filtering and live property suppliers preserved
- OverhaulLib and Toolsmith key-preserving `Equals` prefixes keep the detail index enabled, while definite worker grid matches are disabled so final equality checks stay live
- Toolsmith's modular-part wet-transition postfix is kept live: affected modular-part sources stay in the live processing scan instead of being treated as static
- Astro's Handbook Loading Fix empty-search patch is recognized, so its vanilla empty-search optimization and Okus async filtering can coexist
- Built for 1.22.7, 1.23 untested
- Indexes refresh on handbook reload, world changes, and recipe collection changes, use `/debug reloadhandbook` after a mod edits existing registry entries in place

### Detail optimizer

- `"okus"` default: removes OptiTime's handbook prefix, Okus handles detail pages
- `"optitime"`: OptiTime handles detail pages, enable its `HandbookOptimizations`
- `ReverseIndexing` controls the candidate indexes, staged detail loading waits for a cold index to finish, unavailable indexes use vanilla data

## Benchmark

- Open the handbook then run `.okus benchmark`: vanilla vs Okus matcher on up to 4,000 live pages, prints % matcher CPU saved, excludes GUI work
- `.okus reset-stats`, run searches, `.okus`: snapshot/worker/apply totals and coalesced requests
- A/B: set `"AsyncFiltering": false` and repeat the same searches

### Item detail timing

1. In a loaded world, run `.okus detail` to check index readiness, then run `.okus reset-stats`
2. Hover an inventory item and press **H**, close the handbook and repeat with the same items, including recipe-heavy ones
3. Run `.okus detail` for method timings, staged page counts, worker-resolved grid matches, meal-table counts, and peak time for each section, the report also appears in the client log
4. For a vanilla detail baseline, restart with `"AsyncDetailGeneration": false`, `"ReverseIndexing": false`, and OptiTime handbook optimizations disabled, repeat in the same world with the same items
5. The index can report `keyed equality patches` when OverhaulLib or Toolsmith key-preserving equality hooks are active

With `AsyncDetailSections`, `creation recipes` and `ingredient recipes` are built together on a worker and appended when ready; `DetailSectionLimit` caps each returned list. The cap link expands the page by one chunk per click instead of rebuilding the full list.

Final GUI composition and texture upload still run on the client thread. `ExperimentalProgressiveCompose` splits rich-text drawing across frames, but not composer layout, surface allocation, or `genTexture`. Use the `.okus detail` composer and richtext peaks to separate those costs.

If a section still blocks, first confirm `Detail index: ready` and check for the `incremental detail loading failed; using vanilla` log line. A fallback makes the sections synchronous again.

> **1.23 note:** Some of these optimizations may be replaced by game changes in the next release patch. Re-check the detail staging, recipe indexes, and meal tables against 1.23 before carrying them forward.

## Build

`dotnet build -c Release`

`dotnet run --project tests -c Release`

The installed OverhaulLib/Toolsmith compatibility check is optional:

```powershell
$env:OKUS_TEST_MODS = "$env:APPDATA\RiftLauncherInstallations\My-New-Installation\.extract"
dotnet run --project tests -c Release
```
