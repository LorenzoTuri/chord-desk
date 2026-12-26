using System.Text;
using System.Text.RegularExpressions;
using ChordDesk.Core.Songs;

namespace ChordDesk.Core.Import;

/// <summary>
/// Offline paste/file conversion. Three shapes:
///  - ChordPro text ({title}/{meta} directives, inline [Am] chords) → parsed
///    through the codec so typed metadata and unknown headers survive.
///  - Aligned chord-over-lyrics text → converted via <see cref="AlignedSheetParser"/>.
///  - Anything else → plain-text draft at Review confidence with a warning.
/// Imports always produce a fresh <see cref="Guid"/> and are never written to
/// the library; the editor decides what the user saves. When the paste comes
/// from an ultimate-guitar.com page (provenance URL), a source-aware cleanup
/// strips known page chrome and picks up clearly labeled playing metadata —
/// the terms still require the user to paste; there is no fetch fallback.
/// </summary>
public static partial class PasteSheetImporter
{
    /// <summary>Import a pasted block of text (any supported shape).</summary>
    public static ImportOutcome Parse(string text, Uri? provenance = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new ImportOutcome(null, "Nothing to import — the pasted text is empty.");

        var warnings = new List<string>();
        var provenanceMap = new Dictionary<string, string>();
        if (provenance is not null)
            provenanceMap["source_url"] = provenance.ToString();

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var claimed = new ClaimedMetadata { SourceUrl = provenance?.ToString() };

        if (IsUltimateGuitar(provenance))
        {
            normalized = CleanUltimateGuitarPaste(normalized, claimed, warnings);
            provenanceMap["adapter"] = "ultimate-guitar-paste";
        }

        var draft = Convert(normalized, claimed, warnings, provenanceMap);
        return new ImportOutcome(draft, null);
    }

    /// <summary>Mutable bag for metadata claimed from clearly labeled paste lines.</summary>
    private sealed class ClaimedMetadata
    {
        public string? Title;
        public string? Artist;
        public string? Key;
        public string? Tuning;
        public string? Tempo;
        public int? Capo;
        public string? SourceUrl;
    }

    /// <summary>Import a .cho/.chopro/.pro/.crd file's text.</summary>
    public static ImportDraft FromChordPro(string text, string filename) =>
        FromChordPro(text, filename, out _);

    /// <summary>Same conversion, also reporting the id the file itself
    /// claimed — companion sidecar matching keys off it, never off the
    /// fresh draft id.</summary>
    internal static ImportDraft FromChordPro(string text, string filename, out Guid originalId)
    {
        var warnings = new List<string>();
        var doc = ChordProCodec.Parse(text, filename);
        originalId = doc.Id;
        // Imports always get a fresh identity: the file may be a copy or an
        // arrangement of a sheet that already exists in the library.
        doc = doc with { Id = Guid.NewGuid() };

        var provenance = new Dictionary<string, string> { ["file"] = filename };
        var confidence = ImportConfidence.High;
        if (string.IsNullOrWhiteSpace(doc.Metadata.Title))
        {
            confidence = ImportConfidence.Review;
            warnings.Add("The file has no title — set one before saving.");
        }

        return new ImportDraft(doc, confidence, warnings, provenance);
    }

    /// <summary>Count inline [X] tokens that parse as real chords — used by extractors too.</summary>
    public static int CountBracketedChords(string text) =>
        ChordToken().Matches(text).Count(m => ChordTransposer.IsChordToken(m.Groups[1].Value));

    // ---- shape detection ---------------------------------------------------

    private static ImportDraft Convert(
        string text,
        ClaimedMetadata claimed,
        List<string> warnings,
        Dictionary<string, string> provenance)
    {
        var hasDirectives = DirectiveLine().IsMatch(text);
        var bracketedChords = CountBracketedChords(text);
        var chordRows = text.Split('\n').Count(AlignedSheetParser.IsChordRow);

        if (chordRows > 0)
        {
            // Any aligned chord rows need conversion — the pure ChordPro
            // branch is only for pastes that are already fully bracketed.
            // Header directives/metadata still come from the codec; the body
            // (including mixed inline [Am] lines and {section:} directives)
            // is converted in place.
            SongMetadata? parsedMeta = null;
            IReadOnlyList<string> unknown = Array.Empty<string>();
            var body = text;
            try
            {
                var parsed = ChordProCodec.Parse(text, "pasted.cho");
                parsedMeta = parsed.Metadata;
                body = parsed.Body;
                unknown = parsed.UnknownHeader;
            }
            catch (InvalidDataException)
            {
                warnings.Add("Header directives were not understood — converted the paste as plain aligned text.");
            }

            var convertedBody = AlignedSheetParser.ToChordProBody(body, warnings);
            var doc2 = new SongDocument(Guid.NewGuid(), MergeMetadata(parsedMeta, claimed), convertedBody, unknown);
            warnings.Add("Aligned chord-over-lyrics text was converted — check chord placement before saving.");
            if (string.IsNullOrWhiteSpace(doc2.Metadata.Title))
                warnings.Add("No title was detected — set one before saving.");
            return new ImportDraft(doc2, ImportConfidence.Review, warnings, provenance);
        }

        if (hasDirectives || bracketedChords > 0)
        {
            // Parse through the codec: typed metadata + preserved unknown
            // headers + verbatim body (already bracketed).
            var doc = ChordProCodec.Parse(text, "pasted.cho") with { Id = Guid.NewGuid() };
            doc = doc with { Metadata = MergeMetadata(doc.Metadata, claimed) };
            var confidence = ImportConfidence.High;
            if (string.IsNullOrWhiteSpace(doc.Metadata.Title))
            {
                confidence = ImportConfidence.Review;
                warnings.Add("No title was detected — set one before saving.");
            }
            if (bracketedChords == 0)
                warnings.Add("No chords were detected in the pasted text.");
            return new ImportDraft(doc, confidence, warnings, provenance);
        }

        var plain = new SongDocument(Guid.NewGuid(), MergeMetadata(null, claimed), text, Array.Empty<string>());
        warnings.Add("No chords detected — imported as plain lyrics; add [Chord] markers in the editor.");
        return new ImportDraft(plain, ImportConfidence.Review, warnings, provenance);
    }

