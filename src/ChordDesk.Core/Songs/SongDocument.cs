namespace ChordDesk.Core.Songs;

/// <summary>
/// A standalone arrangement: stable identity, typed metadata, the original
/// body verbatim (including mid-song directives and unknown lines), and any
/// preserved header lines that were not mapped to typed fields.
/// </summary>
public sealed record SongDocument(
    Guid Id,
    SongMetadata Metadata,
    string Body,
    IReadOnlyList<string> UnknownHeader)
{
    /// <summary>
    /// The generated <c>score-*</c> leaf name a score envelope line
    /// (<c>{chorddesk_score_v1 &lt;leaf&gt;}</c>, always the very first line)
    /// references, or null for a plain ChordPro chart. Set only through the
    /// codec — the codec guarantees the leaf is a safe generated name owned
    /// by <see cref="Id"/>.
    /// </summary>
    public string? ScoreFile { get; init; }
}
