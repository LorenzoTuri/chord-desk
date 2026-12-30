using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ChordDesk.Core.Identity;

namespace ChordDesk.Core.Songs;

/// <summary>
/// ChordPro codec for ChordDesk .cho files.
///
/// The header is the run of blank/directive lines before the first body line.
/// Standard directives map to typed metadata; {meta: ...} carries the app ID,
/// tags, generic credits, tuning, notes and source URL. Repeated scalars and
/// unsupported directives are preserved verbatim in UnknownHeader. Everything
/// from the first body line onward — including mid-song directives and unknown
/// lines — is kept byte-for-byte as <see cref="SongDocument.Body"/>.
/// </summary>
public static partial class ChordProCodec
{
    public const string IdMetaKey = "chorddesk_id";
    public const string FieldMetaKey = "chorddesk_field";
    public const string OriginalAudioMetaKey = "chorddesk_audio_original";
    public const string RecordedAudioMetaKey = "chorddesk_audio_recorded";

    /// <summary>Envelope version for charts that reference a score file —
    /// written as the very first line <c>{chorddesk_score_v1 &lt;leaf&gt;</c>
    /// with NO closing brace, so codecs that predate the envelope reject the
    /// record as an unterminated directive instead of silently loading a
    /// song that lost its score.</summary>
    public const string ScoreEnvelopeKey = "chorddesk_score_v1";
    private const string ScoreEnvelopePrefix = "{" + ScoreEnvelopeKey + " ";
    private const string ScoreEnvelopeMarker = "{chorddesk_score_";

    // Sane bounds for custom fields — anything beyond is a hand-edited line
    // kept verbatim in UnknownHeader rather than dropped.
    public const int MaxCustomFields = 100;
    public const int MaxFieldNameLength = 100;
    public const int MaxFieldValueLength = 2000;

    // Directives that introduce body content (sections/comments) rather than
    // header metadata. The first of these ends the header region.
    private static readonly HashSet<string> BodyStartDirectives = new(StringComparer.OrdinalIgnoreCase)
    {
        "section", "comment", "c", "comment_italic", "ci", "comment_box", "cb", "highlight",
        "start_of_verse", "sov", "start_of_chorus", "soc", "start_of_bridge", "sob",
        "start_of_prechorus", "start_of_tab", "sot", "start_of_grid", "sog",
        "end_of_verse", "eov", "end_of_chorus", "eoc", "end_of_bridge", "eob",
        "end_of_tab", "eot", "end_of_grid", "eog",
        "verse", "chorus", "bridge", "image",
    };

