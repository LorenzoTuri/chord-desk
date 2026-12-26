# ChordDesk user guide

ChordDesk is an offline chord-sheet and setlist app. Everything — editing,
pasted or file-based importing, setlists, the reader, printing and library
transfer — works with no network connection. Web URL importing and the
optional MusicBrainz lookup need internet access.

On Windows, use the command strip and sidebar to browse songs and setlists.
Opening a song selects its own closable tab; the editor, metadata lookup,
chart preview and print views open as tabs beside it (a tab with unsaved
changes or a busy job asks before closing). On Android, use the standard
MAUI flyout and Back navigation — the same surfaces open as pages. Both
platforms use native controls outside the chart preview and print surface.

## Install and upgrade (Windows)

Two ways to run ChordDesk on Windows 10/11 x64:

- **Installer** — `ChordDesk-Setup-<version>-win-x64.exe` installs into
  `%LOCALAPPDATA%\Programs\ChordDesk` for the current user only (no admin,
  no certificate). The installer is **unsigned**, so SmartScreen will warn —
  click "More info → Run anyway" if you trust the source. Start-menu and
  optional desktop shortcuts are created; uninstall via Windows Settings →
  Apps. An installed copy keeps its default library at
  `%LOCALAPPDATA%\ChordDesk\Library` — it survives uninstall and upgrades.
- **Portable folder** — copy the published folder anywhere writable and run
  `ChordDesk.App.exe` as a normal user (no admin). The library lives in a
  `Data` folder **beside** the executable; on upgrades copy the new app
  folder and keep the existing `Data` next to it — nothing inside `Data`
  is distributed with the app.

Whichever you use, a library folder you picked under Settings → "Choose
folder…" always wins over the default, and the app never moves files
between roots for you — pick the folder in the other installation (or
transfer a library ZIP) to switch.

- WebView2 Evergreen runtime is required; it is preinstalled on current
  Windows 11 and the installer checks for it before continuing. If it is
  missing, install Microsoft's WebView2 **standalone offline installer**
  (the full Evergreen Standalone Installer from
  <https://developer.microsoft.com/microsoft-edge/webview2/>, not the
  bootstrapper — that one downloads at install time), then run setup again.
- The WebView2 profile is kept in `%LOCALAPPDATA%\ChordDesk\WebView2`, not
  inside the app folder, so the app folder stays clean and portable.

## Library

The **Library** page lists chart titles and artists. Search takes multiple terms —
each can land in the title, artist or tags — and ignores case, accents and
punctuation, ranking title hits first. It can also forgive a small typo in
longer words. **Artist** and **Tag** narrow the list further. Clear the search
and reset the pickers to see the whole library.

**Appearance**: the top of Settings offers **Light**, **Dark** and
**System** (follow the device's theme). The choice is remembered on this
device only and applies immediately — the reader switches in place,
keeping your page and scroll position. Print and PDF always stay light.

**Library folder**: Settings → "Choose folder…" opens the system folder
picker. The choice is stored only if the library opens successfully;
"Use default" returns to the install's default root (`Data` beside the
portable exe, or `%LOCALAPPDATA%\ChordDesk\Library` for an installed copy).

