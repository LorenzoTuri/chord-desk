using ChordDesk.Core.Library;

namespace ChordDesk.Core.Sync;

/// <summary>Which way one folder-exchange entry moves — or that it cannot move safely.</summary>
public enum FolderExchangeDirection
{
    /// <summary>Present only on the device — applying publishes it to the shared folder.</summary>
    ToSharedFolder,
    /// <summary>Present only in the shared folder — applying copies it to the device.</summary>
    ToDevice,
    /// <summary>Both sides carry different content for the same item, or the
    /// item cannot be moved safely — kept unchanged on both sides.</summary>
    Conflict,
    /// <summary>A deletion marker postdates the shared folder's live copy —
    /// applying moves that stale copy to the shared folder's Trash.</summary>
    DeleteOnSharedFolder,
    /// <summary>A deletion marker postdates this device's live copy —
    /// applying moves that stale copy to this device's Trash.</summary>
    DeleteOnDevice,
    /// <summary>The shared folder lacks the latest deletion marker —
    /// applying records it (no live copy moves).</summary>
    RecordDeletionOnSharedFolder,
    /// <summary>This device lacks the latest deletion marker —
    /// applying records it (no live copy moves).</summary>
    RecordDeletionOnDevice,
}

/// <summary>One item's planned action in a reviewed folder exchange.</summary>
public sealed record FolderExchangeEntry(
    SyncItemKind Kind,
    Guid ItemId,
    string Name,
    FolderExchangeDirection Direction,
    string? Warning = null);

/// <summary>
/// A frozen, side-effect-free picture of one folder exchange: the managed
/// destination plus the exact per-item plan. A preview belongs to the
/// repository instance that produced it — apply rejects foreign handles.
/// </summary>
public interface IFolderExchangePreview
{
    /// <summary>Canonical path of the managed "ChordDesk Sync" folder the plan targets.</summary>
    string DestinationPath { get; }

    /// <summary>The per-item plan the user reviews — Conflict entries never write.</summary>
    IReadOnlyList<FolderExchangeEntry> Entries { get; }
}

/// <summary>
/// Reviewed exchange between the open library and a managed sibling folder
/// ("&lt;chosen parent&gt;/ChordDesk Sync") in ordinary library layout —
/// <c>library.json</c>, flat <c>Songs/*.cho</c> with <c>*.png</c> attachments,
/// metadata sidecars and <c>*.deleted.json</c> tombstones, and
/// <c>Setlists/*.json</c> — never an archive. Missing item ids travel in
/// either direction; identical ids with different content are labelled
/// conflicts and left alone on both sides. A deletion tombstone postdating a
/// live copy plans a reviewed soft-delete (chart + sidecar move to that
/// side's Trash); a live copy newer than every tombstone is restored to the
/// missing side; a live copy whose change date cannot be trusted is a
/// conflict. Tombstones propagate like content and are kept indefinitely.
/// Nothing is created, replaced, or deleted until Apply runs.
/// </summary>
public interface IFolderLibraryExchange
{
    /// <summary>
    /// Side-effect-free inventory + plan for the managed folder inside
    /// <paramref name="selectedParent"/>: the destination is not created and
    /// no marker or lock is written. <paramref name="storage"/> is the
    /// supplied open repository the exchange runs against. Throws when the
    /// storage is unsupported, the parent is unavailable or unsafe, or the
    /// content cannot be inventoried.
    /// </summary>
    Task<IFolderExchangePreview> PreviewFolderExchangeAsync(
        ILibraryStorage storage, string selectedParent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes the missing files and planned deletions of a preview
    /// produced against the same supplied repository. Recomputes both
    /// inventories under the repository's gate and a cooperative peer lock;
    /// any staleness refuses before the first write. Returns the number of
    /// planned changes applied; a mid-apply failure reports how far it got
    /// and never rolls user data back.
    /// </summary>
    Task<int> ApplyFolderExchangeAsync(
        ILibraryStorage storage, IFolderExchangePreview preview, CancellationToken cancellationToken = default);
}
