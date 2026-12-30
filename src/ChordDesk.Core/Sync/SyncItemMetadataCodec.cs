using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChordDesk.Core.Songs;

namespace ChordDesk.Core.Sync;

/// <summary>
/// JSON codec for an item's metadata sidecar — the portable blob a provider
/// stores beside item content. Format: camelCase JSON, <c>schemaVersion</c>
/// 1, <c>kind</c> exactly <c>"song"</c>/<c>"setlist"</c>, <c>itemId</c> a
/// GUID, optional <c>changedAtUtc</c>/<c>contentFingerprint</c> (always as a
/// pair — a stamp without its instant is meaningless), optional
/// <c>properties</c> object preserved verbatim. Nothing filename-specific
/// or provider-specific lives here; callers bind sidecars by the stable
/// <see cref="FileName"/>.
/// </summary>
public static class SyncItemMetadataCodec
{
    /// <summary>Suffix of every metadata sidecar name.</summary>
    public const string FileSuffix = ".metadata.json";

    /// <summary>The portable sidecar format this build writes — the version
    /// other devices compare, distinct from the legacy numeric marker.</summary>
    public const string CurrentFormatVersion = "1.0";

    /// <summary>The original numeric marker — written unchanged so older
    /// builds still recognize the file.</summary>
    private const int CurrentSchemaVersion = 1;

    /// <summary>Hard bound on a sidecar — read and write.</summary>
    public const int MaxBytes = 64 * 1024;

    private const int MaxFingerprintLength = 256;

    /// <summary>At most the companion files a chart can reference: 8 images
    /// + 2 audio attachments + 1 score companion.</summary>
    public const int MaxResources = 11;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Prefix of the first-party fingerprint shape.</summary>
    public const string StampPrefix = "sha256:";

    /// <summary>The first-party content stamp: <c>"sha256:"</c> + the
    /// lowercase hex digest of the item's PRIMARY serialized bytes — the
    /// <c>.cho</c> chart or setlist JSON, never an image or the sidecar
    /// itself. Only this exact shape is recognized as ours; imported or
    /// opaque fingerprints are treated as bytes, never interpreted.</summary>
    public static string StampForContent(ReadOnlySpan<byte> content) =>
        StampPrefix + Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    /// <summary>True only for the exact first-party stamp shape
    /// (<see cref="StampForContent"/> emits): prefix plus 64 lowercase hex
    /// digits. A first-party stamp proves WHICH bytes the paired
    /// <c>changedAtUtc</c> recorded — a mismatch means the content moved
    /// on after the stamp, so the date is stale.</summary>
    public static bool IsContentStamp(string? fingerprint)
    {
        if (fingerprint is not { Length: 71 } // 7 prefix + 64 hex
            || !fingerprint.StartsWith(StampPrefix, StringComparison.Ordinal))
            return false;
        foreach (var c in fingerprint.AsSpan(StampPrefix.Length))
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
                return false;
        return true;
    }

    /// <summary>Derive the metadata for a save: the instant paired with a
    /// first-party stamp of <paramref name="content"/>, every other field
    /// (kind, id, properties) carried through untouched.</summary>
    public static SyncItemMetadata RecordContent(
        SyncItemMetadata metadata, ReadOnlySpan<byte> content, DateTimeOffset changedAtUtc) =>
        metadata with
        {
            ChangedAtUtc = changedAtUtc.ToUniversalTime(),
            ContentFingerprint = StampForContent(content),
        };

