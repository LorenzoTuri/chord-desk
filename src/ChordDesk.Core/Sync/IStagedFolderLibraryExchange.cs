using ChordDesk.Core.Library;

namespace ChordDesk.Core.Sync;

/// <summary>
/// The same add-only folder-exchange contract as
/// <see cref="IFolderLibraryExchange"/>, but for provider-staged input the
/// app already holds privately — the staging tree is never user-selected and
/// is not required to carry the managed exchange marker, only a valid
/// library. Everything else (layout, safety, staleness, add-only plan and
/// apply) is identical to the shared-folder exchange.
/// </summary>
public interface IStagedFolderLibraryExchange
{
    /// <summary>
    /// Side-effect-free inventory + plan treating <paramref name="selectedParent"/>
    /// as the parent of a managed "ChordDesk Sync" destination that may be an
    /// ordinary (unmarked) restored library — or absent entirely. Unlike the
    /// user-picked shared folder, the destination here is provider staging:
    /// a plain library IS claimed as the exchange partner. No directory,
    /// marker, or lock is created.
    /// </summary>
    Task<IFolderExchangePreview> PreviewStagedFolderExchangeAsync(
        ILibraryStorage storage, string selectedParent, CancellationToken cancellationToken = default);
}
