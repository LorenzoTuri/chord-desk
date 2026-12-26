namespace ChordDesk.Core.Chords;

/// <summary>
/// A candidate voicing: fret per string, low to high (6th to 1st).
/// -1 = muted, 0 = open. No finger assignments are implied.
/// </summary>
public sealed record GuitarVoicing(IReadOnlyList<int> Frets)
{
    public int MinFret => Frets.Where(f => f > 0).DefaultIfEmpty(0).Min();
    public int MaxFret => Frets.Where(f => f > 0).DefaultIfEmpty(0).Max();
    public int SoundedStrings => Frets.Count(f => f >= 0);
    public int MutedStrings => Frets.Count(f => f < 0);
}
