# Plans

Version-controlled project plans. Plans describe intent; the
[technical guide](../technical-guide.md) describes actual behavior.

| Plan | Status | Notes |
| --- | --- | --- |
| [Offline chord sheet and setlist app](offline-chord-sheet-app.md) | Approved — Stages 0–5 implemented | Stage 0 platform probe accepted (prototype limitations noted); Stage 1 portable library + codec built and unit-tested; Stage 2 app shell wired: singleton LibrarySession + watcher, folder-picker settings, library/setlists/editor/reader pages, measured dynamic paging, transposer; Stage 3 import pipeline: paste/file/URL drafts via paste-only host policy, hardened fetcher, Accordi adapter + generic extractor — nothing auto-saved; Stage 4 dedicated print view (immutable request, WebView2 PDF picker + print UI, Android PrintManager); Stage 5 zip transfer (validated staging, journal + rollback recovery), Android SAF pickers + backup opt-out, user/technical docs, repo skills |
| [Reader, editor, and Drive follow-up](reader-editor-drive-followup.md) | In progress — Reader/Setlists/Paste, Editor metadata/MusicBrainz/Search + Chord diagrams/Tools implemented | Milestone 1: bounded chord-token grammar + aligned paste conversion (bracketed headings → `{section:}`, `xN`/`ad libitum` → `{comment:}`, padded pairing), UG `[ch]`/`[tab]` cleanup, chord-only chips, entry-aware setlist nav, section ribbon, Focus→Live overlay. Milestone 2: `{duration:}` + `{meta: chorddesk_field}` codec support, editor identity/Playing/Catalog/Additional-fields groups, optional MusicBrainz lookup (explicit apply only), `LibrarySearch` ranked tokens + artist/tag filters. Milestone 3: `Core/Chords` tuning catalog + generated voicing lookup, `/tools` page (Import leaves the main nav), reader chord-tap dialog via delegated clicks. Pending: Drive sync — `ChordDesk.Sync.GoogleDrive` project scaffolded, no sync runtime |
| [Native MAUI workspace](native-maui-workspace.md) | **Cutover complete** — native MAUI is the default and only UI (Blazor removed) | Device evaluation and remaining parity gaps pending |

| [Guitar Pro and MusicXML library](guitar-pro-scores.md) | Implemented — pending device validation | Offline alphaTab reader, separate song entries, practice controls, portable score companions, and authorized Songsterr workflow |

Keep follow-up plans in this folder with status and links.
