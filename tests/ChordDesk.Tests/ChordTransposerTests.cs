using ChordDesk.Core.Songs;

namespace ChordDesk.Tests;

public class ChordTransposerTests
{
    [Theory]
    [InlineData("C", 2, false, "D")]
    [InlineData("C", 2, true, "D")]
    [InlineData("A", 3, false, "C")]
    [InlineData("E", -1, false, "D#")]
    [InlineData("E", -1, true, "Eb")]
    [InlineData("F#", 1, false, "G")]
    [InlineData("B", 1, false, "C")]      // wraps the octave
    [InlineData("C", -1, true, "B")]
    [InlineData("F#m", 2, false, "G#m")]
    [InlineData("F#m", 2, true, "Abm")]
    public void English_roots_transpose(string token, int semitones, bool flats, string expected)
    {
        Assert.True(ChordTransposer.TryTranspose(token, semitones, flats, out var result));
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("DO", 2, "D")]
    [InlineData("RE", 2, "E")]
    [InlineData("MI", 1, "F")]
    [InlineData("FA", 7, "C")]
    [InlineData("SOL", -2, "F")]
    [InlineData("LA", 3, "C")]
    [InlineData("SI", 1, "C")]
    public void Italian_fixed_do_roots_transpose(string token, int semitones, string expected)
    {
        Assert.True(ChordTransposer.TryTranspose(token, semitones, false, out var result));
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("Bb", 1, "B")]
    [InlineData("C#", -1, "C")]
    [InlineData("Dbb", 1, "C#")]          // Dbb == C; +1 → C#
    [InlineData("Eb", 2, "F")]
    public void Accidentals_apply_before_shifting(string token, int semitones, string expected)
    {
        Assert.True(ChordTransposer.TryTranspose(token, semitones, false, out var result));
        Assert.Equal(expected, result);
    }

    [Fact]
    public void Quality_suffix_and_slash_bass_transpose_together()
    {
        Assert.True(ChordTransposer.TryTranspose("Cmaj7/G", 2, false, out var up));
        Assert.Equal("Dmaj7/A", up);

        Assert.True(ChordTransposer.TryTranspose("Am7/E", 3, false, out var am));
        Assert.Equal("Cm7/G", am);

        Assert.True(ChordTransposer.TryTranspose("C/E", 1, true, out var flats));
        Assert.Equal("Db/F", flats);
    }

    [Fact]
    public void Zero_offset_preserves_the_source_spelling_exactly()
    {
        Assert.True(ChordTransposer.TryTranspose("Bbbm7b5", 0, false, out var result));
        Assert.Equal("Bbbm7b5", result);
    }

    [Theory]
    [InlineData("not a chord")]
    [InlineData("N.C.")]
    [InlineData("H")]        // H is not an English root letter
    [InlineData("")]
    public void Unknown_tokens_fail_and_echo_the_source(string token)
    {
        var ok = ChordTransposer.TryTranspose(token, 4, false, out var result);
        Assert.False(ok);
        Assert.Equal(token, result);
    }

    [Fact]
    public void Whole_token_must_parse()
    {
        // "CXY" parses root C + suffix "XY" — suffixes pass through verbatim.
        Assert.True(ChordTransposer.TryTranspose("CXY", 2, false, out var result));
        Assert.Equal("DXY", result);
    }

    // ---- IsChordToken: the strict grammar used by the import parsers ----

    [Theory]
    [InlineData("C")]
    [InlineData("F#m")]
    [InlineData("Bbm7b5")]
    [InlineData("F7+")]
    [InlineData("DO7+")]
    [InlineData("Am7")]
    [InlineData("Cmaj7")]
    [InlineData("Amin")]
    [InlineData("Adim")]
    [InlineData("Aaug")]
    [InlineData("Esus4")]
    [InlineData("Gsus")]
    [InlineData("Cadd9")]
    [InlineData("Dno3")]
    [InlineData("Eomit5")]
    [InlineData("Galt")]
    [InlineData("C7(b9)")]
    [InlineData("Cm(maj7)")]
    [InlineData("C/G")]
    [InlineData("C/Bb")]
    [InlineData("Cmaj7/G")]
    [InlineData("SOL")]
    [InlineData("SI")]
    [InlineData("MIm")]
    public void Chord_tokens_recognized(string token)
    {
        Assert.True(ChordTransposer.IsChordToken(token), $"expected '{token}' to be a chord");
    }

