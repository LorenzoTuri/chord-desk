# Knowledge index

Durable, verified project notes. Link to source docs instead of duplicating
them; add a note only when a finding is not already covered by the technical
guide.

| Note | Source |
| --- | --- |
| SDK pin: .NET SDK 11.0.101 (`rollForward: latestPatch` in `global.json`) | [technical-guide.md](../../documentation/technical-guide.md) |
| Unpackaged WebView2 defaults its user-data folder beside the exe; ChordDesk redirects it to `%LOCALAPPDATA%\ChordDesk\WebView2` before host creation | [technical-guide.md](../../documentation/technical-guide.md) |
| AngleSharp must stay ≥ 1.5.0 — NU1902 flagged 1.1.2 (GHSA-pgww-w46g-26qg, moderate); 1.5.0 is the first fixed line. Parse HTML only (DOM in memory), never `innerHTML` output | `src/ChordDesk.Importers.Web/ChordDesk.Importers.Web.csproj` |
| `ChordTransposer.TryTranspose(x, 0, …)` returns true for ANY non-empty token (preserve-source contract) — never use it as a chord validator; use `ChordTransposer.IsChordToken` | `src/ChordDesk.Core/Songs/ChordTransposer.cs` |
| ID derivation uses the file NAME — `ChordProCodec.Parse(text, "same-name.cho")` gives every doc the same UUIDv5 and creates collide on save. Vary the parse filename in tests | `src/ChordDesk.Core/Identity/SongIdentity.cs` |
| In `Platforms/Android`, the identifier `WebView` resolves to `Microsoft.Maui.Controls.WebView`, and `Android.*` resolves against `ChordDesk.App.Platforms.Android` — use `using WebView = Android.Webkit.WebView;` aliases | `src/ChordDesk.App/Platforms/Android/AndroidChartPrintService.cs` |
| `ZipArchiveEntry.Open()` fails after the archive is disposed — validate AND extract inside the zip's lifetime | `src/ChordDesk.Storage.FileSystem/Archive/LibraryArchive.cs` |
| WinRT pickers in unpackaged MAUI need `WinRT.Interop.InitializeWithWindow` + `WindowNative.GetWindowHandle(platformWindow)`; `CachedFileManager.CompleteUpdatesAsync` after writing to a picked file | `src/ChordDesk.App/Platforms/Windows/` |
| `CoreWebView2.ShowPrintUI` requires `CoreWebView2PrintDialogKind.Browser` in this WinAppSDK projection | `src/ChordDesk.App/Platforms/Windows/WindowsChartPrintService.cs` |
