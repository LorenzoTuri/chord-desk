using ChordDesk.Core.Songs;

namespace ChordDesk.Tests;

/// <summary>
/// ChordProEditorInsert — the editor insert bar's pure transforms: chord
/// markers splice before the caret keeping selected text, blocks wrap or
/// sit above whole lines, and the source's newline convention plus every
/// unmodified character is preserved.
/// </summary>
public class ChordProEditorInsertTests
{
    // ---- + Chord ----

    [Fact]
    public void Chord_splices_inline_and_the_suffix_survives()
    {
        var edit = ChordProEditorInsert.Chord("Hello [G]world\r\nNext", 5, "Am");

        Assert.Equal("Hello[Am] [G]world\r\nNext", edit.Text);
        Assert.Equal(5 + "[Am]".Length, edit.CursorPosition);
    }

    [Fact]
    public void Chord_inserts_before_selection_start_keeping_the_selected_text()
    {
        // the caller passes the selection start — the word stays in place
        var edit = ChordProEditorInsert.Chord("Sing a song", 5, "G");

        Assert.Equal("Sing [G]a song", edit.Text);
    }

    [Fact]
    public void Chord_never_splits_a_crlf_pair()
    {
        var edit = ChordProEditorInsert.Chord("one\r\ntwo", 4, "C"); // between \r and \n

        Assert.Equal("one[C]\r\ntwo", edit.Text);
        Assert.Equal(3 + "[C]".Length, edit.CursorPosition);
    }

