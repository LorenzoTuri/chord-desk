namespace ChordDesk.Core.Chords;

/// <summary>The scale spellings the Tools fretboard can draw, as
/// semitone intervals above the root pitch class.</summary>
public enum GuitarScaleKind
{
    Major,
    NaturalMinor,
    MajorPentatonic,
    MinorPentatonic,
    Blues,
}

/// <summary>
/// Interval data and membership lookups for a guitar scale. Pure pitch
/// math — a fret position is "in the scale" when its pitch class is one
/// of the kind's intervals above the root, so any
/// <see cref="GuitarTuning.OpenMidi"/> value works without special-casing.
/// </summary>
public static class GuitarScale
{
    private static readonly int[] MajorIntervals = { 0, 2, 4, 5, 7, 9, 11 };
    private static readonly int[] NaturalMinorIntervals = { 0, 2, 3, 5, 7, 8, 10 };
    private static readonly int[] MajorPentatonicIntervals = { 0, 2, 4, 7, 9 };
    private static readonly int[] MinorPentatonicIntervals = { 0, 3, 5, 7, 10 };
    private static readonly int[] BluesIntervals = { 0, 3, 5, 6, 7, 10 };

    private static readonly IReadOnlyList<int> MajorReadonly = Array.AsReadOnly(MajorIntervals);
    private static readonly IReadOnlyList<int> NaturalMinorReadonly = Array.AsReadOnly(NaturalMinorIntervals);
    private static readonly IReadOnlyList<int> MajorPentatonicReadonly = Array.AsReadOnly(MajorPentatonicIntervals);
    private static readonly IReadOnlyList<int> MinorPentatonicReadonly = Array.AsReadOnly(MinorPentatonicIntervals);
    private static readonly IReadOnlyList<int> BluesReadonly = Array.AsReadOnly(BluesIntervals);

    /// <summary>Semitone intervals above the root, in ascending order —
    /// the one-based index is the scale degree.</summary>
    public static IReadOnlyList<int> Intervals(GuitarScaleKind kind) => kind switch
    {
        GuitarScaleKind.Major => MajorReadonly,
        GuitarScaleKind.NaturalMinor => NaturalMinorReadonly,
        GuitarScaleKind.MajorPentatonic => MajorPentatonicReadonly,
        GuitarScaleKind.MinorPentatonic => MinorPentatonicReadonly,
        GuitarScaleKind.Blues => BluesReadonly,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>The one-based scale degree sounding at
    /// (<paramref name="openMidi"/> + <paramref name="fret"/>), or null
    /// when that pitch class is not a member of the scale. The caller
    /// supplies the open-string MIDI note so custom tunings need no
    /// special handling.</summary>
    public static int? DegreeAt(GuitarScaleKind kind, int rootPitchClass, int openMidi, int fret)
    {
        if (fret < 0 || rootPitchClass is < 0 or > 11)
            return null;
        var relative = ((openMidi + fret - rootPitchClass) % 12 + 12) % 12;
        var intervals = Intervals(kind);
        for (var i = 0; i < intervals.Count; i++)
            if (intervals[i] == relative)
                return i + 1;
        return null;
    }
}
