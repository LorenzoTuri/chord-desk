using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChordDesk.Core.Sync;

/// <summary>
/// A song-deletion tombstone — the portable record that a chart with
/// <see cref="SongId"/> was deleted at <see cref="DeletedAtUtc"/>. Stored as
/// <c>Songs/&lt;guid&gt;.deleted.json</c> beside the (now-absent or
/// newer-restored) chart so every device and provider sees the same flat
/// file; kept indefinitely to protect offline copies. The instant decides
/// only whether a live copy predates the deletion — display/ordering, never
/// content equality.
/// </summary>
public sealed record SongDeletion(Guid SongId, DateTimeOffset DeletedAtUtc);

/// <summary>
/// JSON codec for the <c>.deleted.json</c> tombstone sidecar. Format:
/// camelCase JSON with <c>formatVersion</c> <c>"1.0"</c>, <c>songId</c> and
/// <c>deletedAtUtc</c> — nothing else is interpreted. Reads are strict:
/// malformed JSON, a missing/foreign id, or an unknown format version fails
/// with <see cref="InvalidDataException"/> rather than trusting a marker.
/// </summary>
public static class SongDeletionCodec
{
    /// <summary>Suffix of every deletion tombstone name.</summary>
    public const string FileSuffix = ".deleted.json";

    /// <summary>The portable tombstone format this build writes.</summary>
    public const string CurrentFormatVersion = "1.0";

    /// <summary>Hard bound on a tombstone — read and write.</summary>
    public const int MaxBytes = 4096;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The tombstone's stable name for a song id — identical on
    /// every device and provider.</summary>
    public static string FileName(Guid id)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("A deletion marker name needs a non-empty song id.", nameof(id));
        return $"{id:D}{FileSuffix}";
    }

    /// <summary>
    /// Extracts the song id a tombstone leaf binds to — the name must be
    /// exactly <c>&lt;guid-D&gt;.deleted.json</c> (case-insensitive suffix).
    /// </summary>
    public static bool TryGetId(string leaf, out Guid id)
    {
        id = Guid.Empty;
        if (string.IsNullOrWhiteSpace(leaf)
            || !leaf.EndsWith(FileSuffix, StringComparison.OrdinalIgnoreCase))
            return false;
        var stem = leaf[..^FileSuffix.Length];
        return Guid.TryParseExact(stem, "D", out id) && id != Guid.Empty;
    }

    /// <summary>Serialize a deletion to the canonical tombstone bytes.</summary>
    public static byte[] Write(SongDeletion deletion)
    {
        ArgumentNullException.ThrowIfNull(deletion);
        if (deletion.SongId == Guid.Empty)
            throw new ArgumentException("A tombstone needs a non-empty song id.", nameof(deletion));

        var dto = new DeletionDto
        {
            FormatVersion = CurrentFormatVersion,
            SongId = deletion.SongId.ToString("D"),
            DeletedAtUtc = deletion.DeletedAtUtc.ToUniversalTime(),
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(dto, JsonOptions);
        if (bytes.Length == 0 || bytes.Length > MaxBytes)
            throw new InvalidDataException($"The encoded tombstone is {bytes.Length} bytes — outside 1–{MaxBytes}.");
        return bytes;
    }

    /// <summary>
    /// Read a tombstone and verify it describes the expected song — any
    /// malformed input, missing identity, id mismatch or unknown format
    /// version fails rather than trusting partial data.
    /// </summary>
    public static SongDeletion Read(ReadOnlySpan<byte> bytes, Guid expectedId)
    {
        if (expectedId == Guid.Empty)
            throw new ArgumentException("A tombstone read needs a non-empty expected id.", nameof(expectedId));
        if (bytes.IsEmpty)
            throw new InvalidDataException("The tombstone is empty.");
        if (bytes.Length > MaxBytes)
            throw new InvalidDataException($"The tombstone exceeds {MaxBytes} bytes.");

        DeletionDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<DeletionDto>(bytes, JsonOptions);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The tombstone is not valid deletion JSON.");
        }
        if (dto is null)
            throw new InvalidDataException("The tombstone is empty.");

        if (!string.Equals(dto.FormatVersion, CurrentFormatVersion, StringComparison.Ordinal))
            throw new InvalidDataException("Unsupported tombstone format version.");
        if (!Guid.TryParse(dto.SongId, out var songId) || songId == Guid.Empty)
            throw new InvalidDataException("The tombstone carried no usable song id.");
        if (songId != expectedId)
            throw new InvalidDataException("The tombstone id does not match the expected song.");
        if (dto.DeletedAtUtc is not { } deletedAt)
            throw new InvalidDataException("The tombstone carried no deletion instant.");

        return new SongDeletion(songId, deletedAt.ToUniversalTime());
    }

    private sealed class DeletionDto
    {
        public string? FormatVersion { get; set; }
        public string? SongId { get; set; }
        public DateTimeOffset? DeletedAtUtc { get; set; }
    }
}
