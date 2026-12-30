using System.Text;
using ChordDesk.Core.Songs;
using ChordDesk.Core.Sync;
using ChordDesk.Storage.FileSystem.Repositories;

namespace ChordDesk.Storage.FileSystem;

/// <summary>
/// Decides which of a deleted chart's referenced companion files became
/// exclusive to it — the only files a deletion may move to Trash with the
/// chart. Exclusivity is proven by parsing every OTHER chart in the same
/// flat <c>Songs</c> folder (never the catalog — titleless and duplicate
/// files count too); if any other chart cannot be safely read, the answer
/// is conservatively empty so a shared file is never taken.
/// </summary>
internal static class SongResourceCleanup
{
    /// <summary>
    /// Scans one flat <c>Songs</c> directory for the deleted chart's
    /// exclusivity check — every <c>*.cho</c> except
    /// <paramref name="mainPath"/>. Unreadable, oversized, redirected or
    /// unparseable siblings collapse the answer to empty.
    /// </summary>
    internal static IReadOnlyList<string> FindExclusiveSongResources(
        FileLibraryRepository repo, string mainPath, IEnumerable<string> referenced,
        CancellationToken cancellationToken) =>
        FindExclusiveSongResources(repo.SongsPath, mainPath, referenced, cancellationToken);

    /// <summary>
    /// Same scan over an explicit directory — the folder exchange uses this
    /// for the remote side, which has no repository instance. Siblings are
    /// processed one bounded stream at a time — never accumulated — and
    /// the scan stops as soon as no referenced leaf remains provably
    /// exclusive.
    /// </summary>
    internal static IReadOnlyList<string> FindExclusiveSongResources(
        string songsDir, string mainPath, IEnumerable<string> referenced,
        CancellationToken cancellationToken)
    {
        var wanted = new HashSet<string>(
            referenced.Where(n =>
                ChordProImageReference.IsSafeFileName(n)
                || SongAudioReference.IsSafeFileName(n)
                || ScoreFileReference.IsSafeFileName(n)),
            StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0)
            return Array.Empty<string>(); // nothing to clean
        if (!Directory.Exists(songsDir) || FileLibraryRepository.IsReparsePoint(songsDir))
            return Array.Empty<string>();

        try
        {
            foreach (var chart in Directory.EnumerateFiles(songsDir))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!chart.EndsWith(LibraryFileLayout.SongExtension, StringComparison.OrdinalIgnoreCase))
                    continue; // mixed-case .CHO counts too
                // exact spelling only: case-sensitive storage may hold both
                // song.cho and Song.cho — never exclude both
                if (string.Equals(chart, mainPath, StringComparison.Ordinal))
                    continue;
                if (FileLibraryRepository.IsReparsePoint(chart))
                    return Array.Empty<string>();
                byte[] bytes;
                using (var stream = new FileStream(chart, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var length = stream.Length;
                    if (length <= 0 || length > PortableLibraryFileRules.MaxSheetBytes)
                        return Array.Empty<string>();
                    bytes = new byte[(int)length];
                    stream.ReadExactly(bytes);
                    if (stream.Length != length)
                        return Array.Empty<string>(); // grew mid-read — unprovable
                }
                SongDocument other;
                try
                {
                    other = ChordProCodec.Parse(
                        FileLibraryRepository.DecodeUtf8(bytes), Path.GetFileName(chart));
                }
                catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException)
                {
                    return Array.Empty<string>(); // unprovable — protect everything
                }
                foreach (var used in SongResources.ReferencedFiles(other))
                    wanted.Remove(used);
                if (wanted.Count == 0)
                    return Array.Empty<string>();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or DecoderFallbackException or InvalidDataException)
        {
            return Array.Empty<string>(); // scan itself failed — conservative
        }
        return wanted.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