    /// <summary>The sidecar's stable name for an item id — identical on
    /// every device and provider.</summary>
    public static string FileName(Guid id)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("A sidecar name needs a non-empty item id.", nameof(id));
        return $"{id:D}{FileSuffix}";
    }

    /// <summary>Serialize metadata to the canonical sidecar bytes.</summary>
    public static byte[] Write(SyncItemMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (metadata.Kind is not (SyncItemKind.Song or SyncItemKind.Setlist))
            throw new ArgumentException("Unknown sync item kind.", nameof(metadata));
        if (metadata.ItemId == Guid.Empty)
            throw new ArgumentException("A sidecar needs a non-empty item id.", nameof(metadata));
        if ((metadata.ChangedAtUtc is null) != (metadata.ContentFingerprint is null))
            throw new ArgumentException("ChangedAtUtc and ContentFingerprint must appear together or not at all.", nameof(metadata));
        if (metadata.ContentFingerprint is { } fingerprint
            && (string.IsNullOrWhiteSpace(fingerprint) || fingerprint.Length > MaxFingerprintLength))
            throw new ArgumentException($"ContentFingerprint must be nonblank and at most {MaxFingerprintLength} characters.", nameof(metadata));
        if (!IsValidResources(metadata.Kind, metadata.Resources, out var resourceError))
            throw new ArgumentException(resourceError, nameof(metadata));

        var dto = new MetadataDto
        {
            SchemaVersion = CurrentSchemaVersion,
            FormatVersion = JsonSerializer.SerializeToElement(CurrentFormatVersion),
            Kind = KindName(metadata.Kind),
            ItemId = metadata.ItemId.ToString("D"),
            ChangedAtUtc = metadata.ChangedAtUtc?.ToUniversalTime(),
            ContentFingerprint = metadata.ContentFingerprint,
            Properties = metadata.Properties is null ? null : new Dictionary<string, JsonElement>(metadata.Properties),
            Resources = metadata.Resources?.ToArray(),
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(dto, JsonOptions);
        if (bytes.Length == 0 || bytes.Length > MaxBytes)
            throw new InvalidDataException($"The encoded sidecar is {bytes.Length} bytes — outside 1–{MaxBytes}.");
        return bytes;
    }

    /// <summary>
    /// Read a sidecar and verify it describes the expected item — any
    /// malformed input, unknown schema, identity/kind mismatch, or broken
    /// stamp pair fails with <see cref="InvalidDataException"/> rather than
    /// trusting partial data.
    /// </summary>
    public static SyncItemMetadata Read(ReadOnlySpan<byte> bytes, SyncItemKind expectedKind, Guid expectedId)
    {
        if (expectedKind is not (SyncItemKind.Song or SyncItemKind.Setlist))
            throw new ArgumentException("Unknown expected item kind.", nameof(expectedKind));
        if (expectedId == Guid.Empty)
            throw new ArgumentException("A sidecar read needs a non-empty expected id.", nameof(expectedId));
        if (bytes.IsEmpty)
            throw new InvalidDataException("The sidecar is empty.");
        if (bytes.Length > MaxBytes)
            throw new InvalidDataException($"The sidecar exceeds {MaxBytes} bytes.");

        MetadataDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<MetadataDto>(bytes, JsonOptions);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The sidecar is not valid metadata JSON.");
        }
        if (dto is null)
            throw new InvalidDataException("The sidecar is empty.");

        dto = NormalizeVersion(dto);
        var kind = ParseKind(dto.Kind);
        if (!Guid.TryParse(dto.ItemId, out var itemId) || itemId == Guid.Empty)
            throw new InvalidDataException("The sidecar carried no usable item id.");
        if (kind != expectedKind)
            throw new InvalidDataException("The sidecar kind does not match the expected item.");
        if (itemId != expectedId)
            throw new InvalidDataException("The sidecar id does not match the expected item.");
        if ((dto.ChangedAtUtc is null) != (dto.ContentFingerprint is null))
            throw new InvalidDataException("A sidecar must carry changedAtUtc and contentFingerprint together or not at all.");
        if (dto.ContentFingerprint is { } fingerprint
            && (string.IsNullOrWhiteSpace(fingerprint) || fingerprint.Length > MaxFingerprintLength))
            throw new InvalidDataException($"The sidecar fingerprint must be nonblank and at most {MaxFingerprintLength} characters.");
        if (!IsValidResources(kind, dto.Resources, out var resourceError))
            throw new InvalidDataException($"The sidecar resources are invalid: {resourceError}");

        IReadOnlyDictionary<string, JsonElement>? properties = dto.Properties is null
            ? null
            : new ReadOnlyDictionary<string, JsonElement>(dto.Properties);
        return new SyncItemMetadata(
            kind, itemId, dto.ChangedAtUtc?.ToUniversalTime(), dto.ContentFingerprint, properties,
            dto.Resources?.ToList());
    }

    /// <summary>The resources contract — songs only, at most
    /// <see cref="MaxResources"/> case-insensitively distinct names, each a
    /// safe PNG, MP3 or score attachment leaf.</summary>
    private static bool IsValidResources(
        SyncItemKind kind, IReadOnlyList<string>? resources, out string error)
    {
        error = string.Empty;
        if (resources is null)
            return true;
        if (kind != SyncItemKind.Song)
        {
            error = "Resources are only valid for songs.";
            return false;
        }
        if (resources.Count > MaxResources)
        {
            error = $"At most {MaxResources} resource names are allowed.";
            return false;
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in resources)
        {
            if (name is null
                || !ChordProImageReference.IsSafeFileName(name)
                    && !SongAudioReference.IsSafeFileName(name)
                    && !ScoreFileReference.IsSafeFileName(name))
            {
                error = $"'{name}' is not a safe resource leaf name.";
                return false;
            }
            if (!seen.Add(name))
            {
                error = $"Duplicate resource name '{name}'.";
                return false;
            }
        }
        return true;
    }

    /// <summary>The single seam that maps what was read onto a supported
    /// format — unknown or future versions fail here, never reinterpret.
    /// Numeric-only schema 1 predates <c>formatVersion</c>; it is the same
    /// format as 1.0 and passes through unchanged in memory.</summary>
    private static MetadataDto NormalizeVersion(MetadataDto dto)
    {
        if (dto.SchemaVersion != CurrentSchemaVersion)
            throw new InvalidDataException($"Unsupported sidecar schema version {dto.SchemaVersion}.");
        if (dto.FormatVersion.ValueKind == JsonValueKind.Undefined)
            return dto; // numeric-only schema 1 ≡ format "1.0"
        if (dto.FormatVersion.ValueKind != JsonValueKind.String
            || !string.Equals(dto.FormatVersion.GetString(), CurrentFormatVersion, StringComparison.Ordinal))
            throw new InvalidDataException("Unsupported sidecar format version.");
        return dto;
    }

    private static string KindName(SyncItemKind kind) => kind switch
    {
        SyncItemKind.Song => "song",
        SyncItemKind.Setlist => "setlist",
        _ => throw new ArgumentException("Unknown sync item kind.", nameof(kind)),
    };

    private static SyncItemKind ParseKind(string? kind) => kind switch
    {
        "song" => SyncItemKind.Song,
        "setlist" => SyncItemKind.Setlist,
        _ => throw new InvalidDataException("The sidecar kind is not a known item kind."),
    };

    private sealed class MetadataDto
    {
        public int SchemaVersion { get; set; }

        /// <summary>Element (not string) so an omitted key is
        /// distinguishable from an explicit JSON null.</summary>
        public JsonElement FormatVersion { get; set; }
        public string? Kind { get; set; }
        public string? ItemId { get; set; }
        public DateTimeOffset? ChangedAtUtc { get; set; }
        public string? ContentFingerprint { get; set; }
        public Dictionary<string, JsonElement>? Properties { get; set; }
        public string[]? Resources { get; set; }
    }
}
