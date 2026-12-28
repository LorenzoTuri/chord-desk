using System.Globalization;
using System.Net;
using System.Text;
using ChordDesk.App.Features.Settings;
using ChordDesk.App.Features.Sheets;
using ChordDesk.Core.Songs;

namespace ChordDesk.App.Features.Printing;

/// <summary>
/// Builds a fully self-contained HTML document of a print request — local
/// markup mirroring <c>SheetView</c> plus an embedded print stylesheet, no
/// external assets or scripts. Used by the Android dedicated WebView; the
/// Windows path prints the live /print page instead.
/// </summary>
public static class PrintHtmlBuilder
{
    public static string Build(PrintRequest request, bool useReaderSettings, bool darkPreview = false,
        bool simplify = false)
    {
        var document = request.Song.Document;
        var chart = SheetParser.ForDocument(document, request.Song.Images);
        var transpose = useReaderSettings ? request.Transpose : 0;
        var capo = useReaderSettings
            ? request.CapoOverride ?? document.Metadata.Capo
            : document.Metadata.Capo;

        var sb = new StringBuilder(4096);
        sb.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>")
          .Append(PrintCss)
          .Append(NotationCss)
          .Append(darkPreview ? DarkPreviewCss : "")
          .Append("</style></head><body>");

        RenderSheet(
            sb, chart, document.Metadata.Title, document.Metadata.Artist,
            MetaLine(document.Metadata, capo, transpose, includePlayingDetails: false),
            transpose, request.PreferFlats, ChordNaming.Original,
            interactive: false, extraClass: " print",
            subtitle: document.Metadata.Subtitle, simplify: simplify,
            tone: document.Metadata.Key, capo: capo ?? 0);

        sb.Append("</body></html>");
        return sb.ToString();
    }

