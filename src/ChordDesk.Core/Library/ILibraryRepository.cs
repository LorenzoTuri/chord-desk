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
    /// <paramref name="attachments"/> carries pending file payloads by leaf
    /// file name — PNG images the document body references and MP3 audio the
    /// metadata references are written (create-only; an occupied PNG is
    /// skipped, an occupied MP3 must match byte-for-byte or the save fails)
    /// before the chart itself.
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
    /// Opens a read-only stream for an audio attachment the song's CURRENT
    /// saved metadata references (<c>audio-*.mp3</c> beside the chart) —
    /// used for playback without loading bytes into the snapshot. Returns
    /// null when the song/file is missing, the name is unsafe or not
    /// referenced, or the file cannot be opened. Default: no audio —
    /// implementations without attachments stay compatible.
    /// </summary>
    Task<Stream?> OpenSongAudioAsync(Guid songId, string fileName, CancellationToken cancellationToken = default) =>
        Task.FromResult<Stream?>(null);

    /// <summary>
    /// Returns the bounded, validated bytes of the score companion the
    /// song's CURRENT saved chart references (<c>score-*</c> beside the
    /// chart) — the reader loads these directly into memory. Returns null
    /// when the song/file is missing, the reference is unsafe or not owned
    /// by the song, or the payload fails the score preflight. Default: no
    /// score — implementations without companions stay compatible.
    /// </summary>
    Task<byte[]?> OpenSongScoreAsync(Guid songId, CancellationToken cancellationToken = default) =>
        Task.FromResult<byte[]?>(null);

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
