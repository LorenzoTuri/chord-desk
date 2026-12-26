namespace ChordDesk.Core.Songs;

/// <summary>
/// Typed sheet metadata. Scalar values are null when absent; repeated values
/// live in lists. Unsupported or repeated header directives are preserved on
/// <see cref="SongDocument.UnknownHeader"/> rather than lost.
/// </summary>
/// <summary>
/// A free-form name/value metadata pair carried as
/// <c>{meta: chorddesk_field ["name","value"]}</c> — order and duplicates are
/// preserved; it never merges into typed fields even when names collide.
/// </summary>
public sealed record CustomSongField(string Name, string Value);

public sealed record SongMetadata
{
    public string? Title { get; init; }
    public string? Artist { get; init; }
    /// <summary>A second rendered line under the title — the ChordPro
    /// <c>{subtitle:}</c> meaning, distinct from <see cref="Artist"/>.</summary>
    public string? Subtitle { get; init; }
    /// <summary>Catalog helpers — stored and editable only; no library
    /// ordering reads them yet.</summary>
    public string? SortTitle { get; init; }
    public string? SortArtist { get; init; }
    /// <summary>Time signature as written (<c>4/4</c>, <c>6/8</c>).</summary>
    public string? TimeSignature { get; init; }
    public string? Album { get; init; }
    public string? Year { get; init; }
    public string? Copyright { get; init; }
    public string? Key { get; init; }
    public int? Capo { get; init; }
    public string? Tuning { get; init; }
    public string? Tempo { get; init; }
    public int? DurationSeconds { get; init; }
    public string? Notes { get; init; }
    public string? SourceUrl { get; init; }
    public IReadOnlyList<string> Credits { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Composers { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Lyricists { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Arrangers { get; init; } = Array.Empty<string>();
    public IReadOnlyList<CustomSongField> CustomFields { get; init; } = Array.Empty<CustomSongField>();
}