    /// <summary>
    /// One sheet body shared by the print document and the native reader:
    /// the same DOM <c>SheetView</c> renders — stable <c>data-bid</c> anchors
    /// on the header, section headings (<c>{section.Id}-h</c>) and lines so
    /// reader.js can measure and re-anchor. With <paramref name="interactive"/>
    /// valid chords become <c>.chord-trigger</c> buttons carrying the
    /// displayed token for the delegated click path. All user text and
    /// attributes are HTML-encoded.
    /// </summary>
    internal static void RenderSheet(
        StringBuilder sb,
        SheetChart chart,
        string? title,
        string? artist,
        string? metaLine,
        int transpose,
        bool preferFlats,
        ChordNaming naming,
        bool interactive,
        string? extraClass = null,
        string? subtitle = null,
        bool simplify = false,
        string? tone = null,
        int? capo = null)
    {
        sb.Append("<div class=\"sheet").Append(extraClass).Append("\">");

        // bold Tone/Capo badges — the chart's own written values, styled
        // apart from the quieter tempo/tuning meta line
        var hasPlayingDetails = !string.IsNullOrWhiteSpace(tone) || capo is not null;
        if (title is not null || artist is not null || subtitle is not null
            || metaLine is not null || hasPlayingDetails)
        {
            sb.Append("<header class=\"sheet-header\" data-bid=\"hdr\">");
            if (title is not null)
                sb.Append("<h1 class=\"sheet-title\">").Append(Enc(title)).Append("</h1>");
            if (artist is not null)
                sb.Append("<p class=\"sheet-artist\">").Append(Enc(artist)).Append("</p>");
            if (subtitle is not null)
                sb.Append("<p class=\"sheet-subtitle\">").Append(Enc(subtitle)).Append("</p>");
            if (hasPlayingDetails)
            {
                sb.Append("<div class=\"sheet-playing-details\">");
                if (!string.IsNullOrWhiteSpace(tone))
                    sb.Append("<strong class=\"sheet-playing-detail\">Tone ")
                      .Append(Enc(tone.Trim())).Append("</strong>");
                if (capo is { } capoValue)
                    sb.Append("<strong class=\"sheet-playing-detail\">Capo ")
                      .Append(capoValue.ToString(CultureInfo.InvariantCulture)).Append("</strong>");
                sb.Append("</div>");
            }
            if (metaLine is not null)
                sb.Append("<p class=\"sheet-meta\">").Append(Enc(metaLine)).Append("</p>");
            sb.Append("</header>");
        }

        foreach (var section in chart.Sections)
        {
            sb.Append("<section class=\"sheet-section\" data-bid=\"").Append(Enc(section.Id)).Append("\">");
            if (!string.IsNullOrWhiteSpace(section.Title))
                sb.Append("<h3 class=\"section-title\" data-bid=\"").Append(Enc(section.Id + "-h"))
                  .Append("\">").Append(Enc(section.Title)).Append("</h3>");
            foreach (var line in section.Lines)
            {
                // Notation blocks carry the raw source — never re-tokenized.
                if (line.Notation == ChordProNotationKind.Tab && line.Literal is { } tab)
                {
                    sb.Append("<div class=\"sheet-line sheet-tab sheet-notation\" data-bid=\"")
                      .Append(Enc(line.Id)).Append("\"><span>")
                      .Append(Enc(tab)).Append("</span></div>");
                    continue;
                }
                if (line.Notation == ChordProNotationKind.Grid && line.Literal is { } grid)
                {
                    RenderGridLine(sb, grid, line.Id, line.GridBeats,
                        transpose, preferFlats, naming, interactive, simplify);
                    continue;
                }
                if (line.Image is { } image)
                {
                    // Validated data-URI PNG only; width/height give the
                    // paginator real geometry before the image decodes.
                    sb.Append("<div class=\"sheet-line sheet-image\" data-bid=\"")
                      .Append(Enc(line.Id))
                      .Append("\"><img src=\"").Append(Enc(image.DataUri))
                      .Append("\" width=\"").Append(image.Width)
                      .Append("\" height=\"").Append(image.Height)
                      .Append("\" alt=\"Embedded image (").Append(image.Width)
                      .Append(" × ").Append(image.Height).Append(" px)\">");
                    if (line.ImageCaption is { } caption)
                        sb.Append("<figcaption class=\"sheet-image-caption\">")
                          .Append(Enc(caption)).Append("</figcaption>");
                    sb.Append("</div>");
                    continue;
                }
                if (line.Units.Count == 0)
                {
                    sb.Append("<div class=\"sheet-line spacer\" data-bid=\"")
                      .Append(Enc(line.Id)).Append("\"></div>");
                    continue;
                }
                sb.Append("<div class=\"sheet-line")
                    .Append(line.ChordOnly ? " chord-only" : null)
                    .Append(line.Comment ? " comment" : null);
                if (line.CommentStyle is { } commentStyle)
                    sb.Append(" comment-").Append(Enc(commentStyle));
                sb.Append("\" data-bid=\"").Append(Enc(line.Id)).Append("\">");
                foreach (var unit in line.Units)
                {
                    var chord = DisplayChord(unit.Chord, transpose, preferFlats, naming, simplify);
                    var clickable = interactive && unit.Chord is not null
                        && ChordTransposer.IsChordToken(unit.Chord);
                    sb.Append("<span class=\"cu\">");
                    if (clickable)
                    {
                        // a real button keeps Enter/Space and focus for free;
                        // reader.js picks up clicks via delegation on clones
                        sb.Append("<button type=\"button\" class=\"ch chord-trigger\" data-chord-token=\"")
                          .Append(Enc(chord!))
                          .Append("\" aria-label=\"Chord diagram for ").Append(Enc(chord!))
                          .Append("\">").Append(Enc(chord!)).Append("</button>");
                    }
                    else
                    {
                        sb.Append("<span class=\"ch\">").Append(chord is null ? " " : Enc(chord)).Append("</span>");
                    }
                    if (!line.ChordOnly)
                    {
                        sb.Append("<span class=\"ly\">")
                          .Append(unit.Lyric.Length == 0 ? " " : Enc(unit.Lyric))
                          .Append("</span>");
                    }
                    sb.Append("</span>");
                }
                sb.Append("</div>");
            }
            sb.Append("</section>");
        }

        sb.Append("</div>");
    }

