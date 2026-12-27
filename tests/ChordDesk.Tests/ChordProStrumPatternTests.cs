using ChordDesk.Core.Songs;

namespace ChordDesk.Tests;

/// <summary>
/// The one-bar strum-pattern builder: reading the labelled grid block,
/// round-tripping generated patterns across newline conventions, refusing
/// unsupported labelled grids, and never touching notation-literal text.
/// </summary>
public class ChordProStrumPatternTests
{
    private static StrumStroke[] Pattern(params StrumStroke[] strokes) => strokes;

    [Fact]
    public void Apply_on_an_empty_body_writes_the_standard_block()
    {
        var edit = ChordProStrumPattern.Apply(string.Empty,
            Pattern(StrumStroke.Down, StrumStroke.Rest, StrumStroke.Down, StrumStroke.Up,
                StrumStroke.Rest, StrumStroke.Up, StrumStroke.Down, StrumStroke.Up));

        Assert.Equal(
            "{start_of_grid shape=\"1x4\" label=\"Strumming pattern\"}\n"
            + "|s dn dn~up ~up dn~up |\n{end_of_grid}",
            edit.Text);
        Assert.Equal(edit.Text.Length, edit.CursorPosition); // caret after the block
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void Apply_prepends_below_the_metadata_using_the_bodys_newline(string nl)
    {
        var body = $"{{comment_italic: intro riff}}{nl}[C]first line{nl}";
        var edit = ChordProStrumPattern.Apply(body,
            Pattern(StrumStroke.Down, StrumStroke.Rest, StrumStroke.Rest, StrumStroke.Rest), nl);

        Assert.StartsWith(
            $"{{start_of_grid shape=\"1x2\" label=\"Strumming pattern\"}}{nl}"
            + $"|s dn . |{nl}{{end_of_grid}}{nl}{nl}", edit.Text);
        Assert.EndsWith(body, edit.Text); // existing content rides verbatim
        var read = ChordProStrumPattern.Read(edit.Text, out var unsupported);
        Assert.False(unsupported);
        Assert.Equal(Pattern(StrumStroke.Down, StrumStroke.Rest,
            StrumStroke.Rest, StrumStroke.Rest), read);
    }

    [Fact]
    public void Read_returns_null_without_a_labelled_grid()
    {
        Assert.Null(ChordProStrumPattern.Read("{title: x}\n\n[C]lyric\n", out var u1));
        Assert.False(u1);
        // an UNLABELLED grid — even one holding strum syntax — is not the
        // pattern slot and never blocks the builder
        Assert.Null(ChordProStrumPattern.Read(
            "{start_of_grid}\n|s dn dn |\n{end_of_grid}\n", out var u2));
        Assert.False(u2);
    }

    [Fact]
    public void Read_parses_aliases_blanks_and_the_upper_marker()
    {
        var read = ChordProStrumPattern.Read(
            "{start_of_grid shape=\"1x4\" label=\"Strumming pattern\"}\n"
            + "|S d ~u d~x . |\n{end_of_grid}\n", out var unsupported);

        Assert.False(unsupported);
        Assert.Equal(Pattern(
            StrumStroke.Down, StrumStroke.Rest,
            StrumStroke.Rest, StrumStroke.Up,
            StrumStroke.Down, StrumStroke.Mute,
            StrumStroke.Rest, StrumStroke.Rest), read);
    }

    [Theory]
    // the owned block in a shape the builder can't safely rewrite —
    // never duplicated, never normalized away
    [InlineData("{start_of_grid label=\"Strumming pattern\"}\n|s dn+ up |\n{end_of_grid}\n")] // accented — beyond the builder
    [InlineData("{start_of_grid label=\"Strumming pattern\"}\n|s dn up dn up |\n|s dn up dn up |\n{end_of_grid}\n")] // multi-row
    [InlineData("{start_of_grid label=\"Strumming pattern\"}\n|s dn up | after |s up dn |\n{end_of_grid}\n")] // two measures in one row
    [InlineData("{start_of_grid label=\"Strumming pattern\"}\n| S dn up |\n{end_of_grid}\n")] // marker not adjacent to the bar
    [InlineData("{start_of_grid label=\"Strumming pattern\"}\n\n{end_of_grid}\n")] // empty interior
    [InlineData("{start_of_grid shape=\"1x16\" label=\"Strumming pattern\"}\n|s d d d d d d d d d d d d d d d d |\n{end_of_grid}\n")] // 16 beats — beyond the builder
    [InlineData("{start_of_grid shape=\"1x16\" label=\"Strumming pattern\"}\n|s dn up dn up |\n{end_of_grid}\n")] // shape doesn't match the row
    [InlineData("{start_of_grid swing=\"1\" label=\"Strumming pattern\"}\n|s dn up dn up |\n{end_of_grid}\n")] // unknown attribute — left alone
    [InlineData("{start_of_grid: 2x4 Strumming pattern}\n|s dn up dn up |\n{end_of_grid}")] // legacy measure shape ≠ 1x beats
    [InlineData("{start_of_grid label=\"Strumming pattern\"}\n|s dn up dn up |\n")]
    public void A_labelled_grid_the_builder_cannot_parse_is_unsupported(string body)
    {
        Assert.Null(ChordProStrumPattern.Read(body, out var unsupported));
        Assert.True(unsupported);
        Assert.Throws<InvalidDataException>(() => ChordProStrumPattern.Apply(body,
            Pattern(StrumStroke.Down, StrumStroke.Rest, StrumStroke.Rest, StrumStroke.Rest)));
        Assert.Throws<InvalidDataException>(() => ChordProStrumPattern.Apply(body,
            Array.Empty<StrumStroke>()));
    }

    [Theory]
    // only an exact "Strumming pattern" label owns the builder slot —
    // other named grids, even strum-looking ones, stay untouched and a
    // fresh pattern lands ahead of them
    [InlineData("{start_of_grid label=\"Intro\"}\n|s dn dn |\n{end_of_grid}\n")]
    [InlineData("{start_of_grid: Intro}\n|s dn dn |\n{end_of_grid}\n")]
    [InlineData("{start_of_grid label=\"Strum\"}\n|s dn dn |\n{end_of_grid}\n")]
    [InlineData("{start_of_grid}\n|s dn dn |\n{end_of_grid}\n")]
    public void An_unrelated_labelled_grid_never_claims_the_slot(string body)
    {
        Assert.Null(ChordProStrumPattern.Read(body, out var unsupported));
        Assert.False(unsupported);

        var edit = ChordProStrumPattern.Apply(body,
            Pattern(StrumStroke.Down, StrumStroke.Rest, StrumStroke.Rest, StrumStroke.Rest));
        Assert.StartsWith("{start_of_grid shape=\"1x2\" label=\"Strumming pattern\"}", edit.Text);
        Assert.EndsWith(body, edit.Text); // the unrelated grid is verbatim
    }

    [Fact]
    public void The_owned_block_after_an_unrelated_grid_updates_in_place()
    {
        var body = "{start_of_grid label=\"Intro\"}\n| C . |\n{end_of_grid}\n\n"
            + "{start_of_grid shape=\"1x2\" label=\"Strumming pattern\"}\n|s dn . |\n{end_of_grid}\n"
            + "\n[C]verse\n";
        var edit = ChordProStrumPattern.Apply(body,
            Pattern(StrumStroke.Up, StrumStroke.Rest, StrumStroke.Down, StrumStroke.Rest));

        Assert.StartsWith("{start_of_grid label=\"Intro\"}", edit.Text); // untouched, first
        Assert.Equal(2, edit.Text.Split("{start_of_grid").Length - 1);  // still two grids
        Assert.Contains("|s up dn |", edit.Text);
        Assert.DoesNotContain("|s dn . |", edit.Text);
    }

    [Fact]
    public void Updating_an_upper_marker_grid_keeps_its_bars()
    {
        var body = "{start_of_grid shape=\"1x2\" label=\"Strumming pattern\"}\n|S dn . |\n{end_of_grid}\n";
        var edit = ChordProStrumPattern.Apply(body,
            Pattern(StrumStroke.Down, StrumStroke.Rest, StrumStroke.Up, StrumStroke.Rest));

        Assert.Contains("|S dn up |", edit.Text); // authored uppercase stays uppercase
        Assert.DoesNotContain("|s ", edit.Text);
    }

    [Fact]
    public void A_labelled_grid_inside_tab_is_literal_and_ignored()
    {
        var body = "{start_of_tab}\n{start_of_grid label=\"Strumming pattern\"}\n|s dn |\n{end_of_grid}\n{end_of_tab}\n";
        Assert.Null(ChordProStrumPattern.Read(body, out var unsupported));
        Assert.False(unsupported);

        var edit = ChordProStrumPattern.Apply(body,
            Pattern(StrumStroke.Down, StrumStroke.Rest, StrumStroke.Rest, StrumStroke.Rest));
        Assert.StartsWith("{start_of_grid", edit.Text, StringComparison.Ordinal);
        Assert.EndsWith(body, edit.Text); // the literal block is preserved verbatim
    }

    [Fact]
    public void Repeated_edits_replace_in_place_without_duplicating()
    {
        var first = ChordProStrumPattern.Apply("[C]lyric\n",
            Pattern(StrumStroke.Down, StrumStroke.Rest, StrumStroke.Down, StrumStroke.Rest));
        var second = ChordProStrumPattern.Apply(first.Text,
            Pattern(StrumStroke.Up, StrumStroke.Rest, StrumStroke.Up, StrumStroke.Rest));

        Assert.Equal(1, second.Text.Split("{start_of_grid").Length - 1);
        Assert.Contains("|s up up |", second.Text);
        Assert.DoesNotContain("|s dn dn |", second.Text);
        Assert.EndsWith("[C]lyric\n", second.Text);
        // deterministic: the same input produces the same block
        Assert.Equal(first.Text, ChordProStrumPattern.Apply("[C]lyric\n",
            Pattern(StrumStroke.Down, StrumStroke.Rest, StrumStroke.Down, StrumStroke.Rest)).Text);
    }

    [Fact]
    public void Remove_drops_the_block_and_its_blank_separator_only()
    {
        var withBlock = ChordProStrumPattern.Apply("[C]verse\n\n[G]chorus\n",
            Pattern(StrumStroke.Down, StrumStroke.Rest, StrumStroke.Rest, StrumStroke.Rest));

        var removed = ChordProStrumPattern.Apply(withBlock.Text, Array.Empty<StrumStroke>());
        Assert.Equal("[C]verse\n\n[G]chorus\n", removed.Text);
        // removing a second time is a no-op
        Assert.Equal(removed.Text,
            ChordProStrumPattern.Apply(removed.Text, Array.Empty<StrumStroke>()).Text);
    }

    [Fact]
    public void Remove_in_the_middle_keeps_surrounding_lines()
    {
        var body = "[C]top\n\n"
            + "{start_of_grid shape=\"1x2\" label=\"Strumming pattern\"}\n|s dn . |\n{end_of_grid}\n"
            + "\n[G]bottom\n";
        var removed = ChordProStrumPattern.Apply(body, Array.Empty<StrumStroke>());
        Assert.Equal("[C]top\n\n[G]bottom\n", removed.Text);
    }

    [Theory]
    [InlineData(2)]  // one beat — too few
    [InlineData(18)] // nine beats — too many
    [InlineData(3)]  // odd cell count
    public void Apply_rejects_an_out_of_range_stroke_count(int count)
    {
        Assert.Throws<ArgumentException>(() => ChordProStrumPattern.Apply("",
            new StrumStroke[count]));
    }

    [Fact]
    public void Apply_rejects_an_undefined_stroke_value()
    {
        Assert.Throws<ArgumentException>(() => ChordProStrumPattern.Apply("",
            Pattern((StrumStroke)99, StrumStroke.Rest, StrumStroke.Down, StrumStroke.Rest)));
    }

    [Fact]
    public void Offbeat_and_combined_cells_round_trip()
    {
        var strokes = Pattern(
            StrumStroke.Rest, StrumStroke.Up,    // ~up
            StrumStroke.Down, StrumStroke.Up,    // dn~up
            StrumStroke.Mute, StrumStroke.Rest,  // x
            StrumStroke.Rest, StrumStroke.Rest); // .
        var edit = ChordProStrumPattern.Apply("", strokes);
        Assert.Contains("|s ~up dn~up x . |", edit.Text);
        Assert.Equal(strokes, ChordProStrumPattern.Read(edit.Text, out var unsupported));
        Assert.False(unsupported);
    }

    [Fact]
    public void A_windows_cr_body_round_trips_through_every_step()
    {
        var strokes = Pattern(
            StrumStroke.Down, StrumStroke.Rest, StrumStroke.Rest, StrumStroke.Up,
            StrumStroke.Down, StrumStroke.Up, StrumStroke.Mute, StrumStroke.Rest);
        // WinUI's editor is CR-delimited — the insert must follow it
        var body = "[C]lyric\rline two\r";
        var edit = ChordProStrumPattern.Apply(body, strokes, "\r");
        Assert.Contains("|s dn ~up dn~up x |\r{end_of_grid}\r\r[C]lyric", edit.Text);
        Assert.DoesNotContain("\n", edit.Text); // no foreign LF slipped in
        Assert.Equal(strokes, ChordProStrumPattern.Read(edit.Text, out _));
    }
}
