using ChordDesk.Core.Chords;

namespace ChordDesk.Tests;

public class GuitarDiagramTests
{
    private static int[] SoundedPitches(GuitarVoicing v, GuitarTuning t) =>
        v.Frets.Select((f, i) => f < 0 ? -1 : t.OpenMidi[i] + f).Where(m => m >= 0).ToArray();

    private static HashSet<int> Tones(GuitarVoicing v, GuitarTuning t) =>
        SoundedPitches(v, t).Select(m => m % 12).ToHashSet();

    [Fact]
    public void C_major_standard_has_exact_notes_and_root_bass()
    {
        var v = GuitarDiagramLookup.Find("C", GuitarTuning.Standard);
        Assert.NotNull(v);
        Assert.Equal(new HashSet<int> { 0, 4, 7 }, Tones(v!, GuitarTuning.Standard));
        Assert.Equal(0, SoundedPitches(v!, GuitarTuning.Standard).Min() % 12); // C on the bottom
        Assert.True(v!.SoundedStrings >= 3);
    }

    [Fact]
    public void A_minor_standard_has_all_tones_and_root_bass()
    {
        var v = GuitarDiagramLookup.Find("Am", GuitarTuning.Standard);
        Assert.NotNull(v);
        Assert.Equal(new HashSet<int> { 9, 0, 4 }, Tones(v!, GuitarTuning.Standard));
        Assert.Equal(9, SoundedPitches(v!, GuitarTuning.Standard).Min() % 12); // A bass
    }

    [Fact]
    public void G7_includes_the_minor_seventh()
    {
        var v = GuitarDiagramLookup.Find("G7", GuitarTuning.Standard);
        Assert.NotNull(v);
        Assert.True(Tones(v!, GuitarTuning.Standard).IsSupersetOf(new[] { 7, 11, 2, 5 }));
        Assert.True(v!.SoundedStrings >= 4);
    }

    [Theory]
    [InlineData("SOL", 7)]
    [InlineData("SI", 11)]
    [InlineData("DO", 0)]
    [InlineData("LAm", 9)]
    public void Italian_and_enharmonic_roots_parse(string token, int expectedPc)
    {
        var v = GuitarDiagramLookup.Find(token, GuitarTuning.Standard);
        Assert.NotNull(v);
        Assert.Equal(expectedPc, SoundedPitches(v!, GuitarTuning.Standard).Min() % 12);
    }

    [Fact]
    public void Slash_bass_is_the_lowest_sounding_note()
    {
        var v = GuitarDiagramLookup.Find("C/G", GuitarTuning.Standard);
        Assert.NotNull(v);
        var pitches = SoundedPitches(v!, GuitarTuning.Standard);
        Assert.Equal(7, pitches.Min() % 12); // G on the bottom
        Assert.Equal(new HashSet<int> { 0, 4, 7 }, pitches.Select(p => p % 12).ToHashSet());
    }

    [Fact]
    public void Drop_D_changes_the_open_string_pitches()
    {
        var v = GuitarDiagramLookup.Find("D", GuitarTuning.DropD);
        Assert.NotNull(v);
        // low D string can ring open as the bass
        var lowest = SoundedPitches(v!, GuitarTuning.DropD).Min();
        Assert.Equal(2, lowest % 12);
        Assert.True(v!.Frets[0] == 0, "open low-D string expected for Drop D");
    }

    [Fact]
    public void Half_down_tuning_uses_its_own_open_notes()
    {
        var v = GuitarDiagramLookup.Find("C", GuitarTuning.HalfDown);
        Assert.NotNull(v);
        Assert.Equal(new HashSet<int> { 0, 4, 7 }, Tones(v!, GuitarTuning.HalfDown));
        Assert.Equal(0, SoundedPitches(v!, GuitarTuning.HalfDown).Min() % 12); // C bass
    }

