using ChordDesk.Core.Library;

namespace ChordDesk.Core.Sync;

/// <summary>
/// A frozen, reviewable picture of one Google Drive ZIP exchange: the remote
/// <c>ChordDesk.zip</c> (if found) was downloaded, unpacked into private
/// staging, and planned add-only against the open library. Holds private
/// scratch directories — dispose it when the review is over, whatever the
/// outcome. One-use: a single Apply attempt, then it must be re-previewed.
/// </summary>
public interface IDriveExchangePreview : IDisposable
{
    /// <summary>The per-item plan the user reviews — Conflict entries never write.</summary>
    IReadOnlyList<FolderExchangeEntry> Entries { get; }

    /// <summary>Cosmetic account label for the status line — identity is by id, never by name.</summary>
    string? AccountDisplayName { get; }

    /// <summary>True when an accessible <c>ChordDesk.zip</c> was found and staged — false means Apply is the first upload.</summary>
    bool ArchiveExists { get; }
}

/// <summary>
/// The outcome of a reviewed Drive exchange. <see cref="AddedItems"/> counts
/// items added on BOTH sides of the staging copy (device additions included).
/// <see cref="Uploaded"/> is true only when the merged archive was confirmed
/// written to Drive; <see cref="UploadWarning"/> is set when the local side
/// already applied but the upload did not complete — the caller should
/// tell the user to preview again rather than retry blindly.
/// </summary>
public sealed record DriveExchangeResult(int AddedItems, bool Uploaded, string? UploadWarning = null);

/// <summary>
/// Add-only exchange between the open library and the exact
/// <c>ChordDesk.zip</c> the provider token can access — wherever it sits in
/// My Drive. Preview downloads and unpacks into private scratch (cleaned by
/// the returned handle's Dispose); Apply replays the reviewed plan through
/// the same add-only filesystem provider and uploads the merged archive
/// back, bound by file id + revision + ETag so it can never overwrite a
/// remote change it did not review.
/// </summary>
public interface IDriveLibraryExchange
{
    /// <summary>
    /// Finds the single accessible <c>ChordDesk.zip</c>, stages it under a
    /// fresh private workspace inside <paramref name="privateTempParent"/>
    /// (an app-controlled directory — e.g. the app's private data root), and
    /// freezes the per-item plan. Refuses on ambiguous results (multiple
    /// matching files), provider inconsistencies, or an archive that fails
    /// validation. <paramref name="storage"/> is the supplied open
    /// repository the exchange runs against.
    /// </summary>
    Task<IDriveExchangePreview> PreviewAsync(
        ILibraryStorage storage, string privateTempParent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies a preview produced against the same supplied repository:
    /// re-verifies account and remote revision before the first local write,
    /// runs the add-only filesystem apply, then uploads the MERGED staging
    /// archive (never the whole local library) when the plan had outbound
    /// items. Local additions are never rolled back — if the upload fails
    /// afterwards the result carries <see cref="DriveExchangeResult.UploadWarning"/>.
    /// </summary>
    Task<DriveExchangeResult> ApplyAsync(
        ILibraryStorage storage, IDriveExchangePreview preview, CancellationToken cancellationToken = default);
}