On **Android 11+** you can *opt in* to a shared folder for the live
library: "Choose folder…" first sends you to the system "All files
access" toggle for ChordDesk (never asked at launch) — enable it, tap
Choose folder again, then pick a folder in the device picker. Only
folders inside primary internal storage are accepted — no SD cards,
cloud providers, the storage root itself, or `Android/` — and your files
are never moved; ChordDesk reads and writes them in place. If the grant
is later revoked or the folder disappears, the app falls back to its
private folder and Settings lets you retry. Earlier Android versions
always keep the app-private library, and the ZIP Export/Restore pickers
below remain the recommended way to transfer a library between devices.
(The manifest declares `MANAGE_EXTERNAL_STORAGE` for this opt-in path —
sideloaded APKs grant it from the system toggle; a Play release would be
subject to Google's permission review.)

## Editing charts

**New chart** creates a blank chart; **Edit** on a chart opens the same
editor. Title and the chart body sit up top; every other field — playing
metadata (key, capo, tuning, tempo, duration), album, year, tags, source
URL, subtitle, sort keys, notes, copyright, credits/composers/lyricists/
arrangers and your own name/value pairs — lives under **Song details**,
collapsed by default. **Find recording info…** (under More actions) asks
MusicBrainz for matching recordings — only title and artist are sent —
and lets you tick which suggested fields to apply. Duration accepts
`m:ss` or plain seconds. The body is plain text with `[Chord]` markers —
`[Am]Amazing [G]grace` — and `{section: Chorus}`/`{comment: …}` for
structure. An icon bar pinned above the editor inserts both without
remembering syntax: **Chord** prompts for a chord and drops `[Chord]`
at the caret (selected text is kept), and **Block** offers Verse,
Chorus, Bridge, **Tab**, **Chord grid**, a named Section, a Comment
(plain, italic, boxed or highlight), or **Image…** — pick a block with
lines selected and they're wrapped in `{start_of_…}`/`{end_of_…}`,
otherwise an empty block lands at the caret. **Preview** toggles a
rendered, read-only view in place — beside the source on wide windows,
taking its spot on narrow ones; the source is the only editable text.
**More actions** holds the extras — the same preview toggle, Find
recording info…, and Reload from disk for saved charts. Saving writes a
`.cho` file into `Data/Songs/`. Unsaved changes are protected by a
discard/keep dialog on navigation.

**TAB and chord grids** keep musical notation inside the chart. A
`{start_of_tab}`/`{end_of_tab}` block (or the `{sot}`/`{eot}` short
names) renders every line verbatim in monospace — fret text, `[C]`
shapes and directives inside stay literal — and a row too wide for the
screen scrolls horizontally on its own without moving the page. A
`{start_of_grid}`/`{end_of_grid}` block (`{sog}`/`{eog}`) lays out chord
rows like `| C . G . |`: chords between the bars transpose with the
reader and still open diagrams; bar and volta marks (`|`, `|:`, `:|`,
`:|:`, `||`, `|.`, `|1`, `:|2>` — attached to a chord or spaced) and
fillers (`.` `/` `%` `%%` `~`) keep their glyphs, while lead-in text and
anything unrecognized stays literal. An optional label (`{start_of_tab:
Riff}`, `{start_of_grid: label="Intro"}`) titles the section, and
`shape=8` or `2x4` sets a minimum measure width. Advanced strum glyphs,
volta alignment and margin geometry aren't reformatted — the source text
is preserved instead.

The header form also carries **Subtitle** (a second line under the
artist), **Time signature** (shown as `time 6/8` in the reader's meta
line), **Sort title** / **Sort artist** (stored and editable — the
library doesn't reorder by them yet), and single-line **Notes** /
**Copyright** fields alongside the existing Additional-fields rows.

Charts can include small **PNG images** stored as plain files next to
the chart in `Data/Songs/`: an `{image: src="riff.png"}` directive on
its own body line points at a sibling `.png` file (flat names only —
no folders, links or other formats). On Windows, pasting an image into
the body works like anywhere else — **Ctrl+V** or right-click →
**Paste** drops an `{image: …}` directive at the caret and saves the
PNG alongside the chart (as `image-<id>.png`) on the next save; large
screenshots are shrunk to fit automatically (384 KB, 2048×2048, at
most 8 images per chart). On both platforms **+ Block → Image…** picks
a PNG with the system file picker and inserts the directive at the
caret (selected text is kept, PNG only — no SVG, JPG or web links). Add
a caption with `title="…"` in the directive —
`{image: src="riff.png" title="Intro riff"}` — and it renders under the
image. You can also drop a `.png` into `Songs/`
yourself and reference its file name. The image renders in Preview,
the reader and printouts, and travels inside library archives;
deleting a chart leaves the PNG behind since images can be shared.
Anything that isn't a usable PNG — a web link, an SVG, a missing file —
shows a short "[Image unavailable]" note instead; nothing is fetched.
Charts saved by older builds with embedded
`{image: src="data:image/png;base64,…"}` directives still render — they
just aren't written for new images.

If the file changed on disk since you opened it, saving asks whether to
**reload** the newer file or **save as a new chart** — your edits are never
lost silently.

**Autosave** is always on for *existing* charts: edits save
automatically about a second and a half after you stop typing — with the
same conflict protection as a manual save (a file that changed outside
pauses autosave instead of overwriting). Brand
new charts, samples and imports always need an explicit first Save.

## Importing

The **Import** page offers three paths; every one produces a *draft* in the
editor — nothing is written until you press Save. The **Include chords**
checkbox at the top applies to all of them (search/URL, paste, and
files/ZIPs): it is on by default — turn it off to import lyrics without
chords. The choice only shapes the draft; your source text or file is never
changed.

- **Search accordiespartiti.it** — type a song or artist; results appear as
  titled links from that site only. **Use link** fills the URL field so you
  can review it — nothing is imported until you press Import.
- **From a URL** — paste a public `https://` page address. ChordDesk fetches
  just the HTML (no assets, scripts, cookies or credentials; redirects are
  validated and HTTP is only allowed as a trampoline to HTTPS). Known hosts
  use dedicated adapters; other pages go through a generic extractor that
  reports what it guessed.
- **Paste text** — ChordPro text, aligned chord-over-lyrics text, or plain
  lyrics. From ultimate-guitar.com, pasting is the only supported path
  (their terms restrict automated extraction — the app never fetches it,
  not even via a redirect).
- **From files** — pick one or more `.cho`, `.chopro`, `.pro` or `.crd`
  charts, or a `.zip` of charts (nested folders inside it are read; text
  only — archive images and setlists are not imported). A ChordDesk
  `*.metadata.json` sitting beside its chart (`<id>.metadata.json`,
  `<chart>.metadata.json` or `<chart>.json` — in a ZIP, same folder only)
  comes along too: its saved properties land beside the new chart on save,
  rebound to the chart's fresh ID and without the old sync stamps. Sidecars
  are ChordDesk's portable sync format **1.0** (`formatVersion:"1.0"`);
  files written by older builds — numeric `schemaVersion:1` with no format
  marker — are the same format and read exactly as before, while unknown or
  newer format versions are skipped (the chart still imports). One
  chart opens straight into the editor. A multi-pick stages a list you
  review per item: **Open draft** sends one to the editor, and
  **Save ready charts** — after you confirm — adds every titled draft to
  the current library as a new file. Untitled drafts wait for you to set
  a title in the editor; existing charts and sidecars are never
  overwritten.

Import drafts carry review warnings (missing title, uncertain chord
placement, missing chords) — check them before saving. Imported charts
always get a fresh ID, so they can't clobber an existing chart.

## Reader

Open a chart to perform from it. The reader keeps a slim **action row**
always visible — back, page/song arrows, **Auto**, **Tools** and
**Live** — with everything else under the Tools panel so the chart stays
in front on the light sheet over the dark app.

- **Advance**: on-screen arrows, swipe, or ←/→ keys move one page.
- **Auto**: starts timed page turns (paged) or smooth scrolling
  (continuous). Any manual gesture, wheel, key, resize or window-blur
  pauses it; it stops at the end.
- **Sections**: charts with labeled sections (Intro, Verse, Chorus…) get
  jump chips — on Windows they ride the bottom status bar beside the
  breadcrumb, on Android they sit above the chart. Tapping one scrolls
  straight to that section.
- **Tools**: opens the optional controls — page count (1–3), Paged/
  Continuous mode, **Awake** (keeps the screen on while the reader is
  open), font size, transpose/capo, chord-name spelling, the ♭
  flat-spelling toggle, plus Edit and Print. On Windows it sits as two slim
  rows right under the action row — view controls (pages, mode, awake,
  font, auto) on top and chart controls (transpose, capo, chord names,
  Edit/Print/Delete) below, scrolling sideways together on narrow windows.
- **Live**: reduces reader controls and hides the Windows workspace chrome.
  Use **Exit** to restore the regular layout.
- **Transpose** (♭/♯) shifts the displayed chords and is remembered per
  song on this device — the file and its written key are never touched,
  and ChordDesk doesn't guess the resulting sounding key (the editor's
  Key field records the original key). **Reset** returns to ±0.
- **Capo** is different: it only *displays* the fret to clamp a capo at —
  "put the capo on this fret and play the written chord shapes". It does
  not transpose the chart: a C shape with capo 2 sounds D. Saved charts
  show their stored capo; 0 displays as None.
- **Chord names** can be shown *As written*, in English (C D E…) or
  Italian fixed-do (Do Re Mi…) — a display preference that applies
  everywhere and never rewrites files.
- Your view setup — page spread, mode, font, naming, capo, flat spelling,
  Awake and the open Tools strip — is remembered **per song** on this
  device and restored next time you open that chart. The Settings page
  still holds the defaults used for charts you've never opened.
- Auto-scroll timing (page delay or scroll speed) is adjustable per song
  from the same Tools row; **Reset** returns that song to the global
  Settings values.
- The reader rechecks the chart when you return to it after editing or
  switching views.
- **Tap a chord** to open a popup with suggested guitar voicings in the
  chart's tuning (standard tuning when the chart's tuning isn't
  recognized). One shape is drawn at a time as a fretboard diagram —
  × marks muted strings, ○ open ones, and shapes away from the nut show
  their starting fret — step through the variations with **◀ Prev** /
  **Next ▶**. Tap the dimmed backdrop or **✕** to dismiss it (Back
  closes the popup first). Printouts don't have interactive chords.

