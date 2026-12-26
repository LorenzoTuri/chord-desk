using ChordDesk.Core.Setlists;
using ChordDesk.Core.Songs;
using ChordDesk.Core.Sync;

namespace ChordDesk.Core.Library;

/// <summary>
/// Repository contract for the portable on-disk library. Implementations
/// confine IO to the selected root, use content revisions for conflict checks,
/// and publish immutable snapshots.
/// </summary>
public interface ILibraryRepository
{
    Task<LibrarySnapshot> ScanAsync(CancellationToken cancellationToken = default);

    Task<SongSnapshot?> OpenSongAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Save a song. When <paramref name="expected"/> is supplied, the current
    /// file must still match its revision and identity; when it is null a new
    /// file is created and an existing file is never clobbered.
    /// <paramref name="attachments"/> carries pending PNG image payloads by
    /// leaf file name — only entries actually referenced by the document body
    /// are written (create-only, never overwriting an existing PNG) before
    /// the chart itself.
    /// <paramref name="initialMetadata"/> is a validated song sidecar to
    /// create beside a NEW chart (create-only, same id) — rejected for any
    /// update and never written to an existing sidecar.
    /// </summary>
    Task<SongSnapshot> SaveSongAsync(
        SongDocument document,
        SongSnapshot? expected,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, byte[]>? attachments = null,
        SyncItemMetadata? initialMetadata = null);

    Task DeleteSongAsync(SongSnapshot expected, CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists a setlist. A null <see cref="Setlist.Revision"/> is
    /// create-only — an existing file is never clobbered. A non-null
    /// revision is an optimistic update verified against the bytes on disk;
    /// a mismatch is a <see cref="LibraryConflictException"/>, not a write.
    /// Returns the saved setlist carrying its new revision.
    /// </summary>
    Task<Setlist> SaveSetlistAsync(Setlist setlist, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a setlist. <paramref name="expected"/> must carry the revision
    /// the caller loaded — a stale revision or a file that changed/vanished
    /// outside is a conflict, not a delete.
    /// </summary>
    Task DeleteSetlistAsync(Setlist expected, CancellationToken cancellationToken = default);
}