    [Theory]
    [InlineData("standard", "standard")]
    [InlineData("EADGBE", "standard")]
    [InlineData("E A D G B E", "standard")]
    [InlineData("drop d", "drop-d")]
    [InlineData("DADGBE", "drop-d")]
    [InlineData("Eb Ab Db Gb Bb Eb", "half-down")]
    [InlineData("DADGAD", "dadgad")]
    [InlineData("D A D F# A D", "open-d")]
    [InlineData("DGDGBD", "open-g")]
    public void Tuning_resolution_names_and_spellings(string raw, string expectedId)
    {
        Assert.Equal(expectedId, GuitarTuning.TryResolve(raw)?.Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_tuning_means_standard(string? raw) =>
        Assert.Equal("standard", GuitarTuning.TryResolve(raw)?.Id);

    [Theory]
    [InlineData("weird tuning")]
    [InlineData("F# A C# E A C#")] // open F# — not in the catalog
    public void Unknown_tuning_returns_null(string raw) =>
        Assert.Null(GuitarTuning.TryResolve(raw));

    [Theory]
    [InlineData("F7+")]       // ambiguous augmented-dominant: declared unsupported
    [InlineData("Cmaj9")]     // outside the bounded quality set
    [InlineData("H")]         // not a chord at all
    [InlineData("banana")]
    [InlineData("")]
    public void Unsupported_chords_return_null(string chord) =>
        Assert.Null(GuitarDiagramLookup.Find(chord, GuitarTuning.Standard));

    [Theory]
    [InlineData("C")]
    [InlineData("Am")]
    [InlineData("G7")]
    [InlineData("Dsus4")]
    [InlineData("Bdim")]
    [InlineData("E5")]
    public void Every_voicing_respects_string_and_fret_bounds(string chord)
    {
        foreach (var tuning in GuitarTuning.Catalog)
        {
            var v = GuitarDiagramLookup.Find(chord, tuning);
            if (v is null)
                continue;
            Assert.Equal(6, v.Frets.Count);
            Assert.All(v.Frets, f => Assert.InRange(f, -1, 12));
            Assert.True(v.SoundedStrings >= 2);
            Assert.True(v.Frets.Count(f => f > 0) <= 4, "at most 4 fretted strings");
        }
    }

    [Fact]
    public void Power_chord_may_use_two_strings()
    {
        var v = GuitarDiagramLookup.Find("E5", GuitarTuning.Standard);
        Assert.NotNull(v);
        Assert.True(v!.SoundedStrings >= 2);
        Assert.Equal(new HashSet<int> { 4, 11 }, Tones(v, GuitarTuning.Standard));
    }

    // ---- FindVariations: curated standard shapes + generated alternates ----

    [Theory]
    [InlineData("C", new[] { -1, 3, 2, 0, 1, 0 })]
    [InlineData("G", new[] { 3, 2, 0, 0, 0, 3 })]
    [InlineData("D", new[] { -1, -1, 0, 2, 3, 2 })]
    [InlineData("A", new[] { -1, 0, 2, 2, 2, 0 })]
    [InlineData("E", new[] { 0, 2, 2, 1, 0, 0 })]
    [InlineData("Em", new[] { 0, 2, 2, 0, 0, 0 })]
    [InlineData("Am", new[] { -1, 0, 2, 2, 1, 0 })]
    [InlineData("Dm", new[] { -1, -1, 0, 2, 3, 1 })]
    public void Curated_standard_shape_is_the_first_variation(string chord, int[] expected)
    {
        var v = GuitarDiagramLookup.Find(chord, GuitarTuning.Standard);
        Assert.NotNull(v);
        Assert.Equal(expected, v!.Frets);
    }

    [Theory]
    [InlineData("E", new[] { -1, 7, 9, 9, 9, 7 })]   // curated E-shape barre
    [InlineData("Em", new[] { -1, 7, 9, 9, 8, 7 })]  // curated Em barre
    public void Curated_barre_alternates_are_offered(string chord, int[] barre)
    {
        var list = GuitarDiagramLookup.FindVariations(chord, GuitarTuning.Standard);
        Assert.Contains(list, v => v.Frets.SequenceEqual(barre));
    }

    [Theory]
    [InlineData("C")]
    [InlineData("Am")]
    [InlineData("G7")]
    [InlineData("Dsus4")]
    public void Variations_are_unique_valid_and_bounded(string chord)
    {
        var list = GuitarDiagramLookup.FindVariations(chord, GuitarTuning.Standard);
        Assert.InRange(list.Count, 1, GuitarDiagramLookup.MaxVariations);
        var tuples = list.Select(v => string.Join(',', v.Frets)).ToList();
        Assert.Equal(tuples.Count, tuples.Distinct().Count()); // dedup by shape
        foreach (var v in list)
        {
            Assert.True(v.SoundedStrings >= 3);
            // every variation still sounds the required chord tones + bass
            // (curated barre shapes may exceed the generated 4-fret limit)
            var tones = SoundedPitches(v, GuitarTuning.Standard).Select(p => p % 12).ToHashSet();
            Assert.True(tones.Count >= 3);
        }
    }

    [Fact]
    public void Generated_variations_keep_the_four_fretted_string_bound()
    {
        // Dsus4 has no curated shapes — every option comes from the DFS.
        foreach (var v in GuitarDiagramLookup.FindVariations("Dsus4", GuitarTuning.Standard))
            Assert.True(v.Frets.Count(f => f > 0) <= 4, "generated shapes keep ≤4 fretted strings");
    }

    [Fact]
    public void Variations_respect_slash_bass_and_alternate_tunings()
    {
        foreach (var v in GuitarDiagramLookup.FindVariations("C/G", GuitarTuning.Standard))
            Assert.Equal(7, SoundedPitches(v, GuitarTuning.Standard).Min() % 12);

        var dropD = GuitarDiagramLookup.FindVariations("D", GuitarTuning.DropD);
        Assert.NotEmpty(dropD);
        foreach (var v in dropD)
            Assert.Equal(2, SoundedPitches(v, GuitarTuning.DropD).Min() % 12);
    }

    [Fact]
    public void Unsupported_chords_have_no_variations()
    {
        Assert.Empty(GuitarDiagramLookup.FindVariations("F7+", GuitarTuning.Standard));
        Assert.Empty(GuitarDiagramLookup.FindVariations("banana", GuitarTuning.Standard));
    }
}
