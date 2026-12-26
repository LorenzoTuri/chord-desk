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
    IReadOnlyList<string> UnknownHeader);
