using System.Globalization;
using System.Text.RegularExpressions;
using ChordDesk.Core.Songs;

namespace ChordDesk.App.Features.Sheets;

/// <summary>
/// Display parser: turns a <see cref="SongDocument"/> into a renderable
/// SheetChart. Section/comment directives ({section:}, {start_of_chorus},
/// {comment}, [Heading]) shape sections; everything else becomes lyric lines
/// of chord/lyric units. Each block gets a stable id used as a pagination
/// anchor by the measured JS layout.
/// </summary>
public static partial class SheetParser
{
    // Styled comment kinds — the only styles the renderer knows; "plain"
    // keeps default comments upright (comments were uniformly italic).
    internal const string CommentStylePlain = "plain";
    internal const string CommentStyleItalic = "italic";
    internal const string CommentStyleBox = "box";
    internal const string CommentStyleHighlight = "highlight";

    /// <param name="images">
    /// PNG bytes by safe leaf name (a snapshot's <see cref="SongSnapshot.Images"/>
    /// or an editor's pending map) used to resolve relative
    /// <c>{image: src="name.png"}</c> references. Legacy embedded data URIs
    /// still resolve without it — read-only compatibility.
    /// </param>
    public static SheetChart ForDocument(
        SongDocument document,
        IReadOnlyDictionary<string, byte[]>? images = null)
    {
        var sections = new List<SheetSection>();
        var lines = new List<SheetLine>();
        var sectionTitle = string.Empty;
        var sectionIndex = 0;
        var lineIndex = 0;
        var notation = ChordProNotationKind.None;
        var gridBeats = 0;

        string NextLineId() => $"l{lineIndex++}";

        void Flush()
        {
            if (lines.Count == 0 && sectionTitle.Length == 0)
                return;
            sections.Add(new SheetSection(sectionTitle, lines.ToList(), $"s{sectionIndex++}"));
            lines.Clear();
            sectionTitle = string.Empty;
        }

        foreach (var raw in (document.Body ?? string.Empty).ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw;
            var trimmed = line.Trim();

            // Inside a TAB/grid environment every line is literal source —
            // braces, chord tokens and blank rows are kept verbatim and only
            // the matching terminator closes the block.
            if (notation != ChordProNotationKind.None)
            {
                if (ChordProNotation.IsEnd(trimmed, notation))
                {
                    notation = ChordProNotationKind.None;
                    gridBeats = 0;
                    Flush();
                    continue;
                }
                lines.Add(new SheetLine(
                    Array.Empty<SheetUnit>(), NextLineId(),
                    Notation: notation, Literal: raw, GridBeats: gridBeats));
                continue;
            }
            if (ChordProNotation.TryStart(trimmed, out var started, out var notationArgs))
            {
                Flush();
                var (label, beats) = ParseNotationArguments(started, notationArgs);
                sectionTitle = label
                    ?? (started == ChordProNotationKind.Tab ? "Tab" : "Chord grid");
                notation = started;
                gridBeats = beats;
                continue;
            }

            // A generated {image:} directive glued onto the end of a content
            // line by the old paste bug splits back into two logical lines —
            // the prefix parses normally, the directive resolves below.
            if (ChordProImageReference.TrySplitJoinedDirective(trimmed, out var prefix, out var joined)
                && joined is not null)
            {
                lines.Add(ParseLine(prefix, NextLineId()));
                trimmed = joined;
            }

            var directive = Directive().Match(trimmed);
            if (directive.Success)
            {
                var name = directive.Groups[1].Value.ToLowerInvariant();
                var value = directive.Groups[2].Value.Trim();
                switch (name)
                {
                    case "section":
                        Flush();
                        sectionTitle = value;
                        continue;
                    case "start_of_chorus":
                    case "soc":
                    case "chorus":
                        Flush();
                        sectionTitle = "Chorus";
                        continue;
                    case "start_of_verse":
                    case "sov":
                    case "verse":
                        Flush();
                        sectionTitle = "Verse";
                        continue;
                    case "start_of_bridge":
                    case "sob":
                    case "bridge":
                        Flush();
                        sectionTitle = "Bridge";
                        continue;
                    case "comment":
                    case "c":
                    case "cb": // stays plain — historical mapping, intentionally unchanged
                        lines.Add(new SheetLine(new[] { new SheetUnit(null, value) }, NextLineId(),
                            Comment: true, CommentStyle: CommentStylePlain));
                        continue;
                    case "comment_italic":
                    case "ci":
                        lines.Add(new SheetLine(new[] { new SheetUnit(null, value) }, NextLineId(),
                            Comment: true, CommentStyle: CommentStyleItalic));
                        continue;
                    case "comment_box":
                        lines.Add(new SheetLine(new[] { new SheetUnit(null, value) }, NextLineId(),
                            Comment: true, CommentStyle: CommentStyleBox));
                        continue;
                    case "highlight":
                        lines.Add(new SheetLine(new[] { new SheetUnit(null, value) }, NextLineId(),
                            Comment: true, CommentStyle: CommentStyleHighlight));
                        continue;
                    case "end_of_chorus":
                    case "eoc":
                    case "end_of_verse":
                    case "eov":
                    case "end_of_bridge":
                    case "eob":
                    case "end_of_tab":
                    case "eot":
                    case "end_of_grid":
                    case "eog":
                        continue;
                    case "image":
                        if (TryResolveImage(value, images, out var image, out var caption) && image is not null)
                            lines.Add(new SheetLine(Array.Empty<SheetUnit>(), NextLineId(),
                                Image: image, ImageCaption: caption));
                        else
                            lines.Add(new SheetLine(
                                new[] { new SheetUnit(null, "[Image unavailable: a PNG image file is required.]") },
                                NextLineId(), Comment: true));
                        continue;
                    default:
                        lines.Add(new SheetLine(new[] { new SheetUnit(null, trimmed) }, NextLineId(), Comment: true));
                        continue;
                }
            }

            var heading = SectionHeading().Match(trimmed);
            if (heading.Success)
            {
                Flush();
                sectionTitle = heading.Groups[1].Value.Trim();
                continue;
            }

            if (trimmed.Length == 0)
            {
                lines.Add(new SheetLine(Array.Empty<SheetUnit>(), NextLineId()));
                continue;
            }

            lines.Add(ParseLine(line, NextLineId()));
        }

        Flush();
        return new SheetChart(document.Metadata.Title, document.Metadata.Artist, sections);
    }