## Tools

The **Tools** page is a standalone chord-diagram explorer: type a chord
name (English or Italian roots — `C`, `F#`, `SOL`, `MIb`) to get a
suggested voicing. A tuning selector
covers standard, drop-D, half-step down, DADGAD, open D and open G.
Diagrams show six strings low-to-high with muted (×), open (○) and
fretted dots plus a start-fret marker above fret 1. Up to five variations
are offered — step through them with the ◀ ▶ arrows; the fret row under
the diagram reads low→high (0 open, x muted). These are suggestions, not
guaranteed fingerings, and uncommon chord spellings may simply report
"no diagram".

## Setlists

**Setlists** lists your lists; create one, then edit to name it and add
songs — **More actions → Add songs…** (or the "Add songs…" button on
Android) toggles the inline song picker, and **More actions → Delete**
removes a saved setlist after confirmation. Entries can be reordered and
a song may appear twice (e.g. an
encore). Open a song from a setlist to use the reader's song arrows to move through the
entries in order — the order is snapshotted for the gig, so an edit
elsewhere mid-performance won't reshuffle you. Missing songs are skipped
with a notice.

## Print and PDF

In the reader, press **Print** — the print surface opens as its own tab
(a page on Android) and renders the whole chart once from an immutable
snapshot (not the on-screen pages, so an overlapped
2/3-page spread never duplicates or drops content).

