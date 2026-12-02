# Okus Handbook

Client-only mod for Vintage Story **1.22.7**. Drop `dist/okushandbook_1.0.0.zip` into `Mods`; no server install.

## What it does

- Runs handbook search matching and sorting off the client thread, in configurable batches.
- Reuses the page snapshot across searches; only the latest request may update the list.
- Caches shipped guide text across sessions, with live-text validation.
- Optimizes detail-page harvest/drop scans when OptiTime does not own that path.
- Adds `.okus` stats, benchmark, reset, and rebuild-cache commands.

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

Restart after editing. Each feature can be disabled independently.

## Compatibility

- Additive Harmony patches, no transpilers or vanilla method rewrites.
- Defers to other Harmony owners on the same handbook methods.
- Integrates Attribute Rendering Library 3.2.0 by preserving its `IHandbookARL` exclusion check while running the filter at `Priority.First`; other ARL versions defer to ARL.
- Guide-cache hits are validated against live text, so asset patches are never overridden.
- Does not persist item descriptions, command text, entity data, or rich text.
- Only tested against 1.22.7. Direct page-text mutations need `/debug reloadhandbook` or a client restart.

### Detail optimizer

`DetailOptimizer` chooses who handles item detail pages, and applies when `ReverseIndexing` is enabled:

- `"okus"` (default): Okus removes OptiTime's `com.zaldaryon.optitime` `GetHandbookInfo` prefix at startup and installs its own detail patches. Okus wins.
- `"optitime"`: Okus leaves detail-page handling to OptiTime and only keeps its search optimization. OptiTime must have `"HandbookOptimizations": true` in `OptiTime.json`.

Restart after changing it. Okus's detail path is narrower; switch to `"optitime"` if the remaining H-on-item stutter is still noticeable.

## Build and test

`dotnet build -c Release`

`dotnet run --project tests -c Release`