    /// <summary>
    /// Relative file references resolve only against supplied bytes; anything
    /// else falls back to the legacy embedded data-URI path. The image payload
    /// reaches the reader strictly as a bounded data URI — private WebView
    /// transport, never persisted into charts.
    /// </summary>
    private static bool TryResolveImage(
        string value,
        IReadOnlyDictionary<string, byte[]>? images,
        out ChordProInlineImage? image,
        out string? caption)
    {
        image = null;
        caption = null;
        if (ChordProImageReference.TryGetRelativeImage(value, out var leaf, out var cap) && leaf is not null)
        {
            caption = cap;
            if (images is not null && images.TryGetValue(leaf, out var png)
                && ChordProInlineImage.TryCreatePng(png, out var resolved))
            {
                image = resolved;
            }
            return image is not null;
        }
        return ChordProInlineImage.TryParse(value, out image) && image is not null;
    }

    /// <summary>
    /// Pulls the optional label and beat count out of a notation
    /// directive's arguments. Both kinds accept <c>label="…"</c> /
    /// <c>label='…'</c> or a legacy bare label; grids also accept
    /// <c>shape=&lt;beats&gt;</c> and a leading <c>&lt;measures&gt;x&lt;beats&gt;</c>
    /// shape. Beat counts clamp to 1–16 and pad minimum width only.
    /// </summary>
    private static (string? Label, int Beats) ParseNotationArguments(
        ChordProNotationKind kind, string arguments)
    {
        string? label = null;
        var beats = 0;
        var rest = arguments.Trim();
        if (rest.Length == 0)
            return (null, 0);

        var labelMatch = LabelAttr().Match(rest);
        if (labelMatch.Success)
        {
            var text = labelMatch.Groups[2].Value.Trim();
            if (text.Length > 0)
                label = text;
            rest = (rest[..labelMatch.Index] + rest[(labelMatch.Index + labelMatch.Length)..]).Trim();
        }

        if (kind == ChordProNotationKind.Grid)
        {
            var shape = ShapeAttr().Match(rest);
            if (shape.Success)
            {
                beats = Math.Clamp(int.Parse(shape.Groups[1].Value, CultureInfo.InvariantCulture), 1, 16);
                rest = (rest[..shape.Index] + rest[(shape.Index + shape.Length)..]).Trim();
            }
            var measure = MeasureShape().Match(rest);
            if (measure.Success)
            {
                if (beats == 0)
                    beats = Math.Clamp(int.Parse(measure.Groups[2].Value, CultureInfo.InvariantCulture), 1, 16);
                rest = measure.Groups[3].Value.Trim(); // legacy "<shape> <label>"
            }
        }

        return (label ?? (rest.Length > 0 ? rest : null), beats);
    }

    private static SheetLine ParseLine(string line, string id)
    {
        var matches = ChordToken().Matches(line);
        if (matches.Count == 0)
            return new SheetLine(new[] { new SheetUnit(null, line) }, id);

        var units = new List<SheetUnit>();
        if (matches[0].Index > 0)
            units.Add(new SheetUnit(null, line[..matches[0].Index]));

        for (var i = 0; i < matches.Count; i++)
        {
            var chord = matches[i].Groups[1].Value;
            var start = matches[i].Index + matches[i].Length;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : line.Length;
            units.Add(new SheetUnit(chord, line[start..end]));
        }

        var chordOnly = units.All(u => string.IsNullOrWhiteSpace(u.Lyric));
        return new SheetLine(units, id, chordOnly);
    }

    [GeneratedRegex(@"\{([^}:]+):\s*(.*?)\s*\}")]
    private static partial Regex Directive();

    [GeneratedRegex(@"\[([^\]]+)\]")]
    private static partial Regex ChordToken();

    [GeneratedRegex(@"^\[([^\]]*\s[^\]]*)\]\s*$")]
    private static partial Regex SectionHeading();

    [GeneratedRegex(@"label\s*=\s*([""'])(.*?)\1", RegexOptions.IgnoreCase)]
    private static partial Regex LabelAttr();

    [GeneratedRegex(@"shape\s*=\s*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex ShapeAttr();

    [GeneratedRegex(@"^(\d+)\s*[x×]\s*(\d+)(.*)$")]
    private static partial Regex MeasureShape();
}
