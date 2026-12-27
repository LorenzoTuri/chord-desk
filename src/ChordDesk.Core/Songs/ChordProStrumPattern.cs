using System.Globalization;
using System.Text.RegularExpressions;

namespace ChordDesk.Core.Songs;

/// <summary>One position in a strum cell — the on-beat or its off-beat.</summary>
public enum StrumStroke
{
    /// <summary>Silent position — renders as an empty beat.</summary>
    Rest,
    /// <summary>Downstroke (<c>dn</c>/<c>d</c>).</summary>
    Down,
    /// <summary>Upstroke (<c>up</c>/<c>u</c>).</summary>
    Up,
    /// <summary>Muted stroke (<c>x</c>).</summary>
    Mute,
}

/// <summary>
/// The one-bar "Strumming pattern" grid block the song editor reads and
/// writes: <c>{start_of_grid shape="1xN" label="Strumming pattern"}</c>, a
/// single <c>|s … |</c> row of beat cells, <c>{end_of_grid}</c> — the
/// playing reference the user keeps at the top of a chart. Only a
/// top-level grid labelled exactly <c>Strumming pattern</c> owns the
/// builder slot — other labelled grids are left alone entirely. When the
/// owned block isn't exactly the supported shape (accented marks,
/// multiple bars or rows, unknown attributes, manual expansions),
/// <see cref="Read"/> reports <c>unsupported</c> and <see cref="Apply"/>
/// refuses — the builder never duplicates or rewrites a block it cannot
/// fully parse.
/// </summary>
public static partial class ChordProStrumPattern
{
    /// <summary>Smallest and largest beat count the builder emits.</summary>
    public const int MinBeats = 2;
    public const int MaxBeats = 8;

    /// <summary>The grid label the builder emits and recognizes.</summary>
    public const string PatternLabel = "Strumming pattern";

    /// <summary>
    /// Reads the owned strum block in <paramref name="body"/> as a flat
    /// on/off-beat array — exactly <c>2 × beats</c> entries, beat b at
    /// indices <c>2b</c>/<c>2b+1</c>. Returns null when no
    /// <c>Strumming pattern</c>-labelled top-level grid exists; when one
    /// exists but isn't the supported one-bar shape,
    /// <paramref name="unsupported"/> is true and null is returned —
    /// callers must leave that block alone.
    /// </summary>
    public static StrumStroke[]? Read(string body, out bool unsupported)
    {
        ArgumentNullException.ThrowIfNull(body);
        unsupported = false;
        var block = FindStrumPatternGrid(body);
        if (block is null)
            return null;
        var strokes = block.Value.Row is { } row ? ParseRow(row) : null;
        if (strokes is null || !SupportedOpening(block.Value.Args, strokes.Length / 2))
        {
            unsupported = true;
            return null;
        }
        return strokes;
    }

    /// <summary>
    /// Writes <paramref name="strokes"/> (flat on/off-beat pairs, 2–8
    /// beats) as the standard labelled strum block. An empty list removes
    /// the existing block — including the blank separator line that follows
    /// it, never song content — and a missing block leaves the body
    /// untouched. A new block is prepended (it sits below the metadata
    /// header, ahead of the chart); an existing parseable block is replaced
    /// in its exact span. Anything else throws rather than guessing:
    /// <see cref="ArgumentException"/> for invalid strokes,
    /// <see cref="InvalidDataException"/> for an unsupported labelled grid.
    /// </summary>
    public static ChordProEditorEdit Apply(
        string body, IReadOnlyList<StrumStroke> strokes, string defaultNewline = "\n")
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(strokes);
        if (string.IsNullOrEmpty(defaultNewline))
            throw new ArgumentException("A fallback newline is required.", nameof(defaultNewline));
        var newline = DetectNewline(body) ?? defaultNewline;

        var found = FindStrumPatternGrid(body);

