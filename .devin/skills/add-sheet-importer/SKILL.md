---
name: add-sheet-importer
description: Add a new web source adapter for chord-sheet URL import (adapter project, host matching, synthetic fixtures, narrow tests, DI composition) in ChordDesk.
---

# Add a sheet importer

Use this when a new website should be importable via the `/import` URL path.

## Rules (from the approved plan)

- Nothing is ever auto-saved: an adapter produces an `ImportDraft`; the editor
  decides. Every import gets a fresh `Guid`.
- Fetch only through `HttpSheetFetcher` (public https, no cookies/proxy,
  validated redirects, 5 hops / 15 s / 2 MiB decoded). Never fetch
  paste-required hosts (`ultimate-guitar.com`) — not even to follow redirects.
- Parse HTML with AngleSharp into a DOM in memory; never `innerHTML` output,
  never load assets or execute page scripts.
- Keep AngleSharp ≥ 1.5.0 (moderate advisory on older lines; currently pinned
  1.11.1 in `Directory.Packages.props`).
- If the site's terms/permission for automated fetch can't be confirmed,
  document that explicitly and do not claim it.

## Architecture

- Adapter contract (`ISheetSourceAdapter`, `AdapterMatch`, `AdapterResult`,
  `FetchedPage`, `IWebSheetImporter`, `ImportOutcome`) lives in
  `ChordDesk.Core.Import` — no storage-project dependency in an adapter.
- The import pipeline (`WebSheetImporter`, `HttpSheetFetcher`,
  `IHtmlSheetFetcher`, `ImportHostPolicy`, `ImportUrlPolicy`,
  `GenericHtmlSheetExtractor`) lives in `src/ChordDesk.Importers.Web/`
  (namespace `ChordDesk.Importers.Web`), registered by
  `AddWebSheetImport()`.
- Each site gets its **own project**: `src/ChordDesk.Importers.<Site>/`
  referencing only `ChordDesk.Core` (+ AngleSharp +
  `Microsoft.Extensions.DependencyInjection.Abstractions`, both centrally
  pinned). See `ChordDesk.Importers.AccordiESpartiti` for the shape.
- The adapter owns its host matching inside `Matches(Uri)` — no host
  constants or `<Site>` predicates in `ChordDesk.Importers.Web`.
  `ImportHostPolicy` only knows *policy* (paste-required hosts), never
  adapter scopes.
- `WebSheetImporter` takes `IEnumerable<ISheetSourceAdapter>` — adapters are
  selected by `Matches(finalUri)` after redirects; `NoMatch` falls through to
  the generic extractor. Registration is additive: each adapter module owns a
  `TryAddEnumerable(ServiceDescriptor.Singleton<ISheetSourceAdapter, T>)` call
  so adding one never replaces the others and repeat calls don't duplicate.

## Steps

1. Inspect a real page and record the selectors you will use (title, artist,
   sheet block, credits). Do NOT commit licensed sheet text — synthetic
   fixtures only.
2. Create `src/ChordDesk.Importers.<Site>/ChordDesk.Importers.<Site>.csproj`
   (net11.0, `ProjectReference` to Core, `PackageReference` AngleSharp +
   `Microsoft.Extensions.DependencyInjection.Abstractions` — versions come
   from `Directory.Packages.props`) and add it to `ChordDesk.slnx`.
3. Implement `ISheetSourceAdapter` as `<Site>SheetAdapter` in namespace
   `ChordDesk.Importers.<Site>`:
   - `Matches(Uri)` → `uri.IsAbsoluteUri` and `uri.IdnHost.TrimEnd('.')`
     equals the exact domain or `www.` + domain, `OrdinalIgnoreCase`.
     Paste-only hosts instead live in `ImportHostPolicy.Classify` as a
     `PasteRequired` branch — those are policy, not adapters.
   - `TryExtract(FetchedPage)` → `AdapterResult`: `Draft` with an
     `ImportDraft`, or `NoMatch` (generic extractor gets a turn), or
     `PasteRequired`.
   - Convert aligned chord-over-lyrics blocks with
     `AlignedSheetParser.ToChordProBody`; bracketed ChordPro can go through
     `PasteSheetImporter`/`ChordProCodec`. Chord validation is
     `ChordTransposer.IsChordToken` — NOT `TryTranspose` at 0.
   - Only trust clearly labeled metadata; put `source_url` + adapter name in
     `Provenance`.
4. Give the adapter project its own registration extension
   (`ServiceCollectionExtensions.cs`, pattern after
   `ChordDesk.Importers.AccordiESpartiti`):
   `TryAddEnumerable(ServiceDescriptor.Singleton<ISheetSourceAdapter, <Site>SheetAdapter>())`.
   Then compose it in `MauiProgram` — append `.Add<Site>Importer()` to the
   `AddChordDeskApp().AddFileLibraryStorage().AddWebSheetImport()…` chain —
   plus the project reference in `src/ChordDesk.App/ChordDesk.App.csproj`.
5. Tests: `<Site>SheetAdapterTests.cs` in `tests/ChordDesk.Tests` (add the
   project ref) — `Matches` theory incl. trailing-dot and subdomain cases,
   synthetic fixture `TryExtract`, `NoMatch` on a missing sheet block, and
   one `WebSheetImporter(fetcher, [adapter])` integration. Pipeline tests in
   `ImportTests.cs` must stay adapter-free (`[]` or a fake adapter).

## Verify

```powershell
dotnet test tests/ChordDesk.Tests/ChordDesk.Tests.csproj
```
