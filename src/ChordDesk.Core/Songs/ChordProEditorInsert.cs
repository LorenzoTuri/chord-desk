namespace ChordDesk.Core.Songs;

/// <summary>The named block the editor's "+ Block" action inserts.</summary>
public enum ChordProEditorBlock
{
    Verse, Chorus, Bridge, Section, Comment,
    Tab, Grid, CommentItalic, CommentBox, Highlight, Image,
}

/// <summary>One text splice plus the caret position to restore afterwards.</summary>
public readonly record struct ChordProEditorEdit(string Text, int CursorPosition);

/// <summary>
/// Caret/selection-aware ChordPro insertions for the native editor body —
/// pure text transforms, so the app layer supplies source text and UTF-16
/// offsets in whichever representation its control uses and applies the
/// result back. Existing characters are preserved: insertions add lines
/// around the touched region and never delete selected text, and inserted
/// lines reuse the source's first newline convention (CR / CRLF / LF) so
/// nothing the user already typed is re-terminated.
/// </summary>
public static class ChordProEditorInsert
{
    /// <summary>
    /// Splice <c>[token]</c> at <paramref name="cursor"/> — callers pass the
    /// selection start, so any selected text is kept, not replaced. The
    /// caret lands right after the marker.
    /// </summary>
    public static ChordProEditorEdit Chord(string source, int cursor, string token)
    {
        ArgumentNullException.ThrowIfNull(source);
        token = token.Trim();
        if (!ChordTransposer.IsChordToken(token))
            throw new ArgumentException($"“{token}” is not a recognized chord.", nameof(token));

        var at = SafeStart(source, Math.Clamp(cursor, 0, source.Length));
        var marker = "[" + token + "]";
        return new ChordProEditorEdit(source[..at] + marker + source[at..], at + marker.Length);
    }

