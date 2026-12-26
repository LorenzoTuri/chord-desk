namespace ChordDesk.Core.Songs;

/// <summary>
/// One candidate recording from an optional metadata lookup. Values are
/// suggestions only — lyrics, key and tuning are never looked up.
/// </summary>
public sealed record RecordingSuggestion(
    string RecordingId,
    string Title,
    string? Artist,
    string? Album,
    string? Year,
    int? DurationSeconds);

/// <summary>
/// Optional online metadata lookup (MusicBrainz). Implementations must stay
/// strictly opt-in: called only on explicit user action, with bounded
/// requests and no background traffic.
/// </summary>
public interface ISongMetadataLookup
{
    Task<IReadOnlyList<RecordingSuggestion>> FindAsync(
        string title,
        string? artist,
        CancellationToken cancellationToken = default);
}