    /// <summary>Human-readable playing metadata line (key · capo · tempo · duration · tuning).
    /// <paramref name="includePlayingDetails"/> drops the key/capo pair — HTML
    /// headers show them as <c>sheet-playing-details</c> badges instead, so
    /// only the plain-text callers keep them in the line.</summary>
    public static string? MetaLine(SongMetadata meta, int? capo, int transpose,
        bool includePlayingDetails = true)
    {
        var parts = new List<string>();
        if (includePlayingDetails && !string.IsNullOrWhiteSpace(meta.Key))
            parts.Add($"key {meta.Key}");
        if (includePlayingDetails && capo is not null)
            parts.Add($"capo {capo}");
        if (!string.IsNullOrWhiteSpace(meta.Tempo))
            parts.Add($"tempo {meta.Tempo}");
        if (!string.IsNullOrWhiteSpace(meta.TimeSignature))
            parts.Add($"time {meta.TimeSignature}");
        if (meta.DurationSeconds is { } duration)
            parts.Add(SongDuration.Format(duration));
        if (!string.IsNullOrWhiteSpace(meta.Tuning))
            parts.Add($"tuning {meta.Tuning}");
        if (transpose != 0)
            parts.Add($"display {(transpose > 0 ? "+" : "")}{transpose}");
        return parts.Count == 0 ? null : string.Join("  ·  ", parts);
    }

    private static string? DisplayChord(string? chord, int transpose, bool preferFlats, ChordNaming naming,
        bool simplify)
    {
        if (simplify && chord is not null)
            chord = ChordTransposer.Simplify(chord); // bare chord first, then transpose+naming
        if (chord is null || (transpose == 0 && naming == ChordNaming.Original))
            return chord;
        return ChordTransposer.FormatDisplay(chord, transpose, preferFlats, naming);
    }

    private static string Enc(string text) => WebUtility.HtmlEncode(text);

    private enum GridSegKind { Space, Bar, Word, Tilde }

