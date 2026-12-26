using ChordDesk.Core.Songs;

namespace ChordDesk.Tests;

/// <summary>
/// The embedded-image contract: only real PNG data URIs within the size and
/// dimension ceilings parse — remote, SVG, file, truncated, and oversized
/// inputs are all rejected without echoing their payload.
/// </summary>
public class ChordProInlineImageTests
{
    private static string TinyPngBase64(int width, int height)
    {
        var png = new byte[33]; // signature + chunk len + "IHDR" + 13 data + 4 crc
        byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        signature.CopyTo(png, 0);
        png[11] = 13;
        png[12] = (byte)'I'; png[13] = (byte)'H'; png[14] = (byte)'D'; png[15] = (byte)'R';
        WriteUInt32(png, 16, (uint)width);
        WriteUInt32(png, 20, (uint)height);
        return Convert.ToBase64String(png);
    }

    private static void WriteUInt32(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static string SrcAttr(int width, int height) =>
        $"src=\"data:image/png;base64,{TinyPngBase64(width, height)}\"";

    [Fact]
    public void Src_attribute_form_parses_with_dimensions()
    {
        Assert.True(ChordProInlineImage.TryParse(SrcAttr(4, 6), out var image));
        Assert.NotNull(image);
        Assert.Equal(4, image.Width);
        Assert.Equal(6, image.Height);
        Assert.StartsWith("data:image/png;base64,", image.DataUri);
    }

    [Fact]
    public void Bare_data_uri_form_parses()
    {
        Assert.True(ChordProInlineImage.TryParse(
            $"data:image/png;base64,{TinyPngBase64(2, 3)}", out var image));
        Assert.NotNull(image);
        Assert.Equal(2, image.Width);
    }

    [Fact]
    public void Src_without_quotes_and_mixed_case_prefix_parse()
    {
        Assert.True(ChordProInlineImage.TryParse(
            $"src=DATA:IMAGE/PNG;BASE64,{TinyPngBase64(7, 9)}", out var image));
        Assert.NotNull(image);
        Assert.Equal(7, image.Width);
        Assert.Equal(9, image.Height);
    }

    [Theory]
    [InlineData("src=\"data:image/svg+xml;base64,PHN2Zy8+\"")]
    [InlineData("src=\"https://evil.example/x.png\"")]
    [InlineData("src=\"file:///C:/x.png\"")]
    [InlineData("src=\"data:image/png;base64,!!!notbase64\"")]
    [InlineData("src=\"data:image/png;base64,AAAA\"")]
    [InlineData("src=\"\"")]
    [InlineData("width=10")]
    [InlineData("")]
    public void Non_png_and_malformed_sources_are_rejected(string value)
    {
        Assert.False(ChordProInlineImage.TryParse(value, out var image));
        Assert.Null(image);
    }

    [Theory]
    [InlineData(0, 10)]       // zero width
    [InlineData(10, 0)]       // zero height
    [InlineData(2049, 10)]    // past the dimension ceiling
    [InlineData(10, 99999)]
    public void Out_of_range_dimensions_are_rejected(int width, int height)
    {
        Assert.False(ChordProInlineImage.TryParse(SrcAttr(width, height), out var image));
        Assert.Null(image);
    }

    [Fact]
    public void Boundary_dimensions_2048_are_accepted()
    {
        Assert.True(ChordProInlineImage.TryParse(SrcAttr(2048, 2048), out var image));
        Assert.NotNull(image);
    }

    [Fact]
    public void Payload_over_384_kib_is_rejected_before_decode()
    {
        var big = Convert.ToBase64String(new byte[ChordProInlineImage.MaxImageBytes + 8]);
        Assert.False(ChordProInlineImage.TryParse(
            $"src=\"data:image/png;base64,{big}\"", out var image));
        Assert.Null(image);
    }

    [Fact]
    public void TryCreatePng_round_trips_through_TryParse()
    {
        var bytes = Convert.FromBase64String(TinyPngBase64(12, 14));
        Assert.True(ChordProInlineImage.TryCreatePng(bytes, out var created));
        Assert.NotNull(created);
        Assert.True(ChordProInlineImage.TryParse($"src=\"{created.DataUri}\"", out var parsed));
        Assert.Equal(created, parsed);
    }

    [Fact]
    public void TryCreatePng_rejects_non_png_and_too_big()
    {
        Assert.False(ChordProInlineImage.TryCreatePng("not a png"u8.ToArray(), out _));
        Assert.False(ChordProInlineImage.TryCreatePng(new byte[ChordProInlineImage.MaxImageBytes + 8], out _));
    }

    [Fact]
    public void Image_directive_as_first_line_stays_in_the_body()
    {
        var directive = "{image: src=\"data:image/png;base64," + TinyPngBase64(1, 1) + "\"}";
        var doc = ChordProCodec.Parse(directive + "\n[C]lyric\n", "img.cho");

        Assert.StartsWith("{image:", doc.Body);
        Assert.Contains("[C]lyric", doc.Body);
    }

    [Fact]
    public void Image_directive_after_metadata_is_preserved_verbatim()
    {
        var directive = "{image: src=\"data:image/png;base64," + TinyPngBase64(1, 1) + "\"}";
        var doc = ChordProCodec.Parse(
            "{title: Song}\n{artist: Me}\n\n" + directive + "\n[C]lyric\n", "img.cho");

        Assert.Equal("Song", doc.Metadata.Title);
        Assert.Contains(directive, doc.Body);
        // serialized output keeps the directive byte-for-byte
        Assert.Contains(directive, ChordProCodec.Serialize(doc));
    }
}
