using System.Text.RegularExpressions;
using ChordDesk.Core.Songs;

namespace ChordDesk.Core.Import;

/// <summary>
/// The "Include chords" flag applied to an already-parsed draft: lyrics-only
/// mode removes recognizable inline chord markers and chord-only lines while
/// leaving everything else — directives, section headings, bracketed prose,
/// escapes, whitespace, line endings — exactly as the source had it. Applied
/// once at delivery; metadata, sidecars and provenance are never touched.
/// </summary>
public static partial class ImportChordFilter
{
    /// <summary>Returns <paramref name="draft"/> unchanged when chords stay,
    /// or a copy whose body is lyrics-only.</summary>
    public static ImportDraft Apply(ImportDraft draft, bool includeChords)
    {
        if (includeChords)
            return draft;
        var original = draft.Document.Body;
        // stateful evaluator: inside a TAB/grid block every line — delimiter
        // and blank lines included — drops wholesale in lyrics-only mode
        var notation = ChordProNotationKind.None;
        var lyrics = BodyLine().Replace(original, line => StripLine(line.Value, ref notation));
        return string.Equals(lyrics, original, StringComparison.Ordinal)
            ? draft
            : draft with { Document = draft.Document with { Body = lyrics } };
    }

    /// <summary>Per-line transform: directives and comments pass through,
    /// aligned chord rows and bracket-only lines drop entirely, inline
    /// chord tokens are removed from mixed lyric lines. TAB/grid blocks
    /// drop whole — no bare fret data or grid chords survive.</summary>
    private static string StripLine(string line, ref ChordProNotationKind notation)
    {
        var content = line.TrimEnd('\r', '\n');
        var newline = line[content.Length..];
        if (notation != ChordProNotationKind.None)
        {
            if (ChordProNotation.IsEnd(content.Trim(), notation))
                notation = ChordProNotationKind.None;
            return string.Empty;
        }
        if (ChordProNotation.TryStart(content.Trim(), out var started, out _))
        {
            notation = started;
            return string.Empty;
        }
        if (content.TrimStart().StartsWith('{'))
            return line; // directives/section headings/comments — never touched
        if (AlignedSheetParser.IsChordRow(content))
            return string.Empty; // chord-only aligned row
        var stripped = ChordMarker().Replace(content, static m =>
            ChordTransposer.IsChordToken(m.Groups[1].Value.Trim()) ? string.Empty : m.Value);
        return stripped.Length != content.Length && string.IsNullOrWhiteSpace(stripped)
            ? string.Empty // line held only chords/spacing
            : stripped + newline;
    }

    /// <summary>One body line including its terminator — the bare-newline
    /// alternative keeps blank lines visible so notation state can drop
    /// them inside a block.</summary>
    [GeneratedRegex(@"[^\r\n]+(?:\r\n|\r|\n)?|\r\n|\r|\n")]
    private static partial Regex BodyLine();

    /// <summary>A bracketed marker not preceded by an escape backslash.</summary>
    [GeneratedRegex(@"(?<!\\)\[([^\[\]\r\n]+)\]")]
    private static partial Regex ChordMarker();
}
