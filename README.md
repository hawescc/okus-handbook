# Handbook Perf

Client-only mod for Vintage Story **1.22.7**. Drop `dist/handbookperf_1.0.0.zip` into `Mods`; no server install.

## What it does

- Runs handbook search matching and sorting off the client thread, in configurable batches.
- Reuses the page snapshot across searches; only the latest request may update the list.
- Caches shipped guide text across sessions, with live-text validation.
- Narrows harvest candidates, caches plain block drops, and reuses opened item-page results for detail pages.
- Adds `.handbookperf` stats, benchmark, reset, and rebuild-cache commands.

## Config

`<game data>/ModConfig/handbookperf.json`:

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

Restart after editing. Each feature can be disabled independently.

## Compatibility

- Additive Harmony patches, no transpilers or vanilla method rewrites.
- Defers to other Harmony owners on the same handbook methods.
- Integrates Attribute Rendering Library 3.2.0 by preserving its `IHandbookARL` exclusion check while running the filter at `Priority.First`; other ARL versions defer to ARL.
- Guide-cache hits are validated against live text, so asset patches are never overridden.
- Does not persist item descriptions, command text, entity data, or rich text.
- Only tested against 1.22.7. Direct page-text mutations need `/debug reloadhandbook` or a client restart.

## Build and test

`./.dotnet/dotnet.exe build -c Release`

`powershell -ExecutionPolicy Bypass -File build.ps1`

`./.dotnet/dotnet.exe run --project tests -c Release`
