namespace ChordDesk.Core.Songs;

/// <summary>
/// A song's synced audio attachment: up to two MP3 files (an Original and a
/// Recorded take) referenced by the chart's private metadata
/// (<c>{meta: chorddesk_audio_original|recorded audio-&lt;guidN&gt;.mp3}</c>)
/// and stored as flat <c>Songs/audio-*.mp3</c> files so they travel with
/// archives and folder/Drive sync. Names are generated — only the exact
/// <c>audio-&lt;32 hex&gt;.mp3</c> shape is ever trusted: no paths, no URIs,
/// no external downloads. Validation is a bounded plausibility check (ID3
/// tag and/or MPEG Layer III frame header), never a full decode.
/// </summary>
public static class SongAudioReference
{
    /// <summary>Hard bound on one audio attachment — read and write.</summary>
    public const int MaxBytes = 25 * 1024 * 1024;

    /// <summary>The only extension an attachment may carry.</summary>
    public const string Extension = ".mp3";

    private const int Id3HeaderBytes = 10;
    private const string NamePrefix = "audio-";

    /// <summary>Generated attachment name: <c>audio-&lt;32 lowercase hex&gt;.mp3</c>.</summary>
    public static string NewFileName() => $"audio-{Guid.NewGuid():N}.mp3";

    /// <summary>
    /// The exact generated name shape — <c>audio-</c> prefix, a 32-digit hex
    /// non-empty GUID, <c>.mp3</c> suffix (case-insensitive). Anything else —
    /// separators, schemes, escapes, other stems — is not an attachment name.
    /// </summary>
    public static bool IsSafeFileName(string? value)
    {
        if (value is null
            || value.Length != NamePrefix.Length + 32 + Extension.Length
            || !value.StartsWith(NamePrefix, StringComparison.Ordinal)
            || !value.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
            return false;
        return Guid.TryParseExact(
            value.AsSpan(NamePrefix.Length, 32), "N", out var id) && id != Guid.Empty;
    }

    /// <summary>
    /// The distinct safe attachment names a song's metadata references —
    /// Original first, Recorded second, at most two entries. Unsafe or
    /// absent references simply contribute nothing.
    /// </summary>
    public static IReadOnlyList<string> ReferencedFiles(SongMetadata metadata)
    {
        var names = new List<string>(2);
        if (metadata is null)
            return names;
        if (IsSafeFileName(metadata.OriginalAudio))
            names.Add(metadata.OriginalAudio!);
        if (IsSafeFileName(metadata.RecordedAudio)
            && !names.Contains(metadata.RecordedAudio!, StringComparer.OrdinalIgnoreCase))
            names.Add(metadata.RecordedAudio!);
        return names;
    }

    /// <summary>
    /// Bounded format plausibility: an optional ID3v2 tag (10-byte header
    /// with a valid synchsafe size that lies inside the file) followed by a
    /// plausible MPEG Layer III frame header — sync bits, a defined MPEG
    /// version, Layer III, and valid bitrate/sample-rate indexes. A bare
    /// ID3 tag with no audio behind it fails; anything over the cap or
    /// under one frame fails too. Not a decoder — corrupt mid-stream data
    /// still plays as far as an external player accepts it.
    /// </summary>
    public static bool IsUsable(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 4 || bytes.Length > MaxBytes)
            return false;

        var offset = 0;
        if (bytes.Length >= Id3HeaderBytes
            && bytes[0] == 'I' && bytes[1] == 'D' && bytes[2] == '3')
        {
            if (bytes[3] == 0xFF || bytes[4] == 0xFF)
                return false; // version bytes must be defined
            var tagSize = SynchsafeSize(bytes.Slice(6, 4));
            if (tagSize < 0)
                return false; // malformed synchsafe length
            offset = Id3HeaderBytes + tagSize;
            if (offset >= bytes.Length)
                return false; // ID3-only payload — no audio behind the tag
        }
        return HasMpegLayer3Frame(bytes[offset..]);
    }

    /// <summary>Four-byte synchsafe length: every byte's top bit clear.</summary>
    private static int SynchsafeSize(ReadOnlySpan<byte> b)
    {
        var size = 0;
        foreach (var c in b)
        {
            if ((c & 0x80) != 0)
                return -1;
            size = (size << 7) | c;
        }
        return size;
    }

    /// <summary>One MPEG audio frame header: 11-bit sync, defined version,
    /// Layer III, non-free bitrate index, defined sample-rate index.</summary>
    private static bool HasMpegLayer3Frame(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 4 || bytes[0] != 0xFF || (bytes[1] & 0xE0) != 0xE0)
            return false;
        var version = (bytes[1] >> 3) & 0x03;         // 0=2.5, 2=2, 3=1 — 1 reserved
        var layer = (bytes[1] >> 1) & 0x03;           // 1 = Layer III
        var bitrate = (bytes[2] >> 4) & 0x0F;         // 0=free, 15=bad
        var sampleRate = (bytes[2] >> 2) & 0x03;      // 3 reserved
        return version != 1 && layer == 1
            && bitrate is > 0 and < 15 && sampleRate != 3;
    }
}