    /// <summary>
    /// One chord-grid source row: space-separated tokens with bar segments
    /// detached from attached chords (<c>C:|</c> → <c>C</c> + <c>:|</c>).
    /// Recognized chords between the first and last bar get
    /// <see cref="DisplayChord"/> and — interactive only — the same
    /// chord-trigger buttons as inline chords. Bare unbarred rows, leading
    /// or trailing comment text, fillers (<c>.</c> <c>/</c> <c>%</c>
    /// <c>%%</c> <c>~</c>) and unknown symbols stay literal — nothing is
    /// evaluated or dropped.
    /// A bare <c>s</c>/<c>S</c> token immediately after the first bar marks
    /// a strum row (<c>sheet-strum</c>): the marker itself is omitted,
    /// strum pseudo-chords render as labelled arrow glyphs (never
    /// transposed or clickable — real chords in the same row still are),
    /// <c>~</c> becomes a subdivision spacer instead of a literal tilde,
    /// and lowercase <c>s</c> drops the bar glyphs while the measure
    /// structure is kept.
    /// </summary>
    private static void RenderGridLine(
        StringBuilder sb, string literal, string id, int gridBeats,
        int transpose, bool preferFlats, ChordNaming naming, bool interactive, bool simplify)
    {
        var segs = TokenizeGrid(literal);
        var firstBar = -1;
        var lastBar = -1;
        for (var i = 0; i < segs.Count; i++)
        {
            if (segs[i].Kind == GridSegKind.Bar)
            {
                if (firstBar < 0) firstBar = i;
                lastBar = i;
            }
        }
        // `s` immediately after the opening bar — a Word segment, never
        // inside whitespace and never a partial word — declares a strum row
        var strumMarker = -1;
        if (firstBar >= 0 && firstBar + 1 < lastBar
            && segs[firstBar + 1] is { Kind: GridSegKind.Word, Text: "s" or "S" })
        {
            strumMarker = firstBar + 1;
        }
        var showBars = strumMarker < 0 || segs[strumMarker].Text == "S";

        // a bar-free lowercase row in the strict one-stroke-per-cell
        // grammar gets numbered beats + under-brackets; anything richer —
        // uppercase S bars, chords, repeats, margin text — falls through
        // to the generic row unchanged
        if (strumMarker >= 0 && !showBars && TryParseCountedStrum(literal) is { } counted)
        {
            RenderCountedStrum(sb, id, counted);
            return;
        }

        sb.Append("<div class=\"sheet-line sheet-grid sheet-notation");
        if (strumMarker >= 0)
            sb.Append(" sheet-strum");
        sb.Append("\" data-bid=\"").Append(Enc(id)).Append("\"><span class=\"sheet-grid-line\">");
        var measureOpen = false;
        for (var i = 0; i < segs.Count; i++)
        {
            if (i == strumMarker)
                continue; // the marker declares the row — it is not content
            var seg = segs[i];
            if (seg.Kind == GridSegKind.Space)
            {
                sb.Append(seg.Text); // whitespace runs are encode-safe
                continue;
            }
            if (seg.Kind == GridSegKind.Bar)
            {
                if (measureOpen)
                {
                    sb.Append("</span>");
                    measureOpen = false;
                }
                if (showBars)
                    sb.Append("<span class=\"sheet-grid-bar\">").Append(Enc(seg.Text)).Append("</span>");
                // the closing bar ends the last measure — never open an
                // empty trailing one (trailing text stays a plain token)
                if (i < lastBar)
                {
                    sb.Append("<span class=\"sheet-grid-measure\"");
                    if (gridBeats > 0)
                        sb.Append(" style=\"min-width:")
                          .Append((gridBeats * 1.9).ToString("0.##", CultureInfo.InvariantCulture))
                          .Append("em\"");
                    sb.Append('>');
                    measureOpen = true;
                }
                continue;
            }
            if (seg.Kind == GridSegKind.Tilde)
            {
                // subdivision inside a strum row's bars: a small
                // silent-beat spacer — margin tildes stay literal
                sb.Append(strumMarker >= 0 && i > firstBar && i < lastBar
                    ? "<span class=\"sheet-strum-tie\"></span>"
                    : "<span class=\"sheet-grid-fill\">~</span>");
                continue;
            }
            var barred = firstBar >= 0 && i >= firstBar && i <= lastBar;
            if (barred && strumMarker >= 0 && TryGetStrumMark(seg.Text) is { } mark)
            {
                // a strum pseudo-chord: glyph with the spelled-out
                // description for assistive tech and hover — never a
                // chord trigger, never transposed or simplified
                AppendStrumMark(sb, mark);
            }
            else if (barred && ChordTransposer.IsChordToken(seg.Text))
            {
                var chord = DisplayChord(seg.Text, transpose, preferFlats, naming, simplify)!;
                if (interactive)
                {
                    sb.Append("<button type=\"button\" class=\"ch chord-trigger\" data-chord-token=\"")
                      .Append(Enc(chord)).Append("\" aria-label=\"Chord diagram for ")
                      .Append(Enc(chord)).Append("\">").Append(Enc(chord)).Append("</button>");
                }
                else
                {
                    sb.Append("<span class=\"ch\">").Append(Enc(chord)).Append("</span>");
                }
            }
            else
            {
                // only the recognized beat fillers get their own class —
                // lead-in text and unknown symbols stay plain tokens
                var cls = barred && (seg.Text is "." or "/" or "%" or "%%")
                    ? "sheet-grid-fill" : "sheet-grid-token";
                sb.Append("<span class=\"").Append(cls).Append("\">")
                  .Append(Enc(seg.Text)).Append("</span>");
            }
        }
        if (measureOpen)
            sb.Append("</span>");
        sb.Append("</span></div>");
    }

    /// <summary>One counted-strum beat: <c>null</c> slots are silent —
    /// <see cref="CountedStrumCell.IsRest"/> marks a <c>.</c> rest cell.</summary>
    private sealed record CountedStrumCell(
        bool IsRest,
        (string Glyph, string Description)? On,
        (string Glyph, string Description)? Off);

