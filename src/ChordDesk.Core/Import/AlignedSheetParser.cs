using System.Text;
using System.Text.RegularExpressions;
using ChordDesk.Core.Songs;

namespace ChordDesk.Core.Import;

/// <summary>
/// Shared chord-over-lyrics ("aligned") text conversion, used by the paste
/// importer and the HTML extractors. A chord row is a line whose tokens all
/// parse as chords (English A–G or Italian fixed-do DO/RE/MI/FA/SOL/LA/SI with
/// accidentals, bounded quality suffixes and slash basses). A chord row is
/// merged onto a neighboring lyric — the direct next line, or across exactly
/// one blank line when the paste demonstrably uses that copy-padding —
/// otherwise it is kept verbatim as a bracketed chord-only row. Known
/// bracketed headings ([Intro], [Verse 1], [Chorus:] …) become {section:}
/// directives; a trailing xN / ad libitum on a chord row becomes a {comment:}
/// annotation. Anchors use true column offsets after tab expansion; ambiguous
/// anchors produce warnings, not guesses.
/// </summary>
public static partial class AlignedSheetParser
{
    private const int TabStop = 8;

    /// <summary>
    /// Convert aligned text to a ChordPro body (verbatim line order).
    /// <paramref name="mergePaddedLyricRows"/> enables the copy-padding
    /// heuristic (chord → one blank → lyric merges across the blank) for
    /// pasted text; extracted DOM text carries real stanza blanks and must
    /// NOT merge across them — callers pass false there.
    /// </summary>
    public static string ToChordProBody(string text, IList<string> warnings, bool mergePaddedLyricRows = true)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var padded = mergePaddedLyricRows && UsesPaddedLayout(lines);
        var sb = new StringBuilder(text.Length + 64);
        var notation = ChordProNotationKind.None;

        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            var trimmed = raw.Trim();

            // TAB/grid blocks copy verbatim — fret text, [C] inside tab and
            // grid bars must never be re-anchored or rewritten.
            if (notation != ChordProNotationKind.None)
            {
                if (ChordProNotation.IsEnd(trimmed, notation))
                    notation = ChordProNotationKind.None;
                sb.AppendLine(raw);
                continue;
            }
            if (ChordProNotation.TryStart(trimmed, out notation, out _))
            {
                sb.AppendLine(raw);
                continue;
            }

            if (trimmed.Length == 0)
            {
                sb.AppendLine();
                continue;
            }

            if (IsSectionLabel(trimmed, out var label))
            {
                sb.Append("{section: ").Append(label).AppendLine("}");
                continue;
            }

            if (TryChordRow(raw, out var chords, out var repeat))
            {
                if (repeat is not null)
                {
                    // Instrumental repeat row: keep the chords visible and the
                    // annotation beside them — the next line is never its lyric.
                    sb.AppendLine(ChordOnlyRow(chords!));
                    sb.Append("{comment: ").Append(repeat).AppendLine("}");
                    continue;
                }

                if (i + 1 < lines.Length && IsPlausibleLyric(lines[i + 1]))
                {
                    sb.AppendLine(Merge(chords!, ExpandTabs(lines[i + 1]), i + 2, warnings));
                    i++; // lyric line consumed by the merge
                }
                else if (padded && i + 2 < lines.Length
                    && IsBlank(lines[i + 1]) && IsPlausibleLyric(lines[i + 2]))
                {
                    // Padded paste: the single copy-blank between a verified
                    // chord row and its lyric is part of the layout, not a
                    // musical blank — consume it with the pair.
                    sb.AppendLine(Merge(chords!, ExpandTabs(lines[i + 2]), i + 3, warnings));
                    i += 2;
                }
                else
                {
                    // Chord-only row: keep alignment, mark chords for display.
                    sb.AppendLine(ChordOnlyRow(chords!));
                }
                continue;
            }

