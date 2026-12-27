using System.Text.RegularExpressions;

namespace ChordDesk.Core.Songs;

/// <summary>
/// Reader-side chord transposition. Parses an English (A–G) or Italian
/// fixed-do (DO RE MI FA SOL LA SI) root with accidentals, keeps the chord
/// quality suffix verbatim, and transposes an optional slash-bass root too.
/// A zero offset or an unparseable token yields the source spelling unchanged.
/// </summary>
public static partial class ChordTransposer
{
    private static readonly string[] Sharps = { "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B" };
    private static readonly string[] Flats = { "C", "Db", "D", "Eb", "E", "F", "Gb", "G", "Ab", "A", "Bb", "B" };
    private static readonly string[] ItalianSharps = { "DO", "DO#", "RE", "RE#", "MI", "FA", "FA#", "SOL", "SOL#", "LA", "LA#", "SI" };
    private static readonly string[] ItalianFlats = { "DO", "REb", "RE", "MIb", "MI", "FA", "SOLb", "SOL", "LAb", "LA", "SIb", "SI" };

    private static readonly Dictionary<string, int> ItalianRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DO"] = 0,
        ["RE"] = 2,
        ["MI"] = 4,
        ["FA"] = 5,
        ["SOL"] = 7,
        ["LA"] = 9,
        ["SI"] = 11,
    };

    /// <summary>
    /// Try to transpose <paramref name="token"/> by <paramref name="semitones"/>.
    /// Returns false (with the source in <paramref name="result"/>) when the
    /// token is not a recognizable chord.
    /// </summary>
    public static bool TryTranspose(string token, int semitones, bool preferFlats, out string result)
    {
        result = token;
        if (string.IsNullOrWhiteSpace(token) || semitones == 0)
            return !string.IsNullOrWhiteSpace(token);

        var match = Chord().Match(token);
        if (!match.Success)
            return false;

        if (!TryParseRoot(match.Groups["root"].Value, match.Groups["acc"].Value, out var root))
            return false;

        var transposed = Respell(root + semitones, preferFlats) + match.Groups["quality"].Value;

        if (match.Groups["bass"].Success)
        {
            var bass = match.Groups["bass"].Value;
            var bassMatch = Bass().Match(bass);
            if (!bassMatch.Success || !TryParseRoot(bassMatch.Groups["root"].Value, bassMatch.Groups["acc"].Value, out var bassRoot))
                return false;
            transposed += "/" + Respell(bassRoot + semitones, preferFlats) + bassMatch.Groups["tail"].Value;
        }

        result = transposed;
        return true;
    }

    /// <summary>
    /// Display spelling for the reader: applies <paramref name="semitones"/>
    /// once, then spells the root and slash-bass in the requested naming.
    /// <see cref="ChordNaming.Original"/> keeps <see cref="TryTranspose"/>
    /// semantics (zero offset returns the token verbatim). Explicit namings
    /// only relabel tokens that parse under the strict bounded grammar —
    /// unknown text is returned unchanged, qualities are preserved verbatim
    /// (m/M case included). When the offset is zero the source accidental
    /// direction (sharp vs flat) is kept where the target naming allows it.
    /// </summary>
    public static string FormatDisplay(string token, int semitones, bool preferFlats, ChordNaming naming)
    {
        if (naming == ChordNaming.Original)
            return TryTranspose(token, semitones, preferFlats, out var original) ? original : token;
        if (!IsChordToken(token))
            return token;

        var match = Chord().Match(token.Trim());
        var flats = SourcePrefersFlats(match.Groups["acc"].Value) ?? preferFlats;
        var spelling = Spellings(naming, flats);
        var result = Spell(match.Groups["root"].Value, match.Groups["acc"].Value, semitones, spelling)
            + match.Groups["quality"].Value;

        if (match.Groups["bass"].Success)
        {
            var bass = Bass().Match(match.Groups["bass"].Value);
            var bassFlats = SourcePrefersFlats(bass.Groups["acc"].Value) ?? preferFlats;
            result += "/" + Spell(bass.Groups["root"].Value, bass.Groups["acc"].Value,
                semitones, Spellings(naming, bassFlats)) + bass.Groups["tail"].Value;
        }
        return result;
    }

    /// <summary>
    /// Display-only chord simplification: any recognizable chord collapses to
    /// its bare root (+ accidental + "m" for minor-family qualities). The
    /// source spelling is kept — Italian roots and written accidentals ride
    /// through unchanged. Not a chord → the token returns untouched. "M"
    /// (major) never becomes "m"; dim/ø/half-dim count as minor-family.
    /// </summary>
    public static string Simplify(string token)
    {
        if (!IsChordToken(token))
            return token;
        var match = Chord().Match(token);
        var q = match.Groups["quality"].Value;
        var minor = q.StartsWith("min", StringComparison.OrdinalIgnoreCase)
            || (q.StartsWith('m') && !q.StartsWith("maj", StringComparison.OrdinalIgnoreCase))
            || q.StartsWith("dim", StringComparison.OrdinalIgnoreCase)
            || q.StartsWith('°')
            || q.StartsWith('ø');
        return match.Groups["root"].Value + match.Groups["acc"].Value + (minor ? "m" : "");
    }

    /// <summary>Direction of the written accidental, when there is one —
    /// keeps "Bb" flat and "F#" sharp across a naming switch.</summary>
    private static bool? SourcePrefersFlats(string accidental) => accidental switch
    {
        "b" or "♭" or "es" or "bb" => true,
        "#" or "♯" or "is" or "##" => false,
        _ => null,
    };

    private static string[] Spellings(ChordNaming naming, bool preferFlats) =>
        naming == ChordNaming.Italian
            ? (preferFlats ? ItalianFlats : ItalianSharps)
            : (preferFlats ? Flats : Sharps);

    private static string Spell(string root, string accidental, int semitones, string[] spellings)
    {
        TryParseRoot(root, accidental, out var pc);
        return spellings[((pc + semitones) % 12 + 12) % 12];
    }

    /// <summary>
    /// Strict chord recognition (no transposition). Unlike
    /// <see cref="TryTranspose"/>, which preserves any token at a zero
    /// offset, this answers whether the token is actually a chord — used by
    /// the import parsers to detect chord rows and bracketed chords. The
    /// quality suffix is limited to a bounded grammar (m/M/maj/min, numeric
    /// extensions, +/-, dim/aug/sus/add/no/omit/alt and parenthesized
    /// alterations) so arbitrary words like "Dance" or "fields" never
    /// parse as chords.
    /// </summary>
    public static bool IsChordToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return false;

        var match = Chord().Match(token);
        if (!match.Success || !TryParseRoot(match.Groups["root"].Value, match.Groups["acc"].Value, out _))
            return false;

        if (!IsQuality(match.Groups["quality"].Value))
            return false;

        if (match.Groups["bass"].Success)
        {
            var bassMatch = Bass().Match(match.Groups["bass"].Value);
            if (!bassMatch.Success || !TryParseRoot(bassMatch.Groups["root"].Value, bassMatch.Groups["acc"].Value, out _))
                return false;
            if (!IsQuality(bassMatch.Groups["tail"].Value))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Split a chord token into pitch classes without transposing: root pc
    /// (0–11), the raw quality suffix, and the slash-bass pc when present.
    /// EN/IT roots and enharmonic spellings share the transposer's grammar;
    /// quality itself is not validated here (callers bound it).
    /// </summary>
    public static bool TrySplit(string token, out int rootPc, out string quality, out int? bassPc)
    {
        rootPc = 0;
        quality = string.Empty;
        bassPc = null;

        if (string.IsNullOrWhiteSpace(token))
            return false;
        var match = Chord().Match(token.Trim());
        if (!match.Success || !TryParseRoot(match.Groups["root"].Value, match.Groups["acc"].Value, out rootPc))
            return false;
        quality = match.Groups["quality"].Value;

        if (match.Groups["bass"].Success)
        {
            var bassMatch = Bass().Match(match.Groups["bass"].Value);
            if (!bassMatch.Success
                || !TryParseRoot(bassMatch.Groups["root"].Value, bassMatch.Groups["acc"].Value, out var bass))
                return false;
            bassPc = bass;
        }
        return true;
    }

    /// <summary>Bounded quality suffix: optional base marker, extension digits,
    /// modifiers and parenthesized alterations — the whole string must match.</summary>
    private static bool IsQuality(string quality) => Quality().IsMatch(quality);

    private static bool TryParseRoot(string root, string accidental, out int semitone)
    {
        semitone = 0;
        if (root.Length == 1 && root[0] is >= 'A' and <= 'G' or >= 'a' and <= 'g')
        {
            semitone = char.ToUpperInvariant(root[0]) switch
            {
                'C' => 0,
                'D' => 2,
                'E' => 4,
                'F' => 5,
                'G' => 7,
                'A' => 9,
                'B' => 11,
                _ => -1,
            };
        }
        else if (ItalianRoots.TryGetValue(root, out var italian))
        {
            semitone = italian;
        }
        else
        {
            return false;
        }

        semitone += AccidentalOffset(accidental);
        semitone = ((semitone % 12) + 12) % 12;
        return true;
    }

    private static int AccidentalOffset(string accidental) => accidental switch
    {
        "#" or "♯" or "is" => 1,
        "##" => 2,
        "b" or "♭" or "es" => -1,
        "bb" => -2,
        _ => 0,
    };

    private static string Respell(int semitone, bool preferFlats)
    {
        var n = ((semitone % 12) + 12) % 12;
        return (preferFlats ? Flats : Sharps)[n];
    }

    // Root: Italian fixed-do (longest first) or a single English letter.
    [GeneratedRegex(@"^(?<root>SOL|DO|RE|MI|FA|LA|SI|[A-Ga-g])(?<acc>##|bb|#|b|♯|♭|is|es)?(?<quality>[^/]*)(?:/(?<bass>.+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex Chord();

    [GeneratedRegex(@"^(?<root>SOL|DO|RE|MI|FA|LA|SI|[A-Ga-g])(?<acc>##|bb|#|b|♯|♭|is|es)?(?<tail>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex Bass();

    // Quality grammar: [base]? [digits]* [modifier]* [parenthesized]* — empty is
    // a plain major chord. Modifiers: suspensions, add/no/omit/alt, +/-, and
    // inline #/b alterations. Parens hold maj7, b9, #11-style alterations.
    [GeneratedRegex(@"^(?:(?:maj|min|m|M|dim|aug|ø|°|Δ)?\d*|sus[24]?)(?:sus[24]?|add\d*|no\d*|omit\d+|alt|[+\-]\d*|[#b♯♭]\d+|\d+)*(?:\((?:[#b♯♭]?\d+|maj|min|m|M|dim|aug|sus|add)+\))*$", RegexOptions.IgnoreCase)]
    private static partial Regex Quality();
}
