# Technical guide

See the [developer style guide](style-guide.md) for conventions on extending
the architecture, sharing constants, and verifying changes.

## Architecture

`ChordDesk.slnx` (XML solution format) contains eight source projects. The dependency
direction is always app → modules → Core; every module registers itself via
one `IServiceCollection` extension composed in `MauiProgram`:

```
ChordDesk.App
  ├─ ChordDesk.Storage.FileSystem        ─┐
  ├─ ChordDesk.Sync.FileSystem           ┤
  ├─ ChordDesk.Importers.Web             ├─▶ ChordDesk.Core
  ├─ ChordDesk.Importers.AccordiESpartiti ┤   (no external dependencies)
  ├─ ChordDesk.Metadata.MusicBrainz      ─┤
  └─ ChordDesk.Sync.GoogleDrive          ─┘
```

`ChordDesk.Sync.FileSystem` additionally depends on
`ChordDesk.Storage.FileSystem` for repository synchronization, path
validation, and portable file rules; storage does not reference a sync
provider.

Registration rules: modules use `TryAddSingleton` (or `TryAddEnumerable` for
the adapter set) so callers can substitute fakes and repeat calls never
duplicate; pages/services inject only the neutral contracts
(`ILibraryStorageFactory`, `IWebSheetImporter`, `ISongMetadataLookup`,
`ILibraryRepository`) — a `FileLibraryRepository` is never a DI singleton
because the library root can switch at runtime.

