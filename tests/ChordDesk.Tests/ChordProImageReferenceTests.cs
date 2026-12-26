using ChordDesk.Core.Songs;

namespace ChordDesk.Tests;

/// <summary>
/// The relative image-reference contract: only flat, ASCII-safe PNG leaf
/// names resolve — every form of traversal, URI, escape or platform-unsafe
/// name is rejected, and references are recognized only as whole anchored
/// directive lines, capped per chart.
/// </summary>
public class ChordProImageReferenceTests
{
    [Theory]
    [InlineData("src=\"riff.png\"", "riff.png")]
    [InlineData("src='riff.png'", "riff.png")]
    [InlineData("src=riff.png", "riff.png")]
    [InlineData("riff.png", "riff.png")]
    [InlineData("SRC=\"Chord-Chart.png\"", "Chord-Chart.png")]
    [InlineData("image-a1_b2.PNG", "image-a1_b2.PNG")]
    [InlineData("srccool.png", "srccool.png")] // a bare name may start with "src"
    public void Safe_leaf_forms_resolve(string value, string expected)
    {
        Assert.True(ChordProImageReference.TryGetRelativePath(value, out var leaf));
        Assert.Equal(expected, leaf);
    }

    [Theory]
    [InlineData("../riff.png")]                 // traversal
    [InlineData("sub/riff.png")]                // nested path
    [InlineData("sub\\riff.png")]               // windows separator
    [InlineData("http://x/riff.png")]           // remote URI
    [InlineData("file:///c:/riff.png")]         // file URI
    [InlineData("data:image/png;base64,AAAA")]  // embedded form belongs to the inline parser
    [InlineData("riff.svg")]                    // PNG only
    [InlineData("riff.png.txt")]                // must end in .png
    [InlineData(".png")]                        // empty stem
    [InlineData(".hidden.png")]                 // leading dot (also blocks "." / "..")
    [InlineData("CON.png")]                     // DOS device name
    [InlineData("aux.PNG")]                     // DOS device name, any case
    [InlineData("my riff.png")]                 // no spaces in leaf names
    [InlineData("naïve.png")]                   // ASCII only
    [InlineData("riff%20.png")]                 // no percent escapes
    [InlineData("src=\"\"")]                    // empty operand
    [InlineData("src=")]                        // nothing after src=
    [InlineData("srcfoo=evil.png")]             // src-prefixed attr name is not src=
    [InlineData("")]                            // empty value
    [InlineData(null)]                          // no value
    public void Unsafe_or_malformed_values_are_rejected(string? value)
    {
        Assert.False(ChordProImageReference.TryGetRelativePath(value, out var leaf));
        Assert.Null(leaf);
    }

    [Fact]
    public void Generated_names_are_safe_and_well_formed()
    {
        var name = ChordProImageReference.NewImageFileName();
        Assert.Matches(@"^image-[0-9a-f]{32}\.png$", name);
        Assert.True(ChordProImageReference.IsSafeFileName(name));
    }

    [Fact]
    public void FindRelativePaths_collects_anchored_directives_in_order()
    {
        var body = "[C]lyric\n"
            + "{image: src=\"a.png\"}\n"
            + "text {image: src=\"not-this.png\"} tail\n"   // not anchored — ignored
            + "{image: b.png}\n"
            + "{image: src=\"a.png\"}\n";                  // duplicate — once
        Assert.Equal(new[] { "a.png", "b.png" }, ChordProImageReference.FindRelativePaths(body));
    }

    [Fact]
    public void FindRelativePaths_caps_at_eight()
    {
        var body = string.Join('\n',
            Enumerable.Range(1, 12).Select(i => $"{{image: src=\"img-{i}.png\"}}"));
        Assert.Equal(ChordProImageReference.MaxImagesPerChart,
            ChordProImageReference.FindRelativePaths(body).Count);
    }

    [Fact]
    public void FindRelativePaths_ignores_data_uri_and_invalid_directives()
    {
        var body = "{image: src=\"data:image/png;base64,AAAA\"}\n"
            + "{image: src=\"../evil.png\"}\n"
            + "{image: src=\"ok.png\"}\n";
        Assert.Equal(new[] { "ok.png" }, ChordProImageReference.FindRelativePaths(body));
    }

    [Fact]
    public void FindRelativePaths_reads_cr_only_and_joined_directives()
    {
        var generated = "image-" + new string('a', 32) + ".png";
        var body = "{image: src=\"solo.png\"}\r{image: src=\"miss ing.png\"}\r"
            + "[C]foo{image: src=\"" + generated + "\"}\rnext";
        Assert.Equal(new[] { "solo.png", generated },
            ChordProImageReference.FindRelativePaths(body));
    }

    [Fact]
    public void TrySplitJoinedDirective_only_splits_the_generated_suffix()
    {
        var generated = "image-" + new string('A', 32) + ".png";
        Assert.True(ChordProImageReference.TrySplitJoinedDirective(
            "[LAb]{image: src=\"" + generated + "\"}", out var prefix, out var directive));
        Assert.Equal("[LAb]", prefix);
        Assert.Equal("{image: src=\"" + generated + "\"}", directive);

        // not the generated name, already own line, whitespace-only prefix → untouched
        Assert.False(ChordProImageReference.TrySplitJoinedDirective(
            "x{image: src=\"riff.png\"}", out _, out _));
        Assert.False(ChordProImageReference.TrySplitJoinedDirective(
            "{image: src=\"" + generated + "\"}", out _, out _));
        Assert.False(ChordProImageReference.TrySplitJoinedDirective(
            "  {image: src=\"" + generated + "\"}", out _, out _));
        Assert.False(ChordProImageReference.TrySplitJoinedDirective("plain lyric", out _, out _));
    }