    [Fact]
    public void Chord_never_splits_a_surrogate_pair()
    {
        var edit = ChordProEditorInsert.Chord("A\U0001F3B5B", 2, "C"); // inside the pair

        Assert.Equal("A[C]\U0001F3B5B", edit.Text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a chord")]
    [InlineData("{title: x}")]
    public void Chord_rejects_tokens_the_transposer_does_not_know(string token) =>
        Assert.Throws<ArgumentException>(() => ChordProEditorInsert.Chord("text", 0, token));

    // ---- + Block: named directives ----

    [Theory]
    [InlineData(ChordProEditorBlock.Section, "Intro", "{section: Intro}")]
    [InlineData(ChordProEditorBlock.Comment, "solo cue", "{comment: solo cue}")]
    public void Named_directives_insert_above_the_current_line_regardless_of_selection(
        ChordProEditorBlock kind, string name, string directive)
    {
        var edit = ChordProEditorInsert.Block("first\nsecond\nthird", 8, 4, kind, name);

        Assert.Equal($"first\n{directive}\nsecond\nthird", edit.Text);
        // the caret resumes on the line that was current
        Assert.Equal("second\nthird", edit.Text[edit.CursorPosition..]);
    }

    [Fact]
    public void Named_directive_at_text_end_appends_on_a_new_line()
    {
        var edit = ChordProEditorInsert.Block("last line", 9, 0, ChordProEditorBlock.Section, "Intro");

        Assert.Equal("last line\n{section: Intro}", edit.Text);
        Assert.Equal(edit.Text.Length, edit.CursorPosition); // after the closing brace
    }

    [Fact]
    public void Named_directive_uses_the_source_cr_convention()
    {
        // WinUI's TextBox reports CR delimiters — inserted lines must match
        var edit = ChordProEditorInsert.Block("a\rb", 0, 0, ChordProEditorBlock.Comment, "note", "\r");

        Assert.Equal("{comment: note}\ra\rb", edit.Text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a{b")]
    [InlineData("a}b")]
    [InlineData("a\nb")]
    public void Named_directives_reject_empty_braced_or_multiline_names(string name) =>
        Assert.Throws<ArgumentException>(() =>
            ChordProEditorInsert.Block("x", 0, 0, ChordProEditorBlock.Comment, name));

    // ---- + Block: paired wrappers ----

    [Fact]
    public void Verse_wrap_excludes_a_line_the_selection_only_touches_at_its_start()
    {
        // "two\r\n" selected — the caret ends exactly at "three"'s start
        var edit = ChordProEditorInsert.Block("one\r\ntwo\r\nthree", 5, 5, ChordProEditorBlock.Verse);

        Assert.Equal("one\r\n{start_of_verse}\r\ntwo\r\n{end_of_verse}\r\nthree", edit.Text);
        Assert.Equal("two\r\n{end_of_verse}\r\nthree", edit.Text[edit.CursorPosition..]);
    }

    [Fact]
    public void Verse_wrap_extends_to_cover_the_full_last_touched_line()
    {
        var edit = ChordProEditorInsert.Block("one\r\ntwo words\r\nthree", 6, 3, ChordProEditorBlock.Verse);

        Assert.Equal("one\r\n{start_of_verse}\r\ntwo words\r\n{end_of_verse}\r\nthree", edit.Text);
    }

    [Fact]
    public void Chorus_without_selection_inserts_an_empty_block_with_the_caret_inside()
    {
        var edit = ChordProEditorInsert.Block("line one\nline two", 6, 0, ChordProEditorBlock.Chorus);

        Assert.Equal("{start_of_chorus}\n\n{end_of_chorus}\nline one\nline two", edit.Text);
        Assert.EndsWith("{start_of_chorus}\n", edit.Text[..edit.CursorPosition]);
        Assert.Equal("\n{end_of_chorus}\nline one\nline two", edit.Text[edit.CursorPosition..]);
    }

    [Fact]
    public void Block_at_text_end_appends_on_a_new_line()
    {
        var edit = ChordProEditorInsert.Block("last line", 9, 0, ChordProEditorBlock.Verse);

        Assert.Equal("last line\n{start_of_verse}\n\n{end_of_verse}", edit.Text);
        // the caret sits on the blank inner line, not inside a directive
        Assert.EndsWith("{start_of_verse}\n", edit.Text[..edit.CursorPosition]);
        Assert.StartsWith("\n{end_of_verse}", edit.Text[edit.CursorPosition..]);
    }

    [Fact]
    public void Block_into_an_empty_source_stands_alone()
    {
        var edit = ChordProEditorInsert.Block("", 0, 0, ChordProEditorBlock.Bridge, defaultNewline: "\r");

        Assert.Equal("{start_of_bridge}\r\r{end_of_bridge}", edit.Text);
    }

    [Fact]
    public void Tab_without_selection_inserts_the_paired_environment()
    {
        var edit = ChordProEditorInsert.Block("line one\nline two", 6, 0, ChordProEditorBlock.Tab);

        Assert.Equal("{start_of_tab}\n\n{end_of_tab}\nline one\nline two", edit.Text);
        Assert.EndsWith("{start_of_tab}\n", edit.Text[..edit.CursorPosition]);
        Assert.StartsWith("\n{end_of_tab}\n", edit.Text[edit.CursorPosition..]);
    }

    [Fact]
    public void Grid_wraps_the_selected_lines()
    {
        var edit = ChordProEditorInsert.Block("one\ntwo\nthree", 0, 6, ChordProEditorBlock.Grid);

        Assert.Equal("{start_of_grid}\none\ntwo\n{end_of_grid}\nthree", edit.Text);
        Assert.EndsWith("{start_of_grid}\n", edit.Text[..edit.CursorPosition]);
        Assert.StartsWith("one\ntwo\n{end_of_grid}\nthree", edit.Text[edit.CursorPosition..]);
    }

    [Fact]
    public void Styled_comment_variants_emit_named_directives()
    {
        Assert.Equal("{comment_italic: Watch the dynamics}",
            ChordProEditorInsert.Block("", 0, 0, ChordProEditorBlock.CommentItalic, "Watch the dynamics").Text);
        Assert.Equal("{comment_box: Capo 3}",
            ChordProEditorInsert.Block("", 0, 0, ChordProEditorBlock.CommentBox, "Capo 3").Text);
        Assert.Equal("{highlight: Solo}",
            ChordProEditorInsert.Block("", 0, 0, ChordProEditorBlock.Highlight, "Solo").Text);
    }

    [Fact]
    public void Image_directive_form_is_named()
    {
        Assert.Equal("{image: src=\"cover.png\"}",
            ChordProEditorInsert.Block("", 0, 0, ChordProEditorBlock.Image, "cover.png").Text);
    }
}