    private static SongMetadata MergeMetadata(SongMetadata? parsed, ClaimedMetadata claimed) =>
        // Record-with keeps duration, custom fields and legacy credits/lists
        // automatically; only fields the source page may claim are filled in.
        (parsed ?? new SongMetadata()) with
        {
            Title = parsed?.Title ?? claimed.Title,
            Artist = parsed?.Artist ?? claimed.Artist,
            Key = parsed?.Key ?? claimed.Key,
            Capo = parsed?.Capo ?? claimed.Capo,
            Tuning = parsed?.Tuning ?? claimed.Tuning,
            Tempo = parsed?.Tempo ?? claimed.Tempo,
            SourceUrl = parsed?.SourceUrl ?? claimed.SourceUrl,
        };

    // ---- Ultimate Guitar paste cleanup -------------------------------------

    public static bool IsUltimateGuitar(Uri? uri) =>
        uri is not null && uri.IsAbsoluteUri && IsUltimateGuitarHost(uri.Host);

    /// <summary>ASCII lowercase host with the trailing root dot removed.</summary>
    private static string NormalizeHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return string.Empty;
        try
        {
            host = new System.Globalization.IdnMapping().GetAscii(host.TrimEnd('.'));
        }
        catch (ArgumentException)
        {
            host = host.TrimEnd('.');
        }
        return host.ToLowerInvariant();
    }

    public static bool IsUltimateGuitarHost(string host)
    {
        host = NormalizeHost(host);
        return host == "ultimate-guitar.com" || host.EndsWith(".ultimate-guitar.com", StringComparison.Ordinal);
    }

    /// <summary>
    /// Strip known UG page chrome and pick up clearly labeled playing metadata
    /// (Capo:/Key:/Tuning:/Tempo:/BPM:) from pasted text the user has rights to
    /// use. Only labels are trusted — no inferred fields.
    /// </summary>
    private static string CleanUltimateGuitarPaste(string text, ClaimedMetadata claimed, IList<string> warnings)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var raw in text.Split('\n'))
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                sb.AppendLine();
                continue;
            }

            if (UgChrome().IsMatch(trimmed))
                continue;

            var labeled = UgLabel().Match(trimmed);
            if (labeled.Success)
            {
                var key = labeled.Groups[1].Value.ToLowerInvariant();
                var value = labeled.Groups[2].Value.Trim();
                switch (key)
                {
                    case "capo":
                        if (int.TryParse(new string(value.TakeWhile(char.IsDigit).ToArray()), out var capo))
                            claimed.Capo ??= capo;
                        break;
                    case "key":
                        claimed.Key ??= value;
                        break;
                    case "tuning":
                        claimed.Tuning ??= value;
                        break;
                    case "tempo":
                    case "bpm":
                        claimed.Tempo ??= value;
                        break;
                    case "artist":
                        claimed.Artist ??= value;
                        break;
                    case "title":
                    case "song":
                        claimed.Title ??= value;
                        break;
                    default:
                        sb.AppendLine(raw);
                        break;
                }
                continue;
            }

            // UG markup: "[ch]Am[/ch]" → [Am] only for real chords (a bogus
            // inner word loses the brackets rather than faking a chord) and
            // "[tab]…[/tab]" wrappers are stripped outright. Tag-only lines
            // (a bare [tab] row) disappear with the wrapper.
            if (trimmed.Contains("[ch]", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("[/ch]", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("[tab]", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("[/tab]", StringComparison.OrdinalIgnoreCase))
            {
                var line = UgChord().Replace(raw, m =>
                    ChordTransposer.IsChordToken(m.Groups[1].Value)
                        ? $"[{m.Groups[1].Value}]"
                        : m.Groups[1].Value);
                line = UgTag().Replace(line, string.Empty);
                if (line.Trim().Length == 0)
                    continue;
                sb.AppendLine(line);
                continue;
            }

            sb.AppendLine(raw);
        }

        return sb.ToString();
    }

    [GeneratedRegex(@"\{[A-Za-z_][A-Za-z0-9_]*\s*(?::[^}]*)?\}", RegexOptions.Multiline)]
    private static partial Regex DirectiveLine();

    [GeneratedRegex(@"\[([^\]]+)\]")]
    private static partial Regex ChordToken();

    [GeneratedRegex(@"(?i)ultimate.?guitar|all rights reserved|please rate|auto.?scroll|tabs?\.ultimate|^[*#=\-]{3,}\s*$|^\d+\s+contributors?", RegexOptions.None)]
    private static partial Regex UgChrome();

    [GeneratedRegex(@"(?i)^(capo|key|tuning|tempo|bpm|artist|title|song)\s*:\s*(.+)$", RegexOptions.None)]
    private static partial Regex UgLabel();

    [GeneratedRegex(@"\[/?(?:ch|tab)\]", RegexOptions.IgnoreCase)]
    private static partial Regex UgTag();

    [GeneratedRegex(@"\[ch\]([^\[\]]*)\[/ch\]", RegexOptions.IgnoreCase)]
    private static partial Regex UgChord();
}