    /// <summary>
    /// The strict counted-strum grammar — used only for a lowercase
    /// <c>s</c> row: trimmed source must start <c>|s </c> and end on a
    /// plain bar, each <c>|</c>-separated measure holds whitespace-split
    /// beat cells of <c>.</c>, a stroke, <c>~stroke</c> or
    /// <c>stroke~stroke</c>. Empty measures or unknown cells return
    /// <c>null</c> and the row keeps the generic rendering.
    /// </summary>
    private static List<List<CountedStrumCell>>? TryParseCountedStrum(string literal)
    {
        var text = literal.Trim();
        if (!text.StartsWith("|s", StringComparison.Ordinal) || text.Length < 4
            || !char.IsWhiteSpace(text[2]) || text[^1] != '|')
            return null;
        var measures = new List<List<CountedStrumCell>>();
        foreach (var part in text[2..^1].Split('|'))
        {
            var cells = part.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (cells.Length == 0)
                return null; // an empty measure is outside the grammar
            var measure = new List<CountedStrumCell>(cells.Length);
            foreach (var cell in cells)
            {
                if (!TryParseStrumCell(cell, out var parsed) || parsed is null)
                    return null;
                measure.Add(parsed);
            }
            measures.Add(measure);
        }
        return measures.Count == 0 ? null : measures;
    }

    /// <summary>One beat cell: <c>.</c> rest, <c>stroke</c>,
    /// <c>~stroke</c> (silent downbeat) or <c>stroke~stroke</c>.</summary>
    private static bool TryParseStrumCell(string cell, out CountedStrumCell? result)
    {
        result = null;
        if (cell == ".")
        {
            result = new CountedStrumCell(true, null, null);
            return true;
        }
        var tilde = cell.IndexOf('~');
        if (tilde < 0)
        {
            if (TryGetStrumMark(cell) is { } single)
                result = new CountedStrumCell(false, single, null);
            return result is not null;
        }
        var on = cell[..tilde];
        var off = cell[(tilde + 1)..];
        if (off.Length == 0 || off.Contains('~')
            || TryGetStrumMark(off) is not { } offMark)
            return false;
        if (on.Length == 0)
        {
            result = new CountedStrumCell(false, null, offMark);
            return true;
        }
        if (TryGetStrumMark(on) is { } onMark)
        {
            result = new CountedStrumCell(false, onMark, offMark);
            return true;
        }
        return false;
    }

    /// <summary>Renders a counted strum row: each beat is a two-slot
    /// grid (down stroke + offbeat) with its <c>n</c>/<c>&amp;</c>
    /// labels and an under-bracket; counts restart at every
    /// <c>sheet-strum-measure</c> separator.</summary>
    private static void RenderCountedStrum(
        StringBuilder sb, string id, IReadOnlyList<List<CountedStrumCell>> measures)
    {
        sb.Append("<div class=\"sheet-line sheet-grid sheet-notation sheet-strum\" data-bid=\"")
          .Append(Enc(id)).Append("\"><span class=\"sheet-grid-line\">");
        foreach (var measure in measures)
        {
            sb.Append("<span class=\"sheet-grid-measure sheet-strum-measure\">");
            var beat = 0;
            foreach (var cell in measure)
            {
                beat++;
                sb.Append("<span class=\"sheet-strum-beat\">");
                if (cell.IsRest)
                {
                    // a dim dot on the downbeat reads as a silent rest
                    // without faking a stroke mark
                    sb.Append("<span class=\"sheet-strum-slot\"><span class=\"sheet-strum-dot\" aria-hidden=\"true\">\u00b7</span></span>");
                    sb.Append("<span class=\"sheet-strum-slot\"><span class=\"sheet-strum-tie\" aria-hidden=\"true\"></span></span>");
                }
                else
                {
                    AppendStrumSlot(sb, cell.On);
                    AppendStrumSlot(sb, cell.Off);
                }
                sb.Append("<span class=\"sheet-strum-count\">").Append(beat)
                  .Append("</span><span class=\"sheet-strum-count\">&amp;</span></span>");
            }
            sb.Append("</span>");
        }
        sb.Append("</span></div>");
    }

