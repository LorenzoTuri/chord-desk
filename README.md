# ChordDesk

Offline chord sheet and setlist app: a Windows-first native .NET MAUI
application for editing chord-over-lyrics sheets and performing from them
without a network connection, with an Android build from the same codebase.
Only chart rendering uses a WebView.

Implemented: a file-based `.cho` library with an exclusive instance lock and
watcher-driven refresh; editor with metadata form (subtitle, time
signature, sort fields, notes/copyright), chart preview, a compact
+ Chord/+ Block insert bar (blocks, TAB, chord grids, styled comments,
PNG images) and
conflict-aware saving; verbatim guitar TAB and transposing chord-grid
notation in the reader and print; culture-aware library search; ordered setlists with a
performance reader (measured 1/2/3-page paging, continuous mode, auto-scroll,
temporary transpose/capo); paste/file/URL import producing editable drafts —
local multi-pick accepts ChordPro charts, their `*.metadata.json` companions,
and ZIPs of charts, with a reviewed batch save;
a Light/Dark/System appearance choice remembered per device — print and
PDF always stay light;
a dedicated print view (WebView2 PDF + system print on Windows, PrintManager
on Android); and zip archive export/restore with preview, rollback copy and
crash recovery — exports carry each item's sync sidecar (real
`*.metadata.json` byte-exact, a stamped stub synthesized in the ZIP only
for items that lack one).

Current release is **ChordDesk 1.0** (the version the installer name and
project carry). The portable `*.metadata.json` sidecars exchanged between
devices are versioned separately — **sidecar format 1.0**, which also reads
the numeric-only schema-1 files older builds wrote.

**Sync → Shared folder** can exchange missing songs and setlists through a
normal folder, without a ZIP or an online account. Pick the provider on the
Sync page (Off by default, remembered per install); the location is stored
per library and chosen once with the native folder picker. On Windows, the
folder can be on a network share or a removable drive. While the app is in
the foreground it re-checks the folder about once a minute — read-only;
copying always waits for your reviewed apply. The preview warns about
differing copies of the same item and leaves both untouched.

**Sync → Google Drive** exchanges the same add-only plan through one
`ChordDesk.zip` in the signed-in account — wherever in My Drive it lives.
Preview downloads and unpacks the file into private scratch; apply adds
the missing items locally and uploads the merged ZIP back, bound to the
exact file revision it reviewed (no overwrite of a changed remote, no
delete-and-recreate, no retries). `drive.file` scope means a `ChordDesk.zip`
the app itself created on another device is visible; one uploaded manually
through the Drive web UI or desktop client is not — ChordDesk reports it
as "not found", and an apply then creates its own copy.

## Distribution

- **Windows installer**: `pwsh packaging/windows/Build-Installer.ps1`
  publishes a fresh self-contained win-x64 payload and compiles
  `packaging/windows/ChordDesk.iss` into
  `artifacts/visual-studio/windows-setup/ChordDesk-Setup-<version>-win-x64.exe`
  — a per-user, unsigned Inno Setup exe (needs Inno Setup 6/7's `ISCC.exe`;
  pass `-CompilerPath` when it isn't on PATH). The same output path is
  reused; pass `-Force` when rerunning the script directly over an existing
  installer of the same version. Installed libraries default to
  `%LOCALAPPDATA%\ChordDesk\Library` via the `chorddesk.installed` marker;
  a Settings-picked folder always wins. The WebView2 runtime stays an
  external Microsoft prerequisite — the installer checks and explains,
  never downloads.
- **Visual Studio publish profiles** (`src/ChordDesk.App/Properties/PublishProfiles/`):
  `WindowsFolder` → portable payload in `artifacts/visual-studio/windows-folder/`;
  `WindowsSetup` → same publish plus the Inno installer in
  `artifacts/visual-studio/windows-setup/` (reuses the repo-local ISCC or
  `-CompilerPath` candidates); `AndroidApk` → debug-signed sideload APK in
  `artifacts/visual-studio/android-apk/` (workstation debug key only —
  for a real release signature use Archive Manager → Distribute → Ad Hoc
  with your own keystore). In the IDE pick Windows Machine + Release/x64
  and right-click the **app project** (not the solution) → Publish; some
  VS versions hide Folder Publish for unpackaged MAUI — the exact CLI
  equivalents are in the technical guide.

## Documentation

- [User guide](documentation/user-guide.md) — install, edit, import, reader,
  setlists, print/PDF, transfer/recovery
- [Approved plan](documentation/plans/offline-chord-sheet-app.md) and
  [plan index](documentation/plans/README.md)
- [Technical guide](documentation/technical-guide.md) — architecture and exact
  build/publish commands
- [Developer style guide](documentation/style-guide.md) — code organization,
  compatibility, testing, and review conventions
- [Devin knowledge index](.devin/knowledge/README.md) and [AGENTS.md](AGENTS.md)
