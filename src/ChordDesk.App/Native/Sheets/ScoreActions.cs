using ChordDesk.Core.Songs;

namespace ChordDesk.App.Native.Sheets;

/// <summary>
/// The shared "Score options" menu + export used by every reader host —
/// workspace tab (Windows) and reader page (Android) show the same action
/// sheet and route through their own task/modal surfaces.
/// </summary>
internal static class ScoreActions
{
    /// <summary>Display name for a score companion's container kind.</summary>
    public static string KindLabel(string leaf) =>
        Path.GetExtension(leaf) switch
        {
            ".musicxml" or ".xml" => "MusicXML",
            ".mxl" => "MusicXML (compressed)",
            _ => "Guitar Pro",
        };

    /// <summary>
    /// The action sheet: Details and Replace open the score task through
    /// <paramref name="openEditor"/> (replace focuses the file picker),
    /// Export writes the stored source file through the transfer picker,
    /// Print uses the platform print UI, Delete goes through the host's
    /// existing confirmation path.
    /// </summary>
    public static async Task ShowAsync(Page owner, NativeWorkspaceFeatures f,
        NativeReaderView reader, SongSnapshot snapshot,
        Action<SongSnapshot, bool> openEditor, Func<Task> deleteAsync)
    {
        if (snapshot.Document.ScoreFile is null)
            return;
        var buttons = reader.CanPrintScore
            ? new[] { "Details", "Replace score…", "Export source file…", "Print", "Delete" }
            : new[] { "Details", "Replace score…", "Export source file…", "Delete" };
        var choice = await owner.DisplayActionSheetAsync(
            "Score options", "Cancel", null, buttons);
        switch (choice)
        {
            case "Details":
                openEditor(snapshot, false);
                break;
            case "Replace score…":
                openEditor(snapshot, true);
                break;
            case "Export source file…":
                await ExportSourceAsync(owner, f, snapshot);
                break;
            case "Print":
                if (!reader.PrintScore())
                    await owner.DisplayAlertAsync("Print", "The score is not ready to print yet.", "OK");
                break;
            case "Delete":
                await deleteAsync();
                break;
        }
    }

    /// <summary>Writes the CURRENT stored score bytes to a picked
    /// destination — the suggested name is sanitized title + real
    /// extension, and the exact on-disk payload is streamed, never a
    /// re-encode.</summary>
    public static async Task ExportSourceAsync(Page owner, NativeWorkspaceFeatures f, SongSnapshot snapshot)
    {
        var leaf = snapshot.Document.ScoreFile;
        if (leaf is null)
            return;
        try
        {
            var bytes = await f.Session.OpenSongScoreAsync(snapshot.Document.Id);
            if (bytes is null)
            {
                await owner.DisplayAlertAsync("Export", "The score file is missing or unreadable in the library.", "OK");
                return;
            }
            var ext = Path.GetExtension(leaf) ?? string.Empty;
            var (label, mime) = ext switch
            {
                ".musicxml" or ".xml" => ("MusicXML file", "application/vnd.recordare.musicxml+xml"),
                ".mxl" => ("Compressed MusicXML", "application/vnd.recordare.musicxml"),
                _ => ("Guitar Pro file", "application/octet-stream"),
            };
            var stem = snapshot.Document.Metadata.Title?.Trim();
            if (string.IsNullOrEmpty(stem))
                stem = snapshot.Document.Id.ToString("N");
            foreach (var c in Path.GetInvalidFileNameChars())
                stem = stem!.Replace(c, '_');

            await using var stream = new MemoryStream(bytes, writable: false);
            var saved = await f.Transfer.SaveFileAsync(stem + ext, label, ext, mime, stream);
            if (!saved)
                await owner.DisplayAlertAsync("Export", "The file was not saved.", "OK");
        }
        catch (Exception ex)
        {
            await owner.DisplayAlertAsync("Export failed", ex.Message, "OK");
        }
    }
}