    /// <summary>One stroke slot inside a counted beat — an empty slot
    /// keeps its width as an inert spacer so glyphs still align under
    /// the <c>&amp;</c> count.</summary>
    private static void AppendStrumSlot(
        StringBuilder sb, (string Glyph, string Description)? mark)
    {
        sb.Append("<span class=\"sheet-strum-slot\">");
        if (mark is { } m)
            AppendStrumMark(sb, m);
        else
            sb.Append("<span class=\"sheet-strum-tie\" aria-hidden=\"true\"></span>");
        sb.Append("</span>");
    }

    /// <summary>The shared strum glyph span — labelled for assistive
    /// tech and hover, never a chord trigger.</summary>
    private static void AppendStrumMark(StringBuilder sb, (string Glyph, string Description) mark)
    {
        sb.Append("<span class=\"sheet-strum-mark\" role=\"img\" aria-label=\"")
          .Append(Enc(mark.Description)).Append("\" title=\"")
          .Append(Enc(mark.Description)).Append("\">")
          .Append(Enc(mark.Glyph)).Append("</span>");
    }

    /// <summary>A barred strum token → its glyph and spelled-out meaning —
    /// the lowercase pseudo-chords of the strum standard only (<c>D</c>
    /// still renders as a real chord, <c>U</c> and other unknown tokens
    /// stay literal). Combined accents compose so every mark stays
    /// legible.</summary>
    private static (string Glyph, string Description)? TryGetStrumMark(string token) =>
        token switch
        {
            "d" or "dn" => ("\u2193", "Strum down"),
            "u" or "up" => ("\u2191", "Strum up"),
            "d+" or "dn+" => ("\u2193+", "Accented strum down"),
            "u+" or "up+" => ("\u2191+", "Accented strum up"),
            "da" => ("\u2193~", "Arpeggio strum down"),
            "ua" => ("\u2191~", "Arpeggio strum up"),
            "da+" => ("\u2193~+", "Accented arpeggio strum down"),
            "ua+" => ("\u2191~+", "Accented arpeggio strum up"),
            "dx" => ("\u2193\u00d7", "Muted strum down"),
            "ux" => ("\u2191\u00d7", "Muted strum up"),
            "dx+" => ("\u2193\u00d7+", "Accented muted strum down"),
            "ux+" => ("\u2191\u00d7+", "Accented muted strum up"),
            "ds" => ("\u2193\u2022", "Staccato strum down"),
            "us" => ("\u2191\u2022", "Staccato strum up"),
            "ds+" => ("\u2193\u2022+", "Accented staccato strum down"),
            "us+" => ("\u2191\u2022+", "Accented staccato strum up"),
            "x" => ("\u00d7", "Muted strum"),
            _ => null,
        };

