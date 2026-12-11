# Okus Handbook

Client-side handbook performance mod for Vintage Story **1.22.7**.

## What it does

Okus moves expensive handbook work off the client thread, publishes pages while the handbook loads, and keeps vanilla matching and final rendering in place.

## Changes in 1.1.3

- Persisted the detail index in multiplayer instead of single player only

## Changes in 1.1.2

- Kept recipe-heavy pages loading in the background when meal or pie caching is unavailable
- Capped oversized recipe and ingredient lists with clickable `+N more entries`
- Fixed detail loading stalling while paused, search missing newly added pages, and culling clipping at viewport edges

### Search

- Matches and sorts handbook search results on a worker, separate from detail generation
- Reuses the page snapshot between searches. The newest search wins and obsolete searches are canceled
- Batches cancellation checks, configurable with `BatchSize`
- Caches static guide text across sessions

### Page loading

- Publishes game item pages first, then Toolsmith pages, then the rest while the vanilla page builder continues in the background
- Publishes one batch per frame on the client thread, then reconciles against the original result so temporary standalone duplicates are removed and grouped pages are kept
- Stands down when another mod patches `LoadPages_Async`. That mod keeps control of page loading
- Keeps the overview open and shows a local chat message when hover-H targets a page that is not published yet

### Detail pages

- Builds reverse indexes for drops, harvests, processing, storage, and grid recipe inputs and outputs
- Resolves definite grid recipe matches and counts clay recipe voxels on a worker. Custom matching and page composition stay on the client thread
- Shows a loading page while candidates are prepared, then builds page sections across frames
- Builds ready pages inline within a configurable frame budget instead of always paying for a loading frame and a second compose
- Builds creation recipes and ingredient-for sections on a worker
- Serializes Cairo text measurement with the client renderer and returns worker text textures to the client thread
- Defers overview setup on hover-H until the overview is shown

### Recipes and meals

- Looks up knapping, clay forming, smithing, cooking, and barrel recipe candidates on a worker for both recipe directions
- Prepares cooking-recipe valid-stack tables for meal pages on a worker and shares them with the game's handbook cache when no foreign meal generator owns the method, so food pages do not rescan every stack
- Caps oversized recipe lists and makes the cap expandable in clickable chunks
- Caps the ingredient icon list on meal recipe pages, reports the hidden variant count, and makes the hidden variants expandable

### Rendering

- Skips per-frame rendering of handbook item and tooltip components scrolled outside the frame

## Configuration

Path: `<game data>/ModConfig/okushandbook.json`

