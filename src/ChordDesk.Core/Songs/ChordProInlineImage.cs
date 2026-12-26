namespace ChordDesk.Core.Songs;

/// <summary>
/// An embedded PNG image inside a ChordPro chart, written as
/// <c>{image: src="data:image/png;base64,…"}</c> (a bare data URI as the
/// directive value is also accepted). Only embedded PNGs are allowed — no
/// SVG, remote URLs, or file paths — and the decoded payload is capped so
/// one directive can never hold an unbounded blob.
/// </summary>
public sealed record ChordProInlineImage(string DataUri, int Width, int Height)
{
    /// <summary>Decoded PNG bytes ceiling (384 KiB).</summary>
    public const int MaxImageBytes = 384 * 1024;

    /// <summary>Longest accepted PNG edge.</summary>
    public const int MaxDimension = 2048;

    /// <summary>
    /// Whole-chart UTF-8 ceiling for charts embedding images — mirrors
    /// <c>LibraryArchive.MaxSheetBytes</c> (storage stays out of Core, so the
    /// value is duplicated rather than referenced).
    /// </summary>
    public const int MaxChartUtf8Bytes = 2 * 1024 * 1024;

    private const string DataUriPrefix = "data:image/png;base64,";

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// PNG signature + leading IHDR chunk only — no dimension or size rules.
    /// For checks that only need a file to be structurally a PNG (e.g. a
    /// staged archive restore), not renderable inside a chart.
    /// </summary>
    public static bool HasPngStructure(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 33
        && bytes[..8].SequenceEqual(PngSignature)
        && ReadUInt32(bytes.Slice(8, 4)) == 13
        && bytes.Slice(12, 4).SequenceEqual("IHDR"u8);

    /// <summary>
    /// Parses a directive value: <c>src="data:…"</c>, <c>src='data:…'</c>,
    /// <c>src=data:…</c>, or a bare <c>data:…</c> URI.
    /// </summary>
    public static bool TryParse(string? value, out ChordProInlineImage? image)
    {
        image = null;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var uri = value.Trim();
        if (uri.StartsWith("src", StringComparison.OrdinalIgnoreCase))
        {
            var eq = uri.IndexOf('=');
            if (eq < 0)
                return false;
            uri = uri[(eq + 1)..].Trim();
            if (uri.Length >= 2
                && ((uri[0] == '"' && uri[^1] == '"') || (uri[0] == '\'' && uri[^1] == '\'')))
                uri = uri[1..^1];
        }

        if (!uri.StartsWith(DataUriPrefix, StringComparison.OrdinalIgnoreCase))
            return false; // not an embedded PNG data URI
        return TryDecode(uri[DataUriPrefix.Length..], out image);
    }

    /// <summary>Validates raw PNG bytes and wraps them as a data URI.</summary>
    public static bool TryCreatePng(ReadOnlySpan<byte> bytes, out ChordProInlineImage? image)
    {
        image = null;
        if (bytes.Length > MaxImageBytes || !ValidatePng(bytes, out var width, out var height))
            return false;
        image = new ChordProInlineImage(
            DataUriPrefix + Convert.ToBase64String(bytes), width, height);
        return true;
    }

    private static bool TryDecode(string base64, out ChordProInlineImage? image)
    {
        image = null;
        // base64 expands ~4:3 — reject before allocating/decoding.
        if (base64.Length > ((MaxImageBytes / 3) + 1) * 4)
            return false;

        var buffer = new byte[MaxImageBytes];
        if (!Convert.TryFromBase64String(base64, buffer, out var written)
            || !ValidatePng(buffer.AsSpan(0, written), out var width, out var height))
            return false;

        image = new ChordProInlineImage(DataUriPrefix + base64, width, height);
        return true;
    }

    /// <summary>PNG signature + IHDR chunk with sane dimensions.</summary>
    private static bool ValidatePng(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = height = 0;
        // 8-byte signature, then chunk: length(4) type(4) data(13) crc(4).
        if (!HasPngStructure(bytes))
            return false;

        var w = ReadUInt32(bytes.Slice(16, 4));
        var h = ReadUInt32(bytes.Slice(20, 4));
        if (w < 1 || h < 1 || w > MaxDimension || h > MaxDimension)
            return false;

        width = (int)w;
        height = (int)h;
        return true;
    }

    private static uint ReadUInt32(ReadOnlySpan<byte> bytes) =>
        ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
}