        if (strokes.Count == 0)
        {
            if (found is null)
                return new ChordProEditorEdit(body, 0); // nothing to remove
            var gone = found.Value;
            var goneStrokes = gone.Row is { } goneRow ? ParseRow(goneRow) : null;
            if (goneStrokes is null || !SupportedOpening(gone.Args, goneStrokes.Length / 2))
                throw new InvalidDataException(
                    "The labelled grid block is not a pattern this editor can remove.");
            // the block's own line newline plus ONE blank separator line
            // go with it — preceding and following content lines stay
            var removeEnd = gone.End + NewlineAt(body, gone.End);
            if (NewlineAt(body, removeEnd) > 0)
                removeEnd += NewlineAt(body, removeEnd);
            var trimmed = body[..gone.Start] + body[removeEnd..];
            return new ChordProEditorEdit(trimmed, gone.Start);
        }

        if (strokes.Count % 2 != 0 || strokes.Count / 2 is < MinBeats or > MaxBeats)
            throw new ArgumentException(
                $"A pattern needs {MinBeats}–{MaxBeats} beats (on- and off-beat cells).", nameof(strokes));
        foreach (var stroke in strokes)
            if (stroke is not (StrumStroke.Rest or StrumStroke.Down or StrumStroke.Up or StrumStroke.Mute))
                throw new ArgumentException("Unknown strum stroke.", nameof(strokes));

        var beats = strokes.Count / 2;
        var cells = new string[beats];
        for (var b = 0; b < beats; b++)
            cells[b] = Cell(strokes[b * 2], strokes[b * 2 + 1]);

        string marker = "s";
        if (found is { } span)
        {
            var existing = span.Row is { } existingRow ? ParseRow(existingRow) : null;
            if (existing is null || !SupportedOpening(span.Args, existing.Length / 2))
                throw new InvalidDataException(
                    "The labelled grid block is not a pattern this editor can rewrite.");
            // keep a previously-authored uppercase S (visible bars)
            marker = span.Row!.StartsWith("|S", StringComparison.Ordinal) ? "S" : "s";
        }
        var block = $"{{start_of_grid shape=\"1x{beats}\" label=\"{PatternLabel}\"}}{newline}"
            + $"|{marker} {string.Join(" ", cells)} |{newline}"
            + "{end_of_grid}";

