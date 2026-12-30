namespace ChordDesk.Core.Songs;

/// <summary>
/// Lightweight row for library cards and search; parsed on demand. The
/// positional members keep the original signature — catalog/playing details
/// are optional projections populated by the repository scan (never by
/// per-render file reads).
/// </summary>
public sealed record SongSummary(
    Guid Id,
    string Title,
    string? Artist,
    IReadOnlyList<string> Tags)
{
    public string? Album { get; init; }
    public string? Year { get; init; }
    public string? Key { get; init; }
    public int? Capo { get; init; }
    public int? DurationSeconds { get; init; }

    /// <summary>The score companion leaf a score-envelope chart references —
    /// populated by the repository scan, never read per render.</summary>
    public string? ScoreFile { get; init; }
}
