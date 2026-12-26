# ChordDesk.Sync.GoogleDrive

Google Drive ZIP exchange: one `ChordDesk.zip` anywhere in My Drive holds
the exchange library. There is no Drive folder selection — the app finds
the single accessible file by name, downloads it into private scratch,
previews the same add-only filesystem exchange against the staged copy,
and uploads the merged ZIP back to that exact file revision.

## Flow

1. **Preview exchange** signs in, lists files named `ChordDesk.zip` under
   `drive.file` (exactly one match; duplicates or an incomplete listing
   refuse), binds its `id` + `version` + size + capabilities, downloads it
   bounded into a fresh private workspace, and restores it to a temp
   repository — never the user's library. The staged filesystem preview
   then reports what would be added in each direction. Conflicts and
   identical items stay untouched on both sides.
2. **Apply reviewed changes** re-verifies account and remote revision,
   applies the add-only plan locally and against the staging copy, then —
   only when reviewed outbound items exist — zips the merged staging tree
   and writes it back to the same file id, or creates `ChordDesk.zip` in
   My Drive when no file existed. The remote revision is re-listed
   immediately before the write.

The upload is bound to the preview's **strong ETag**: updates use the v2
media `PUT` with an exact `If-Match`; a 409/412 or a moved file refuses,
never falls back to an unconditional write, and never retries. A preview
that can't secure an upload precondition refuses to apply outbound items
instead of reporting a false success. If the upload fails after local
additions committed, the result says so honestly — preview again rather
than re-applying blindly. Remote content is never deleted, trashed, or
replaced outside the reviewed ZIP, and inbound-only previews never touch
Drive.

Under `drive.file` the app only sees ZIPs it created itself (on this or
another device under the same OAuth client). A `ChordDesk.zip` uploaded
by hand through the Drive web UI or desktop client is invisible — it
reads as "not found", and an apply then creates the app's own copy in
the My Drive root. Two devices racing their first create can leave
duplicates; subsequent previews refuse them, so delete the extra copy in
Drive. Legacy `ChordDesk.zip` files from earlier builds are never deleted
by the app.

Scratch workspaces (`<temp>/.chorddesk-drive-<guid>/`, with `ChordDesk
Sync` inside as the managed exchange directory) are exclusive per
preview, freed on disposal/failure/cancel, and never reused across
previews. Downloads are capped at 105 MiB; archive safety (traversal,
overwrite, size) comes from the same storage validator used by local
restore.

## Test the connection

1. Enable the Google Drive API in the Cloud project with both OAuth
   clients. For a consent screen in Testing, add the account you will
   use on both devices to the test-user list.
2. On Windows, launch the connection-test build from
   `artifacts/visual-studio/windows-folder/`. It opens the default
   browser and uses the
   [Cloudflare OAuth broker](../../documentation/cloudflare-setup.md),
   which holds the Google **Web application** OAuth client secret. No
   credentials file or secret ships with the Windows app.
3. On Android, install the signed test APK from
   `artifacts/visual-studio/android-apk/` over the existing same-
   signature build. Google Play services uses the registered
   `com.chorddesk.app` package name and signing certificate; do not copy
   the desktop JSON to Android.
4. On both devices, open **Sync > Google Drive** and choose **Preview
   exchange** with the same Google account. Apply on one device, then
   preview on the other to see the items arrive.

## Boundaries

- Implements `IDriveLibraryExchange` from `ChordDesk.Core`; registered
  via `AddGoogleDriveDiscovery()`. The legacy
  `ISyncDestinationDiscovery`/`ISyncDestinationSetup` services remain
  registered for compatibility but the app UI no longer drives them.
- Never references `ChordDesk.Storage.FileSystem` or `ChordDesk.App` —
  the storage seam lives behind `ILibraryStorage`/`ILibraryRepository`
  in Core, and the staged exchange reuses `IStagedFolderLibraryExchange`
  from the FileSystem provider (no duplicated merge/collision logic).
- The app's platform services sign in and supply an access token to the
  adapter through `DriveTokenSession`, reused in memory until shortly
  before expiry (or up to five minutes on Android when no lifetime is
  reported). Closing the app clears it. A rejected token is discarded
  without retrying the action.
- Writes bind by **file id + revision/ETag**, never by name. The v3
  `version` confirms id/trash/size but is not a write precondition —
  the v2 `etag` with `If-Match` is. Creates use a generated file id in a
  single multipart POST; Drive rejects a repeated create with 409 rather
  than silently duplicating the app-created archive.
- Automated tests use fake HTTP/auth and temp file repos only — no live
  Drive requests have been made; remote semantics are implemented per
  the documented API contract, not observed behavior.