    /// <summary>Splits a grid row into whitespace runs, bar segments
    /// (<c>|</c> <c>|:</c> <c>:|</c> <c>:|:</c> <c>||</c> <c>|.</c> <c>|1</c>
    /// <c>:|2&gt;</c> …) and word segments — bars detach from attached
    /// chords at <c>|</c>/<c>:</c> boundaries.</summary>
    private static List<(string Text, GridSegKind Kind)> TokenizeGrid(string literal)
    {
        var segs = new List<(string, GridSegKind)>();
        var i = 0;
        while (i < literal.Length)
        {
            if (char.IsWhiteSpace(literal[i]))
            {
                var j = i;
                while (j < literal.Length && char.IsWhiteSpace(literal[j])) j++;
                segs.Add((literal[i..j], GridSegKind.Space));
                i = j;
                continue;
            }
            var end = i;
            while (end < literal.Length && !char.IsWhiteSpace(literal[end])) end++;
            var token = literal[i..end];
            i = end;

            var start = 0;
            var p = 0;
            while (p < token.Length)
            {
                // a delimiter starts at '|', or at ':' only directly
                // before '|' — margin text like "then:" stays a word
                var isBar = token[p] == '|'
                    || (token[p] == ':' && p + 1 < token.Length && token[p + 1] == '|');
                if (!isBar)
                {
                    p++;
                    continue;
                }
                if (p > start)
                    EmitWords(token[start..p], segs);
                var q = p;
                if (token[q] == ':') q++; // optional leading colon
                q++;                      // the pipe
                if (q < token.Length && token[q] is '|' or ':' or '.')
                {
                    q++; // one extra bar char: ||  |:  :|:  |.  :|.
                }
                else
                {
                    // volta digits with an optional '>' — |1  |12>  :|2>
                    while (q < token.Length && char.IsAsciiDigit(token[q])) q++;
                    if (q < token.Length && token[q] == '>') q++;
                }
                segs.Add((token[p..q], GridSegKind.Bar));
                p = q;
                start = q;
            }
            if (start < token.Length)
                EmitWords(token[start..], segs);
        }
        return segs;
    }

    /// <summary>"~" splits a word into chord atoms (the repeat marker) so
    /// each valid atom transposes on its own.</summary>
    private static void EmitWords(string word, List<(string Text, GridSegKind Kind)> segs)
    {
        var start = 0;
        for (var i = 0; i < word.Length; i++)
        {
            if (word[i] != '~')
                continue;
            if (i > start)
                segs.Add((word[start..i], GridSegKind.Word));
            segs.Add(("~", GridSegKind.Tilde));
            start = i + 1;
        }
        if (start < word.Length)
            segs.Add((word[start..], GridSegKind.Word));
    }

    // Notation (TAB + chord grids), styled comments, subtitle and image
    // captions — appended to both the print sheet and the reader page.
    internal static readonly string NotationCss = $$"""
        .sheet-subtitle { margin: 0.1rem 0 0; font-size: 0.95rem; font-style: italic; }
        .sheet-notation {
            display: block; min-width: 0; max-width: 100%; overflow-x: auto;
            white-space: pre; touch-action: pan-x pan-y;
            font-family: 'Cascadia Mono', Consolas, 'Courier New', monospace;
            font-size: 0.92em; line-height: 1.4;
        }
        .sheet-notation span { white-space: pre; }
        .sheet-grid-token, .sheet-grid-fill { white-space: pre; }
        .sheet-grid-fill { opacity: 0.7; }
        .sheet-grid-bar { padding-inline: 0.08em; }
        .sheet-grid-measure { display: inline-block; min-width: 2.2em; padding-inline: 0.12em; }
        .sheet-grid .ch { font-weight: 600; font-family: Consolas, monospace; }
        /* strum rows — arrow glyphs inherit the theme ink; the tie is a
           silent subdivision spacer, never a literal tilde */
        .sheet-strum-mark {
            display: inline-block; min-width: 1.15em; text-align: center;
            font-weight: 600; font-size: 1.05em;
        }
        .sheet-strum-tie { display: inline-block; width: 0.55em; }
        .sheet-strum .sheet-grid-fill { opacity: 0.55; }
        /* counted strum rows: two stroke slots over their n/& labels,
           the under-bracket groups each beat, measures keep a thin
           separator like drawn bars */
        .sheet-strum-measure { display: inline-flex; gap: 0.35em; vertical-align: top; }
        .sheet-strum-measure + .sheet-strum-measure {
            margin-inline-start: 0.45em; padding-inline-start: 0.45em;
            border-inline-start: 1px solid;
        }
        .sheet-strum-beat {
            display: inline-grid; grid-template-columns: repeat(2, minmax(1.2em, auto));
            text-align: center;
        }
        .sheet-strum-beat::after {
            content: ''; grid-column: 1 / -1; border: solid currentColor;
            border-width: 0 1px 1px; height: 0.25em; margin-inline: 0.1em; opacity: 0.55;
        }
        .sheet-strum-slot { display: inline-block; min-width: 1.2em; text-align: center; }
        .sheet-strum-count { font-size: 0.72em; opacity: 0.75; line-height: 1.1; }
        .sheet-strum-dot { opacity: 0.5; }
        /* bold Tone/Capo badges under the subtitle — accent ink on every
           surface, falling back to the action blue outside the reader */
        .sheet-playing-details {
            display: flex; flex-wrap: wrap; gap: 0.3em 0.85em;
            margin: 0.2em 0; font-size: 0.9em;
            color: var(--reader-accent, {{AppPalette.ActionTextLight}});
        }
        .sheet-playing-detail { font-weight: 700; }
        .sheet-image-caption { font-size: 0.85em; margin-top: 0.15em; }
        .sheet-line.comment-box .ly { border: 1px solid; border-radius: 3px; padding: 0.1em 0.45em; }
        .sheet-line.comment-highlight .ly { background: {{AppPalette.CommentHighlight}}; padding: 0.1em 0.3em; }
        .sheet-line.comment-plain, .sheet-line.comment-plain .ly { font-style: normal; }
        @media print {
            .sheet-grid, .sheet-grid .sheet-grid-line { white-space: normal; overflow: visible; }
            .sheet-strum-measure { break-inside: avoid; }
            .sheet-tab { font-size: 0.8em; overflow: visible; }
        }
        """;