            sb.AppendLine(raw);
        }

        return sb.ToString();
    }

    /// <summary>True when every token on the line parses as a chord.</summary>
    public static bool IsChordRow(string line) => TryChordRow(line, out _, out _);

    /// <summary>
    /// Padded copy layout: at least two chord→blank→lyric pairs and more of
    /// those than direct chord→lyric adjacencies. The blank must be exactly
    /// one line — two blanks still separate sections.
    /// </summary>
    private static bool UsesPaddedLayout(string[] lines)
    {
        var padded = 0;
        var direct = 0;
        var notation = ChordProNotationKind.None;
        for (var i = 0; i < lines.Length - 1; i++)
        {
            // rows inside a notation block aren't lyric/chord pairs — they
            // can't evidence the copy-padding layout
            var t = lines[i].Trim();
            if (notation != ChordProNotationKind.None)
            {
                if (ChordProNotation.IsEnd(t, notation))
                    notation = ChordProNotationKind.None;
                continue;
            }
            if (ChordProNotation.TryStart(t, out notation, out _))
                continue;
            if (!TryChordRow(lines[i], out _, out var repeat) || repeat is not null)
                continue;
            if (IsPlausibleLyric(lines[i + 1]))
            {
                direct++;
            }
            else if (i + 2 < lines.Length && IsBlank(lines[i + 1]) && IsPlausibleLyric(lines[i + 2]))
            {
                padded++;
            }
        }
        return padded >= 2 && padded > direct;
    }

    private static bool IsBlank(string line) => string.IsNullOrWhiteSpace(line);

    private static bool TryChordRow(string line, out List<(string Token, int Column)>? chords, out string? repeat)
    {
        chords = null;
        repeat = null;

        var expanded = ExpandTabs(line);

        // A trailing "x2" / "ad libitum" annotates an instrumental chord row;
        // it is only a repeat marker when real chords precede it.
        var repeatMatch = RepeatSuffix().Match(expanded);
        var body = repeatMatch.Success ? expanded[..repeatMatch.Index] : expanded;

        var matches = Token().Matches(body);
        if (matches.Count == 0)
            return false;

        var found = new List<(string Token, int Column)>(matches.Count);
        var hasStrongToken = false;
        foreach (Match m in matches)
        {
            var token = m.Value;
            // Chords never end in punctuation; keeps lyric fragments out.
            if (token[^1] is ',' or '.' or ';' or ':' or '!' or '?')
                return false;
            if (!ChordTransposer.IsChordToken(token))
                return false;
            // A bare root letter alone is indistinguishable from lyric words
            // ("A", "I"); require at least one token with more substance.
            if (token.Length > 1)
                hasStrongToken = true;
            found.Add((token, m.Index));
        }

        if (!hasStrongToken && found.Count < 2)
            return false;

        chords = found;
        if (repeatMatch.Success)
            repeat = repeatMatch.Groups[1].Value.Trim();
        return true;
    }

    private static bool IsPlausibleLyric(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0)
            return false;
        if (trimmed.StartsWith('{'))
            return false; // directives are never merge targets
        if (IsBracketedChordRow(trimmed))
            return false; // an already-converted chord row stays untouched
        if (IsSectionLabel(trimmed, out _))
            return false;
        if (IsChordRow(line))
            return false; // a chord row after a chord row stays chord-only
        return true;
    }

    /// <summary>Whole line is only bracketed chord tokens, e.g. "[C] [G] [Am]" —
    /// a ChordPro chord-only row, not a lyric to re-anchor.</summary>
    private static bool IsBracketedChordRow(string trimmed)
    {
        var found = false;
        var i = 0;
        while (i < trimmed.Length)
        {
            if (trimmed[i] == '[')
            {
                var close = trimmed.IndexOf(']', i + 1);
                if (close < 0 || !ChordTransposer.IsChordToken(trimmed[(i + 1)..close].Trim()))
                    return false;
                found = true;
                i = close + 1;
            }
            else if (char.IsWhiteSpace(trimmed[i]))
            {
                i++;
            }
            else
            {
                return false;
            }
        }
        return found;
    }

    /// <summary>"Verse 1:", "Chorus:", "[Intro]", "[Verse 2]", "[Chorus:]" —
    /// short capitalized label ending in ':', or a known bracketed heading
    /// with an optional number and colon. Chords like [Am] and arbitrary
    /// bracketed words are not headings.</summary>
    public static bool IsSectionLabel(string trimmed, out string label)
    {
        label = string.Empty;

        var bracketed = BracketedHeading().Match(trimmed);
        if (bracketed.Success)
        {
            var inner = bracketed.Groups[1].Value.Trim();
            var text = inner.TrimEnd(':');
            var numbered = HeadingNumber().Match(text);
            var name = numbered.Success ? text[..numbered.Index].TrimEnd() : text;
            if (KnownHeading(name))
            {
                label = text;
                return true;
            }
            return false;
        }

        var m = SectionLabel().Match(trimmed);
        if (!m.Success)
            return false;
        label = m.Groups[1].Value.Trim();
        return label.Length > 0 && label.Length <= 40;
    }

    private static bool KnownHeading(string name) => name.ToLowerInvariant() switch
    {
        "intro" or "verse" or "chorus" or "pre-chorus" or "prechorus"
        or "instrumental" or "bridge" or "outro" or "solo" or "interlude"
        or "refrain" or "hook" or "coda" or "ending" or "break" or "tag" => true,
        _ => false,
    };

    private static string Merge(
        List<(string Token, int Column)> chords,
        string lyric,
        int lineNumber,
        IList<string> warnings)
    {
        var sb = new StringBuilder(lyric.Length + chords.Count * 8);
        var cursor = 0;
        foreach (var (token, column) in chords)
        {
            if (column < cursor)
            {
                warnings.Add($"Line {lineNumber}: overlapping chord anchors near column {column} — check placement.");
                continue;
            }

            var anchor = Math.Min(column, lyric.Length);
            // Never split a surrogate pair on the anchor boundary.
            while (anchor > cursor && anchor < lyric.Length && char.IsLowSurrogate(lyric[anchor]))
                anchor--;
            if (column > lyric.Length)
                warnings.Add($"Line {lineNumber}: chord '{token}' anchored past the lyric end — placed at the line end.");

            sb.Append(lyric, cursor, anchor - cursor);
            sb.Append('[').Append(token).Append(']');
            cursor = anchor;
        }

        sb.Append(lyric, cursor, lyric.Length - cursor);
        return sb.ToString();
    }

    private static string ChordOnlyRow(List<(string Token, int Column)> chords)
    {
        var sb = new StringBuilder();
        var cursor = 0;
        foreach (var (token, column) in chords)
        {
            var anchor = Math.Max(column, cursor);
            sb.Append(' ', anchor - cursor);
            sb.Append('[').Append(token).Append(']');
            cursor = anchor + token.Length;
        }

        return sb.ToString();
    }

    private static string ExpandTabs(string line)
    {
        if (line.IndexOf('\t') < 0)
            return line;
        var sb = new StringBuilder(line.Length + 8);
        var col = 0;
        foreach (var ch in line)
        {
            if (ch == '\t')
            {
                var pad = TabStop - col % TabStop;
                sb.Append(' ', pad);
                col += pad;
            }
            else
            {
                sb.Append(ch);
                col++;
            }
        }

        return sb.ToString();
    }

    [GeneratedRegex(@"\S+")]
    private static partial Regex Token();

    [GeneratedRegex(@"^([A-Za-zÀ-ÖØ-öø-ÿ][\w'’\- ]{0,38})\s*:$", RegexOptions.None)]
    private static partial Regex SectionLabel();

    // [Intro], [Verse 1], [Pre-Chorus], [Chorus:] — whole-line brackets.
    [GeneratedRegex(@"^\[([^\[\]]+)\]\s*:?\s*$", RegexOptions.None)]
    private static partial Regex BracketedHeading();

    // Trailing " 1" / " 12" on a known heading name ([Verse 1], [Chorus 2]).
    [GeneratedRegex(@"\s+\d+$", RegexOptions.None)]
    private static partial Regex HeadingNumber();

    // Trailing " x2" or " ad libitum" after chord tokens.
    [GeneratedRegex(@"\s+(x\d+|ad\s+libitum)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex RepeatSuffix();
}
