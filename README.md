# Okus Handbook

Client-side handbook performance mod for Vintage Story **1.22.7**. No server install.

## What it does

- Search matching and sorting off the client thread.
- Reuses the page snapshot between searches; newest search wins.
- Batches cancellation checks; configurable `BatchSize`.
- Caches static guide text across sessions.
- Indexes harvest and plain block-drop lookups for detail pages.
- Every optimization has its own switch.

## Install

Drop `dist/okushandbook_1.0.0.zip` into `Mods`; do not extract.

## Config

`<game data>/ModConfig/okushandbook.json`:

```json
{
  "AsyncFiltering": true,
  "BatchFiltering": true,
  "BatchSize": 512,
  "PersistentCaching": true,
  "ReverseIndexing": true,
  "DebugLogging": false,
  "DetailOptimizer": "okus"
}
```

- `AsyncFiltering`: search work off the client thread.
- `BatchFiltering` / `BatchSize`: how often newer searches cancel older work.
- `PersistentCaching`: static guide text across sessions.
- `ReverseIndexing`: detail-page indexes; enables `DetailOptimizer`.
- `DebugLogging`: extra patch/cache details in the client log.
- `DetailOptimizer`: `okus` or `optitime` detail handling.

Restart after editing.

## Compatibility

- Additive Harmony patches; no transpilers, no vanilla method rewrites.
- Defers to other Harmony owners on shared handbook methods.
- Attribute Rendering Library 3.2.0 supported; variant filtering preserved.
- Built for 1.22.7; 1.23 untested.
- If a mod changes handbook text at runtime: `/debug reloadhandbook` or restart.

### Detail optimizer

- `"okus"` (default): removes OptiTime's handbook prefix; Okus handles detail pages.
- `"optitime"`: OptiTime handles detail pages; enable its `HandbookOptimizations`.
- Applies only when `ReverseIndexing` is enabled.
- Restart after changing; try `optitime` if `H` on an item still stutters.

## Benchmark

- Open the handbook, then `.okus benchmark`: vanilla vs Okus matcher on up to 4,000 live pages; prints % matcher CPU saved. Excludes GUI work.
- `.okus reset-stats`, run searches, `.okus`: snapshot/worker/apply totals and coalesced requests.
- A/B: set `"AsyncFiltering": false`, restart, repeat the same searches.

## Build

`dotnet build -c Release`

`dotnet run --project tests -c Release`
