using ChordDesk.Core.Chords;

namespace ChordDesk.Tests;

public class GuitarScaleTests
{
    [Theory]
    [InlineData(GuitarScaleKind.Major, new[] { 0, 2, 4, 5, 7, 9, 11 })]
    [InlineData(GuitarScaleKind.NaturalMinor, new[] { 0, 2, 3, 5, 7, 8, 10 })]
    [InlineData(GuitarScaleKind.MajorPentatonic, new[] { 0, 2, 4, 7, 9 })]
    [InlineData(GuitarScaleKind.MinorPentatonic, new[] { 0, 3, 5, 7, 10 })]
    [InlineData(GuitarScaleKind.Blues, new[] { 0, 3, 5, 6, 7, 10 })]
    public void Intervals_match_the_scale_formula(GuitarScaleKind kind, int[] expected)
    {
        Assert.Equal(expected, GuitarScale.Intervals(kind));
    }

    [Fact]
    public void Intervals_are_not_writable_through_the_returned_list()
    {
        Assert.Throws<NotSupportedException>(() =>
            ((IList<int>)GuitarScale.Intervals(GuitarScaleKind.Major))[0] = 9);
    }

    [Fact]
    public void A_minor_pentatonic_on_the_low_E_string_hits_the_known_frets()
    {
        const int lowE = 40; // standard tuning, low-to-high OpenMidi[0]
        Assert.Equal(1, GuitarScale.DegreeAt(GuitarScaleKind.MinorPentatonic, 9, lowE, 5)); // A root
        Assert.Equal(2, GuitarScale.DegreeAt(GuitarScaleKind.MinorPentatonic, 9, lowE, 8)); // C, the b3
        Assert.Null(GuitarScale.DegreeAt(GuitarScaleKind.MinorPentatonic, 9, lowE, 6));    // A# not a member
    }

    [Fact]
    public void E_major_is_the_root_on_both_E_strings_and_open_notes()
    {
        var standard = GuitarTuning.Standard;
        Assert.Equal(1, GuitarScale.DegreeAt(GuitarScaleKind.Major, 4, standard.OpenMidi[0], 0)); // low E open
        Assert.Equal(1, GuitarScale.DegreeAt(GuitarScaleKind.Major, 4, standard.OpenMidi[5], 0)); // high e open
        Assert.Equal(1, GuitarScale.DegreeAt(GuitarScaleKind.Major, 4, standard.OpenMidi[5], 12));
    }

    [Fact]
    public void Blues_scale_reaches_the_flat_five_as_degree_four()
    {
        const int aString = 45; // open A; fret 6 = Eb, the b5 of an A blues
        Assert.Equal(4, GuitarScale.DegreeAt(GuitarScaleKind.Blues, 9, aString, 6));
    }

    [Fact]
    public void A_custom_tuning_works_through_its_open_midi_value()
    {
        // DADGAD low string is 38 — a D minor pentatonic root sits at fret 0
        // and degree 2 (F, interval 3) lands on fret 3
        Assert.Equal(1, GuitarScale.DegreeAt(GuitarScaleKind.MinorPentatonic, 2, 38, 0));
        Assert.Equal(2, GuitarScale.DegreeAt(GuitarScaleKind.MinorPentatonic, 2, 38, 3));
    }

    [Fact]
    public void Negative_frets_and_out_of_range_roots_are_rejected()
    {
        Assert.Null(GuitarScale.DegreeAt(GuitarScaleKind.Major, 0, 40, -1));
        Assert.Null(GuitarScale.DegreeAt(GuitarScaleKind.Major, -1, 40, 0));
        Assert.Null(GuitarScale.DegreeAt(GuitarScaleKind.Major, 12, 40, 0));
    }
}
