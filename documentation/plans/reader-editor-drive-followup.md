# Reader, Editor, and Drive Follow-up

Improve offline reading and editing first, then add opt-in metadata suggestions and reviewed Google Drive sync.

## Reader, Setlists, and Imports

- Give chord-only lines consistent separation even when the source has no spacing. Use a small gap and optional faint chord border on screen; leave print clean with spacing. Check Windows and Android print markup as well as the shared renderer.
- Improve user-provided pasted text: accept known bracketed section headings, single blank copy-padding between aligned chord/lyric lines when the paste reliably has that pattern, and recognized instrumental repeats (`x2`, `ad libitum`). Preserve musical blank lines and arbitrary lyrics. Show review warnings for ambiguous positions. Ultimate Guitar URL import stays off under current terms; no automatic fetch fallback. Use synthetic test examples, not the user's pasted song.
- Back from a setlist chart returns to the originating setlist editor; a standalone chart returns to Library. Navigation distinguishes entries, so repeat performances of the same song work. Provide named Previous/Next Song actions and position. Keep unavailable entries in the list and skip them with feedback.
- Show a compact, ordered section ribbon in normal reading, including repeats. Derive sections from chart headings rather than guessing them from lyrics. Selecting a section jumps to the corresponding block in either reader mode.
- Rename Focus to Live. Hide main navigation, tools, and noncritical status; place a compact setlist/Exit overlay above the full chart. Retain keyboard, page and touch interaction; provide accessible page controls without permanently taking up a toolbar row.

## Editor, Library, and Chord Tools

- Put title and artist first and the source editor in reach. Move key/capo/tuning/tempo/duration into a Playing group; album/year/tags/source into Details. Keep Guitar arrangement properties nullable. Use a repeatable name/value section for custom fields and expose existing copyright, credits, composer, lyricist, arranger, and notes there without discarding previously saved data or changing existing charts on open. Keep ChordPro as the file format.
- Optional MusicBrainz recording suggestions use only submitted title and artist. Show candidate recording, artist, release and duration; apply only explicitly selected values. Do not guess key, capo, tuning or lyrics. Keep manual entry fully offline. Respect API request throttling and provide a descriptive User-Agent; test against synthetic JSON rather than depending on the live service for CI.
- Library search accepts multiple tokens, ignores case/accents and ranks closer matches first. Artist and tag filters narrow results; no dependency on an external search service. Use menu order Library, Setlists, Tools, Settings; keep Import accessible from Library including when empty.
- Add a Chord Diagrams page under Tools and open a keyboard-accessible diagram when a rendered chord is tapped in the normal reader. Recognize Italian and English roots, including slash basses when supported. Support Standard, Drop D, half-step down, DADGAD, Open D, and Open G. Use the chart tuning if recognized, allow an explicit override in Tools, and clearly say when no supported shape is available. The chord click uses the displayed transposed chord. A shape is relative to the capo; it does not change when only the capo label changes. No diagram controls in print output.

## Google Drive Sync

Status: planned, not in the Songbook build. A ZIP exported from Settings can
be stored in Drive manually; archive restore replaces the local library and
is not a merge. Do not point the live writable library at a Drive mirror as
a substitute for conflict-aware sync.

- Use a visible app-created folder and the least-privilege `drive.file` scope. Windows and Android need separately configured OAuth clients and a real consent/device test. Use the system authorization flow and platform secure storage; no browser password collection, committed credentials, or tokens in library files or logs.
- Keep the portable local folders authoritative for offline use. Track a per-device base revision for each song/setlist ID and compare local and remote against it. Preview creates, edits, deletions and conflicts in both directions. Confirm before applying any sync; no background or startup upload. In a two-sided conflict offer keep local, keep Drive, or keep both, with a deliberate choice. Deletions must be explicit; unavailable paths should not masquerade as deleted content.
- Stage and validate downloads with the same schema, path and size rules as the library. Before applying, recheck local content revisions and remote version conditions; if changed, invalidate preview. Preserve rollback ability, keep checkpoints for interrupted apply, and never mark a partial result as a complete sync.
- Test against a fake Drive gateway first (first upload/import, unchanged re-sync, duplicate IDs, conflict, deletion, stale preview, offline, permission failure, interrupted upload), then exercise two real installs with a non-production test library. Document Google Cloud setup and the separate platform release gates.

### Setup prerequisites

1. Enable the Google Drive API in a Google Cloud project and configure its
   OAuth consent screen and test users. Request only `drive.file`.
2. Register a Desktop OAuth client for Windows (system browser, loopback
   redirect, PKCE). Register an Android client for `com.chorddesk.app` with
   the SHA-1 fingerprint of the signing certificate for each build used in
   testing; Windows loopback auth is not the Android flow.
3. Verify that a second install can discover the **same** app-created folder
   under the narrow scope before wiring writes. Bind by Drive folder ID, not
   by name. Verify conditional writes in a test project; do not rely on a
   read-then-overwrite sequence for concurrency.

References: [Drive scopes](https://developers.google.com/workspace/drive/api/guides/api-specific-auth)
and [Google installed-app OAuth](https://developers.google.com/identity/protocols/oauth2/native-app).
