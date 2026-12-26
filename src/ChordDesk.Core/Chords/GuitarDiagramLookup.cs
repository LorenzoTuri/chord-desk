using System.Collections.Concurrent;
using ChordDesk.Core.Songs;

namespace ChordDesk.Core.Chords;

/// <summary>
/// Offline voicing lookup: explicitly coded standard-tuning shapes for the
/// common chords first, then a bounded DFS over a 4-fret window per position
/// (0..9), each string muted, open or fretted inside the window. Requires
/// every chord tone, ≥max(3, tone count) sounded strings (power chords may
/// use 2), and the slash/root bass as the lowest *sounding* MIDI note — not
/// merely the first displayed string. Generated candidates rank fewer
/// internal mutes first, then fewer isolated strings, fuller grips, span and
/// position. Results are "suggested voicings" — no ergonomics or fingering
/// guarantee is implied. Unsupported chords return nothing rather than a
/// misleading diagram.
/// </summary>
public static class GuitarDiagramLookup
{
    public const int MaxVariations = 5;

    /// <summary>Suffix → chord tones (pitch-class offsets from the root).
    /// Exact-match list: ambiguous/rare spellings return false — deliberately
    /// unsupported rather than a misleading diagram.</summary>
    private static bool TryQualityTones(string quality, out int[] tones)
    {
        tones = quality.Trim() switch
        {
            "" or "maj" or "Maj" or "MAJ" or "major" or "Major" or "M" => new[] { 0, 4, 7 },
            "m" or "min" or "Min" or "MIN" or "minor" or "Minor" => new[] { 0, 3, 7 },
            "7" => new[] { 0, 4, 7, 10 },
            "m7" or "min7" or "Min7" => new[] { 0, 3, 7, 10 },
            "maj7" or "Maj7" or "MAJ7" or "M7" => new[] { 0, 4, 7, 11 },
            "sus2" or "Sus2" => new[] { 0, 2, 7 },
            "sus" or "sus4" or "Sus" or "Sus4" => new[] { 0, 5, 7 },
            "dim" or "Dim" or "°" => new[] { 0, 3, 6 },
            "dim7" or "Dim7" or "°7" => new[] { 0, 3, 6, 9 },
            "aug" or "Aug" or "+" or "+5" => new[] { 0, 4, 8 },
            "5" => new[] { 0, 7 },
            "add9" or "Add9" => new[] { 0, 4, 7, 2 },
            _ => Array.Empty<int>(),
        };
        return tones.Length > 0;
    }

