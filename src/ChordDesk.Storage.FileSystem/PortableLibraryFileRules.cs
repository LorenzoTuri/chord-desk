using System.Text;
using ChordDesk.Core.Songs;
using ChordDesk.Core.Sync;

namespace ChordDesk.Storage.FileSystem;

/// <summary>
/// Portable leaf-name and size rules shared by the ZIP archive and the
/// folder exchange — identical limits and validation on every host so a
/// library written on Windows survives Android/FAT-style volumes and back.
/// </summary>
internal static class PortableLibraryFileRules
{
    internal const int MaxFiles = 5_000;
    internal const long MaxSheetBytes = 2L * 1024 * 1024;
    internal const long MaxTotalBytes = 100L * 1024 * 1024;

    // Windows device basenames are illegal on both targets (Android external
    // storage mounts may be FAT/vfat with the same restrictions).
    private static readonly HashSet<string> DosReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "CONIN$", "CONOUT$",
    };

    // Path.GetInvalidFileNameChars is platform-dependent — enforce the full
    // Windows/Android set explicitly so the archive is rejected the same on
    // every host.
    private static readonly char[] InvalidFileNameChars =
        Path.GetInvalidFileNameChars().Concat(new[] { '/', '\\', ':', '<', '>', '|', '?', '*' }).Distinct().ToArray();

    /// <summary>Windows/Android-safe leaf name: no invalid chars, no trailing space/dot, no DOS device basename.</summary>
    internal static void ValidateFileName(string name, string fullName)
    {
        if (name.EndsWith(' ') || name.EndsWith('.') || name.IndexOfAny(InvalidFileNameChars) >= 0)
            throw new InvalidDataException($"Unsafe file name '{fullName}'.");
        var stem = Path.GetFileNameWithoutExtension(name);
        // "file .cho" / "file..cho" are equally unwritable on Windows —
        // the trailing rule applies to the basename too.
        if (stem.Length == 0 || stem != stem.TrimEnd(' ', '.'))
            throw new InvalidDataException($"Unsafe file name '{fullName}'.");
        if (DosReservedNames.Contains(stem))
            throw new InvalidDataException($"File name '{fullName}' uses a reserved device name.");
    }

    /// <summary>Per-file size cap: sidecars and tombstones are much smaller
    /// than sheets; audio and score companions get their own bounds.</summary>
    internal static long EntryByteLimit(string name) =>
        LibraryFileLayout.IsMetadataName(name)
            ? SyncItemMetadataCodec.MaxBytes
            : LibraryFileLayout.IsDeletionName(name)
                ? SongDeletionCodec.MaxBytes
                : ScoreFileReference.IsSafeFileName(name)
                    ? ScoreFileReference.MaxBytes
                    : name.EndsWith(SongAudioReference.Extension, StringComparison.OrdinalIgnoreCase)
                        ? SongAudioReference.MaxBytes
                        : MaxSheetBytes;

    /// <summary>
    /// The audio attachment names referenced across the given chart files —
    /// each path is opened bounded (chart size cap), UTF-8-decoded and parsed
    /// by the real ChordPro codec; unreadable or unparseable charts contribute
    /// nothing. The caller guarantees the paths are plain files inside the
    /// library (reparse checks happen before this runs) — this helper only
    /// reads, never follows redirects itself.
    /// </summary>
    internal static HashSet<string> FindReferencedAudioFiles(IEnumerable<string> songPaths, CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        foreach (var path in songPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SongDocument? document = null;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length > MaxSheetBytes)
                    continue;
                document = ChordProCodec.Parse(
                    utf8.GetString(File.ReadAllBytes(path)), Path.GetFileName(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException
                or InvalidDataException or DecoderFallbackException)
            {
                continue;
            }
            foreach (var name in SongAudioReference.ReferencedFiles(document!.Metadata))
                names.Add(name);
        }
        return names;
    }

    /// <summary>
    /// The score companion names referenced across the given chart files —
    /// same bounded parse rules as <see cref="FindReferencedAudioFiles"/>; a
    /// chart's envelope already guarantees the leaf is safe and owned by the
    /// chart's own id, so at most one leaf comes from each chart.
    /// </summary>
    internal static HashSet<string> FindReferencedScoreFiles(IEnumerable<string> songPaths, CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        foreach (var path in songPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SongDocument? document = null;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length > MaxSheetBytes)
                    continue;
                document = ChordProCodec.Parse(
                    utf8.GetString(File.ReadAllBytes(path)), Path.GetFileName(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException
                or InvalidDataException or DecoderFallbackException)
            {
                continue;
            }
            if (ScoreFileReference.IsSafeFileName(document!.ScoreFile))
                names.Add(document.ScoreFile!);
        }
        return names;
    }
}
