using System.Text.RegularExpressions;

namespace ChordDesk.Core.Songs;

/// <summary>
/// A relative image reference inside a ChordPro chart:
/// <c>{image: src="riff.png"}</c> pointing at a flat PNG file beside the
/// chart in <c>Songs/</c>. Only simple ASCII leaf names are accepted — no
/// directories, URI schemes, escapes, or platform-unsafe names — so a
/// reference can never address anything outside the song folder.
/// Legacy embedded <c>data:image/png;base64,…</c> values are handled by
/// <see cref="ChordProInlineImage"/> instead and are never produced here.
/// </summary>
public static partial class ChordProImageReference
{
    /// <summary>Most images a single chart renders.</summary>
    public const int MaxImagesPerChart = 8;

    private const int MaxFileNameLength = 200;
    private const int MaxCaptionLength = 200;

    private static readonly HashSet<string> DosReservedStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "CONIN$", "CONOUT$",
    };

    /// <summary>Generated attachment name: <c>image-&lt;32 lowercase hex&gt;.png</c>.</summary>
    public static string NewImageFileName() => $"image-{Guid.NewGuid():N}.png";

    /// <summary>
    /// Extracts the leaf file name from a directive value —
    /// <c>src="riff.png"</c>, <c>src='riff.png'</c>, <c>src=riff.png</c>, or a
    /// bare <c>riff.png</c> — when it is a safe flat PNG name.
    /// </summary>
    public static bool TryGetRelativePath(string? directiveValue, out string? relativePath) =>
        TryGetRelativeImage(directiveValue, out relativePath, out _);

    /// <summary>
    /// Extracts the leaf file name and optional caption from a directive
    /// value — <c>src="riff.png" title="Intro riff"</c> (either order),
    /// <c>src='riff.png'</c>, <c>src=riff.png</c>, or a bare or quoted
    /// <c>riff.png</c> with an optional quoted <c>title=</c> attribute.
    /// Only a safe flat PNG name and a bounded single-line caption are
    /// accepted — no directories, URI schemes, markup or braces.
    /// </summary>
    public static bool TryGetRelativeImage(string? directiveValue, out string? leaf, out string? caption)
    {
        leaf = null;
        caption = null;
        if (string.IsNullOrWhiteSpace(directiveValue))
            return false;

        var rest = directiveValue.Trim();
        string? captionValue = null;
        var title = TitleAttr().Match(rest);
        if (title.Success)
        {
            captionValue = title.Groups[2].Value;
            rest = (rest[..title.Index] + rest[(title.Index + title.Length)..]).Trim();
        }

        // "src=…" strips to its operand; a bare name that merely starts with
        // "src" (srccool.png) is still a bare name — but an '=' after
        // anything other than the bare attribute name is malformed, not a
        // bare name carrying an '='.
        if (rest.StartsWith("src", StringComparison.OrdinalIgnoreCase))
        {
            var eq = rest.IndexOf('=');
            if (eq >= 0)
            {
                if (!rest.AsSpan(0, eq).Trim().Equals("src", StringComparison.OrdinalIgnoreCase))
                    return false;
                rest = rest[(eq + 1)..].Trim();
            }
        }
        if (rest.Length >= 2
            && ((rest[0] == '"' && rest[^1] == '"') || (rest[0] == '\'' && rest[^1] == '\'')))
            rest = rest[1..^1];

        if (!IsSafeFileName(rest) || !IsSafeCaption(captionValue))
            return false;
        leaf = rest;
        caption = captionValue;
        return true;
    }

    /// <summary>Captions are display text — one bounded line, no markup or
    /// braces (encoded again at render).</summary>
    private static bool IsSafeCaption(string? caption) =>
        caption is null
        || (caption.Length <= MaxCaptionLength
            && !caption.Any(c => c is '<' or '>' or '{' or '}' || char.IsControl(c)));

    /// <summary>
    /// Every valid relative image path referenced by whole-line
    /// <c>{image: …}</c> directives in a body — directive names embedded in
    /// other text are not recognized. Distinct, in order, capped at
    /// <see cref="MaxImagesPerChart"/>.
    /// </summary>
    public static IReadOnlyList<string> FindRelativePaths(string? body)
    {
        var found = new List<string>();
        if (string.IsNullOrEmpty(body))
            return found;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var notation = ChordProNotationKind.None;
        foreach (var raw in body.ReplaceLineEndings("\n").Split('\n'))
        {
            var trimmed = raw.Trim();
            // literal `{image:…}` text inside a notation block is TAB/grid
            // content — never an attachment reference
            if (notation != ChordProNotationKind.None)
            {
                if (ChordProNotation.IsEnd(trimmed, notation))
                    notation = ChordProNotationKind.None;
                continue;
            }
            if (ChordProNotation.TryStart(trimmed, out notation, out _))
                continue;
            // a directive glued onto content by the old paste bug still counts
            if (TrySplitJoinedDirective(trimmed, out _, out var joined) && joined is not null)
                trimmed = joined;
            var match = ImageDirective().Match(trimmed);
            if (!match.Success)
                continue;
            if (TryGetRelativeImage(match.Groups[1].Value, out var leaf, out _)
                && leaf is not null && seen.Add(leaf))
            {
                found.Add(leaf);
                if (found.Count >= MaxImagesPerChart)
                    break;
            }
        }
        return found;
    }

    /// <summary>
    /// Detects a generated <c>{image: src="image-&lt;32hex&gt;.png"}</c>
    /// directive glued onto the end of a non-empty line — the shape the old
    /// native-paste bug produced when WinUI's CR delimiters ate the inserted
    /// separators. Only that exact generated-name suffix splits a line;
    /// arbitrary <c>{…}</c> text inside lyrics is never reinterpreted.
    /// </summary>
    public static bool TrySplitJoinedDirective(string line, out string prefix, out string? directive)
    {
        prefix = line;
        directive = null;
        var match = JoinedImageSuffix().Match(line);
        if (!match.Success || match.Index == 0)
            return false;
        if (string.IsNullOrWhiteSpace(line[..match.Index]))
            return false;
        prefix = line[..match.Index];
        directive = match.Value.TrimEnd();
        return true;
    }

    /// <summary>
    /// Splices <c>{image: src="<paramref name="imageFileName"/>"}</c> into raw
    /// editor text so it always lands on its own physical line, returning the
    /// new text and the caret position at the end of the directive. A
    /// collapsed caret inside CRLF snaps after the pair and a selection
    /// ending inside CRLF expands to cover it; a caret or partial selection
    /// inside a non-blank line places the directive <em>after</em> that line
    /// instead of splitting its content; a caret on a blank line or a
    /// selection covering the whole line content replaces in place.
    /// Surrounding separators are added with <paramref name="lineEnding"/>
    /// only where neighbors aren't already line boundaries — existing
    /// CR/LF/CRLF delimiters are preserved verbatim.
    /// </summary>
    public static (string Text, int Caret) InsertDirective(
        string text, int selectionStart, int selectionLength, string imageFileName, string lineEnding)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!IsSafeFileName(imageFileName))
            throw new ArgumentException("Image file name is not a safe flat PNG leaf.", nameof(imageFileName));
        lineEnding ??= "\n";

        var len = text.Length;
        var start = Math.Clamp(selectionStart, 0, len);
        var end = Math.Clamp(start + Math.Max(selectionLength, 0), start, len);

        // never land inside a CRLF pair
        if (start < len && text[start] == '\n' && start > 0 && text[start - 1] == '\r')
            start++;
        if (end < len && text[end] == '\n' && end > 0 && text[end - 1] == '\r')
            end++;
        if (end < start)
            end = start;

        // the physical line containing the caret
        var lineStart = start;
        while (lineStart > 0 && text[lineStart - 1] is not ('\r' or '\n'))
            lineStart--;
        var contentEnd = lineStart;
        while (contentEnd < len && text[contentEnd] is not ('\r' or '\n'))
            contentEnd++;
        var nextStart = contentEnd;
        if (nextStart < len)
        {
            if (text[nextStart] == '\r')
            {
                nextStart++;
                if (nextStart < len && text[nextStart] == '\n')
                    nextStart++;
            }
            else
            {
                nextStart++;
            }
        }

        int insPos;
        var removed = end - start;
        if (start == end)
        {
            insPos = string.IsNullOrWhiteSpace(text[lineStart..contentEnd]) ? start : nextStart;
        }
        else if (end <= contentEnd
            && string.IsNullOrWhiteSpace(text[lineStart..start])
            && string.IsNullOrWhiteSpace(text[end..contentEnd]))
        {
            insPos = start; // the selection covers the line's real content — replace it
        }
        else if (end <= contentEnd)
        {
            // a selection inside one content line drops the fragment and
            // places the directive after the line — the rest stays coherent
            insPos = nextStart - removed;
        }
        else
        {
            insPos = start; // the selection spans line boundaries — replace in place
        }

        var result = removed > 0 ? text.Remove(start, removed) : text;

        var directive = "{image: src=\"" + imageFileName + "\"}";
        var needBefore = insPos > 0 && result[insPos - 1] is not ('\r' or '\n');
        var needAfter = insPos < result.Length && result[insPos] is not ('\r' or '\n');
        var insert = (needBefore ? lineEnding : string.Empty) + directive
            + (needAfter ? lineEnding : string.Empty);
        var caret = insPos + (needBefore ? lineEnding.Length : 0) + directive.Length;
        return (result.Insert(insPos, insert), caret);
    }

    /// <summary>
    /// Safe flat PNG leaf: ASCII letters/digits/<c>-</c>/<c>_</c>/<c>.</c>
    /// only, non-empty stem ending in <c>.png</c>, no leading dot (which
    /// also rules out <c>.</c>/<c>..</c> segments), no URI schemes,
    /// percent-encoding, separators, or Windows device basenames.
    /// </summary>
    public static bool IsSafeFileName(string? leaf)
    {
        if (string.IsNullOrEmpty(leaf) || leaf.Length > MaxFileNameLength)
            return false;
        if (leaf[0] == '.')
            return false;
        foreach (var c in leaf)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9')
                or '-' or '_' or '.'))
                return false;
        }
        if (!leaf.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            return false;
        var stem = leaf[..^4];
        return stem.Length > 0 && !DosReservedStems.Contains(stem);
    }

    [GeneratedRegex(@"^\{image\s*:\s*(.*?)\s*\}$", RegexOptions.IgnoreCase)]
    private static partial Regex ImageDirective();

    // title="…" / title='…' anywhere in the value — a quoted operand only.
    [GeneratedRegex(@"(?:^|\s)title\s*=\s*([""'])(.*?)\1", RegexOptions.IgnoreCase)]
    private static partial Regex TitleAttr();

    [GeneratedRegex(@"\{image\s*:\s*src\s*=\s*""image-[0-9a-fA-F]{32}\.png""\}\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex JoinedImageSuffix();
}