    [Theory]
    [InlineData("Dance")]
    [InlineData("fields")]
    [InlineData("Bass")]
    [InlineData("Age")]
    [InlineData("Adds")]
    [InlineData("Abba")]      // parses "Abb" + stray 'a' → not a chord
    [InlineData("Fade")]
    [InlineData("C/banana")]  // slash bass must be a real root
    [InlineData("CXY")]       // permissive TryTranspose still takes it; IsChordToken does not
    [InlineData("H")]
    [InlineData("N.C.")]
    [InlineData("")]
    public void Lyric_words_are_not_chords(string token)
    {
        Assert.False(ChordTransposer.IsChordToken(token), $"expected '{token}' to be rejected");
    }

    // ---- FormatDisplay: naming switch + single transpose ----

    [Theory]
    [InlineData("C", 0, ChordNaming.Original, "C")]        // verbatim at zero
    [InlineData("Dance", 0, ChordNaming.Original, "Dance")] // unknown text preserved
    [InlineData("C", 2, ChordNaming.Original, "D")]        // same as TryTranspose
    [InlineData("DO", 0, ChordNaming.Original, "DO")]      // no relabel in Original
    public void FormatDisplay_original_matches_transpose_semantics(string token, int semis, ChordNaming naming, string expected)
    {
        Assert.Equal(expected, ChordTransposer.FormatDisplay(token, semis, false, naming));
    }

    [Theory]
    [InlineData("DO", "C")]
    [InlineData("REm", "Dm")]
    [InlineData("MIm", "Em")]   // lowercase m kept minor, not major
    [InlineData("SOL", "G")]
    [InlineData("SI", "B")]
    [InlineData("SOL/SI", "G/B")]
    [InlineData("LAm7", "Am7")]
    public void FormatDisplay_italian_to_english(string token, string expected)
    {
        Assert.Equal(expected, ChordTransposer.FormatDisplay(token, 0, false, ChordNaming.English));
    }

    [Theory]
    [InlineData("C", "DO")]
    [InlineData("Am", "LAm")]
    [InlineData("G7/B", "SOL7/SI")]
    [InlineData("F#m", "FA#m")]      // source sharp kept sharp
    [InlineData("Bbmaj7/Eb", "SIbmaj7/MIb")] // source flats kept flat
    [InlineData("EM", "MIM")]        // uppercase M kept major
    public void FormatDisplay_english_to_italian(string token, string expected)
    {
        Assert.Equal(expected, ChordTransposer.FormatDisplay(token, 0, false, ChordNaming.Italian));
    }

    [Theory]
    [InlineData("C", 2, ChordNaming.Italian, "RE")]
    [InlineData("DO", 2, ChordNaming.English, "D")]
    [InlineData("Eb", 1, ChordNaming.Italian, "MI")]
    [InlineData("Am", 3, ChordNaming.English, "Cm")]
    [InlineData("Bb", -1, ChordNaming.Italian, "LA")] // transposed: natural spelling
    public void FormatDisplay_transposes_once_then_spells(string token, int semis, ChordNaming naming, string expected)
    {
        Assert.Equal(expected, ChordTransposer.FormatDisplay(token, semis, false, naming));
    }

    [Theory]
    [InlineData("Dance")]
    [InlineData("N.C.")]
    [InlineData("H")]
    public void FormatDisplay_leaves_unknown_text_alone(string token)
    {
        Assert.Equal(token, ChordTransposer.FormatDisplay(token, 2, false, ChordNaming.English));
        Assert.Equal(token, ChordTransposer.FormatDisplay(token, 0, false, ChordNaming.Italian));
    }

    // ---- Simplify: display-only collapse to the bare root ----

    [Theory]
    [InlineData("C", "C")]
    [InlineData("Cmaj7", "C")]
    [InlineData("C7(b9)", "C")]
    [InlineData("Csus4", "C")]
    [InlineData("C/E", "C")]              // slash bass dropped
    [InlineData("EM", "E")]               // uppercase M is major, not minor
    [InlineData("Emaj7", "E")]
    [InlineData("Am7/G", "Am")]
    [InlineData("Amin", "Am")]
    [InlineData("Adim", "Am")]
    [InlineData("Cm(maj7)", "Cm")]
    [InlineData("F#m7b5", "F#m")]         // written accidental kept
    [InlineData("Bbm7", "Bbm")]
    [InlineData("DO7+", "DO")]            // Italian spelling kept
    [InlineData("MIm7", "MIm")]
    [InlineData("LAm9", "LAm")]
    [InlineData("SOL/SI", "SOL")]
    [InlineData("Dance", "Dance")]        // not a chord → untouched
    [InlineData("CXY", "CXY")]
    [InlineData("N.C.", "N.C.")]
    [InlineData("", "")]
    public void Simplify_collapses_to_bare_root(string token, string expected)
    {
        Assert.Equal(expected, ChordTransposer.Simplify(token));
    }
}