    /// <summary>Hand-written standard-tuning shapes, low→high frets
    /// (-1 mute), keyed root-pc|tone-offsets. Every entry is still validated
    /// against the chord tones and bass before it is offered — an editing
    /// mistake degrades to generated shapes, never a wrong diagram.</summary>
    private static readonly Dictionary<string, int[][]> Curated = new()
    {
        // major triads
        ["0|0,4,7"] = new[] { new[] { -1, 3, 2, 0, 1, 0 }, new[] { -1, 3, 5, 5, 5, 3 } },   // C
        ["2|0,4,7"] = new[] { new[] { -1, -1, 0, 2, 3, 2 }, new[] { -1, 5, 7, 7, 7, 5 } }, // D
        ["4|0,4,7"] = new[] { new[] { 0, 2, 2, 1, 0, 0 }, new[] { -1, 7, 9, 9, 9, 7 } },   // E
        ["5|0,4,7"] = new[] { new[] { 1, 3, 3, 2, 1, 1 }, new[] { -1, -1, 3, 2, 1, 1 } },   // F
        ["7|0,4,7"] = new[] { new[] { 3, 2, 0, 0, 0, 3 }, new[] { 3, 5, 5, 4, 3, 3 } },    // G
        ["9|0,4,7"] = new[] { new[] { -1, 0, 2, 2, 2, 0 }, new[] { 5, 7, 7, 6, 5, 5 } },    // A
        ["11|0,4,7"] = new[] { new[] { -1, 2, 4, 4, 4, 2 } },                               // B
        // minor triads
        ["2|0,3,7"] = new[] { new[] { -1, -1, 0, 2, 3, 1 }, new[] { -1, 5, 7, 7, 6, 5 } }, // Dm
        ["4|0,3,7"] = new[] { new[] { 0, 2, 2, 0, 0, 0 }, new[] { -1, 7, 9, 9, 8, 7 } },   // Em
        ["5|0,3,7"] = new[] { new[] { 1, 3, 3, 1, 1, 1 } },                                // Fm
        ["9|0,3,7"] = new[] { new[] { -1, 0, 2, 2, 1, 0 }, new[] { 5, 7, 7, 5, 5, 5 } },   // Am
        ["11|0,3,7"] = new[] { new[] { -1, 2, 4, 4, 3, 2 } },                              // Bm
        // dominant sevenths
        ["0|0,4,7,10"] = new[] { new[] { -1, 3, 2, 3, 1, 0 } },                            // C7
        ["2|0,4,7,10"] = new[] { new[] { -1, -1, 0, 2, 1, 2 }, new[] { -1, 5, 7, 5, 7, 5 } }, // D7
        ["4|0,4,7,10"] = new[] { new[] { 0, 2, 0, 1, 0, 0 }, new[] { 0, 2, 2, 1, 3, 0 } }, // E7
        ["5|0,4,7,10"] = new[] { new[] { 1, 3, 1, 2, 1, 1 } },                             // F7
        ["7|0,4,7,10"] = new[] { new[] { 3, 2, 0, 0, 0, 1 }, new[] { 3, 5, 3, 4, 3, 3 } }, // G7
        ["9|0,4,7,10"] = new[] { new[] { -1, 0, 2, 0, 2, 0 }, new[] { 5, 7, 5, 6, 5, 5 } }, // A7
        ["11|0,4,7,10"] = new[] { new[] { -1, 2, 1, 2, 0, 2 } },                           // B7
        // minor sevenths
        ["0|0,3,7,10"] = new[] { new[] { -1, 3, 5, 3, 4, 3 } },                            // Cm7
        ["2|0,3,7,10"] = new[] { new[] { -1, -1, 0, 2, 1, 1 } },                           // Dm7
        ["4|0,3,7,10"] = new[] { new[] { 0, 2, 0, 0, 0, 0 }, new[] { 0, 2, 2, 0, 3, 0 } }, // Em7
        ["9|0,3,7,10"] = new[] { new[] { -1, 0, 2, 0, 1, 0 }, new[] { 5, 7, 5, 5, 5, 5 } }, // Am7
        ["11|0,3,7,10"] = new[] { new[] { -1, 2, 0, 2, 0, 2 }, new[] { -1, 2, 4, 2, 3, 2 } }, // Bm7
        // major sevenths
        ["0|0,4,7,11"] = new[] { new[] { -1, 3, 2, 0, 0, 0 } },                            // Cmaj7
        ["2|0,4,7,11"] = new[] { new[] { -1, -1, 0, 2, 2, 2 } },                           // Dmaj7
        ["4|0,4,7,11"] = new[] { new[] { 0, 2, 1, 1, 0, 0 }, new[] { 0, 2, 2, 1, 2, 0 } }, // Emaj7
        ["5|0,4,7,11"] = new[] { new[] { -1, -1, 3, 2, 1, 0 }, new[] { 1, 3, 2, 2, 1, 1 } }, // Fmaj7
        ["7|0,4,7,11"] = new[] { new[] { 3, 2, 0, 0, 0, 2 }, new[] { 3, 5, 4, 4, 3, 3 } }, // Gmaj7
        ["9|0,4,7,11"] = new[] { new[] { -1, 0, 2, 1, 2, 0 }, new[] { 5, 7, 6, 6, 5, 5 } }, // Amaj7
    };

    private const int MaxCached = 512;
    private const int KeepPerWindow = 4;
    private static readonly ConcurrentDictionary<string, GuitarVoicing[]> Cache = new();

    /// <summary>Preferred voicing for <paramref name="chord"/> in
    /// <paramref name="tuning"/>, or null when unsupported.</summary>
    public static GuitarVoicing? Find(string chord, GuitarTuning tuning) =>
        FindVariations(chord, tuning) is { Count: > 0 } list ? list[0] : null;

