namespace ChordDesk.Core.Chords;

/// <summary>
/// A six-string guitar tuning, low to high, as open-string MIDI notes.
/// <see cref="TryResolve"/> accepts catalog ids, display names, aliases and
/// six-note spellings ("EADGBE", "Eb Ab Db Gb Bb Eb", "DADGAD"). Unknown or
/// ambiguous spellings return null — callers must not auto-guess a diagram.
/// </summary>
public sealed partial record GuitarTuning(string Id, string Name, IReadOnlyList<int> OpenMidi)
{
    public static readonly GuitarTuning Standard = new("standard", "Standard (E A D G B E)", new[] { 40, 45, 50, 55, 59, 64 });
    public static readonly GuitarTuning DropD = new("drop-d", "Drop D (D A D G B E)", new[] { 38, 45, 50, 55, 59, 64 });
    public static readonly GuitarTuning HalfDown = new("half-down", "Half-step down (Eb Ab Db Gb Bb Eb)", new[] { 39, 44, 49, 54, 58, 63 });
    public static readonly GuitarTuning Dadgad = new("dadgad", "DADGAD", new[] { 38, 45, 50, 55, 57, 62 });
    public static readonly GuitarTuning OpenD = new("open-d", "Open D (D A D F# A D)", new[] { 38, 45, 50, 54, 57, 62 });
    public static readonly GuitarTuning OpenG = new("open-g", "Open G (D G D G B D)", new[] { 38, 43, 50, 55, 59, 62 });

    public static readonly IReadOnlyList<GuitarTuning> Catalog =
        new[] { Standard, DropD, HalfDown, Dadgad, OpenD, OpenG };

    private static readonly Dictionary<string, GuitarTuning> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["standard"] = Standard,
        ["e"] = Standard,
        ["eb standard"] = HalfDown,
        ["drop d"] = DropD,
        ["drop-d"] = DropD,
        ["dropd"] = DropD,
        ["half step down"] = HalfDown,
        ["half-step down"] = HalfDown,
        ["half down"] = HalfDown,
        ["eb"] = HalfDown,
        ["half-down"] = HalfDown,
        ["dadgad"] = Dadgad,
        ["open d"] = OpenD,
        ["open-d"] = OpenD,
        ["open g"] = OpenG,
        ["open-g"] = OpenG,
    };

    /// <summary>Resolve a chart's tuning text to a catalog tuning. Null/blank
    /// means "no tuning declared" → Standard; unrecognized text → null.</summary>
    public static GuitarTuning? TryResolve(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Standard;
        var text = raw.Trim();

        if (Aliases.TryGetValue(text, out var named))
            return named;
        foreach (var t in Catalog)
            if (text.Equals(t.Id, StringComparison.OrdinalIgnoreCase) || text.Equals(t.Name, StringComparison.OrdinalIgnoreCase))
                return t;

        // Six-note spelling, e.g. "EADGBE", "E A D G B E", "Eb Ab Db Gb Bb Eb".
        var notes = NoteSpelling().Matches(text);
        if (notes.Count == 6)
        {
            var residue = NoteSpelling().Replace(text, " ").Trim();
            if (residue.Length == 0 || residue.All(c => c is ' ' or ',' or '-' or '(' or ')'))
            {
                var pcs = new List<int>();
                var ok = true;
                foreach (System.Text.RegularExpressions.Match m in notes)
                {
                    if (!TryNotePc(m.Value, out var pc)) { ok = false; break; }
                    pcs.Add(pc);
                }
                if (ok)
                    foreach (var t in Catalog)
                        if (t.OpenMidi.Select(o => o % 12).SequenceEqual(pcs))
                            return t;
            }
        }
        return null;
    }

    private static bool TryNotePc(string token, out int pc)
    {
        pc = token.Length > 0
            ? char.ToUpperInvariant(token[0]) switch
            {
                'C' => 0,
                'D' => 2,
                'E' => 4,
                'F' => 5,
                'G' => 7,
                'A' => 9,
                'B' => 11,
                _ => -1,
            }
            : -1;
        if (pc < 0)
            return false;
        foreach (var c in token[1..])
        {
            if (c is '#' or '♯') pc += 1;
            else if (c is 'b' or '♭') pc -= 1;
            else return false;
        }
        pc = ((pc % 12) + 12) % 12;
        return true;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"[A-Ga-g](?:#|b|♯|♭)?")]
    private static partial System.Text.RegularExpressions.Regex NoteSpelling();
}