- The output carries title, artist and playing metadata (key, capo,
  tempo, tuning) with fixed print margins; controls and screen chrome are
  excluded. Chord/lyric pairs and section headings are kept together.
- **Include reader transpose/capo** applies the reader's temporary display
  settings to the print. Uncheck it to print the saved chords and capo.
- **Windows**: "Save PDF…" generates the PDF and asks where to put it with
  the system save dialog (an existing file is only replaced when you pick
  it; a cancel or failure writes nothing). "Print…" opens the browser
  print UI, which also offers Save as PDF.
- **Android**: "Print…" opens the Android print UI; choose "Save as PDF"
  there for PDF output.

## Moving a library (transfer)

Settings → **Transfer**:

- **Export library…** writes the whole library (`library.json`, `Songs/`,
  `Setlists/`) to a single `.zip` via the system save picker. The archive
  is fully written to a temp file before the picker opens, and the export
  aborts if a source file changes mid-write — never a mixed copy. Every
  song and setlist travels with a `<id>.metadata.json` sync sidecar: real
  sidecars go byte-exact, and items without one get a stamped stub
  generated inside the archive only — nothing is written back to the
  library itself. The stub's recorded date is the file's own timestamp, a
  best-effort estimate.
- **Restore library…** picks a `.zip` and shows a preview (song and
  setlist counts, plus warnings like setlist entries pointing at missing
  songs) before asking for confirmation. Restore **replaces** the current
  library — the old folder is kept beside it as a `Data.rollback-*`
  directory you can delete or swap back manually.