    // ---- InsertDirective: the directive always lands on its own physical
    // line and the caret at its end; existing delimiters are preserved ----

    private const string PasteName = "image-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.png";
    private const string PasteDirective = "{image: src=\"" + PasteName + "\"}";

    private static void AssertInserted(string text, int start, int length,
        string lineEnding, string expected)
    {
        var (result, caret) = ChordProImageReference.InsertDirective(
            text, start, length, PasteName, lineEnding);
        Assert.Equal(expected, result);
        Assert.True(result[..caret].EndsWith(PasteDirective),
            $"caret {caret} should sit at the end of the directive");
    }

    [Fact]
    public void Insert_at_eof_appends_its_own_line() =>
        AssertInserted("abc", 3, 0, "\r", "abc\r" + PasteDirective);

    [Fact]
    public void Insert_mid_line_places_directive_after_the_line() =>
        AssertInserted("ab\rcd", 1, 0, "\r", "ab\r" + PasteDirective + "\rcd");

    [Fact]
    public void Insert_on_blank_line_keeps_the_placement() =>
        AssertInserted("ab\r\rcd", 3, 0, "\r", "ab\r" + PasteDirective + "\rcd");

    [Fact]
    public void Insert_at_line_start_of_content_moves_after_that_line() =>
        AssertInserted("ab\rcd", 3, 0, "\r", "ab\rcd\r" + PasteDirective);

    [Fact]
    public void Insert_between_cr_and_lf_snaps_after_the_pair() =>
        AssertInserted("ab\r\ncd", 3, 0, "\r\n", "ab\r\ncd\r\n" + PasteDirective);

    [Fact]
    public void Insert_preserves_crlf_delimiters() =>
        AssertInserted("ab\r\ncd\r\n", 5, 0, "\r\n", "ab\r\ncd\r\n" + PasteDirective);

    [Fact]
    public void Insert_with_lf_line_endings() =>
        AssertInserted("ab\ncd", 1, 0, "\n", "ab\n" + PasteDirective + "\ncd");

    [Fact]
    public void Insert_replaces_a_whole_line_selection_in_place() =>
        AssertInserted("abc", 0, 3, "\r", PasteDirective);

    [Fact]
    public void Insert_replaces_a_partial_selection_and_keeps_fragments() =>
        AssertInserted("abcd", 1, 2, "\r", "ad\r" + PasteDirective);

    [Fact]
    public void Insert_replaces_a_multi_line_selection_with_its_own_line() =>
        AssertInserted("ab\rcd", 1, 3, "\r", "a\r" + PasteDirective + "\rd");

    [Fact]
    public void Insert_selection_ending_inside_crlf_covers_the_whole_pair() =>
        AssertInserted("ab\r\ncd", 2, 1, "\r\n", "ab\r\n" + PasteDirective + "\r\ncd");

    [Fact]
    public void Insert_into_empty_text_produces_the_directive() =>
        AssertInserted("", 0, 0, "\r", PasteDirective);

    [Fact]
    public void InsertDirective_rejects_unsafe_file_names() =>
        Assert.Throws<ArgumentException>(() =>
            ChordProImageReference.InsertDirective("x", 0, 0, "../evil.png", "\r"));

    // ---- captions: bounded quoted title on a relative reference ----

    [Theory]
    [InlineData("src=\"riff.png\" title=\"Intro riff\"", "riff.png", "Intro riff")]
    [InlineData("title=\"Intro riff\" src=\"riff.png\"", "riff.png", "Intro riff")]
    [InlineData("src='riff.png' title='A \"quote\"'", "riff.png", "A \"quote\"")]
    [InlineData("riff.png title=\"Cap\"", "riff.png", "Cap")]
    [InlineData("\"riff.png\" title=\"Cap\"", "riff.png", "Cap")]
    [InlineData("src=riff.png title=\"Cap\"", "riff.png", "Cap")]
    [InlineData("src=\"riff.png\"", "riff.png", null)]
    public void Captioned_leaf_forms_resolve(string value, string expectedLeaf, string? expectedCaption)
    {
        Assert.True(ChordProImageReference.TryGetRelativeImage(value, out var leaf, out var caption));
        Assert.Equal(expectedLeaf, leaf);
        Assert.Equal(expectedCaption, caption);
    }

    [Theory]
    [InlineData("src=\"riff.png\" title=\"<b>x</b>\"")]   // markup in the caption
    [InlineData("src=\"riff.png\" title=\"{x}\"")]         // braces
    [InlineData("src=\"riff.png\" title=unquoted")]        // unquoted attribute
    [InlineData("src=\"riff.png\" title=\"x\" extra=1")]   // unknown attribute
    [InlineData("title=\"only a title\"")]                 // no source
    [InlineData("src=\"../evil.png\" title=\"cap\"")]      // unsafe leaf still rejected
    public void Unsafe_or_malformed_captioned_values_are_rejected(string value)
    {
        Assert.False(ChordProImageReference.TryGetRelativeImage(value, out var leaf, out var caption));
        Assert.Null(leaf);
        Assert.Null(caption);
    }

    [Fact]
    public void FindRelativePaths_skips_image_directives_inside_notation()
    {
        var body = "{image: src=\"real.png\"}\n"
            + "{start_of_tab}\n"
            + "{image: src=\"tab-text.png\"}\n"
            + "{end_of_tab}\n"
            + "{start_of_grid}\n"
            + "{image: src=\"grid-text.png\"}\n"
            + "{end_of_grid}\n"
            + "{image: src=\"also-real.png\"}\n";

        Assert.Equal(new[] { "real.png", "also-real.png" },
            ChordProImageReference.FindRelativePaths(body));
    }
}
