namespace ChordDesk.Core.Songs;

/// <summary>
/// The portable companion files a chart references — relative
/// <c>{image: src="…"}</c> PNG leaves plus the two audio metadata slots —
/// as one deterministic, case-insensitively distinct, sorted list. This is
/// the canonical "what must travel with this song" answer: sidecars record
/// it (<c>resources</c>), archives and sync carry it, and deletions use it
/// to decide which companions become exclusive when the chart leaves.
/// </summary>
public static class SongResources
{
    /// <summary>Every safe leaf name the song references — images first by
    /// body order, then audio slots, then the score companion — de-duplicated
    /// and sorted ordinal-ignore-case so the same song always produces the
    /// same list.</summary>
    public static IReadOnlyList<string> ReferencedFiles(SongDocument song)
    {
        ArgumentNullException.ThrowIfNull(song);
        var names = ChordProImageReference.FindRelativePaths(song.Body)
            .Concat(SongAudioReference.ReferencedFiles(song.Metadata));
        if (ScoreFileReference.IsSafeFileName(song.ScoreFile))
            names = names.Concat(new[] { song.ScoreFile! });
        return names
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