        if (found is null)
        {
            var text = body.Length == 0 ? block : block + newline + newline + body;
            return new ChordProEditorEdit(text, block.Length);
        }
        var replaced = body[..found.Value.Start] + block + body[found.Value.End..];
        return new ChordProEditorEdit(replaced, found.Value.Start + block.Length);
    }

    // ---- block discovery -------------------------------------------------

    /// <summary>The first <c>Strumming pattern</c>-labelled top-level
    /// grid: span covers the opening directive's line start through the
    /// closing directive's line END (excluding the newline);
    /// <see cref="Row"/> is the single interior content line, or null for
    /// anything not one parseable strum row.</summary>
    private readonly record struct PatternBlock(int Start, int End, string Args, string? Row);

    /// <summary>Finds the first top-level grid whose label is exactly
    /// <see cref="PatternLabel"/> — every other grid (labelled or not,
    /// strum-looking or not) is scanned past untouched.</summary>
    private static PatternBlock? FindStrumPatternGrid(string body)
    {
        var notation = ChordProNotationKind.None;
        var collecting = false;
        var start = -1;
        var args = string.Empty;
        string? row = null;
        var multiple = false;
        var end = -1;

        foreach (var (offset, length, text) in Lines(body))
        {
            var trimmed = text.Trim();
            if (notation != ChordProNotationKind.None)
            {
                if (ChordProNotation.IsEnd(trimmed, notation))
                {
                    if (collecting)
                    {
                        end = offset + length - NewlineLength(text);
                        break; // the owned block ends here
                    }
                    notation = ChordProNotationKind.None;
                    continue;
                }
                if (collecting)
                {
                    var content = text.Trim();
                    if (content.Length > 0)
                    {
                        if (row is not null)
                            multiple = true;
                        else
                            row = content;
                    }
                }
                continue;
            }
            if (!ChordProNotation.TryStart(trimmed, out var kind, out var arguments))
                continue;
            notation = kind;
            if (kind == ChordProNotationKind.Grid
                && string.Equals(LabelOf(arguments), PatternLabel, StringComparison.OrdinalIgnoreCase))
            {
                collecting = true;
                start = offset;
                args = arguments;
                row = null;
                multiple = false;
            }
        }
        if (start < 0)
            return null;
        if (end < 0)
            return new PatternBlock(start, body.Length, args, null); // unterminated — unsupported

        // exactly one non-blank interior row may carry the strum cells;
        // anything else (blank-only or multi-row) is beyond the builder
        return new PatternBlock(start, end, args, multiple ? null : row);
    }

    /// <summary>The grid's label text — the <c>label="…"</c>/<c>label='…'</c>
    /// attribute value when present, else any bare label left after shape
    /// arguments; null for an unlabelled opener.</summary>
    private static string? LabelOf(string arguments)
    {
        var rest = arguments.Trim();
        if (rest.Length == 0)
            return null;
        var attr = LabelAttr().Match(rest);
        if (attr.Success)
            return attr.Groups[1].Success ? attr.Groups[1].Value : attr.Groups[2].Value;
        rest = ShapeAttr().Replace(rest, "");
        var measure = MeasurePrefix().Match(rest);
        if (measure.Success)
            rest = measure.Groups[3].Value;
        var bare = rest.Trim();
        return bare.Length > 0 ? bare : null;
    }

    /// <summary>The owned block is only rewritten when its opener carries
    /// nothing beyond the builder's own arguments — a
    /// <c>shape="1x&lt;beats&gt;"</c> matching the row (or none) plus the
    /// label. Unknown attributes or extra text make it unsupported rather
    /// than silently normalized away.</summary>
    private static bool SupportedOpening(string args, int beats)
    {
        var rest = args.Trim();
        var labelled = false;
        var attr = LabelAttr().Match(rest);
        if (attr.Success)
        {
            var value = attr.Groups[1].Success ? attr.Groups[1].Value : attr.Groups[2].Value;
            if (!string.Equals(value, PatternLabel, StringComparison.OrdinalIgnoreCase))
                return false;
            labelled = true;
            rest = rest.Remove(attr.Index, attr.Length);
        }
        var shape = ShapeAttr().Match(rest);
        if (shape.Success)
        {
            if (!string.Equals(shape.Groups[1].Value.Replace(" ", ""), $"1x{beats}",
                    StringComparison.OrdinalIgnoreCase))
                return false;
            rest = rest.Remove(shape.Index, shape.Length);
        }
        var measure = MeasurePrefix().Match(rest);
        if (measure.Success)
        {
            // a legacy "NxM" bare shape only counts when it is the
            // builder's own 1x<beats> — and never on top of an explicit
            // shape= attribute
            if (shape.Success
                || measure.Groups[1].Value != "1"
                || measure.Groups[2].Value != beats.ToString(CultureInfo.InvariantCulture))
                return false;
            rest = measure.Groups[3].Value;
        }
        var leftover = rest.Trim();
        // bare-label form: the whole remainder is the label itself
        if (!labelled)
            return string.Equals(leftover, PatternLabel, StringComparison.OrdinalIgnoreCase);
        return leftover.Length == 0;
    }

    // ---- row cells --------------------------------------------------------

    /// <summary>One content row: an opening bar with the s/S marker
    /// immediately adjacent (<c>|s</c>/<c>|S</c> — the same adjacency the
    /// renderer requires), the whitespace-separated cells and the closing
    /// bar — nothing else.</summary>
    private static StrumStroke[]? ParseRow(string row)
    {
        var match = StrumRow().Match(row);
        if (!match.Success)
            return null;
        var cells = Cells().Split(match.Groups[2].Value.Trim());
        if (cells.Length is < MinBeats or > MaxBeats)
            return null;
        var strokes = new StrumStroke[cells.Length * 2];
        for (var i = 0; i < cells.Length; i++)
        {
            if (!TryParseCell(cells[i], out var on, out var off))
                return null;
            strokes[i * 2] = on;
            strokes[i * 2 + 1] = off;
        }
        return strokes;
    }

    /// <summary>A cell is <c>.</c>, a stroke, <c>~stroke</c> (off-beat only)
    /// or <c>stroke~stroke</c> — plain <c>d</c>/<c>u</c> aliases count;
    /// anything more (accents, extra tildes, trailing ~) is not builder
    /// syntax.</summary>
    private static bool TryParseCell(string cell, out StrumStroke on, out StrumStroke off)
    {
        on = StrumStroke.Rest;
        off = StrumStroke.Rest;
        if (cell == ".")
            return true;
        var parts = cell.Split('~');
        if (parts.Length > 2 || parts[^1].Length == 0)
            return false;
        if (parts.Length == 1)
            return TryStroke(parts[0], out on);
        if (parts[0].Length > 0 && !TryStroke(parts[0], out on))
            return false;
        if (!TryStroke(parts[1], out off))
            return false;
        return on != StrumStroke.Rest || off != StrumStroke.Rest;
    }

    /// <summary>Cell token → stroke; only the lowercase builder spellings
    /// count — uppercase could be a chord the user meant literally.</summary>
    private static bool TryStroke(string token, out StrumStroke stroke)
    {
        switch (token)
        {
            case "d" or "dn": stroke = StrumStroke.Down; return true;
            case "u" or "up": stroke = StrumStroke.Up; return true;
            case "x": stroke = StrumStroke.Mute; return true;
            default: stroke = StrumStroke.Rest; return false;
        }
    }

    private static string Cell(StrumStroke on, StrumStroke off) => (on, off) switch
    {
        (StrumStroke.Rest, StrumStroke.Rest) => ".",
        (_, StrumStroke.Rest) => Token(on),
        (StrumStroke.Rest, _) => "~" + Token(off),
        _ => Token(on) + "~" + Token(off),
    };

    private static string Token(StrumStroke stroke) => stroke switch
    {
        StrumStroke.Down => "dn",
        StrumStroke.Up => "up",
        StrumStroke.Mute => "x",
        _ => ".",
    };

    // ---- physical-line scanning ------------------------------------------

    /// <summary>Physical lines as (offset, length-including-newline, text)
    /// — CR, CRLF and LF separators all count.</summary>
    private static IEnumerable<(int Offset, int Length, string Text)> Lines(string text)
    {
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('\r' or '\n'))
                continue;
            var end = i + 1;
            if (text[i] == '\r' && end < text.Length && text[end] == '\n')
                end++;
            yield return (start, end - start, text[start..end]);
            start = end;
        }
        if (start < text.Length)
            yield return (start, text.Length - start, text[start..]);
    }

    /// <summary>Bytes of the newline starting at <paramref name="offset"/> —
    /// 0 when none starts there.</summary>
    private static int NewlineAt(string text, int offset)
    {
        if (offset >= text.Length || text[offset] is not ('\r' or '\n'))
            return 0;
        return text[offset] == '\r' && offset + 1 < text.Length && text[offset + 1] == '\n' ? 2 : 1;
    }

    private static int NewlineLength(string line)
    {
        if (line.EndsWith("\r\n", StringComparison.Ordinal))
            return 2;
        return line.EndsWith('\n') || line.EndsWith('\r') ? 1 : 0;
    }

    private static string? DetectNewline(string source)
    {
        var i = source.IndexOfAny('\r', '\n');
        if (i < 0)
            return null;
        return source[i] == '\r' && i + 1 < source.Length && source[i + 1] == '\n' ? "\r\n"
            : source[i] == '\r' ? "\r" : "\n";
    }

    [GeneratedRegex(@"^\s*\|([sS])(?:\s+(.*?))?\s*\|\s*$")]
    private static partial Regex StrumRow();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Cells();

    [GeneratedRegex(@"label\s*=\s*(?:""(.*?)""|'(.*?)')", RegexOptions.IgnoreCase)]
    private static partial Regex LabelAttr();

    [GeneratedRegex(@"shape\s*=\s*""?(\d+\s*[x×]\s*\d+|\d+)""?", RegexOptions.IgnoreCase)]
    private static partial Regex ShapeAttr();

    [GeneratedRegex(@"^\s*(\d+)\s*[x×]\s*(\d+)(.*)$")]
    private static partial Regex MeasurePrefix();
}
