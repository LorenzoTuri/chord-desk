# Native MAUI workspace

## Target and current status

Replace the Blazor application UI without changing the portable library,
ChordPro source, setlists, importer contracts, or Android storage. Keep
WebView content limited to offline chart previews and print rendering.

**Status: cutover complete.** The app is native-only — `Microsoft.NET.Sdk`,
always-`AddNativeWorkspace()`, no `WebView.Maui` package; the Blazor UI is
retired and removed entirely — its reader script lives at
`src/ChordDesk.App/Native/Sheets/reader.js` (embedded as
`ChordDesk.Reader.js`) and the browser-test fixtures at
`tests/ChordDesk.BrowserTests/Fixtures/Web/`. Library workflows, editor,
import, setlists, settings, tools, the reader (production reader.js engine
in a locked-down WebView + native chrome), and the dedicated print page are
all ported. Remaining parity gaps and device/desktop smoke verification are
tracked below.

- **Windows:** Explorer-inspired layout built from the real WinUI
  `TabView` and `NavigationView` (bridged via
  `WindowsChromeHost`/`WindowsChromeHandler`), not MAUI facsimiles:
  closable song tabs with a pinned home tab, a same-row icon cluster
  (New / Import / Refresh), a left LeftCompact pane with expandable
  setlists, a MAUI breadcrumb status row, and a title-bar sidebar toggle.
  Fixed light Explorer palette (`#F3F6FA` chrome). The right pane is
  MAUI-only; routine destinations swap in place (no navigation) while task
  surfaces (editors, print, confirmations) stay modal with sticky close
  rows. Device/desktop smoke testing of the WinUI bridge is the open gate.
- **Android:** Start with standard MAUI Shell flyout and navigation stack.
  Check system Back, rotation, keyboard, and system insets on a device
  before adding custom navigation chrome.
- **Preview:** The current slice opens songs and ordered setlists, renders
  charts using the existing encoded HTML builder, and doesn't edit the
  library. Both targets compile; native interaction still needs a device
  or desktop smoke test.

## ChordPro library decision

| Candidate | What it offers | Decision |
| --- | --- | --- |
| [Menees.Chords](https://www.nuget.org/packages/Menees.Chords/) | MIT-licensed .NET package with a document model, ChordPro and aligned-sheet parsing, and formatting utilities | First candidate for a chart-model adapter. Test it before adopting. |
| [MusicTheory.ChordPro](https://github.com/phmatray/MusicTheory) | .NET parsing, transposition, and writing | Alternate parser candidate; does not replace the preview or performance reader. |
| [ChordSheetJS](https://github.com/martijnversluis/ChordSheetJS/) | ChordPro parsing and HTML formatters; GPL-2.0 | Useful comparison; do not bundle without a licensing decision and tests for output and whitespace. |
| [Official ChordPro](https://github.com/ChordPro/chordpro/) | Reference implementation and PDF output; Perl runtime | Reference for format behavior; not the default embedded Windows/Android dependency. |

No candidate was verified as a drop-in replacement for the existing reader.
Evaluate an adapter with synthetic fixtures covering Italian and English
names, slash chords, unknown directives, section markers, consecutive
chords, chords before indented lyrics, and safe rendering of markup-like
text. Keep the current codec as the source-of-truth writer: testing a
preview parser must not rewrite existing charts. Adopt only if it removes
more code than it adds and keeps compatibility.

## Cutover stages

1. **Try the read-only preview:** check Windows tab selection/closing,
   sidebar and command consistency, and Android navigation and offline
   startup. Verify repeated and missing setlist entries and that the app
   can open the existing library without migration.
2. **Port library workflows:** search/filters, native setlist editing,
   source editor and preview, import drafts, optional metadata lookup,
   autosave/conflict handling, and storage/ZIP settings. Share view models
   where behavior is common, not platform-specific navigation.
3. **Restore reader and print parity:** 1/2/3-page spreads that advance one
   page, continuous and auto-scroll, transpose/capo, section jumps, chord
   diagrams, Live mode, and PDF/print. Keep tab state isolated and pause
   auto-scroll on tab switches. Use an explicit per-preview bridge only
   where native controls need chart layout or interaction events.
4. **Remove Blazor:** make the native workspace the default after smoke
   tests on Windows/Surface and Android plus storage and reader regression
   checks. Then remove the flag, Razor hosts and pages, Blazor package, and
   styles/scripts that are no longer used. Preserve tests for chart HTML.