```json
{
  "AsyncFiltering": true,
  "BatchFiltering": true,
  "BatchSize": 512,
  "BatchPageLoading": true,
  "PageBatchSize": 512,
  "WorkerBudget": 0,
  "DetailFrameBudgetMs": 4,
  "InlineDetailBudgetMs": 8,
  "ProgressiveFrameBudgetMs": 2,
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

| Option | Default | Effect |
| --- | --- | --- |
| `AsyncFiltering` | `true` | Runs search matching and sorting on a worker. `false` uses the vanilla synchronous path. |
| `BatchFiltering` | `true` | Enables cancellation checks during search batches. |
| `BatchSize` | `512` | Pages processed per cancellation check when batching is enabled. Clamped to 1–8192. |
| `BatchPageLoading` | `true` | Publishes vanilla item pages before meal and remaining pages while the handbook opens. Disabled automatically when another mod patches `LoadPages_Async`. |
| `PageBatchSize` | `512` | Pages per main-thread publish batch. Clamped to 64–4096. |
| `WorkerBudget` | `0` | Concurrent background jobs. `0` derives from processor count (1–4). Search and the requested detail page are not counted. Clamped to 0–8. |
| `DetailFrameBudgetMs` | `4` | Main-thread budget per detail step frame. Clamped to 1–16. |
| `InlineDetailBudgetMs` | `8` | Budget for composing an already-ready detail page without a loading frame. Clamped to 2–32. |
| `ProgressiveFrameBudgetMs` | `2` | Frame budget for experimental progressive rich-text compose. Clamped to 1–16. |
| `PersistentCaching` | `true` | Enables disk caches for static guide text and the detail index in single player and multiplayer. |
| `ReverseIndexing` | `true` | Builds reverse indexes for item details and recipe lookups. Enables the Okus detail optimizer. |
| `AsyncDetailGeneration` | `true` | Builds the detail index and prepares page candidates on a worker. Enables staged detail loading. |
| `BatchDetailGeneration` | `true` | Spreads client-thread detail capture over ticks. |
| `DetailBatchSize` | `512` | Maximum sources captured per tick when batching is enabled. Capture yields after roughly 2 ms. Clamped to 1–8192. |
| `CacheDetailData` | `true` | Reuses detail candidate lists in memory. With `PersistentCaching`, the detail index is also persisted to disk. |
| `MealRecipeCache` | `true` | Builds cooking-recipe valid-stack tables on a worker and publishes them under the game's `valstacksbying-*` keys. Skips preparation when another mod owns `GenerateRandomMeal` and removes tables it published if a foreign patch appears later. |
| `CullHandbookRendering` | `true` | Skips the per-frame render and tooltip pass for rich-text item components outside the frame. |
| `MealIngredientDisplayLimit` | `24` | Caps ingredient variants drawn per required or optional meal ingredient. Hidden variants show a clickable `+N more variants` link. `0` keeps all. Clamped to 0–4096. Nutrition facts still use the full list. |
| `AsyncDetailSections` | `true` | Builds creation recipes, ingredient recipes, and meal recipe page text on a worker while the loading page is shown. Cairo measurement is serialized with the client renderer. Text textures are filled on the client thread before compose. `false` keeps both item sections synchronous and meal recipe pages on the vanilla path. |
| `DetailSectionLimit` | `200` | Caps each worker-built recipe section before final GUI compose and appends a clickable `+N more entries` link. Each click adds one base-sized chunk. `0` keeps every entry. Clamped to 0–4096. |
| `ExperimentalProgressiveCompose` | `false` | Composes large detail rich text in client-thread batches across rendered frames and falls back to synchronous composition on error. |
| `ProgressiveComposeBatchSize` | `64` | Maximum components drawn per frame while progressive compose is active, also limited by `ProgressiveFrameBudgetMs`. Clamped to 1–4096. |
| `DetailOptimizer` | `"okus"` | `"okus"` handles detail pages and removes OptiTime's handbook prefix. `"optitime"` lets OptiTime handle detail pages and requires its `HandbookOptimizations` option. |
| `DebugLogging` | `false` | Adds patch and cache details to the client log. |

## Compatibility

All compatibility checks are optional and runtime-only. `modinfo.json` depends only on the game, so Okus has no hard dependency on any compatibility mod.

- Harmony patches limit selected vanilla scans to candidate data and keep vanilla matching and page composition
- Okus defers to other Harmony owners on shared handbook methods
- Unknown or changed foreign patches disable the affected index optimization and fall back to vanilla behavior
- Grouped weapon pages from OverhaulLib Legacy Compat are staged and its grouped recipe matching is preserved
- Attribute Rendering Library 3.2.0 is supported through its public handbook and property interfaces, including its `Block.GetDropsForHandbook` postfix and `ItemStack.ItemAttributes` redirection, with variant filtering and live property suppliers preserved
- OverhaulLib and Toolsmith key-preserving `Equals` prefixes keep the detail index enabled, while definite worker grid matches are disabled so final equality checks stay live
- Toolsmith's modular-part wet-transition postfix stays live, so affected modular-part sources remain in the live processing scan instead of being treated as static
- Astro's Handbook Loading Fix prefixes `LoadPages_Async`, so it owns page batch loading when installed. Okus leaves batching to Astro and keeps its async search enabled through Astro's `CountMatches` patch. Recommended: use Okus without Astro's Handbook Loading Fix. Okus's page batching supersedes it
- Handbook Optimizer patches the same handbook methods. Okus treats it as foreign ownership and falls back per feature. The combination is not supported, so use one optimizer
- A Culinary Artillery keeps control of meal generation, so Okus disables its meal recipe cache while ACA is present
- Built for 1.22.7. 1.23 is untested
- Indexes refresh on handbook reload, world changes, and recipe collection changes. Use `/debug reloadhandbook` after a mod edits existing registry entries in place

### Detail optimizer

- `"okus"` default: removes OptiTime's handbook prefix and handles detail pages with Okus
- `"optitime"`: OptiTime handles detail pages. Enable its `HandbookOptimizations`
- `ReverseIndexing` controls the candidate indexes. Staged detail loading waits for a cold index to finish. Unavailable indexes use vanilla data

## Benchmark

### Matcher

- Open the handbook and run `.okus benchmark` to compare the vanilla and Okus matchers on up to 4,000 live pages and print the matcher CPU saved. GUI work is excluded
- Run `.okus modules` to list enabled modules and the config or foreign patch that turned any off
- Run `.okus reset-stats`, perform searches, then run `.okus` for snapshot, worker, and apply totals plus coalesced requests
- For A/B testing, set `"AsyncFiltering": false` and repeat the same searches

### Page loading and workers

- Cold and warm startup on a large modpack. `.okus detail` includes queue depth, started/completed jobs, cancellations, and average wait/run time
- A/B `"WorkerBudget": 0` against a fixed value, and `"BatchPageLoading": true` against `false`
- Hover-H on an unpublished item during startup should keep the overview open and show the loading message

### Item detail timing

1. In a loaded world, run `.okus detail` to check index readiness, then run `.okus reset-stats`
2. Hover an inventory item and press **H**. Close the handbook and repeat with the same items, including recipe-heavy ones
3. Run `.okus detail` for method timings, staged page counts, worker-resolved grid matches, meal-table counts, and peak time per section. The report also appears in the client log
4. For a vanilla detail baseline, restart with `"AsyncDetailGeneration": false`, `"ReverseIndexing": false`, and OptiTime handbook optimizations disabled. Repeat in the same world with the same items
5. The index can report `keyed equality patches` when OverhaulLib or Toolsmith key-preserving equality hooks are active

With `AsyncDetailSections`, creation recipes and ingredient recipes are built together on a worker and appended when ready. `DetailSectionLimit` caps each returned list. The cap link expands the page by one chunk per click.

Final GUI composition and texture upload still run on the client thread. `ExperimentalProgressiveCompose` splits rich-text drawing across frames, but not composer layout, surface allocation, or `genTexture`. Use the `.okus detail` composer and richtext peaks to separate those costs.

If a section still blocks, first confirm `Detail index: ready` and check for the `incremental detail loading failed; using vanilla` log line. A fallback makes the sections synchronous again.

> **1.23 note:** Some of these optimizations may be replaced by game changes in the next release patch. Re-check detail staging, recipe indexes, and meal tables against 1.23 before carrying them forward.

## License

GPL-3.0. See [LICENSE](LICENSE).