    public static SongDocument Parse(string source, string fileName)
    {
        ArgumentNullException.ThrowIfNull(source);

        // A score envelope is exactly the first physical line; anything else
        // in the reserved {chorddesk_score_*} space — a different version, a
        // closed directive, a malformed leaf — fails loudly rather than
        // degrading to a chart that lost its score.
        string? scoreLeaf = null;
        var firstLine = EnumerateLines(source).FirstOrDefault() ?? string.Empty;
        var firstTrimmed = firstLine.Trim();
        if (firstTrimmed.StartsWith(ScoreEnvelopeMarker, StringComparison.Ordinal))
        {
            if (!firstTrimmed.StartsWith(ScoreEnvelopePrefix, StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"Unsupported score envelope version: \"{firstTrimmed}\"");
            var leaf = firstTrimmed[ScoreEnvelopePrefix.Length..].Trim();
            if (!ScoreFileReference.IsSafeFileName(leaf))
                throw new InvalidDataException($"Malformed score file reference \"{leaf}\".");
            source = source[firstLine.Length..];
            scoreLeaf = leaf;
        }

        string? title = null, artist = null, album = null, year = null,
            copyright = null, key = null, tuning = null, tempo = null,
            notes = null, sourceUrl = null, originalAudio = null, recordedAudio = null,
            subtitle = null, sortTitle = null, sortArtist = null, timeSignature = null;
        int? capo = null, duration = null;
        var credits = new List<string>();
        var customFields = new List<CustomSongField>();
        var tags = new List<string>();
        var composers = new List<string>();
        var lyricists = new List<string>();
        var arrangers = new List<string>();
        var unknown = new List<string>();
        Guid? embeddedId = null;

        var offset = 0;
        string? body = null;
        foreach (var rawLine in EnumerateLines(source))
        {
            var line = rawLine;
            var trimmed = line.Trim();
            var lineStart = offset;
            offset += line.Length;

            if (trimmed.Length == 0)
                continue;

            // A notation block opener starts the body even when its
            // attributes don't fit the plain directive shape.
            if (ChordProNotation.TryStart(trimmed, out _, out _))
            {
                body = source[lineStart..];
                break;
            }

            var directive = DirectiveLine().Match(trimmed);
            if (!directive.Success)
            {
                // A '{' line that is not a complete directive is an unterminated
                // (multiline) header value: reject loudly rather than guessing.
                if (trimmed.StartsWith('{'))
                    throw new InvalidDataException(
                        $"Unterminated or multiline header directive: \"{trimmed}\"");
                body = source[lineStart..];
                break;
            }

            var name = directive.Groups[1].Value.ToLowerInvariant();
            if (BodyStartDirectives.Contains(name))
            {
                // Sections/comments start the body even before the first lyric;
                // they are body content and are preserved verbatim there.
                body = source[lineStart..];
                break;
            }
            var value = directive.Groups[2].Success ? directive.Groups[2].Value.Trim() : string.Empty;

            if (name == "meta")
            {
                var meta = MetaValue().Match(value);
                if (!meta.Success)
                {
                    unknown.Add(line.TrimEnd());
                    continue;
                }

                var metaKey = meta.Groups[1].Value.ToLowerInvariant();
                var metaValue = meta.Groups[2].Value.Trim();
                switch (metaKey)
                {
                    case IdMetaKey:
                        if (Guid.TryParse(metaValue, out var parsed) && parsed != Guid.Empty && embeddedId is null)
                            embeddedId = parsed;
                        else
                            unknown.Add(line.TrimEnd());
                        break;
                    case "tag":
                    case "tags":
                        tags.Add(metaValue);
                        break;
                    case "credit":
                    case "credits":
                        credits.Add(metaValue);
                        break;
                    case "composer":
                        composers.Add(metaValue);
                        break;
                    case "lyricist":
                        lyricists.Add(metaValue);
                        break;
                    case "arranger":
                        arrangers.Add(metaValue);
                        break;
                    case "title":
                        SetScalar(ref title, metaValue, line, unknown);
                        break;
                    case "artist":
                        SetScalar(ref artist, metaValue, line, unknown);
                        break;
                    case "subtitle":
                        SetScalar(ref subtitle, metaValue, line, unknown);
                        break;
                    case "sorttitle":
                        SetScalar(ref sortTitle, metaValue, line, unknown);
                        break;
                    case "sortartist":
                        SetScalar(ref sortArtist, metaValue, line, unknown);
                        break;
                    case "time":
                        SetScalar(ref timeSignature, metaValue, line, unknown);
                        break;
                    case "album":
                        SetScalar(ref album, metaValue, line, unknown);
                        break;
                    case "year":
                        SetScalar(ref year, metaValue, line, unknown);
                        break;
                    case "copyright":
                        SetScalar(ref copyright, metaValue, line, unknown);
                        break;
                    case "key":
                        SetScalar(ref key, metaValue, line, unknown);
                        break;
                    case "capo":
                        SetCapo(ref capo, metaValue, line, unknown);
                        break;
                    case "tempo":
                        SetScalar(ref tempo, metaValue, line, unknown);
                        break;
                    case "duration":
                        SetDuration(ref duration, metaValue, line, unknown);
                        break;
                    case FieldMetaKey:
                        AddCustomField(customFields, metaValue, line, unknown);
                        break;
                    case "tuning":
                        SetScalar(ref tuning, metaValue, line, unknown);
                        break;
                    case "notes":
                    case "note":
                        SetScalar(ref notes, metaValue, line, unknown);
                        break;
                    case "source_url":
                    case "source":
                        SetScalar(ref sourceUrl, metaValue, line, unknown);
                        break;
                    case OriginalAudioMetaKey:
                        SetAudioReference(ref originalAudio, metaValue, line, unknown);
                        break;
                    case RecordedAudioMetaKey:
                        SetAudioReference(ref recordedAudio, metaValue, line, unknown);
                        break;
                    default:
                        unknown.Add(line.TrimEnd());
                        break;
                }

                continue;
            }

            switch (name)
            {
                case "title":
                case "t":
                    SetScalar(ref title, value, line, unknown);
                    break;
                case "artist":
                    SetScalar(ref artist, value, line, unknown);
                    break;
                case "subtitle":
                case "st":
                    SetScalar(ref subtitle, value, line, unknown);
                    break;
                case "sorttitle":
                    SetScalar(ref sortTitle, value, line, unknown);
                    break;
                case "sortartist":
                    SetScalar(ref sortArtist, value, line, unknown);
                    break;
                case "time":
                    SetScalar(ref timeSignature, value, line, unknown);
                    break;
                case "tag":
                case "tags":
                    tags.Add(value);
                    break;
                case "album":
                    SetScalar(ref album, value, line, unknown);
                    break;
                case "year":
                    SetScalar(ref year, value, line, unknown);
                    break;
                case "copyright":
                    SetScalar(ref copyright, value, line, unknown);
                    break;
                case "key":
                    SetScalar(ref key, value, line, unknown);
                    break;
                case "capo":
                    SetCapo(ref capo, value, line, unknown);
                    break;
                case "tempo":
                    SetScalar(ref tempo, value, line, unknown);
                    break;
                case "duration":
                    SetDuration(ref duration, value, line, unknown);
                    break;
                case "composer":
                    composers.Add(value);
                    break;
                case "lyricist":
                    lyricists.Add(value);
                    break;
                case "arranger":
                    arrangers.Add(value);
                    break;
                default:
                    unknown.Add(line.TrimEnd());
                    break;
            }
        }

        body ??= string.Empty;

        var metadata = new SongMetadata
        {
            Title = title,
            Artist = artist,
            Subtitle = subtitle,
            SortTitle = sortTitle,
            SortArtist = sortArtist,
            TimeSignature = timeSignature,
            Album = album,
            Year = year,
            Copyright = copyright,
            Key = key,
            Capo = capo,
            Tuning = tuning,
            Tempo = tempo,
            DurationSeconds = duration,
            Notes = notes,
            SourceUrl = sourceUrl,
            OriginalAudio = originalAudio,
            RecordedAudio = recordedAudio,
            Credits = credits,
            Tags = tags,
            Composers = composers,
            Lyricists = lyricists,
            Arrangers = arrangers,
            CustomFields = customFields,
        };

        var id = embeddedId ?? SongIdentity.FromFileName(fileName);
        if (scoreLeaf is not null && !ScoreFileReference.BelongsTo(scoreLeaf, id))
            throw new InvalidDataException(
                $"The score file '{scoreLeaf}' is not owned by this song's id.");
        return new SongDocument(id, metadata, body, unknown) { ScoreFile = scoreLeaf };
    }

    /// <summary>
    /// Serialize back to .cho text. A non-empty title is required to save;
    /// externally added files that lack one surface as a scan problem instead.
    /// </summary>
    public static string Serialize(SongDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var metadata = document.Metadata;
        if (string.IsNullOrWhiteSpace(metadata.Title))
            throw new ArgumentException("A non-empty title is required to save a song.", nameof(document));

        var sb = new StringBuilder();
        if (document.ScoreFile is { } scoreLeaf)
        {
            // The envelope is generated names owned by the song's own id —
            // anything else refuses rather than writing a dangling record.
            if (!ScoreFileReference.BelongsTo(scoreLeaf, document.Id))
                throw new ArgumentException(
                    "The score reference must be a generated score-* name owned by this song's id.",
                    nameof(document));
            sb.Append(ScoreEnvelopePrefix).Append(scoreLeaf).Append('\n');
        }
        sb.Append("{meta: ").Append(IdMetaKey).Append(' ').Append(document.Id.ToString("D")).AppendLine("}");
        AppendDirective(sb, "title", metadata.Title);
        AppendDirective(sb, "subtitle", metadata.Subtitle);
        AppendDirective(sb, "artist", metadata.Artist);
        AppendDirective(sb, "sorttitle", metadata.SortTitle);
        AppendDirective(sb, "sortartist", metadata.SortArtist);
        AppendDirective(sb, "time", metadata.TimeSignature);
        AppendDirective(sb, "album", metadata.Album);
        AppendDirective(sb, "year", metadata.Year);
        AppendDirective(sb, "copyright", metadata.Copyright);
        AppendDirective(sb, "key", metadata.Key);
        if (metadata.Capo is { } capo)
            sb.Append("{capo: ").Append(capo).AppendLine("}");
        AppendDirective(sb, "tempo", metadata.Tempo);
        if (metadata.DurationSeconds is { } duration)
            sb.Append("{duration: ").Append(SongDuration.Format(duration)).AppendLine("}");
        foreach (var composer in metadata.Composers)
            AppendDirective(sb, "composer", composer);
        foreach (var lyricist in metadata.Lyricists)
            AppendDirective(sb, "lyricist", lyricist);
        foreach (var arranger in metadata.Arrangers)
            AppendDirective(sb, "arranger", arranger);
        foreach (var credit in metadata.Credits)
            AppendMeta(sb, "credit", credit);
        foreach (var tag in metadata.Tags)
            AppendMeta(sb, "tag", tag);
        AppendMeta(sb, "tuning", metadata.Tuning);
        AppendMeta(sb, "notes", metadata.Notes);
        AppendMeta(sb, "source_url", metadata.SourceUrl);
        // Audio refs are generated names only — an unsafe programmatic
        // value is dropped rather than written into the file.
        if (SongAudioReference.IsSafeFileName(metadata.OriginalAudio))
            AppendMeta(sb, OriginalAudioMetaKey, metadata.OriginalAudio);
        if (SongAudioReference.IsSafeFileName(metadata.RecordedAudio))
            AppendMeta(sb, RecordedAudioMetaKey, metadata.RecordedAudio);
        foreach (var field in metadata.CustomFields)
            AppendMeta(sb, FieldMetaKey, JsonSerializer.Serialize(new[] { field.Name, field.Value }));

        foreach (var line in document.UnknownHeader)
            sb.AppendLine(line);

        sb.AppendLine();
        sb.Append(document.Body);
        return sb.ToString();
    }

    private static void AppendDirective(StringBuilder sb, string name, string? value)
    {
        if (value is null)
            return;
        sb.Append('{').Append(name).Append(": ").Append(value).AppendLine("}");
    }

    private static void AppendMeta(StringBuilder sb, string key, string? value)
    {
        if (value is null)
            return;
        sb.Append("{meta: ").Append(key).Append(' ').Append(value).AppendLine("}");
    }

    private static void SetScalar(ref string? field, string value, string originalLine, List<string> unknown)
    {
        if (field is null)
            field = value;
        else
            unknown.Add(originalLine.TrimEnd()); // repeated scalar directives are preserved, not lost
    }

    private static void SetCapo(ref int? field, string value, string originalLine, List<string> unknown)
    {
        if (field is null && int.TryParse(value, out var parsed))
            field = parsed;
        else
            unknown.Add(originalLine.TrimEnd());
    }

    private static void SetDuration(ref int? field, string value, string originalLine, List<string> unknown)
    {
        if (field is null && SongDuration.TryParse(value, out var parsed))
            field = parsed;
        else
            unknown.Add(originalLine.TrimEnd()); // invalid or repeated — preserved, not lost
    }

    /// <summary>An audio reference binds only to a strict generated leaf
    /// name — a malformed value or a repeated key survives verbatim in
    /// UnknownHeader, never silently dropped or accepted.</summary>
    private static void SetAudioReference(ref string? field, string value, string originalLine, List<string> unknown)
    {
        if (field is null && SongAudioReference.IsSafeFileName(value))
            field = value;
        else
            unknown.Add(originalLine.TrimEnd());
    }

    /// <summary>
    /// One JSON string array ["name","value"] per custom field. Malformed JSON,
    /// null/empty names and entries past the bounds all survive verbatim in
    /// UnknownHeader — a hand-edited line is never silently dropped.
    /// </summary>
    private static void AddCustomField(List<CustomSongField> fields, string raw, string originalLine, List<string> unknown)
    {
        try
        {
            var pair = JsonSerializer.Deserialize<string?[]>(raw);
            if (pair is [not null, not null]
                && pair[0]!.Trim().Length is > 0 and <= MaxFieldNameLength
                && pair[1]!.Length <= MaxFieldValueLength
                && fields.Count < MaxCustomFields)
            {
                fields.Add(new CustomSongField(pair[0]!.Trim(), pair[1]!));
                return;
            }
        }
        catch (JsonException) { }
        unknown.Add(originalLine.TrimEnd());
    }

    private static IEnumerable<string> EnumerateLines(string source)
    {
        var start = 0;
        while (start < source.Length)
        {
            var end = start;
            while (end < source.Length && source[end] is not ('\r' or '\n'))
                end++;
            if (end < source.Length)
            {
                // one physical delimiter — CR alone, LF alone, or CRLF as a pair
                if (source[end++] == '\r' && end < source.Length && source[end] == '\n')
                    end++;
            }
            yield return source[start..end];
            start = end;
        }
    }

    [GeneratedRegex(@"^\{\s*([A-Za-z_][A-Za-z0-9_]*)\s*(?::\s*(.*?)\s*)?\}$")]
    private static partial Regex DirectiveLine();

    [GeneratedRegex(@"^([A-Za-z_][A-Za-z0-9_]*)\s+(.*)$")]
    private static partial Regex MetaValue();
}