    // Mirrors the print rules in the test-only
    // tests/ChordDesk.BrowserTests/Fixtures/Web/reader.css — keep in sync.
    private static readonly string PrintCss = $$"""
        @page { margin: 16mm; }
        html, body { margin: 0; padding: 0; background: {{AppPalette.PrintPaper}}; color: {{AppPalette.PrintInk}};
                     color-scheme: only light;
                     font-family: 'Segoe UI', 'Open Sans', sans-serif; }
        .sheet-header { margin-bottom: 0.4rem; }
        .sheet-title { font-family: Georgia, 'Times New Roman', serif; font-size: 1.6rem;
                       margin: 0 0 0.15rem; break-after: avoid; }
        .sheet-artist { margin: 0; font-size: 1rem; color: {{AppPalette.PrintMuted}}; }
        .sheet-meta { margin: 0.15rem 0 0.7rem; font-size: 0.85rem; color: {{AppPalette.PrintFaint}}; }
        .sheet-section { margin-bottom: 0.55rem; }
        .section-title { font-family: Georgia, serif; font-size: 0.95rem; margin: 0.35rem 0 0.1rem;
                         color: {{AppPalette.PrintFaint}}; border-bottom: 1px solid {{AppPalette.ReaderBorderLight}};
                         padding-bottom: 0.15em; break-after: avoid; }
        .sheet-line { display: flex; flex-wrap: wrap; align-items: baseline;
                      break-inside: avoid; }
        .sheet-line.spacer { height: 0.7em; }
        .sheet-line.comment .ly { font-style: italic; }
        .sheet-line.chord-only { column-gap: 0.36em; }
        .sheet-line.sheet-image { break-inside: avoid; }
        .sheet-line.sheet-image img { max-width: 100%; height: auto; }
        .cu { display: inline-flex; flex-direction: column; justify-content: flex-end;
              break-inside: avoid; }
        .ch { font-weight: 600; font-family: Consolas, monospace; white-space: pre; }
        .ly { white-space: pre; }
        """;

    // On-screen dark preview only — screen media plus the base
    // `color-scheme: only light` keeps printed/PDF output on the light rules.
    private static readonly string DarkPreviewCss = $$"""
        @media screen {
            html, body { color-scheme: dark; background: {{AppPalette.PaperDark}}; color: {{AppPalette.InkDark}}; }
            .sheet-artist, .sheet-meta { color: {{AppPalette.MutedDark}}; }
            .section-title { color: {{AppPalette.MutedDark}}; border-bottom-color: {{AppPalette.ReaderBorderDark}}; }
            .sheet-playing-details { color: {{AppPalette.AccentDark}}; }
            .ch { color: {{AppPalette.AccentDark}}; }
        }
        """;
}