- `src/ChordDesk.Core/` — plain `net11.0`: `SongDocument`/`SongMetadata`/
  `SongSnapshot`/`Setlist` records, `ChordProCodec` (parse/serialize, unknown
  headers preserved, body verbatim from the first body line; `{duration:}`
  and `{meta: duration}` → `DurationSeconds`, `{meta: chorddesk_field
  ["name","value"]}` → ordered `CustomFields`; `{subtitle:}`/`{sorttitle:}`/
  `{sortartist:}`/`{time:}` (+ `{meta:}` aliases) → `Subtitle`/`SortTitle`/
  `SortArtist`/`TimeSignature` — the sort pair is stored and editable only,
  nothing orders by it yet; repeated `{tag: …}` lines join `{meta: tag}` on
  `Tags` and serialize back canonically), `SongIdentity`
  (embedded id > GUID filename > RFC 4122 UUIDv5 of normalized name),
  `ChordProNotation` (anchored `{start_of_tab}`/`{sot}` + `{start_of_grid}`/
  `{sog}` openers with colon-or-space arguments and matching-terminator-only
  `IsEnd` — the codec treats a leading notation opener as body start, and
  `ImportChordFilter`'s lyrics-only pass drops whole environments including
  delimiters and blank rows), `ChordProEditorInsert`
  (`Chord`/`Block`/`SpliceBlockAbove` pure text transforms — CRLF/surrogate
  safe, first-newline convention, block wrap or skeleton caret placement —
  driving the editor's + Chord/+ Block bar), `ChordProStrumPattern` +
  `StrumStroke` (the one-bar `label="Strumming pattern"` grid block: only
  an exact label match claims the builder slot — other named grids are
  ignored outright; `Read` → flat on/offbeat array or null, `unsupported`
  for an owned grid that isn't the emitted one-row/`1xN`-shape or the
  renderer's `|s` marker adjacency; `Apply` writes the standard form —
  prepend for new, in-span replace preserving an authored `|S` marker,
  empty array removes the block and its blank separator, anything else →
  `InvalidDataException`),
  `ChordTransposer` (EN/IT roots, accidentals, suffix, slash bass;
  `ChordNaming` + `FormatDisplay` re-label roots/bass as written, English
  C D E or Italian Do Re Mi after a single transpose — qualities verbatim,
  accidental direction kept at zero offset, unknown text untouched),
  `SongDuration` (`m:ss`/`h:mm:ss`/seconds parse + canonical format),
  `ChordProInlineImage` (PNG signature/IHDR validation → bounded data URI —
  embedded-form read compat plus the shared PNG payload checks),
  `ChordProImageReference` (relative `{image: src="leaf.png"}` parsing —
  `TryGetRelativeImage` returns leaf + optional quoted `title=` caption in
  either order or on a bare name; ASCII/device-safe flat leaf names,
  anchored `FindRelativePaths` that skips literal image text inside
  notation blocks, 8-image cap),
  `SongAudioReference` (the two MP3 slots — strict `audio-<guidN>.mp3`
  leaf names, a bounded ID3/MPEG Layer III plausibility check at a 25 MB
  cap, `ReferencedFiles` returning the metadata's safe names), `LibrarySearch` (folded token ranking + conservative single-edit typo
  fallback), `ISongMetadataLookup`/`RecordingSuggestion`,
  `Core/Chords/`: `GuitarTuning` (six-entry catalog — standard, drop-D,
  half-down, DADGAD, open-D, open-G — `TryResolve` maps id/alias/spelled
  low-to-high note lists, blank → standard), `GuitarVoicing` (low-to-high
  frets, -1 mute / 0 open), and `GuitarDiagramLookup` —
  `FindVariations` returns up to 5 distinct shapes: explicitly coded
  standard-tuning grips (C x32010, Em 022000, barre alternates like
  x79997/x79987 — each still validated against tones + bass) first, then a
  bounded DFS (4-fret window over positions 0–9, all chord tones + slash
  bass enforced, generated shapes ≤4 fretted strings, ranked internal
  mutes → isolated strings → fullness → span → position) — "suggested
  voicing", not a fingering prescription,
  `ILibraryRepository`, `LibrarySnapshot`/`LibraryIssue`, conflict/lock
  exceptions, `MetadataLookupException`. `Core/Library/` also carries the
  neutral storage seam: `ILibraryStorage` (`ILibraryRepository` +
  `Initialize`, `CreateMonitor`, archive export/prepare/apply),
  `ILibraryStorageFactory`, `ILibraryChangeMonitor`, and
  `IPreparedLibraryRestore` (`SongCount`/`SetlistCount`/`Warnings`,
  `IDisposable`). `Core/Import/`: `ImportDraft`/
  `ImportOutcome`/`ImportConfidence`, `IWebSheetImporter`,
  `PasteSheetImporter` (ChordPro → aligned → plain
  cascade, Ultimate-Guitar-aware cleanup, `FromChordPro` for file import —
  always a fresh `Guid`, never an automatic write) and `AlignedSheetParser`
  (bounded EN/IT chord-token grammar, bracketed section headings →
  `{section:}`, `xN`/`ad libitum` repeats → `{comment:}`, single-blank
  padded pairing when demonstrable).
- `src/ChordDesk.Storage.FileSystem/` — storage + archive only; implements
  the neutral Core contracts. `Repositories/FileLibraryRepository`
  (`library.json`
  version marker, `Songs/`, `Setlists/`, `Trash/`, `Data.lock` beside the root,
  SHA-256 revisions, atomic same-directory writes, gated scan/mutations,
  reparse-point rejection, duplicate alias/ID exclusion, create-only PNG
  chart-image attachments loaded through `SongSnapshot.Images`, create-only
  referenced MP3 audio attachments (validated payloads, exact-match
  occupied-path refusal, never auto-pruned) plus the bounded read-only
  `OpenSongAudioAsync` playback stream that re-verifies the live chart
  still references the leaf, and revision
  checks on song and setlist updates/deletes) implements
  `ILibraryStorage`; `PrepareRestoreAsync`/`ApplyRestoreAsync` forward to
  `Archive/LibraryArchive` and reject any `IPreparedLibraryRestore` handle
  the provider did not prepare (`ArgumentException`, before file IO).
  `Monitoring/LibraryWatcher`
  (Windows `FileSystemWatcher`, serialized debounced coordinator,
  `RequestRefresh()` seam, `Rebind()`) implements `ILibraryChangeMonitor`.
  `FileLibraryStorageFactory` (`AddFileLibraryStorage()`) is the DI
  singleton — it creates independent `ILibraryStorage` instances per root.
- `src/ChordDesk.Importers.Web/` — the URL import pipeline:
  `HttpSheetFetcher` (no auto-redirect, no cookies,
  no proxy — every hop validated by `ImportUrlPolicy` and every connection by
  `ConnectCallback`; HTTP only allowed to redirect to HTTPS; 5 redirects /
  15 s / 2 MiB decoded caps), `ImportHostPolicy` (paste-only hosts such as
  ultimate-guitar.com never reach the network — checked before fetch and again
  on the final post-redirect URI), `GenericHtmlSheetExtractor` (AngleSharp,
  DOM in memory only), `WebSheetImporter : IWebSheetImporter` dispatching
  over injected `IEnumerable<ISheetSourceAdapter>`. Registered via
  `AddWebSheetImport()` (`TryAddSingleton` fetcher + importer).
- `src/ChordDesk.Importers.<Site>/` — one project per site adapter, owning
  its host match in `Matches(Uri)` (contract `ISheetSourceAdapter`,
  `AdapterMatch`, `AdapterResult`, `FetchedPage` lives in
  `ChordDesk.Core.Import`). Each registers itself via an
  `Add<Site>Importer()` extension →
  `TryAddEnumerable(ServiceDescriptor.Singleton<ISheetSourceAdapter, T>)`.
  Current: `ChordDesk.Importers.AccordiESpartiti` (Core + AngleSharp +
  DI.Abstractions only).
- `src/ChordDesk.Metadata.MusicBrainz/` — `MusicBrainzSongMetadataLookup`
  (owns/disposes its `HttpClient` when built through DI; injectable client
  for tests) registered via `AddMusicBrainzMetadata()`
  (`TryAddSingleton<ISongMetadataLookup>`).
- `src/ChordDesk.Sync.GoogleDrive/` — optional Google OAuth and Drive
  transport using `drive.file`. `GoogleDriveLibraryExchange`
  (`IDriveLibraryExchange`, `AddGoogleDriveDiscovery()`) runs the ZIP
  exchange: `DriveExchangeClient` finds the single accessible
  `ChordDesk.zip` under My Drive (duplicates refuse), downloads it
  bounded into private workspace scratch, and the archive pipeline
  restores it to a temp repository — never the user's library. The same
  filesystem exchange then plans/applies add-only against the staged
  copy via `IStagedFolderLibraryExchange` (no exchange marker required),
  and the merged staging directory — not the local library — is zipped
  and sent back: a v2 `If-Match` media PUT bound to the preview's strong
  ETag, or a generated-id multipart create when no file existed. Any
  drift between preview and write fails closed; writes are never retried
  and remote content is never deleted. The legacy destination-discovery
  services stay registered for compatibility but are no longer driven by
  the app UI.
- `src/ChordDesk.Sync.FileSystem/` — shared-folder exchange: a stateless
  `IFolderLibraryExchange` (`AddFileSystemSync()`) that takes the active
  `ILibraryStorage` per call, independently of the Drive adapter. The
  managed folder holds the ordinary library files, not an archive. Apply
  rechecks the preview, creates missing files only, and reports
  differences rather than replacing conflicting versions. The same
  provider also implements `IStagedFolderLibraryExchange` for
  provider-owned staging trees.
  Audio never rides loose: the Songs scan skips `*.mp3` on the first pass,
  then re-tracks only the generated names an existing chart's parsed
  metadata references, and each item's `Files` list carries usable
  referenced MP3s ahead of the sidecar so bytes compare and travel with
  the chart — orphans and corrupt payloads stay put on both sides.
  `LibraryArchive` holds the same bar on write: an MP3 entry is created
  only after its hash-matched captured bytes pass `IsUsable`, so a
  corrupt referenced attachment aborts the whole export instead of
  producing an archive restore would reject.
  A shared folder's `library.json` carries a unique exchange ID. Writers
  use the same exclusive sibling lock the library repository uses, then
  publish each new file with a same-directory rename that refuses to
  overwrite. If a run is interrupted, preview again to see what landed.
- **Deletion tombstones** (`SongDeletion`/`SongDeletionCodec`,
  `Core/Sync/`): deleting a song writes a permanent
  `Songs/<guid>.deleted.json` marker (`formatVersion:"1.0"`, `songId`,
  `deletedAtUtc`; ≤4 KiB) under the mutation gate BEFORE
  `MoveItemToTrash` runs — the recorded instant is `UtcNow` never earlier
  than a valid existing marker, and an unsafe or malformed marker refuses
  the delete rather than being replaced. Markers are kept indefinitely so
  a restored chart can coexist with them and no stale copy resurrects;
  deletions predating this feature carry no marker and are never inferred
  from Trash or missing files — re-delete to record one.
  `LibraryArchive` enumerates, whitelists and canonicalizes markers like
  any Songs file (they are never synthesized as sidecars) and refuses an
  archive whose staged tombstone fails `Read` against its own name id,
  even with no matching chart. `FolderLibraryExchange` parses every
  `Songs/*.deleted.json` into the inventory's deletion table — a
  malformed marker fails the whole scan — then plans tombstoned ids
  separately from the add-only path: the latest valid deletion wins, a
  live copy needs a TRUSTED sidecar instant (first-party `sha256:` stamp
  that still matches the chart bytes — opaque imported stamps and stale
  stamps are unknown and conflict with zero side effects), a stale live
  copy (≤ deletion instant) plans a reviewed soft-delete of chart +
  sidecar + exclusive companion resources to that side's Trash after the
  marker lands (shared files stay; setlist refs stay dangling — details
  under exclusive-resource cleanup below), a strictly newer live copy restores
  through the normal add path, two newer copies fall back to the ordinary
  equality/conflict rule, and every side lacking the latest marker
  records it. Four appended `FolderExchangeDirection` values carry these
  reviewed rows (`DeleteOn`/`RecordDeletionOn` × `SharedFolder`/`Device`);
  apply counts them in the change total and the Drive adapter counts them
  as outbound/inbound (a deletion-only outbound still uploads the merged
  ZIP; staging keeps the marker and excludes Trash).
- **Exclusive-resource Trash cleanup** (`SongResourceCleanup`,
  `Storage.FileSystem/`): when a chart is deleted — locally or via a
  reviewed exchange apply — its referenced companions (safe PNG leaves
  from `{image:…}` + the two audio slots) move with it only if NO other
  chart on that side still references them. Exclusivity is proven by
  parsing every OTHER `.cho` in the same flat `Songs` folder — including
  titleless and duplicate files, never the catalog — and the list always
  comes from the chart bytes themselves (verified disk bytes locally,
  `item.Files[^1]` in a reviewed apply), never from sidecar claims. Any
  unreadable, reparse, oversized or unparseable sibling collapses the
  answer to empty: a shared or unprovable file is always left behind.
  Companions are further restricted to real verified payloads (sync:
  tracked previewed files whose bytes re-verify at move time, minus any
  leaf a planned incoming song on the same target will still need). The
  ordered move is sidecar → companions → chart, all restored in reverse
  on failure: no companions keeps the flat unique-name Trash convention,
  with companions everything lands in one `Trash/<item-id>.<guidN>/`
  folder under the original leaf names. Detaching a slot and setlist
  deletes never collect files.
- `src/ChordDesk.App/` — .NET MAUI app (plain `Microsoft.NET.Sdk`),
  `net11.0-windows10.0.19041.0` (Windows only) and `net11.0-android`
  (min API 29). The UI is fully native MAUI under `Native/`; feature
  services live under `Features/<Area>/` (namespace matches folder). The
  former Blazor UI is retired and removed entirely; the reader script it
  once hosted lives at `Native/Sheets/reader.js` (embedded as the
  `ChordDesk.Reader.js` assembly resource), and the test-only
  HTML/CSS/JS fixtures it used live under
  `tests/ChordDesk.BrowserTests/Fixtures/Web/`.
  - `Features/Library/LibrarySession.cs` — singleton: owns the
    `ILibraryStorage` + `ILibraryChangeMonitor` created through the injected
    `ILibraryStorageFactory` (the root can switch, so no DI repo), offloads IO
    with `Task.Run`, publishes immutable `LibrarySnapshot` via `Changed`,
    reports status/init errors; root from injected `IPreferences` or the
    beside-exe `Data` default; archive export/restore forward through the
    storage interface.
  - `Features/Import/ImportDraftBuffer.cs` — single-slot Put/Take hand-off from the
    import page to the editor (`/new?import=1`); the draft is only persisted
    when the user presses Save.
  - `Features/Reader/ReaderPreferences.cs` — persisted font size, chord naming,
    continuous scroll speed, paged auto-scroll interval, preferred page
    count (interval and speed selectable on `/settings`). Per-song
    overrides keyed by chart id: remembered transpose (`Get/SetTranspose`,
    ±12 clamp, 0 clears) and auto-scroll timing (`Get/SetPagedIntervalMs`,
    `Get/SetScrollSpeed` — null falls back to the globals). Capo stays a
    session-only display hint — never written to the `.cho`.
  - `Features/Sheets/SheetParser.cs` (with `SheetModel`) — `SongDocument` → `SheetChart` (`{section:}`,
    `{start_of_*}`, `{comment}`, `[Heading]` → sections; `[Chord]` tokens →
    chord/lyric units; stable `data-bid` block ids for pagination anchors).
    Notation openers consume their whole environment: TAB/grid lines ride
    as `Literal` source on `SheetLine` (`Notation`/`GridBeats`/`CommentStyle`/
    `ImageCaption` records) until the matching terminator — never
    re-tokenized; `{comment_italic}`/`{comment_box}`/`{highlight}` map to
    fixed comment-style classes (legacy `{cb}` keeps its plain mapping).
  - `Features/Sheets/SheetView.razor` — shared renderer used by reader,
    editor preview, and print view; renders chords through
    `ChordTransposer.FormatDisplay` (transpose + `Naming`).
  - `Features/Library/Library.razor` — `/`: `LibrarySearch` ranked token
    search (accent/case/punctuation fold, artist + tag filter selects,
    clear/reset, match counts), repair issues, New/Edit. Rows use the full
    workspace width (`.library-workspace`) as a grid table — title/artist
    plus Album·Year, Key·Capo, Length and tag cells projected from
    `SongSummary` optional fields during the repository scan (no extra disk
    reads); cells collapse under 720px.
  - `Features/Setlists/Setlists.razor` + `SetlistEdit.razor` — `/setlists` and
    `/setlists/{id}/edit`: name, add/remove/reorder entries (duplicate entries
    allowed, each with its own id), delete with confirmation, Play into reader.
  - `Features/Songs/SongEdit.razor` — `/edit/{id}` + `/new`: identity row
    (title/artist + optional "Find details" lookup), `<details>` groups for
    Playing (key/capo/tuning/tempo/duration) and Catalog (album/year/tags/
    source), an Additional-fields editor that projects legacy directives
    (copyright/notes/credits/composer/lyricist/arranger) plus free-form
    `chorddesk_field` pairs into removable rows — origin, not the row's
    name, decides the wire type on save; duration validated as
    `m:ss`/seconds (blank clears, invalid blocks save); body textarea with
    live preview, preserved `UnknownHeader`, save/discard with dirty
    confirmation, conflict → reload or Save-as-new (`new Guid`,
    `expected: null`). Opt-in **autosave** (`editor.autosave` preference,
    off by default): 1.5 s debounce on real edits (`MarkDirty` also bumps
    an edit generation — a write that lands mid-edit never clears dirty),
    saved charts only (new/sample/import need an explicit first Save),
    serialized with manual Save/SaveAsNew/Reload through one semaphore,
    conflicts park autosave instead of retrying, and the pending timer is
    cancelled on dispose/discard/reload/manual save. Lookup checkboxes
    don't mark dirty (input events stopped at `.lookup-panel`) — only
    Apply does.
  - `Features/Reader/Reader.razor` — `/reader/{SongId:guid}` (+ `?setlist=`
    `&entry=` session): paged/continuous modes, 1/2/3 preferred pages,
    auto-scroll (per-song delay/speed via `ReaderPreferences`, Reset falls
    back to globals), keep-awake, font size, per-song remembered transpose
    (display only — the sounding key is not inferred) + a Reset control,
    capo display ("play the written shapes at this fret", 0 = None),
    chord-name spelling selector (As written / C D E / Do Re Mi, persisted
    globally), flat preference, external-change notice with
    explicit reload, setlist prev/next over a copied entry array (missing
    entries show as unavailable). The always-visible `.reader-actions` row
    keeps Back, page/song arrows (aria-labeled), Auto/Pause, **Focus** and a
    **Tools** disclosure (`aria-expanded`/`aria-controls` → `#reader-tools`,
    closed by default); the panel holds page-count (`aria-pressed`), mode,
    keep-awake, font, transpose/capo/flat spelling, Edit and Print — hidden
    entirely while `focus` is on. Window `Deactivated`/`Stopped` release
    keep-awake and stop auto-scroll; `Activated`/`Resumed` re-apply
    keep-awake only while opted in. All JS interop funnels through one
    guarded helper (`JSDisconnectedException` → actionable status, no
    analyzer suppressions).
  - `Features/Settings/Settings.razor` — `/settings`: library folder via
    `IFolderPicker` (Windows `FolderPicker` anchored to the MAUI window);
    selection persisted only after the library opens cleanly.
  - `Features/Printing/PrintSheet.razor` — `/print`: renders the immutable
    `PrintSession.Request` captured on Reader → Print (full chart once,
    metadata, print CSS, no controls in output); optional "include current
    transpose/capo" checkbox. Buttons disabled without a request.
  - `Native/Sheets/reader.js` — measured pagination engine (embedded as
    `ChordDesk.Reader.js`): hidden `.measure`
    copy at real slot width, leaf flow blocks (`data-bid`), greedy pack with
    keep-with-next (headers/section titles stay with their next line),
    over-tall wrapped lines split by unit rows, clones into a JS-owned `.pages`
    host, `ResizeObserver`+`fonts.ready` repagination anchored on the first
    visible block, one logical `start` for buttons/swipe/keys/auto-scroll,
    debounced report dedup (no render loop), RAF fractional continuous scroll,
    AbortController disposal.
  - `Platforms/Windows/` — `WindowsFolderPicker` (anchored `FolderPicker`),
    `WindowsChartPrintService` (`PrintToPdfAsync` → temp → `FileSavePicker`,
    browser `ShowPrintUI`, header/footer off; every call receives the
    caller's own `WebView` and runs `EnsureCoreWebView2Async` on its live
    handler `WebView2` — there is no shared accessor or captured session),
    `WindowsTransferPicker`;
  - `Platforms/Android/` — `AndroidChartPrintService` (off-screen WebView +
    `PrintManager`, per-job retained view/adapter), `AndroidTransferPicker`
    (ACTION_OPEN/CREATE_DOCUMENT), `AndroidFolderPicker` not supported.
  - `MauiProgram.cs` — sets `WEBVIEW2_USER_DATA_FOLDER` to
    `%LOCALAPPDATA%\ChordDesk\WebView2` **before** host creation; the
    composition root is one chain —
    `services.AddChordDeskApp().AddFileLibraryStorage().AddWebSheetImport()
    .AddAccordiESpartitiImporter().AddMusicBrainzMetadata()` — followed by
    `AddChordDeskWindows()` / `AddChordDeskAndroid()` per target
    (`Platforms/<OS>/…ServiceCollectionExtensions.cs`). `AddChordDeskApp`
    (`AppServiceCollectionExtensions.cs`) registers `IPreferences`, the app
    state singletons (`LibrarySession`, `ReaderPreferences`) and `TryAdd`
    Null fallbacks for the platform contracts — any other target keeps those
    placeholders.
- `tests/ChordDesk.Tests/` — xUnit: codec tables, UUIDv5 vector, repository
  save/conflict/duplicate/setlist/trash tests, watcher coalescing, transposer
  tables, archive round-trip/rejection/recovery, import pipeline, Stage-1-review
  regressions.
- `tests/ChordDesk.BrowserTests/` — Playwright suite over the app's embedded
  `ChordDesk.Reader.js` script plus the test-only `Fixtures/Web/` CSS/JS
  assets via a test-only host page
  (`ReaderHost`), no app server: paged navigation/clamp, slot fallback,
  `data-bid` anchoring, timed auto-scroll, gesture pause, print-media
  rendering, and theme checks (dark shell/light sheet computed colors with a
  WCAG AAA contrast floor, no horizontal overflow at phone width). Requires
  a one-time `playwright.ps1 install chromium` before first run.

### UI theme

> Historical note: these stylesheets described the retired Blazor shell.
> They now live only as browser-test fixtures under
> `tests/ChordDesk.BrowserTests/Fixtures/Web/` — the native MAUI app
> expresses the same tokens through XAML resources and `Native/` styles.

- `Fixtures/Web/theme.css` — design tokens: Windows-slate shell
  (`--app-bg #202329`, `--surface #272b33`, `--accent #8bb9ff`,
  `--accent-ink #102544`), light sheet
  (`--sheet-bg #fcfdff`, `--sheet-ink`, `--sheet-chord`), semantic
  warn/danger vars, `color-scheme: dark` on the shell / `light` on sheet
  surfaces. `--shell-head-font` (Segoe UI Variable Display) covers shell
  chrome while `--head-font` (Georgia) stays scoped to chart/editor type.
- `Fixtures/Web/app.css` — reset, Fluent app shell: `.app-shell` grid
  `184px minmax(0,1fr)` with a left `aside.navigation-pane` (linked
  wordmark + segmented entries, 3px accent rail + soft fill on the active
  item, Settings pinned to the bottom via `.nav-end`). At ≤640px the shell
  switches to `auto minmax(0,1fr) auto` rows and `.navigation-pane` goes
  `display:contents` — wordmark row, workspace, and four equal bottom-nav
  entries pinned to `grid-row` 1/2/3 (DOM order alone would float the nav
  to the top). Reader pages compact the pane to a 56px icon rail via
  `.app-shell:has(.reader-root)` (labels clipped, still accessible);
  `.reader-root[data-focus="true"]` drops the pane entirely. Controls
  (`.action-button` + `.primary` fill, `.button-group`, `.small-action`,
  `.row-link`, `.toggle-field`, `.action-status`), forms, lists, editor
  split: 6px control / 8px surface radii, ~36px fine-pointer height,
  44px under `@media (pointer: coarse)`; `.nav-arrow` reader arrows are
  44px/48px.
- `Fixtures/Web/reader.css` — reader layout (`.reader-actions`,
  `.reader-tools`, `.reader-status`), `.pages-viewport`/`.sheet-page`/
  `.measure`, continuous `.sheet-scroll`, sheet typography and all
  `@media print` rules (white page, dark ink, `.navigation-pane` and all
  chrome hidden, `.app-shell` released to `display:block`, `.print-wrap`
  overflow released).
- The retired Blazor `wwwroot/index.html` loaded theme → app → studio →
  reader css; no Bootstrap, no viewport zoom lock, no scoped-css bundle.
  Native assets retinted to slate/ice:
  `appicon.svg` bg `#202329`, `MauiIcon`/`MauiSplashScreen`
  `Color="#202329"`, Android `colors.xml` (`colorPrimary #244878`).

### Brand

- `wwwroot/brand/chorddesk-mark.svg` — minimal chord-diagram mark: rounded
  `#244878` tile, `#aacaee` strings/frets as one path, three white/ice
  finger dots. Used as the nav wordmark, favicon and `#app` boot-state
  logo; the same geometry is the adaptive-icon foreground
  (`appiconfg.svg`, viewBox `-18 -18 100 100`) and `splash.svg`, on the
  slate `appicon.svg` background.
- `wwwroot/brand/ui-icons.svg` — local outline sprite (`library`,
  `setlists`, `import`, `settings`, `plus`, `search`, `refresh`, `arrow`,
  `edit`, `diagram`), consumed via `Components/Shared/UiIcon.razor` (`<use>` +
  symbol id, `aria-hidden`, `currentColor` stroke).
- `Components/Shared/PageHeading.razor` — shared `Eyebrow`/`Title`/`Description`
  h1 header used on Library/Setlists/Import/Settings inside `.workspace`
  (~70rem left-aligned measure under `.page-pad`); pages pass no Eyebrow —
  the count lives in the subtitle.
- `css/studio.css` — wordmark, `.app-loading`, `.page-heading`, hero
  onboarding panel (slate icon tile holding the mark, hidden under 640px),
  one 160ms `prefers-reduced-motion`-gated reveal.
- Empty library renders the `library-hero` panel (Start your songbook →
  primary New chart / Import a sheet / Try a sample text action); loading
  uses a `role=status` placeholder, `InitError` keeps the Settings link.

### Paging rule

All navigation (buttons, touch swipe, arrow keys, paged auto-scroll) uses the
same clamped step, now inside `reader.js`:

```js
start = Math.min(Math.max(0, start + delta), Math.max(0, pageCount - visible));
```

Page boundaries are measured from rendered DOM, not source sections:
`visible = min(preferred, floor((viewportWidth - padding + gap) / (460 + gap)))`
with a floor of 1; each page packs flow blocks up to the usable height and
repagination restores position via the `data-bid` anchor of the first visible
block.

### Chord diagrams

- `Features/Chords/ChordDiagram.razor` renders a voicing as inline SVG — nut/
  fret wires, strings low→high left→right, ×/○ markers, filled fret dots,
  a start-fret label when the shape sits above fret 1, and a
  `role="img"` aria-label enumerating per-string "muted/open/fret N".
  (SVG `<text>` collides with Razor's `<text>` pseudo-element, so the
  three text nodes are emitted as `MarkupString`.)
- `/tools` (`Features/Chords/Tools.razor`) is a standalone explorer: typed chord
  lookup, common-chord chips, and a tuning override select; it accepts
  `?chord=` + `?tuning=` for hand-off from the reader. The main nav order
  is Library, Setlists, **Tools**, Settings (the Import entry moved out of
  the nav — the Library page still carries its Import affordances).
- `Features/Chords/ChordVoicingPanel.razor` is the shared variations view:
  `FindVariations` list + ◀ ▶ variant navigation ("n of m"), the low→high
  fret row (0 open, x muted), and the suggested-voicing caption; the
  variant index resets whenever a new list arrives (new chord/tuning).
- Reader opt-in: `SheetView.ChordInteraction` renders each displayed chord
  as `<button class="ch chord-trigger" data-chord-token>` (plain spans
  when off, so Print/Editor stay inert). Paged clones drop Blazor event
  wiring, so `reader.js` installs a delegated click handler on the sheet
  surface that forwards `data-chord-token` to `[JSInvokable]
  OnChordActivatedAsync`; a native `<dialog>` (`.chord-dialog`) shows the
  suggested voicing resolved through the chart's tuning (or standard when
  the tuning isn't in the catalog) plus a Tools link for overrides.
  `openDialog` dismisses on Escape *and* on a true backdrop click
  (target is the dialog element itself and the point lies outside its
  border box — padding/content taps are ignored), both routed through one
  close notification guarded by a WeakSet so re-renders can't stack
  listeners. Opening the dialog pauses auto-advance; nothing interactive
  renders in Live mode or print.

## Toolchain

Package versions are centrally pinned in `Directory.Packages.props` (CPM —
csproj `PackageReference`s carry no `Version`): AngleSharp `1.11.1`,
Microsoft.Maui.Controls `11.0.20`, Logging.Debug `11.0.1`,
Microsoft.NET.Test.Sdk `18.13.0`, xunit `2.9.3` +
xunit.runner.visualstudio `4.0.2` (v4 adapter runs the v2 framework),
coverlet.collector `10.1.1`, Microsoft.Playwright `1.66.1`. Shared
`Nullable`/`ImplicitUsings` live in `Directory.Build.props`; `.editorconfig`
pins UTF-8 (no BOM), 4-space code / 2-space project XML, final newline.

| Item | Value |
| --- | --- |
| SDK | .NET SDK `11.0.101` (pinned in `global.json`, `rollForward: latestPatch`); 9.0.321 also installed |
| Workloads | `android` 37.2.31, `maui-windows` 11.0.0 (both via VS), plus ios/maccatalyst/wasm-tools |
| `maui-android` | **not required** — the `android` workload alone restored and built `net11.0-android` (verified below) |
| Windows TFM | `net11.0-windows10.0.19041.0` |
| Android TFM / min API | `net11.0-android`, `SupportedOSPlatformVersion` 29.0 |
| Windows packaging | unpackaged (`WindowsPackageType=None`), self-contained win-x64 |
| WebView2 | Evergreen runtime still required at runtime (self-contained publish does not bundle it) |

`ChordDeskIncludeAndroid` (default `true`) gates the Android TFM so a Windows
host build works on a machine without the Android workload:
`-p:ChordDeskIncludeAndroid=false`.

## Commands (verified on this machine, 2025-12-18)

```powershell
# restore + build, Windows host
dotnet restore src/ChordDesk.App/ChordDesk.App.csproj
dotnet build src/ChordDesk.App/ChordDesk.App.csproj -f net11.0-windows10.0.19041.0

# unit + integration tests (344 tests)
dotnet test tests/ChordDesk.Tests/ChordDesk.Tests.csproj

# Android build (worked with the `android` workload alone)
dotnet build src/ChordDesk.App/ChordDesk.App.csproj -f net11.0-android

# browser tests (one-time browser install first)
pwsh tests/ChordDesk.BrowserTests/bin/Debug/net11.0/playwright.ps1 install chromium
dotnet test tests/ChordDesk.BrowserTests/ChordDesk.BrowserTests.csproj

# release outputs — the MSBuild publish profiles (what Visual Studio invokes);
# all three land at fixed paths under artifacts/visual-studio/
dotnet publish src/ChordDesk.App/ChordDesk.App.csproj -f net11.0-windows10.0.19041.0 -c Release -r win-x64 -p:PublishProfile=WindowsFolder
dotnet publish src/ChordDesk.App/ChordDesk.App.csproj -f net11.0-windows10.0.19041.0 -c Release -r win-x64 -p:PublishProfile=WindowsSetup   # also compiles the Inno installer
dotnet publish src/ChordDesk.App/ChordDesk.App.csproj -f net11.0-android -c Release -p:PublishProfile=AndroidApk
```

### Visual Studio publish profiles

`src/ChordDesk.App/Properties/PublishProfiles/` ships three FileSystem
profiles, each landing under the ignored `artifacts/visual-studio/` tree:

- **WindowsFolder** — unpackaged self-contained win-x64 portable payload
  (`windows-folder/`).
- **WindowsSetup** — imports WindowsFolder, publishes to
  `windows-setup/payload/`, then a `BuildChordDeskSetup` target
  (`AfterTargets="Publish"`, Windows TFM only, skipped during design-time
  builds) runs `packaging/windows/Build-Installer.ps1
  -PublishedAppDirectory … -OutputDirectory … -Force`, producing the
  per-user installer next to the payload. The script skips its own
  publish when given a directory, resolves ISCC from `-CompilerPath`,
  `CHORDDESK_ISCC`, PATH, the repo-local `artifacts/tooling/InnoSetup/`,
  or standard install dirs, and still refuses payloads containing `Data*`.
- **AndroidApk** — `net11.0-android` Release APK
  (`android-apk/com.chorddesk.app-Signed.apk`), embedded assemblies,
  signed with the workstation **debug** key only (`AndroidKeyStore=false`)
  — fine for sideloading, never for distribution. For a real release
  signature use VS **Archive Manager → Distribute → Ad Hoc** with your own
  keystore; note the installer-side upgrade key pin means a signature
  change requires uninstalling the debug-signed build first.
  `AndroidPackageFormats=apk` is also set project-level for Android
  Release so Archive Manager doesn't default to an .aab.

In Visual Studio: pick the **Windows Machine** target + Release/x64,
right-click the **ChordDesk.App project** (not the solution) → Publish
and choose the profile if offered. Some VS versions hide Folder Publish
for unpackaged MAUI — the CLI commands above are the exact equivalent and
work in the IDE's Developer Terminal. Android: select the Android target,
Release → Publish/Archive Manager → Distribute → Ad Hoc with a user
release key, or run the profile command in the VS terminal.


### Verified results

- `dotnet test tests/ChordDesk.Tests` — **344/344 pass** (unit + integration;
  includes duration/custom-field codec, LibrarySearch, MusicBrainz
  stub-handler (retry/fallback/malformed), `FormatDisplay` naming tables,
  GuitarDiagramLookup curated-variation tables, aligned-paste
  regression tables, and the `ModuleCompositionTests` DI-module seam tests).
- `dotnet test tests/ChordDesk.BrowserTests` — **25/25 pass** (Playwright,
  headless Chromium 161 / playwright v1260). Covers brand sprite decode,
  the 56px reader icon rail, focus-mode pane removal, bottom-nav fit at
  320/375px, delegated chord-trigger clicks (paged clones + continuous),
  chord-trigger typography parity, dialog inside/backdrop/Escape
  dismissal, print chrome hiding, and theme colors.
- `dotnet build -f net11.0-windows10.0.19041.0` and `-f net11.0-android` —
  **succeeded, zero warnings** (earlier BL0016/CS0649/BL0012 warnings were
  fixed; NU1902 is gone with AngleSharp 1.11.1).
- The Windows x64 self-contained publish succeeds at
  `artifacts/visual-studio/windows-folder/`. An earlier build was verified
  to launch on the development PC (it created its portable
  `Data/library.json`).
- No Android device/emulator was attached, so on-device checks (offline
  launch, Surface touch, native printing, Android deployment) were not run —
  report them only after they actually run.

## Import pipeline (Stage 3)

- `/import` offers three entry points: URL fetch, pasted text, and a
  `.cho/.chopro/.pro/.crd` file picker (2 MiB cap, normalized through
  `PasteSheetImporter.FromChordPro`). Every path produces an `ImportDraft`
  that lands in the editor unsaved; warnings and provenance are shown there.
- `ultimate-guitar.com` is a **paste-only** host: `ImportHostPolicy` marks it
  `PasteRequired`, which `WebSheetImporter` enforces before any request and
  again on the final URI after redirects, so a redirect into UG also bails.
  The paste view is UG-aware (strips `[ch]..[/ch]` markup, page chrome, and
  claims `Capo:`/`Key:`/`Tuning:` labels) because that is the sanctioned path.
- `HttpSheetFetcher` uses `SocketsHttpHandler` with `AllowAutoRedirect=false`,
  `UseCookies=false`, `UseProxy=false`; `ConnectCallback` resolves DNS itself
  and rejects non-public destination addresses at connection time (the
  HttpClient `Host` header is pinned so TLS/SNI still work). URI policy
  rejects userinfo, non-default ports, non-http(s) schemes, and literal
  private/reserved IPs up front; each redirect hop is re-validated and the
  loop is bounded at 5 redirects / 15 s / 2 MiB of decoded HTML. No assets or
  scripts from source pages are fetched or executed.
- `ChordDesk.Importers.AccordiESpartiti.AccordiESpartitiSheetAdapter` (its own
  project, Core + AngleSharp only) extracts `h1#post-title`, `#category-name`,
  `pre > .chiave` (aligned sheet), and `#credits`; the `name="DO"` attribute
  is a pitch notation, **not** the song key, and is never used as such. Its
  `Matches` is the exact domain + `www` on the IDN host minus trailing dot —
  no Accordi constants live in the storage project. Accordi e Spartiti's
  terms/permission for automated fetch could not be confirmed — the adapter
  exists with synthetic fixtures only; do not assert otherwise.
- `WebSheetImporter` composes as `(IHtmlSheetFetcher, IEnumerable<ISheetSourceAdapter>)`;
  the app registers adapters explicitly
  (`TryAddEnumerable` inside `AddAccordiESpartitiImporter()`).
  Selection is by `Matches` on the **final** post-redirect URI.
- `GenericHtmlSheetExtractor` scores candidate blocks (`pre`, chord-like
  class/id containers, `<article>`/`<section>`) by bracketed-chord density,
  aligned chord-row count, and content length; it only runs when the host
  policy allowed the fetch and any registered adapter returned `NoMatch`.

## Optional recording lookup (MusicBrainz)

- `ISongMetadataLookup.FindAsync(title, artist, ct)` →
  `IReadOnlyList<RecordingSuggestion>` (recording id, title, artist, album,
  year, duration). Implemented by
  `ChordDesk.Metadata.MusicBrainz` `MusicBrainzSongMetadataLookup`: single endpoint
  `https://musicbrainz.org/ws/2/recording`, escaped quoted Lucene
  `recording:"…" AND artist:"…"` terms, `limit=8&fmt=json`, descriptive
  User-Agent `ChordDesk/1.0 (ChordDesk offline songbook; optional recording
  lookup)`, requests serialized at one per second on a monotonic clock with
  a 10 s budget covering every attempt, and a 1 MiB decoded cap. A 429/503
  earns one retry (Retry-After honored only up to 3 s, otherwise 1 s) then
  a clear "busy" message; when a title+artist query matches nothing, one
  title-only fallback runs and results are still presented as suggestions
  (they may name a different artist). Malformed JSON is a polite failure.
  Artist names are assembled from
  `artist-credit` join phrases; duration from `length` ms; album/year from
  the first release only — a hint, not a canonical claim. No lyrics/key/
  tuning are fetched, ever.
- The editor's "Find details" button is the only trigger; results render as
  a selectable list with a per-field apply step (checkboxes default-checked
  only on currently-blank fields — typed values are never overridden unless
  explicitly selected). In-flight requests are cancelled on navigation or a
  newer lookup; failures surface the reason and manual entry stays usable.

## Print presenter (Stage 4)

- `PrintSession.Request` (`SongSnapshot + Transpose + CapoOverride +
  PreferFlats`) is captured once when the reader's **Print** button navigates
  to `/print`; the view renders the full chart once from that immutable
  snapshot via the shared `SheetView` — no viewport, no controls, no
  navigation UI in the output. "Include current transpose/capo" (default
  off) selects the request's display settings vs the saved values; the
  metadata line lists key/capo/tempo/duration/tuning.
- Print CSS lives in `PrintHtmlBuilder`'s `PrintCss` constant, mirrored by
  the test-only `Fixtures/Web/reader.css` `@media print` rules (`@page`
  margins, `.cu`/`.sheet-line` `break-inside: avoid`, heading
  `break-after: avoid`, screen chrome hidden). `PrintHtmlBuilder` produces
  the same markup + an embedded copy of those rules for the Android
  dedicated WebView — keep them in sync.
- `IChartPrintService` (`CanSavePdf`, `CanPrint`, `SavePdfAsync(name)`,
  `PrintAsync(title)`):
  - Windows (`WindowsChartPrintService`): `ShowPrintUI(Browser)` for
    printing; `PickSaveFileAsync` → `PrintToPdfAsync` to a **same-directory
    temp file** → `File.Move(overwrite)` so cancel/failure leaves nothing
    partial and replacement only happens via the picker.
  - Android (`AndroidChartPrintService`): dedicated off-screen
    `Android.Webkit.WebView` (JavaScript off) loaded with the app-generated
    HTML via `LoadDataWithBaseURL(null, …)`; on `OnPageFinished` →
    `PrintManager.Print(title, webView.CreatePrintDocumentAdapter(title), …)`;
    view + adapter retained until the job reaches a finished state.
    `CanSavePdf = false` — Android's print UI offers Save as PDF itself.

## Archive transfer (Stage 5)

- `Storage.FileSystem/Archive/LibraryArchive` + `PreparedLibraryRestore`
  (the concrete handle behind `Core/Library/IPreparedLibraryRestore`).
  Bounds: 5,000 entries (counted across **all** zip entries incl. directory
  placeholders), 2 MiB per file, 100 MiB expanded total — enforced on
  **actual streamed bytes**, not declared entry lengths (a declared/actual
  mismatch rejects the archive).
- **Export**: under `repo.MutationGate`, takes a sorted inventory of
  `library.json`, `Songs/*.cho`, safe-named flat `Songs/*.png`,
  `Setlists/*.json` (reparse points and
  over-limit files rejected before any read), SHA-256s every source,
  streams into the zip while re-hashing (a mismatch aborts mid-write),
  then re-inventories and re-hashes — a file added, removed or modified
  during export aborts rather than shipping a mixed snapshot. The app
  stages the zip to a temp file before the save picker opens.
- **Entry policy** (restore): only `library.json`, flat `Songs/*.cho`,
  `Setlists/*.json`, flat `Songs/*.png` whose leaf passes the
  ASCII/device-name image-name rules (staged PNG payloads are then verified
  structurally — signature + IHDR — before the staged scan), flat
  `Songs/audio-<guidN>.mp3` attachments (staged payloads verified through
  `SongAudioReference.IsUsable`), and flat `Songs/score-<idN>-<guidN>.<ext>`
  score companions (staged payloads verified through
  `ScoreFileReference.Validate`, and every referenced leaf must be present
  or the restore is rejected); rejects
  `..`/empty segments, `\`, `:`/absolute paths,
  nesting, wrong extensions, trailing space/dot names (basename too),
  Windows-invalid characters, reserved DOS device basenames
  (CON/PRN/AUX/NUL/COM1-9/LPT1-9/CONIN$/CONOUT$), NFC+case-insensitive
  duplicate names, and unix-symlink entries (checked **before** the
  directory-entry skip). Only `Songs/` and `Setlists/` directory
  placeholders are allowed; any other dir entry rejects.
- **Prepare**: extracts to `<root>.restore-<guid>` (sibling, same volume),
  then initializes a staged `FileLibraryRepository` over it — marker
  version, UTF-8, titles, IDs and setlist schema are validated by the real
  scan; any issue rejects. Only missing song references survive, as
  warnings on `PreparedLibraryRestore` (counts for the confirmation UI).
  Dispose deletes staging when never applied.
- **Apply**: verifies the staging dir still matches the deterministic
  `<root>.restore-<guid:N>` sibling naming under the same parent, rejects
  reparse points at journal/rollback/root/staging BEFORE writing, then —
  inside `repo.MutationGate` — writes `<root>.restore-journal` **before**
  renaming `root → <root>.rollback-<guid:N>` then `staging → root`;
  deletes the journal on success, keeps the rollback sibling.
  `repo.NoteReplacedRoot()` drops the cached `Guid→path` map.
- **Recovery**: `FileLibraryRepository.Initialize` acquires the sibling
  exclusive lock **before** recovery — a second instance fails at the lock
  (`LibraryLockException`) and can never race a restore. Under the lock the
  journal is checked (a reparse-point journal rejects before existence);
  root absent → the journal's `rollback` name is used only after the strict
  `<root>.rollback-<guid:N>` check, parent containment and reparse
  rejection — other valid-named siblings (older backups) do not obstruct
  it. Journals without the field fall back to exactly one strictly-named
  sibling; zero, many or an invalid name → `InvalidDataException` for
  manual recovery. Root present + journal → swap completed, journal is
  cleaned. If init fails after acquiring the lock, the lock is released.
- `LibrarySession.ApplyRestoreAsync` serializes the swap under the session
  gate: monitor disposed and rebound, `Snapshot` invalidated, then a fresh
  scan is published.
- `ITransferPicker`: Windows `FileOpenPicker`/`FileSavePicker` +
  `CachedFileManager.CompleteUpdatesAsync`; Android
  `ACTION_OPEN_DOCUMENT`/`ACTION_CREATE_DOCUMENT` streams via
  `AndroidTransferPicker` + `MainActivity.OnActivityResult` forwarding.
  `AndroidManifest` sets `android:allowBackup="false"` (no implicit cloud
  backup of the private library).

### Sidecar format 1.0

Per-item `*.metadata.json` sidecars (`SyncItemMetadataCodec`,
`Core/Sync/`) are the portable sync metadata a device stores beside a song
or setlist so another device can compare without downloading content.
Canonical form:

```json
{
  "schemaVersion": 1,
  "formatVersion": "1.0",
  "kind": "song",
  "itemId": "f0322727-dd1c-4ac5-8de0-009f31655aed",
  "properties": {}
}
```

- `formatVersion` is the contract devices compare — this release writes
  `"1.0"` (`SyncItemMetadataCodec.CurrentFormatVersion`). The legacy
  numeric `schemaVersion:1` is written alongside so older builds keep
  recognizing the file; a numeric-only sidecar (no `formatVersion` key) is
  the same format as 1.0.
- `Read` normalizes supported versions in memory through one seam —
  `NormalizeVersion`, the only place a version maps onto today's shape.
  `Write` always emits the current pair.
- **Saves write the sidecar.** `FileLibraryRepository.SaveItemWithSidecar`
  stamps every new/updated item through
  `SyncItemMetadataCodec.RecordContent`: `contentFingerprint` is the
  first-party `sha256:` + lowercase-hex digest of the primary bytes (the
  `.cho` or setlist JSON — never images, never the sidecar itself) and
  `changedAtUtc` is the save's UTC instant. Re-saving byte-identical
  content with a matching first-party stamp keeps the recorded instant;
  imported stamps travel verbatim on the first save; existing properties
  are kept on update; a malformed, oversized or redirected physical
  sidecar is left untouched rather than rewritten; a fresh item refuses
  an occupied sidecar path. Song sidecars additionally carry a
  `resources` list — the flat safe PNG/MP3 leaf names
  `SongResources.ReferencedFiles(document)` computes from the chart
  itself (≤10 distinct names; write validates, read rejects invalid
  input; absent/`null` on legacy sidecars means "unknown"). The list is
  re-derived on every save — including over an imported stamp, whose
  date/properties/fingerprint still travel verbatim — so a stale
  declaration never survives a save. Deletes move the sidecar to Trash
  with the item. Libraries from older builds simply lack sidecars until
  items are next saved — scans never backfill.
- **Dates are bookkeeping, not arbitration.** `changedAtUtc` is shown in
  conflict warnings (`This device: …; Other copy: …`, `unknown` when
  absent or when a first-party stamp proves the stamp predates an
  external edit) but add-only sync never orders by clock. The folder
  exchange filters HOUSEKEEPING sidecars — valid, property-free, either
  undated (legacy stub) or `sha256:`-stamped — out of the bytewise
  signature, so a save- or export-generated stamp can never manufacture a
  conflict; stamped-with-properties or opaque sidecars still compare
  byte-exact. Export-synthesized stubs stamp the legacy file mtime as a
  best-effort instant (`QueueExportSidecar`) and song stubs carry the
  canonical `resources` list. A real song sidecar missing or carrying a
  stale list is enriched inside the ZIP only — the verified on-disk chart
  (not the sidecar's claims) supplies the list, date/properties/
  fingerprint are preserved, byte growth counts against the expanded cap,
  an over-bound rewrite refuses the export, and the local file is never
  touched; ambiguous song ids and malformed sidecars copy byte-exact.
- Unknown, malformed or **newer** format versions are rejected
  (`InvalidDataException`), never reinterpreted or silently downgraded.
  A future format bump must add an explicit migration function plus tests,
  and keep fixtures for every supported version as new formats are
  introduced — no ad-hoc "probably close enough" readers.
- File/ZIP import: a sidecar that fails validation is skipped with a
  notice and the chart still imports; a valid one is rebound to the
  chart's fresh id with stamps cleared, then re-validated through `Write`
  because canonical encoding can expand past `MaxBytes`.

### Score companions (`{chorddesk_score_v1}`)

A chart can carry a score file (Guitar Pro / MusicXML) as a portable
companion: `SongDocument.ScoreFile` holds the generated
`score-<song-id:N>-<guid:N>.<ext>` leaf stored flat in `Songs/`.

- **Envelope line.** `ChordProCodec` serializes it as the very first line
  `{chorddesk_score_v1 <leaf>` with **no closing brace** — an older build
  hits it as an unterminated header directive and rejects the record, which
  is intentional: an old client can never load or sync a score library as
  if it were an ordinary chart (that is exactly the loss we refuse to
  hide). Libraries containing score songs are therefore **not** supported
  for backup/exchange on builds that predate the envelope; the library
  marker stays `{"version":1}` and sidecar format stays 1.0. Unknown or
  malformed `chorddesk_score_*` versions and leaves owned by a different
  song id fail the parse.
- **`ScoreFileReference`** (`Core/Songs/`): `MaxBytes` 16 MiB, the
  `.gp3/.gp4/.gp5/.gpx/.gp/.musicxml/.xml/.mxl` extension set, the exact
  lowercase generated-name shape plus `BelongsTo(leaf, songId)` ownership,
  and `Validate(leaf, bytes)` — a bounded structure/signature preflight
  (GP3–5 `FICHIER GUITAR PRO` header, `.gpx` BCFS/BCFZ whole-sector
  container, `.gp`/`​.mxl` bounded ZIPs requiring `score.gpif` /
  `META-INF/container.xml` whose inner XML is re-checked with DTD
  ignored and no external resolution, plain MusicXML
  `score-partwise`/`score-timewise` root). It never decodes — alphaTab in
  the WebView remains the only real parser.
- **Saves** (`SaveSongAsync`): a new or replaced leaf needs its exact
  payload in `attachments` (validated; occupied names must match
  byte-for-byte, never substituted); a metadata edit with the same leaf
  needs none but the existing file must still validate. Detaching the
  envelope on an existing id refuses; a replace stages the old bytes and
  retires the old leaf to a grouped `Trash/<id>.<guid>/` folder after
  commit (no tombstone — cleanup failure leaves a harmless orphan).
  `OpenSongScoreAsync` returns the bounded validated payload referenced by
  the CURRENT chart under the mutation gate.
- **Scan** flags a missing or invalid referenced score as an issue without
  discarding the song. **Deletes** move the exclusive score leaf to Trash
  through the same `SongResources`/`SongResourceCleanup` path as audio.
  **Archive/export** carries only referenced companions, validates
  captured bytes pre-write, fails on a missing referenced score, and
  staged restore re-validates payloads and references. **Folder sync**
  tracks referenced score files in the bounded scan, attaches them before
  the chart, and conflicts (both directions) any id whose score is missing
  or invalid.

## Known limitations (Stage 5)

- `LibraryWatcher` only creates `FileSystemWatcher`s on Windows; elsewhere the
  refresh seam is `RequestRefresh()` (app activation drives it).
- The reader's measured paging, the print view's PDF/paper output, archive
  pickers and restore swap are not yet verified on hardware.
- Android signing is left to the user's key — unsigned Release packaging is
  untested; no device/emulator is attached on this machine.
- `.NET 11` warning BL0016 (unguarded JS interop) may still appear in build
  output for reader interop calls.

## Native MAUI workspace (the app's only UI)

The native workspace **is** the app — plain `Microsoft.NET.Sdk`, no Razor
SDK, no `WebView.Maui` package. `MauiProgram` registers
`AddNativeWorkspace()` unconditionally, `App` resolves
`Native.INativeWorkspace` for the window's root page, and session
initialization + the activation-driven `NotifyPossiblyChanged` reconcile
are preserved. The retired Blazor UI (pages, `MainPage`, `ImportDraftBuffer`,
`wwwroot`) is removed entirely — its reader script lives on at
`Native/Sheets/reader.js`, embedded as the `ChordDesk.Reader.js` assembly
resource for the native reader, and the browser-test fixtures it served are
test-only files under `tests/ChordDesk.BrowserTests/Fixtures/Web/` (copied
next to the test assembly, never packaged).

Layout under `src/ChordDesk.App/Native/` (pure MAUI controls, no Razor):

- `INativeWorkspace` + `AddNativeWorkspace` — per-platform `INativeWorkspace`
  singleton (`Windows`/`Android` via compiler conditionals), both taking the
  `NativeWorkspaceFeatures` facade (session, importer + site search, metadata
  lookup, pickers, reader/app preferences, print service).
- `WorkspaceTaskView` + `WorkspaceTaskHost` — shared base for every
  secondary surface: `Title` (+`TitleChanged`), `DialogOwner` (real host
  page or its wrapper), `CanCloseAsync` close guard, `OnBackRequested`,
  `OpenTaskAsync`/`CloseTaskAsync`/`CompleteTaskAsync`, and `CreatePage()`
  → `TaskWrapperPage` (SafeAreaEdges.Container, hardware-Back forwarded)
  for Android modals. On Windows the host opens/closes ordered **task
  tabs** merged into the same `TabView` as songs.
- `Library/` — `NativeListRow` (shared bordered list card with hover and a
  chevron/action trailing slot), `NativeSongList` (single-selection
  CollectionView raising `SongOpened(Guid)`; `rowAction` mode renders an
  explicit per-row button with selection off) and `LibraryBrowserView`
  (wrapping filter bar: search + "All artists"/"All tags" sentinel pickers
  via `LibrarySearch.Find`).
- `Songs/SongEditorView` — full native editor as a `WorkspaceTaskView`
  (typed metadata fields; key/capo/tuning/sort/time fields stay
  stored-only and ride through `with` untouched, with Capo/Transpose
  read-only mirrors of the reader view; legacy/custom ChordPro rows, raw
  body preserving `UnknownHeader`, conflict → Reload/Save-copy, always-on
  autosave for saved charts, dirty-guard on `CanCloseAsync`, MusicBrainz
  lookup → `MetadataLookupView` task, in-place `NativeSheetPreview`
  column fed by live reader view settings + a Simplify checkbox bound to
  the shared `SongReaderViewState.Simplify` flag — never a dirty edit, and
  a `StrumPatternEditor` overlay panel (Block → Strumming pattern…)
  replacing `_work` at the outer grid's row 1 while toolbar/footer hide —
  tappable beat/offbeat cells cycling Rest→Down→Up→Mute, a 2–8 beat
  picker preserving prefix cells, `ChordProStrumPattern.Read` gating an
  unsupported labelled block to a source-only note, writes only through
  `ApplyBodyEdit` after the panel closes, Back consumed by
  `OnBackRequested` before the task — and
  a Song-details Audio section with Original/Recorded slots: bounded
  FilePicker MP3 reads validated then renamed to generated `audio-<id>`
  leaves, pending payloads merged into both save paths' attachments
  dictionaries, Remove clearing only the reference). On Windows
  the body's native `TextBox` claims Ctrl+V/Shift+Insert and offers a
  context flyout Paste for bitmap clipboards → relative `{image:
  src="image-<id>.png"}` directives with PNG bytes pending as save
  attachments (never persisted as base64; legacy embedded data URIs still
  render read-only).
- `Import/NativeImportView` — URL / paste / FilePicker import into unsaved
  drafts (bounded reads, existing importers, warnings surfaced) plus the
  labeled accordiespartiti.it site search (`ISheetSourceSearch`) whose
  results fill the URL field only — never auto-imports.
- `Settings/NativeSettingsView` — folder pick (Windows) / app-private retry
  (Android), archive export/restore with preview + confirm, reader defaults.
- `Setlists/SetlistEditorView` — save/delete/reorder/repeats task with an
  **inline** add-songs panel (`LibraryBrowserView` in `Add` mode — no
  nested modal; each pick appends to the draft immediately, repeats
  allowed, "Done adding" returns); confirmed delete completes the task.
- `Tools/NativeToolsView` + `Tools/NativeVoicingGrid` +
  `Tools/FretboardDrawable` — guitar diagram lookup rendered natively (no
  WebView for diagrams); the reader's chord popup draws each voicing with
  `FretboardDrawable` on a `GraphicsView`.
- `Sheets/ReaderEngine` — the production `Native/Sheets/reader.js` embedded
  as the `ChordDesk.Reader.js` assembly resource, plus the locked-down reader
  document (CSP denies every remote scheme; sheet markup comes from the
  shared `PrintHtmlBuilder.RenderSheet` emitter — a `Word` `s`/`S`
  immediately after the first bar marks a strum row: the marker is
  omitted, the row gets `sheet-strum`, lowercase `s` drops the
  `sheet-grid-bar` spans while measure geometry stays, barred strum
  pseudo-chords emit `sheet-strum-mark` glyph+label spans checked *before*
  `IsChordToken` (never triggers, never transposed — real chords in the
  row still are) and `~` becomes a subdivision spacer instead of a
  literal). Engine↔host calls pass
  through `https://chorddesk.invalid/…` sentinel navigations that the
  WebView's `Navigating` handler cancels — nothing else is allowed to
  navigate (only `about:`/`data:` for the local document).
- `Sheets/NativeReaderView` — the reader surface both platforms host:
  toolbar (back / setlist Prev-Next / page ◀▶ / Auto / Tools / Live; on
  Windows Edit/Print/Delete pin to the same row's right edge beside a
  horizontally scrolling toolbar, hidden wholesale in Live), collapsed
  tools — on Windows two compact rows under the toolbar (view:
  pages/font+auto; chart: transpose/capo/naming/spelling+simplify) in
  one horizontal scroller, on Android one stacked group with
  transpose/capo as side-by-side stepper columns and the action row
  last — (Pages 0–3 where 0 = continuous scrolling, font, per-song auto
  speed, transpose ±12 persisted, capo fret — both center values
  tap-to-reset, chord naming, flat-spelling, **Simplify** —
  `ChordTransposer.Simplify` collapses a token to its bare root before
  transpose/naming via `PrintHtmlBuilder`'s `simplify` flag, TAB literals
  untouched, per-song on `SongReaderViewState.Simplify` and shared with
  the editor preview), an Audio group with one play button per referenced
  slot — `OpenSongAudioAsync` → atomic copy into
  `FileSystem.CacheDirectory/audio/` under the immutable leaf →
  `Launcher` `OpenFileRequest` to the device's own MP3 player, failures
  as a short group note — section chips (`SectionNavigation` — reparented
  into the Windows status bar, kept inside the reader on Android),
  status line,
  and a chord popup: dimmed backdrop + centered opaque card showing **one
  voicing at a time** as a `FretboardDrawable` diagram with Prev/Next and
  count; backdrop/Back/tab-switch dismiss it (the overlay lives in an
  `overlayHost` Grid above the reader, no row spans). Live mode hides the
  whole toolbar row (`LiveChanged` lets the Windows host collapse
  ribbon/sidebar). An active reader always holds `KeepScreenOn` and
  releases it on `SetActive(false)` — `SongReaderViewState.KeepAwake`
  stays in the blob only for legacy compatibility. `SetActive(true)`
  re-reads the shared Simplify flag and rebuilds only on change; the
  host also drives `ReloadIfChangedAsync` (revision compare) across
  lifecycle.
- `Sheets/SongPreviewPage` — Android pushable reader page: spinner/missing/
  error states, error label above the chart, setlist traversal by
  occurrence index (repeats kept), revision re-check on `OnAppearing`,
  auto-scroll pause on `OnDisappearing`.
- `Printing/PrintTaskView` — immutable `PrintRequest` captured at open, a
  local "include reader transpose/capo" checkbox and a dedicated static
  WebView (`PrintHtmlBuilder`, never the reader view). `IChartPrintService`
  takes everything per call — `SavePdfAsync(name, preview, request,
  useReaderSettings)` / `PrintAsync(title, preview, request,
  useReaderSettings)` — so no shared session or accessor exists; on Windows
  the service `EnsureCoreWebView2Async`s the WebView's live handler
  (`preview.Handler?.PlatformView is WebView2`), and the buttons stay
  gated on `_loaded && NativeReady && !_busy`. Android consumes the request
  directly into its off-screen PrintManager WebView.
- `Windows/WorkspacePage` + `WindowsExplorerChrome` + `WindowsChromeHost` —
  persistent Explorer chrome from **real WinUI controls** bridged into the
  MAUI tree by `WindowsChromeHost`/`WindowsChromeHandler` (registered in
  `MauiProgram` under `#if WINDOWS`): one top row — a `TabView` (pinned
  home tab + closable song tabs, no duplicates, reselects, scrolling
  overflow) with a compact icon cluster on the right (New flyout with
  chart/setlist, Import, Refresh; tooltips carry the labels) — and a left
  `NavigationView` in `Left` mode with `IsPaneOpen` pinned (Library /
  expandable Setlists / Import / Tools / Settings; the compact-rail modes
  render blank inside a pane-only host, so visibility is driven by the
  workspace's `_sidebarOpen` + fixed 240px column — no pane events — via a
  hamburger `AppBarButton` in the top row; the MAUI `TitleBar` view is
  deliberately unused — it crashes the unpackaged win-x64 app).
  A MAUI status row at the bottom shows the breadcrumb plus the active
  reader's section chips (`_sectionHost` reparents the reader's
  `SectionNavigation` per selection, detached for Home/tasks; Live hides
  both). All custom app colors centralize in
  `Features/Settings/AppPalette` — plain hex constants (no MAUI types, so
  the browser-test assembly links the file) consumed by MAUI
  `Color.FromArgb`, WinUI brushes via `AppPalette.ToRgb`, and the
  reader/print stylesheets through interpolated raw strings. The right pane is the only MAUI area: a
  home-destination model (`HomeLocation` + `SelectHome`) swaps routine
  views in place — no navigation for Library/Setlists/Import/Tools/Settings.
  One reader tab per song id (persistent `NativeReaderView`, paused on
  leave, revision-checked on return); Live collapses every chrome row
  (tabs, sidebar, status) and restores the pane state. Task surfaces
  (chart/setlist editors, metadata lookup, print, chart preview) are
  `WorkspaceTaskView`s merged into the same `TabView` after the song tabs —
  deduped by chart/setlist id, close-guarded per tab (`CanCloseAsync` +
  busy/dirty checks), and returning to their originating tab or Home on
  close. Session refresh re-renders only the visible Library/Setlist
  destination — an in-use Import/Tools/Settings view is never swapped, and
  leaving Import cancels its fetch.
- `Android/` — standard MAUI `Shell` flyout (Library, Setlists, Import,
  Tools, Settings); `CollectionView` lists; the same task views wrapped by
  `TaskWrapperPage` modals; `SongPreviewPage` reader pushed via the
  serialized `NativeNavigation`
  gate; `SafeAreaEdges.Container` on every page.

**Known gaps in this slice:** library *search* exists in the browser view
but there is no trash-restore UI (delete moves to `Data/Trash/`; the
repository exposes no restore contract); settings/transpose changes rebuild
the reader document and re-seek to the page index rather than repaginating
in place; Live mode hides this app's chrome but not the OS-level elements.
Song parsing stays in `ChordDesk.Core`; no new packages were added (the
Menees.Chords parsing candidate remains a researched-but-untested option
pending the lead's decision doc).
