# Guitar Pro and MusicXML library

Status: implemented — pending device validation. The offline alphaTab
reader, portable score companions, score metadata editor, file import
with review queue, source export/replacement, platform print paths, and
per-device practice state are built and covered by unit and browser
gates. Real WebView2/Android surfaces (interception, audio worklet,
touch, print pagination, long scores) still need device runs before the
feature is declared shipped.

Current limitations versus this plan: no ZIP-of-scores batch import
(each pick stages up to 20 loose files / 64 MiB for review; a `.mxl` is
always one score), no direct online score import (Songsterr is an
external-browser download + Source URL), and older builds refuse score
records so both sync peers need a score-capable build.

## Product decisions

- Score imports are separate Songs entries with their own IDs, even when a
  ChordPro chart has the same title and artist. They can appear in the same
  setlists as ordinary charts, and the library identifies their format.
- Import Guitar Pro 3-8 and MusicXML. Reuse review-before-save for single
  files and propose the existing multi-file and ZIP workflow for batches.
  A `.gp` or compressed `.mxl` is one score, not a batch archive. Confirm
  support for `.mxl` with the pinned alphaTab version in the platform probe.
- Notes and tracks are read-only. Title, artist, tags, notes, and source
  link can be edited in ChordDesk without rewriting the original score.
- Default to wrapped rhythmic tablature with bar numbers. Offer standard
  notation and an optional continuous horizontal layout. Use standard
  notation for tracks that do not have fretted tablature.
- First usable release includes synthesized playback, synchronized cursor,
  track switching, range looping, speed, mute/solo, track volume, count-in,
  and metronome. Remember track, bar, zoom, and speed per score per device.
  Print/PDF is planned after the interactive reader works on both platforms.
- All local workflows work offline: import, metadata edits, score replacement,
  export of the source file for external editing, reading, playback, practice
  state, setlists, and print/PDF. No account or first-run asset download is
  required. Songsterr and Google Drive are optional online services; local ZIP
  archives and shared folders on accessible local media work without Internet.

## Replace a score without replacing the song

Add **Export source file** and **Replace score...** to the song's actions.
Export provides a copy for external editing; it does not expose a writable
library path. Replace opens the file picker, validates the selected score,
and shows a preview for confirmation before writing anything. Keep the song
ID, setlist references, user-edited library metadata, and source link. Refresh
file-derived details such as tracks and duration. Keep compatible practice
settings and reset track, loop, or position selections that no longer resolve.

Commit the replacement and sidecar update together against the current
revision. Keep the prior score recoverable in Trash; this is an update to the
same song, not a song deletion, so do not create a tombstone. An invalid
replacement, cancellation, or failed save must leave the original playable.
If another device still has a different version, use reviewed sync and never
silently overwrite either copy. Test replacement, recovery, and the same
song ID and setlist entries across a library round trip.

## Renderer and offline proof of concept

Try a dedicated reader using the JavaScript alphaTab SDK in the existing
native Windows and Android workspace. Keep the ChordPro reader unchanged.
Bundle the pinned script, worker, audio worklet, music font, and SoundFont
locally. Keep the browser document app-owned: no external navigation, no
remote scripts or assets, and no broad library filesystem access. Pass only
the selected, validated score and narrowly scoped reader messages. Dispose
the player and stop audio when the reader is hidden or closed.

Before committing to that host, test actual Windows WebView2 and Android
WebView: offline cold start, local assets/worker/worklet loading, responsive
layout, touch, playback after a tap, long multitrack scores, Live mode, and
pausing or closing while playing. Use original or redistribution-safe test
scores. Check the pinned SDK and each bundled asset's license and attribution.
If offline WebView playback blocks the release, evaluate native alphaTab
hosting separately; WPF/WinForms controls are not WinUI controls.

## Portable storage

Proposed layout: an ID-based ChordDesk song record (reuse the existing `.cho`
metadata envelope if the compatibility tests support it), its
`<id>.metadata.json` sidecar, and the byte-for-byte original score companion.
Only the envelope is ChordPro; the score is never converted. Keep the typed
score reference in the song record and list the companion in sidecar
resources. Do not overload arbitrary sidecar properties or change the schema
without an explicit compatibility plan. The same ID drives search, setlists,
portable ZIP export, Shared Folder, Google Drive, and tombstones. Older
ChordDesk versions must be tested for a safe failure mode: they must not
silently exchange a score record without its file.

Validate signatures and supported structure, portable names, file and
expanded archive sizes, and XML parsing. Treat nested containers as untrusted;
do not fetch external resources. Keep writes transactional and compare the
score bytes as part of sync content. Missing or invalid companions must be
reported, not turned into empty playable songs. Exercise archive/restore,
both sync directions, conflict detection, and deletion/recovery with synthetic
fixtures. Include score companions in the existing Trash and exclusivity
rules; only sync files the user has permission to copy.

## Songsterr

Ship a supported path: open Songsterr in the external browser, let the user
download the score using Songsterr's own export, and import the local file.
Allow the source link to be kept with the entry. Songsterr's terms describe
downloads as a Plus feature for personal use, subject to fair-use limits.
Its help documents an official MCP for discovery and account operations,
but it explicitly does not expose tab notation. Investigate an authorized
provider integration separately; do not implement scraping, unofficial
player endpoints, embedded playback, or automated exports as substitutes.

Sources: [alphaTab SDK](https://alphatab.net/docs/introduction),
[alphaTab licenses](https://github.com/CoderLine/alphaTab#license),
[Songsterr help](https://www.songsterr.com/help), and
[Songsterr terms](https://www.songsterr.com/terms).

## Delivery gates

1. Prove rendering and audio offline on Windows and Android.
2. Ship validated import, separate library entries, editable library
   metadata, offline source export and replacement, and portable storage with
   full round-trip tests.
3. Finish the track controls, practice playback, Live mode, and per-device
   practice state. Verify touch, keyboard, and lifecycle behavior.
4. Add tab Print/PDF without the playback chrome. Verify pagination and
   legibility on both platforms.
5. Revisit direct Songsterr import only if an official notation/export
   integration is documented or permission is obtained.