    /// <summary>
    /// Insert a directive line or a paired block at the caret/selection.
    /// Section and Comment are single directives that land above the
    /// current line regardless of selection; the paired blocks wrap every
    /// touched line — or, with no selection, insert an empty skeleton the
    /// caret lands inside. A caret at the end of the text appends instead.
    /// </summary>
    public static ChordProEditorEdit Block(
        string source, int cursor, int selectionLength,
        ChordProEditorBlock kind, string? text = null, string defaultNewline = "\n")
    {
        ArgumentNullException.ThrowIfNull(source);
        if (string.IsNullOrEmpty(defaultNewline))
            throw new ArgumentException("A fallback newline is required.", nameof(defaultNewline));
        var newline = DetectNewline(source) ?? defaultNewline;

        var rawStart = Math.Clamp(cursor, 0, source.Length);
        var start = SafeStart(source, rawStart);
        // the end is measured from the raw position so normalizing a
        // mid-CRLF/surrogate start can't shrink the selection
        var selectionEnd = selectionLength <= 0
            ? start
            : SafeEnd(source, rawStart + Math.Clamp(selectionLength, 0, source.Length - rawStart));

        string open, close;
        switch (kind)
        {
            case ChordProEditorBlock.Verse:
                (open, close) = ("{start_of_verse}", "{end_of_verse}");
                break;
            case ChordProEditorBlock.Chorus:
                (open, close) = ("{start_of_chorus}", "{end_of_chorus}");
                break;
            case ChordProEditorBlock.Bridge:
                (open, close) = ("{start_of_bridge}", "{end_of_bridge}");
                break;
            case ChordProEditorBlock.Tab:
                (open, close) = ("{start_of_tab}", "{end_of_tab}");
                break;
            case ChordProEditorBlock.Grid:
                (open, close) = ("{start_of_grid}", "{end_of_grid}");
                break;
            case ChordProEditorBlock.Section:
            case ChordProEditorBlock.Comment:
            case ChordProEditorBlock.CommentItalic:
            case ChordProEditorBlock.CommentBox:
            case ChordProEditorBlock.Highlight:
            case ChordProEditorBlock.Image:
            {
                var directive = NamedDirective(kind, text);
                var at = start == source.Length ? source.Length : LineStart(source, start);
                // the caret resumes on the original line under the directive
                var caret = directive.Length + (at < source.Length ? newline.Length : 0);
                return SpliceBlockAbove(source, at, directive, caret, newline);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }

        if (selectionEnd > start)
        {
            // wrap every touched line — existing text and its separators
            // ride inside the pair untouched
            var first = LineStart(source, start);
            var outerEnd = selectionEnd;
            if (outerEnd > first && IsBreak(source[outerEnd - 1]))
            {
                // ends just after a break (or at the next line's start):
                // leave the separator — and the next line — outside
                var separator = source[--outerEnd];
                if (separator == '\n' && outerEnd > first && source[outerEnd - 1] == '\r')
                    outerEnd--;
            }
            else
            {
                while (outerEnd < source.Length && !IsBreak(source[outerEnd]))
                    outerEnd++;
            }
            return new ChordProEditorEdit(
                source[..first] + open + newline
                    + source[first..outerEnd] + newline + close
                    + source[outerEnd..],
                first + open.Length + newline.Length);
        }

        // no selection: an empty block above the current line — or appended
        var skeleton = open + newline + newline + close;
        return SpliceBlockAbove(source,
            start == source.Length ? source.Length : LineStart(source, start),
            skeleton, open.Length + newline.Length, newline);
    }

    private static string NamedDirective(ChordProEditorBlock kind, string? text)
    {
        var label = text?.Trim() ?? string.Empty;
        if (label.Length == 0)
            throw new ArgumentException("A name is required.", nameof(text));
        if (label.Any(c => c is '{' or '}' || char.IsControl(c)))
            throw new ArgumentException("The name can't contain braces or line breaks.", nameof(text));
        return kind switch
        {
            ChordProEditorBlock.Section => "{section: " + label + "}",
            ChordProEditorBlock.Comment => "{comment: " + label + "}",
            ChordProEditorBlock.CommentItalic => "{comment_italic: " + label + "}",
            ChordProEditorBlock.CommentBox => "{comment_box: " + label + "}",
            ChordProEditorBlock.Highlight => "{highlight: " + label + "}",
            ChordProEditorBlock.Image => "{image: src=\"" + label + "\"}",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    /// <summary>Splice <paramref name="block"/> on its own lines above
    /// <paramref name="at"/>: a delimiter goes before it only when the
    /// preceding character isn't already a break, and after it only when
    /// more source follows. <paramref name="caretOffset"/> is measured
    /// inside the block+suffix run — callers don't count the prefix.</summary>
    private static ChordProEditorEdit SpliceBlockAbove(
        string source, int at, string block, int caretOffset, string newline)
    {
        var prefix = at > 0 && !IsBreak(source[at - 1]) ? newline : string.Empty;
        var suffix = at < source.Length ? newline : string.Empty;
        return new ChordProEditorEdit(
            source[..at] + prefix + block + suffix + source[at..],
            at + prefix.Length + Math.Clamp(caretOffset, 0, block.Length + suffix.Length));
    }

    private static bool IsBreak(char c) => c is '\r' or '\n';

    /// <summary>The source's first newline convention, or null when the
    /// body has no line break yet.</summary>
    private static string? DetectNewline(string source)
    {
        var i = source.IndexOfAny('\r', '\n');
        if (i < 0)
            return null;
        return source[i] == '\r' && i + 1 < source.Length && source[i + 1] == '\n' ? "\r\n"
            : source[i] == '\r' ? "\r" : "\n";
    }

    private static int LineStart(string source, int index)
    {
        while (index > 0 && !IsBreak(source[index - 1]))
            index--;
        return index;
    }

    /// <summary>A boundary mid-pair (UTF-16 surrogate or CRLF) steps back
    /// before the pair — splitting either would corrupt or re-terminate
    /// existing text.</summary>
    private static int SafeStart(string source, int index)
    {
        if (index > 0 && index < source.Length &&
            (char.IsHighSurrogate(source[index - 1]) && char.IsLowSurrogate(source[index])
                || source[index - 1] == '\r' && source[index] == '\n'))
            return index - 1;
        return index;
    }

    /// <summary>The end-side counterpart: a selection end mid-pair steps
    /// forward so the touched range never tears a pair.</summary>
    private static int SafeEnd(string source, int index)
    {
        if (index > 0 && index < source.Length &&
            (char.IsHighSurrogate(source[index - 1]) && char.IsLowSurrogate(source[index])
                || source[index - 1] == '\r' && source[index] == '\n'))
            return index + 1;
        return index;
    }
}