- Archives are validated strictly: only the marker plus flat
  `Songs/*.cho`/`Setlists/*.json`, no nested folders, traversal, symlinks,
  duplicates or oversize content. If ChordDesk is interrupted mid-restore
  (power loss), the next launch detects the journal and puts the rollback
  back before opening the library.
- On Android the same picker flows use the system document picker — no
  storage permission needed, and app-private storage is excluded from
  cloud backup.

## Shared-folder exchange

Use the **Sync provider** picker on the Sync page and choose **Shared
folder** to exchange saved songs and setlists without Google Drive or a
ZIP. Choose **Off** to stop sync entirely; your choice is remembered.
Keep each device's regular library where it is; the shared folder is for
exchange, not a live library.

1. Choose **Select location** and pick the parent directory in the native
   folder picker — the location is remembered per library. On Windows
   this can be a local folder, a mapped network share, or a removable
   drive. Android's current folder picker supports eligible folders in
   primary shared storage, not USB/SD or cloud document providers.
2. Choose **Preview exchange**. Review which items will be copied to this
   device, which will be copied to the share, and which will be skipped.
3. Apply the reviewed changes. ChordDesk uses a `ChordDesk Sync` subfolder
   and writes ordinary library files into it. On the other device, select
   the same **parent** directory; don't select the `ChordDesk Sync` subfolder.

While the app is in the foreground it re-checks the configured location
about once a minute and reports waiting items — the check is read-only;
nothing is ever copied without your reviewed apply, and Google Drive is
never checked automatically.

This first version copies missing items in both directions. It does not
overwrite differing versions of the same item or propagate deletions.
Each save records a change date and content stamp in the item's
`<id>.metadata.json` sidecar; when the same item differs on both sides,
the preview's conflict note shows each copy's recorded date so you can
tell the copies apart. Those dates are never used to pick a winner —
add-only means no last-write-wins. (Sidecars from older versions may not
carry a date until the item is next saved.) If the folder changes after
preview or a drive disconnects during apply,
reconnect it and preview again before retrying. An interrupted copy may
leave some additions already present, but it does not remove existing files.

## Google Drive exchange

Choose **Google Drive** on the Sync page to exchange through a single
`ChordDesk.zip` in the signed-in Google account. There is no folder
picking or linking — the app searches the files it can access for that
exact name and refuses if more than one matches (Drive allows duplicate
names; keep a single copy).

1. **Preview exchange** signs in if needed, downloads the found ZIP into
   private app scratch, and lists what would be added to this device and
   what would go to Drive. Conflicts stay untouched on both sides.
2. **Apply reviewed changes** first confirms the plan, then adds the
   missing items to this library and uploads the merged ZIP back to the
   same file — or creates `ChordDesk.zip` in My Drive when none existed.

The upload is bound to the exact file revision the preview saw: if the
remote file changed meanwhile, the apply refuses to overwrite it and asks
you to preview again. An upload that fails after local additions reports
that honestly — the local items stay added; preview again instead of
retrying blindly. Nothing on Drive is ever deleted, trashed, or replaced
outside the reviewed ZIP, and writes are never retried silently.

Under the current `drive.file` grant the app can only see ZIPs it
created itself (on this or another device under the same app
registration). A `ChordDesk.zip` you uploaded by hand through the Drive
web UI or desktop client is invisible to ChordDesk — it reads as "not
found", and applying then creates the app's own copy at the My Drive
root. If two devices each create the first ZIP at once, duplicates can
result; the next preview refuses them, so delete the extra copy in Drive.
Legacy `ChordDesk.zip` files from earlier builds are never deleted by
the app — remove them manually in Drive when no longer needed.

## Files on disk

Charts are plain UTF-8 `.cho` (ChordPro-style) files under `Data/Songs/`;
setlists are `{id}.json` under `Data/Setlists/`; `library.json` carries
the format version; `Data.lock` is a live-instance lock beside the folder.
Every save also writes a `<id>.metadata.json` sidecar recording when the
content last changed plus a `sha256:` stamp of it — saving identical
content keeps the original date. Deleted charts go to `Data/Trash/`
together with their sidecar. All of it stays inspectable and
editable outside the app — external changes are picked up by the watcher
and surfaced as notices rather than silent overwrites.
