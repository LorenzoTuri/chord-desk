using ChordDesk.Core.Songs;
using ChordDesk.Core.Sync;

namespace ChordDesk.Core.Import;

/// <summary>How trustworthy the automatic conversion is — Review always shows the warnings.</summary>
public enum ImportConfidence
{
    High,
    Review,
}

/// <summary>
/// An editable conversion result. The document carries a fresh ID and is never
/// written to the library until the user explicitly saves it. Provenance keeps
/// where each input came from (source URL, file name, adapter) so the editor
/// can show it and the codec stores the final source URL on save.
/// </summary>
public sealed record ImportDraft(
    SongDocument Document,
    ImportConfidence Confidence,
    IReadOnlyList<string> Warnings,
    IReadOnlyDictionary<string, string> Provenance)
{
    /// <summary>A validated song metadata sidecar that traveled with this
    /// import — rebound to the document's fresh id, carried into the first
    /// save only. Nothing is written until the user saves.</summary>
    public SyncItemMetadata? SongMetadataSidecar { get; init; }
}

/// <summary>
/// Outcome of an import attempt: a draft, or a structured failure with a
/// user-facing reason. <see cref="PasteRequired"/> marks hosts whose terms
/// don't allow automated extraction — offer the paste path, never a fetch.
/// </summary>
public sealed record ImportOutcome(
    ImportDraft? Draft,
    string? Reason,
    bool PasteRequired = false);
