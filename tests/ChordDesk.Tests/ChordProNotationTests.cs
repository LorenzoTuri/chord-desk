using ChordDesk.Core.Import;
using ChordDesk.Core.Songs;

namespace ChordDesk.Tests;

/// <summary>
/// TAB/grid notation environments: delimiter recognition (long + short
/// aliases, anchored directives only, matching terminators), codec header
/// boundaries, verbatim passes through the aligned importer, and the
/// lyrics-only filter dropping whole environments.
/// </summary>
public class ChordProNotationTests
{
    [Theory]
    [InlineData("{start_of_tab}", ChordProNotationKind.Tab)]
    [InlineData("{sot}", ChordProNotationKind.Tab)]
    [InlineData("{START_OF_TAB}", ChordProNotationKind.Tab)]
    [InlineData("{SoT}", ChordProNotationKind.Tab)]
    [InlineData("{start_of_grid}", ChordProNotationKind.Grid)]
    [InlineData("{sog}", ChordProNotationKind.Grid)]
    [InlineData("{start_of_tab: Intro riff}", ChordProNotationKind.Tab)]
    [InlineData("{start_of_tab Intro riff}", ChordProNotationKind.Tab)]
    [InlineData("{start_of_grid: 4x4 Intro}", ChordProNotationKind.Grid)]
    public void TryStart_recognizes_long_and_short_names(string line, ChordProNotationKind kind)
    {
        Assert.True(ChordProNotation.TryStart(line, out var actual, out _));
        Assert.Equal(kind, actual);
    }

    [Theory]
    [InlineData("{start_of_table}")]     // not a notation name
    [InlineData("x{start_of_tab}")]      // not anchored
    [InlineData("{start_of_tab")]        // missing close brace
    [InlineData("{start_of_tab} tail")]  // trailing text
    [InlineData("{end_of_tab}")]         // a terminator is not a start
    [InlineData("start_of_tab")]         // no braces
    [InlineData("{comment: start_of_tab}")]
    public void TryStart_rejects_non_starts(string line) =>
        Assert.False(ChordProNotation.TryStart(line, out _, out _));

    [Fact]
    public void TryStart_returns_colon_or_whitespace_arguments()
    {
        Assert.True(ChordProNotation.TryStart("{start_of_grid: 4x4 Intro}", out _, out var colon));
        Assert.Equal("4x4 Intro", colon);
        Assert.True(ChordProNotation.TryStart("{sot Riff}", out _, out var spaced));
        Assert.Equal("Riff", spaced);
    }

    [Theory]
    [InlineData("{end_of_tab}", ChordProNotationKind.Tab, true)]
    [InlineData("{eot}", ChordProNotationKind.Tab, true)]
    [InlineData("{EOT}", ChordProNotationKind.Tab, true)]
    [InlineData("{end_of_grid}", ChordProNotationKind.Grid, true)]
    [InlineData("{eog}", ChordProNotationKind.Grid, true)]
    [InlineData("{end_of_tab}", ChordProNotationKind.Grid, false)]  // only the matching terminator exits
    [InlineData("{eot}", ChordProNotationKind.Grid, false)]
    [InlineData("{end_of_grid}", ChordProNotationKind.Tab, false)]
    [InlineData("{comment: x}", ChordProNotationKind.Tab, false)]
    public void IsEnd_only_the_matching_terminator_exits(string line, ChordProNotationKind kind, bool expected) =>
        Assert.Equal(expected, ChordProNotation.IsEnd(line, kind));

    // ---- codec: a leading notation directive ends the header ----

    [Fact]
    public void Codec_body_starts_at_a_leading_grid_with_attributes()
    {
        // grid arguments don't fit the plain {name: value} header shape —
        // the notation opener must still end the header
        var source = "{title: T}\n{start_of_grid: 4x4 Intro}\n| C . G . |\n{end_of_grid}\n";
        var doc = ChordProCodec.Parse(source, "g.cho");

        Assert.Equal("T", doc.Metadata.Title);
        Assert.Equal("{start_of_grid: 4x4 Intro}\n| C . G . |\n{end_of_grid}\n", doc.Body);
        Assert.Empty(doc.UnknownHeader);
    }

    [Fact]
    public void Codec_body_starts_at_a_short_tab_alias()
    {
        var doc = ChordProCodec.Parse("{title: T}\n{sot Riff}\ne|-0-|\n{eot}\n", "t.cho");

        Assert.Equal("{sot Riff}\ne|-0-|\n{eot}\n", doc.Body);
    }

    // ---- aligned importer: notation lines copy verbatim ----

    [Fact]
    public void Aligned_import_keeps_tab_rows_literal()
    {
        var source = "{start_of_tab: Riff}\n"
            + "e|--0--2--|\n"
            + "B|--1--3--| [C] not-a-chord\n"
            + "{comment: literal inside the block}\n"
            + "{end_of_tab}\n"
            + "Amazing [G]grace\n";
        var warnings = new List<string>();

        var body = AlignedSheetParser.ToChordProBody(source, warnings).ReplaceLineEndings("\n");

        // nothing inside the block is re-anchored or rewritten
        Assert.Contains("e|--0--2--|\nB|--1--3--| [C] not-a-chord\n{comment: literal inside the block}\n", body);
        Assert.Contains("{end_of_tab}\nAmazing [G]grace", body);
    }

    [Fact]
    public void Aligned_import_ignores_notation_rows_when_detecting_padded_layout()
    {
        // tab rows that happen to look like chord-over-lyric pairs must not
        // trigger padded merge — everything inside stays verbatim
        var source = "{sot}\nE   A   D   G\nspacey tab note\n{eot}\nlyrics here\n";
        var warnings = new List<string>();

        var body = AlignedSheetParser.ToChordProBody(source, warnings).ReplaceLineEndings("\n");

        Assert.Equal("{sot}\nE   A   D   G\nspacey tab note\n{eot}\nlyrics here\n\n", body);
    }

    // ---- lyrics-only filter: whole environments drop, lyrics survive ----

    private static ImportDraft DraftOf(string body) =>
        PasteSheetImporter.FromChordPro("{title: T}\n\n" + body, "t.cho");

    [Fact]
    public void Lyrics_only_removes_tab_and_grid_including_blank_rows()
    {
        var draft = DraftOf(
            "Intro [C]line\n"
            + "{start_of_tab}\n"
            + "e|--0--|\n"
            + "\n"
            + "B|--1--| [Am]literal\n"
            + "{end_of_tab}\n"
            + "Words [Am]here\n"
            + "{sog: 4x4}\n"
            + "| C . G . |\n"
            + "{eog}\n"
            + "Last line\n");

        var stripped = ImportChordFilter.Apply(draft, false);

        // no fret data, no grid chords, no delimiter or blank block rows
        Assert.Equal("Intro line\nWords here\nLast line\n", stripped.Document.Body);
        Assert.DoesNotContain("--", stripped.Document.Body);
    }

    [Fact]
    public void Lyrics_only_removes_an_unterminated_block_to_the_end()
    {
        var draft = DraftOf("Words\n{start_of_tab}\ne|--0--|\nmiddle\n");

        var stripped = ImportChordFilter.Apply(draft, false);

        Assert.Equal("Words\n", stripped.Document.Body);
    }

    [Fact]
    public void Normal_import_keeps_notation_verbatim()
    {
        var body = "{start_of_tab}\ne|--0--|\n{end_of_tab}\n";
        var draft = DraftOf(body);

        Assert.Same(draft, ImportChordFilter.Apply(draft, true));
        Assert.Equal(body, draft.Document.Body);
    }
}