    /// <summary>Up to <see cref="MaxVariations"/> distinct voicings, best
    /// first. Standard tuning prefers the curated shapes; every shape —
    /// curated or generated — is validated against the chord tones and the
    /// required lowest-sounding bass before it is offered.</summary>
    public static IReadOnlyList<GuitarVoicing> FindVariations(string chord, GuitarTuning tuning)
    {
        ArgumentNullException.ThrowIfNull(tuning);
        if (string.IsNullOrWhiteSpace(chord) || tuning.OpenMidi.Count != 6)
            return Array.Empty<GuitarVoicing>();

        if (!ChordTransposer.TrySplit(chord.Trim(), out var rootPc, out var quality, out var bassPc))
            return Array.Empty<GuitarVoicing>();
        if (!TryQualityTones(quality, out var toneOffsets))
            return Array.Empty<GuitarVoicing>();

        var tonesKey = string.Join(",", toneOffsets.OrderBy(o => o));
        var key = $"v|{rootPc}|{tonesKey}|{bassPc?.ToString() ?? ""}|{tuning.Id}";
        if (Cache.TryGetValue(key, out var hit))
            return hit;

        var tones = toneOffsets.Select(o => (rootPc + o) % 12).ToHashSet();
        var requiredBass = bassPc ?? rootPc;
        var minSounded = toneOffsets.OrderBy(o => o).SequenceEqual(new[] { 0, 7 })
            ? 2
            : Math.Max(3, tones.Count);

        var results = new List<GuitarVoicing>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Curated shapes only apply literally in standard tuning with a
        // root-position bass; inversions and other tunings are generated.
        if (IsStandard(tuning.OpenMidi) && requiredBass == rootPc
            && Curated.TryGetValue($"{rootPc}|{tonesKey}", out var shapes))
        {
            foreach (var shape in shapes)
            {
                if (shape.Length != 6 || results.Count >= MaxVariations)
                    continue;
                if (Validate(tuning.OpenMidi, shape, tones, requiredBass, minSounded)
                    && seen.Add(TupleKey(shape)))
                    results.Add(new GuitarVoicing(shape.ToArray()));
            }
        }

        foreach (var voicing in Generate(tuning.OpenMidi, tones, requiredBass, minSounded))
        {
            if (results.Count >= MaxVariations)
                break;
            if (seen.Add(TupleKey(voicing.Frets)))
                results.Add(voicing);
        }

        var list = results.ToArray();
        if (Cache.Count >= MaxCached)
            Cache.Clear(); // bounded memoization — entries are cheap to rebuild
        Cache[key] = list;
        return list;
    }

    private static bool IsStandard(IReadOnlyList<int> open) =>
        open.SequenceEqual(GuitarTuning.Standard.OpenMidi);

    private static string TupleKey(IReadOnlyList<int> frets) => string.Join(',', frets);

    /// <summary>A shape is offerable only when it sounds every chord tone,
    /// enough strings, and the required bass as its lowest note.</summary>
    private static bool Validate(IReadOnlyList<int> open, IReadOnlyList<int> frets,
        HashSet<int> tones, int bassPc, int minSounded)
    {
        var present = new HashSet<int>();
        var lowestMidi = int.MaxValue;
        var lowestPc = -1;
        var sounded = 0;
        for (var i = 0; i < 6; i++)
        {
            if (frets[i] < 0)
                continue;
            sounded++;
            var midi = open[i] + frets[i];
            present.Add(midi % 12);
            if (midi < lowestMidi) { lowestMidi = midi; lowestPc = midi % 12; }
        }
        return sounded >= minSounded && tones.IsSubsetOf(present) && lowestPc == bassPc;
    }

