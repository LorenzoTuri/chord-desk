using System.IO.Compression;
using System.Text;
using ChordDesk.Core.Songs;

namespace ChordDesk.Tests;

/// <summary>
/// Score companion naming, extension gating and the bounded content
/// preflight — synthetic payloads only: no real score files anywhere.
/// </summary>
public class ScoreFileReferenceTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>A plausible synthetic leaf owned by <paramref name="songId"/>.</summary>
    internal static string Name(Guid songId, string extension = ".gp5", int seed = 1) =>
        $"score-{songId:N}-{new Guid(seed, 0, 0, new byte[8]):N}{extension}";

    /// <summary>Minimal score-partwise MusicXML.</summary>
    internal static byte[] MusicXml() => Utf8NoBom.GetBytes(
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n"
        + "<score-partwise version=\"4.0\"><part-list/></score-partwise>\n");

    /// <summary>MusicXML carrying the standard DOCTYPE the preflight must ignore.</summary>
    internal static byte[] MusicXmlWithDoctype() => Utf8NoBom.GetBytes(
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n"
        + "<!DOCTYPE score-partwise PUBLIC \"-//Recordare//DTD MusicXML 4.0 Partwise//EN\" \"http://www.musicxml.org/dtds/partwise.dtd\">\n"
        + "<score-partwise version=\"4.0\"><part-list/></score-partwise>\n");

    /// <summary>GP3–5 Pascal version string (length byte, then
    /// 'FICHIER GUITAR PRO v…') + filler — signature-level plausibility only.</summary>
    internal static byte[] Gp(int version = 5)
    {
        var header = Encoding.ASCII.GetBytes($"FICHIER GUITAR PRO v{version}.00");
        var bytes = new byte[64];
        bytes[0] = (byte)header.Length; // byte-length-prefixed, as alphaTab reads it
        header.CopyTo(bytes, 1);
        return bytes;
    }

    /// <summary>A BCFZ header whose declared expanded size is plausible —
    /// the proprietary stream itself is never decoded here.</summary>
    internal static byte[] Gpx()
    {
        var bytes = new byte[64];
        "BCFZ"u8.CopyTo(bytes);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(
            bytes.AsSpan(4, 4), 4 + 4100); // 4-byte prefix + one filesystem block
        return bytes;
    }

    /// <summary>A ZIP laid out like the real alphaTab Gp7 exporter: VERSION
    /// marker, Content/ placeholder and the GPIF under Content/.</summary>
    internal static byte[] Gp7Zip() => MakeZip(
        ("VERSION", "7.0"),
        ("Content/", ""),
        ("Content/score.gpif", "<GPIF><GPRevision>7.0</GPRevision></GPIF>"));

    /// <summary>A compressed MusicXML container: META-INF/container.xml + the
    /// rootfile it names.</summary>
    internal static byte[] MxlZip() => MakeZip(
        ("META-INF/container.xml",
            "<?xml version=\"1.0\"?><container><rootfiles>"
            + "<rootfile full-path=\"score.musicxml\"/>"
            + "</rootfiles></container>"),
        ("score.musicxml", Utf8NoBom.GetString(MusicXml())));

    private static byte[] MakeZip(params (string Name, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = zip.CreateEntry(name);
                var bytes = Utf8NoBom.GetBytes(content);
                using var sink = entry.Open();
                sink.Write(bytes, 0, bytes.Length);
            }
        }
        return ms.ToArray();
    }

    [Theory]
    [InlineData(".gp3", true)]
    [InlineData(".gp4", true)]
    [InlineData(".gp5", true)]
    [InlineData(".gpx", true)]
    [InlineData(".gp", true)]
    [InlineData(".musicxml", true)]
    [InlineData(".xml", true)]
    [InlineData(".mxl", true)]
    [InlineData(".GP5", true)]
    [InlineData(".MusicXML", true)]
    [InlineData(".mp3", false)]
    [InlineData(".gp6", false)]
    [InlineData(".gpif", false)]
    [InlineData("gp5", false)]
    [InlineData(null, false)]
    public void IsSupportedExtension_gates_the_score_formats(string? extension, bool expected) =>
        Assert.Equal(expected, ScoreFileReference.IsSupportedExtension(extension));

    [Fact]
    public void Create_produces_an_owner_bound_lowercase_leaf()
    {
        var id = Guid.NewGuid();
        var leaf = ScoreFileReference.Create(id, ".MXL"); // normalized

        Assert.True(ScoreFileReference.IsSafeFileName(leaf));
        Assert.True(ScoreFileReference.BelongsTo(leaf, id));
        Assert.False(ScoreFileReference.BelongsTo(leaf, Guid.NewGuid()));
        Assert.EndsWith(".mxl", leaf, StringComparison.Ordinal);
        Assert.Equal(leaf, Path.GetFileName(leaf));
        Assert.Throws<ArgumentException>(() => ScoreFileReference.Create(id, ".exe"));
    }

    [Fact]
    public void Create_rejects_an_empty_owner_id() =>
        Assert.Throws<ArgumentException>(() => ScoreFileReference.Create(Guid.Empty, ".gp5"));

    [Theory]
    [InlineData("score-0123456789abcdef0123456789abcdef-0123456789abcdef0123456789abcdef.gp5", true)]
    [InlineData("score-0123456789abcdef0123456789abcdef-0123456789abcdef0123456789abcdef.musicxml", true)]
    [InlineData("score-0123456789abcdef0123456789abcdef-0123456789abcdef0123456789abcdef.mxl", true)]
    [InlineData("SCORE-0123456789abcdef0123456789abcdef-0123456789abcdef0123456789abcdef.gp5", false)] // uppercase
    [InlineData("score-0123456789abcdef0123456789abcdef-0123456789abcdef0123456789abcdef.GP5", false)] // lowercase canonically
    [InlineData("score-01234567-89ab-cdef-0123-456789abcdef-0123456789abcdef0123456789abcdef.gp5", false)] // D format
    [InlineData("score-0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef.gp5", false)] // missing separator
    [InlineData("score-00000000000000000000000000000000-0123456789abcdef0123456789abcdef.gp5", false)] // empty owner guid
    [InlineData("score-0123456789abcdef0123456789abcdef-0123456789abcdef0123456789abcdef.mp3", false)]
    [InlineData("score-0123456789abcdef0123456789abcdef-0123456789abcdef0123456789abcdef.gp5.bak", false)]
    [InlineData("../score-0123456789abcdef0123456789abcdef-0123456789abcdef0123456789abcdef.gp5", false)]
    [InlineData("Songs/score-0123456789abcdef0123456789abcdef-0123456789abcdef0123456789abcdef.gp5", false)]
    [InlineData("score-0123456789abcdef0123456789abcdef-.gp5", false)]
    [InlineData("x.gp5", false)]
    [InlineData("", false)]
    public void IsSafeFileName_accepts_only_the_generated_lowercase_shape(string leaf, bool expected) =>
        Assert.Equal(expected, ScoreFileReference.IsSafeFileName(leaf));

    [Fact]
    public void Validate_accepts_each_supported_container()
    {
        var id = Guid.NewGuid();
        ScoreFileReference.Validate(Name(id, ".gp5"), Gp(5));
        ScoreFileReference.Validate(Name(id, ".gp3"), Gp(3));
        ScoreFileReference.Validate(Name(id, ".gp4"), Gp(4));
        ScoreFileReference.Validate(Name(id, ".gpx"), Gpx());
        ScoreFileReference.Validate(Name(id, ".gp"), Gp7Zip());
        ScoreFileReference.Validate(Name(id, ".mxl"), MxlZip());
        ScoreFileReference.Validate(Name(id, ".musicxml"), MusicXml());
        ScoreFileReference.Validate(Name(id, ".xml"), MusicXml());
        ScoreFileReference.Validate(Name(id, ".musicxml"), MusicXmlWithDoctype()); // ignored, never resolved
    }

    [Fact]
    public void Validate_rejects_empty_oversized_and_misnamed_payloads()
    {
        var id = Guid.NewGuid();
        Assert.Throws<InvalidDataException>(() => ScoreFileReference.Validate(Name(id, ".gp5"), Array.Empty<byte>()));
        Assert.Throws<InvalidDataException>(() =>
            ScoreFileReference.Validate(Name(id, ".gp5"), new byte[ScoreFileReference.MaxBytes + 1]));
        Assert.Throws<InvalidDataException>(() => ScoreFileReference.Validate("song.gp5", Gp()));
        Assert.Throws<InvalidDataException>(() => ScoreFileReference.Validate(null!, Gp()));
    }

    [Theory]
    [InlineData(".gp5", new byte[] { 0x50, 0x4B, 0x03, 0x04 })] // ZIP, not a length-prefixed FICHIER
    [InlineData(".gp5", new byte[] { (byte)'F', (byte)'I', (byte)'C', (byte)'H' })] // raw FICHIER at offset 0 is not the wire shape
    [InlineData(".gpx", new byte[] { (byte)'B', (byte)'C', (byte)'F', (byte)'Z', 1 })] // truncated header
    [InlineData(".gpx", new byte[] { 0x50, 0x4B, 0x03, 0x04, 0, 0, 0, 0 })] // no BCFS/BCFZ signature
    [InlineData(".gpx", new byte[] { (byte)'B', (byte)'C', (byte)'F', (byte)'Z', 1, 0, 0, 0 })] // declared expanded size below the filesystem minimum
    [InlineData(".musicxml", new byte[] { (byte)'<', (byte)'h', (byte)'t', (byte)'m', (byte)'l', (byte)'>' })] // wrong root
    public void Validate_rejects_wrong_signatures(string extension, byte[] payload)
    {
        var id = Guid.NewGuid();
        Assert.Throws<InvalidDataException>(() => ScoreFileReference.Validate(Name(id, extension), payload));
    }

    [Fact]
    public void Validate_accepts_the_real_alphatab_gp7_exporter_fixture()
    {
        // tests/ChordDesk.BrowserTests/Fixtures/Score/fixture.gp — written by
        // the vendored alphaTab 1.10 Gp7Exporter; Content/score.gpif layout.
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "fixture.gp");
        Assert.True(File.Exists(path), $"fixture missing at {path}");
        ScoreFileReference.Validate(
            ScoreFileReference.Create(Guid.NewGuid(), ".gp"), File.ReadAllBytes(path));
    }

    [Fact]
    public void Validate_rejects_containers_missing_their_required_entries()
    {
        var id = Guid.NewGuid();
        // .gp without score.gpif
        Assert.Throws<InvalidDataException>(() =>
            ScoreFileReference.Validate(Name(id, ".gp"), MakeZip(("other.xml", "<x/>"))));
        // .mxl without META-INF/container.xml
        Assert.Throws<InvalidDataException>(() =>
            ScoreFileReference.Validate(Name(id, ".mxl"), MakeZip(("score.musicxml", "<x/>"))));
        // .mxl whose container names a rootfile outside the archive
        Assert.Throws<InvalidDataException>(() =>
            ScoreFileReference.Validate(Name(id, ".mxl"), MakeZip(
                ("META-INF/container.xml",
                    "<container><rootfiles><rootfile full-path=\"missing.musicxml\"/></rootfiles></container>"))));
        // .mxl whose container names a traversal rootfile
        Assert.Throws<InvalidDataException>(() =>
            ScoreFileReference.Validate(Name(id, ".mxl"), MakeZip(
                ("META-INF/container.xml",
                    "<container><rootfiles><rootfile full-path=\"../evil.xml\"/></rootfiles></container>"))));
        // .mxl whose rootfile is not MusicXML
        Assert.Throws<InvalidDataException>(() =>
            ScoreFileReference.Validate(Name(id, ".mxl"), MakeZip(
                ("META-INF/container.xml",
                    "<container><rootfiles><rootfile full-path=\"score.xml\"/></rootfiles></container>"),
                ("score.xml", "<html/>"))));
        // a ZIP holding a traversal member is rejected outright
        Assert.Throws<InvalidDataException>(() =>
            ScoreFileReference.Validate(Name(id, ".gp"),
                MakeZip(("score.gpif", "<GPIF/>"), ("../escape.txt", "x"))));
        // not a ZIP at all
        Assert.Throws<InvalidDataException>(() =>
            ScoreFileReference.Validate(Name(id, ".gp"), "not zip bytes"u8.ToArray()));
    }
}
