using System.Globalization;
using System.Text;
using ChordDesk.Core.Songs;

namespace ChordDesk.Core.Library;

/// <summary>
/// Ranked, accent-insensitive token search over library summaries. Every
/// query token must appear somewhere in the title, artist or tags (folded:
/// case, accents and punctuation ignored), optionally narrowed by an artist
/// filter and selected tags. Ranking prefers exact title, then title
/// prefix, then title-only and artist-only matches, with the existing list
/// order as the final tie-break.
///
/// Typo tolerance is deliberately conservative: only when the exact tokens
/// produce no results at all, each token of four or more letters is replaced
/// by a corpus word within a single edit — and only when exactly one such
/// candidate exists. Ambiguous or short tokens are never guessed.
/// </summary>
public static class LibrarySearch
{
    public static IReadOnlyList<SongSummary> Find(
        IReadOnlyList<SongSummary> songs,
        string? query,
        string? artist = null,
        IReadOnlySet<string>? selectedTags = null)
    {
        ArgumentNullException.ThrowIfNull(songs);

        var artistFold = string.IsNullOrWhiteSpace(artist) ? null : Normalize(artist);
        var tagFolds = (selectedTags ?? (IReadOnlySet<string>)new HashSet<string>())
            .Select(Normalize).Where(t => t.Length > 0).ToList();
        var tokens = Tokens(query);

        var results = Match(songs, tokens, artistFold, tagFolds);
        if (results.Count == 0 && tokens.Length > 0)
        {
            var corrected = CorrectTokens(songs, tokens);
            if (corrected is not null)
                results = Match(songs, corrected, artistFold, tagFolds);
        }
        return results;
    }

    private static List<SongSummary> Match(
        IReadOnlyList<SongSummary> songs, string[] tokens, string? artistFold, List<string> tagFolds)
    {
        var scored = new List<(int Score, int Index, SongSummary Song)>();
        for (var i = 0; i < songs.Count; i++)
        {
            var song = songs[i];

            if (!string.IsNullOrEmpty(artistFold) && Normalize(song.Artist) != artistFold)
                continue;
            if (tagFolds.Count > 0)
            {
                var folded = song.Tags.Select(Normalize).ToList();
                if (tagFolds.Any(t => !folded.Contains(t)))
                    continue;
            }

            if (tokens.Length == 0)
            {
                scored.Add((4, i, song)); // filter-only listing keeps list order
                continue;
            }

            var titleFold = Fold(song.Title);
            var artistText = Fold(song.Artist);
            var tagText = song.Tags.Select(Fold).ToList();

            var haystacks = new List<string> { titleFold, artistText };
            haystacks.AddRange(tagText);
            if (!tokens.All(t => haystacks.Any(h => h.Contains(t, StringComparison.Ordinal))))
                continue;

            var titleNorm = string.Join(' ', Tokens(song.Title));
            var artistNorm = string.Join(' ', Tokens(song.Artist));
            var queryNorm = string.Join(' ', tokens);
            var score =
                titleNorm == queryNorm ? 0 :
                titleNorm.StartsWith(queryNorm, StringComparison.Ordinal) ? 1 :
                tokens.All(t => titleFold.Contains(t, StringComparison.Ordinal)) ? 2 :
                tokens.All(t => artistText.Contains(t, StringComparison.Ordinal)) ? 3 :
                4;
            scored.Add((score, i, song));
        }

        return scored.OrderBy(e => e.Score).ThenBy(e => e.Index).Select(e => e.Song).ToList();
    }

    /// <summary>Unique single-edit corrections only; null when nothing
    /// correctable changed.</summary>
    private static string[]? CorrectTokens(IReadOnlyList<SongSummary> songs, string[] tokens)
    {
        if (tokens.All(t => t.Length < 4))
            return null;

        var corpus = new HashSet<string>(StringComparer.Ordinal);
        foreach (var song in songs)
        {
            foreach (var w in Tokens(song.Title)) corpus.Add(w);
            foreach (var w in Tokens(song.Artist)) corpus.Add(w);
            foreach (var tag in song.Tags)
                foreach (var w in Tokens(tag)) corpus.Add(w);
        }

        var corrected = (string[])tokens.Clone();
        var changed = false;
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.Length < 4)
                continue;
            var candidates = corpus.Where(w => w != token && WithinOneEdit(token, w)).ToList();
            if (candidates.Count == 1)
            {
                corrected[i] = candidates[0];
                changed = true;
            }
        }
        return changed ? corrected : null;
    }

    /// <summary>Levenshtein distance ≤ 1 (substitution, insertion or deletion).</summary>
    private static bool WithinOneEdit(string a, string b)
    {
        var (s, l) = a.Length <= b.Length ? (a, b) : (b, a);
        if (l.Length - s.Length > 1)
            return false;
        var i = 0;
        var j = 0;
        var edited = false;
        while (i < s.Length && j < l.Length)
        {
            if (s[i] == l[j])
            {
                i++;
                j++;
                continue;
            }
            if (edited)
                return false;
            edited = true;
            if (s.Length == l.Length)
                i++;
            j++;
        }
        return true;
    }

    /// <summary>Accent/case/punctuation-insensitive fold: letters and digits
    /// survive, everything else becomes a word separator.</summary>
    private static string Fold(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        var sb = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;
            sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }
        return sb.ToString();
    }

    /// <summary>Folded single string for equality comparisons.</summary>
    private static string Normalize(string? text) => string.Join(' ', Tokens(text));

    private static string[] Tokens(string? text) =>
        Fold(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