    /// <summary>Enumerate (window × per-string option) combinations, keep the
    /// best <see cref="KeepPerWindow"/> per window, then merge + rank. Rank:
    /// internal mutes, isolated strings, thin grips, span, window, total
    /// mutes, fewest opens.</summary>
    private static List<GuitarVoicing> Generate(IReadOnlyList<int> open, HashSet<int> tones, int bassPc, int minSounded)
    {
        var collected = new List<(int[] Frets, RankKey Key)>();
        var frets = new int[6];

        for (var w = 0; w <= 9; w++)
        {
            var lo = w == 0 ? 1 : w;
            var hi = w == 0 ? 3 : w + 3; // 4-fret window (open position = frets 1–3)

            var options = new List<int>[6];
            for (var s = 0; s < 6; s++)
            {
                var list = new List<int> { -1 };
                if (tones.Contains(open[s] % 12))
                    list.Add(0);
                for (var f = lo; f <= hi; f++)
                    if (tones.Contains((open[s] + f) % 12))
                        list.Add(f);
                options[s] = list;
            }

            var windowBest = new List<(int[] Frets, RankKey Key)>();
            var present = new HashSet<int>();

            void Dfs(int s)
            {
                if (s == 6)
                {
                    var sounded = frets.Count(f => f >= 0);
                    if (sounded < minSounded || !tones.IsSubsetOf(present))
                        return;
                    if (frets.Count(f => f > 0) > 4)
                        return;

                    var lowestMidi = int.MaxValue;
                    var lowestPc = -1;
                    for (var i = 0; i < 6; i++)
                    {
                        if (frets[i] < 0) continue;
                        var midi = open[i] + frets[i];
                        if (midi < lowestMidi) { lowestMidi = midi; lowestPc = midi % 12; }
                    }
                    if (lowestPc != bassPc)
                        return;

                    // muted string wedged between sounded neighbours is the
                    // most awkward kind of gap — rank it first
                    var internalMutes = 0;
                    var isolated = 0;
                    for (var i = 0; i < 6; i++)
                    {
                        var below = false;
                        for (var j = i - 1; j >= 0 && !below; j--) below = frets[j] >= 0;
                        var above = false;
                        for (var j = i + 1; j < 6 && !above; j++) above = frets[j] >= 0;
                        if (frets[i] < 0)
                        {
                            if (below && above) internalMutes++;
                        }
                        else if (!(i > 0 && frets[i - 1] >= 0) && !(i < 5 && frets[i + 1] >= 0))
                        {
                            isolated++;
                        }
                    }

                    var fretted = frets.Where(f => f > 0).ToArray();
                    var span = fretted.Length > 0 ? fretted.Max() - fretted.Min() : 0;
                    var key = new RankKey(internalMutes, isolated, -sounded, span,
                        w, frets.Count(f => f < 0), -frets.Count(f => f == 0));
                    Insert(windowBest, (frets.ToArray(), key), KeepPerWindow);
                    return;
                }

                foreach (var f in options[s])
                {
                    frets[s] = f;
                    var added = f >= 0 && present.Add((open[s] + f) % 12);
                    Dfs(s + 1);
                    if (added) present.Remove((open[s] + f) % 12);
                }
            }
            Dfs(0);

            collected.AddRange(windowBest);
        }

        return collected
            .OrderBy(c => c.Key)
            .Select(c => new GuitarVoicing(c.Frets))
            .ToList();
    }

    private static void Insert(List<(int[] Frets, RankKey Key)> list, (int[] Frets, RankKey Key) item, int cap)
    {
        var idx = list.FindIndex(e => item.Key.CompareTo(e.Key) < 0);
        if (idx < 0)
        {
            if (list.Count < cap)
                list.Add(item);
        }
        else
        {
            list.Insert(idx, item);
            if (list.Count > cap)
                list.RemoveAt(list.Count - 1);
        }
    }

    private readonly record struct RankKey(
        int InternalMutes, int Isolated, int NegSounded, int Span,
        int Window, int Mutes, int NegOpens) : IComparable<RankKey>
    {
        public int CompareTo(RankKey other) =>
            InternalMutes != other.InternalMutes ? InternalMutes.CompareTo(other.InternalMutes)
            : Isolated != other.Isolated ? Isolated.CompareTo(other.Isolated)
            : NegSounded != other.NegSounded ? NegSounded.CompareTo(other.NegSounded)
            : Span != other.Span ? Span.CompareTo(other.Span)
            : Window != other.Window ? Window.CompareTo(other.Window)
            : Mutes != other.Mutes ? Mutes.CompareTo(other.Mutes)
            : NegOpens.CompareTo(other.NegOpens);
    }
}
