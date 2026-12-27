using System.Text;
using System.Text.Json;
using ChordDesk.Core.Sync;

namespace ChordDesk.Tests;

/// <summary>
/// The portable sidecar codec: canonical write, strict read, and every
/// malformed-input rejection — pure bytes, no provider involvement.
/// </summary>
public class SyncItemMetadataCodecTests
{
    [Theory]
    [InlineData(SyncItemKind.Song)]
    [InlineData(SyncItemKind.Setlist)]
    public void Metadata_roundtrips_kind_id_instant_fingerprint_and_properties(SyncItemKind kind)
    {
        var id = Guid.NewGuid();
        var changed = new DateTimeOffset(2026, 1, 1, 2, 20, 0, TimeSpan.FromHours(2));
        var properties = new Dictionary<string, JsonElement>
        {
            ["example"] = JsonSerializer.SerializeToElement(new { source = "example", flags = new[] { "a", "b" } }),
        };
        var meta = new SyncItemMetadata(kind, id, changed, "sha256:abc", properties);

        var bytes = SyncItemMetadataCodec.Write(meta);
        Assert.EndsWith($"{id:D}.metadata.json", SyncItemMetadataCodec.FileName(id));

        var read = SyncItemMetadataCodec.Read(bytes, kind, id);
        Assert.Equal(kind, read.Kind);
        Assert.Equal(id, read.ItemId);
        Assert.Equal(changed, read.ChangedAtUtc); // same instant…
        Assert.Equal(TimeSpan.Zero, read.ChangedAtUtc!.Value.Offset); // …normalized to UTC
        Assert.Equal("sha256:abc", read.ContentFingerprint);
        Assert.Equal("example", read.Properties!["example"].GetProperty("source").GetString());
        Assert.Equal("b", read.Properties["example"].GetProperty("flags")[1].GetString());
    }

    [Fact]
    public void Metadata_without_a_stamp_stays_unknown_instead_of_guessing()
    {
        var id = Guid.NewGuid();
        var meta = new SyncItemMetadata(SyncItemKind.Setlist, id, null, null);

        var read = SyncItemMetadataCodec.Read(SyncItemMetadataCodec.Write(meta), SyncItemKind.Setlist, id);

        Assert.Null(read.ChangedAtUtc);
        Assert.Null(read.ContentFingerprint);
        Assert.Null(read.Properties);
    }

    [Fact]
    public void Kind_or_id_mismatch_is_rejected()
    {
        var id = Guid.NewGuid();
        var bytes = SyncItemMetadataCodec.Write(
            new SyncItemMetadata(SyncItemKind.Song, id, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "fp"));

        Assert.Throws<InvalidDataException>(() =>
            SyncItemMetadataCodec.Read(bytes, SyncItemKind.Setlist, id));
        Assert.Throws<InvalidDataException>(() =>
            SyncItemMetadataCodec.Read(bytes, SyncItemKind.Song, Guid.NewGuid()));
    }

    // shared so embedded ids pass identity checks and reach the intended rule
    private static readonly Guid SidecarId = Guid.NewGuid();

    public static IEnumerable<object[]> InvalidSidecars()
    {
        yield return new object[] { Bytes($$"""{"schemaVersion":2,"kind":"song","itemId":"{{SidecarId:D}}"}""") };        // unknown schema
        yield return new object[] { Bytes("""{"schemaVersion":1,"kind":"SONG","itemId":"x"}""") };                       // kind is exact-case
        yield return new object[] { Bytes("""{not json""") };                                                           // malformed JSON
        yield return new object[] { Bytes($$"""{"schemaVersion":1,"kind":"song","itemId":"{{SidecarId:D}}","changedAtUtc":"2026-01-01T00:00:00+00:00"}""") }; // timestamp without fingerprint
        yield return new object[] { Bytes($$"""{"schemaVersion":1,"kind":"song","itemId":"{{SidecarId:D}}","changedAtUtc":"2026-01-01T00:00:00+00:00","contentFingerprint":"  "}""") }; // blank fingerprint
        yield return new object[] { Encoding.UTF8.GetBytes("{\"schemaVersion\":1,\"pad\":\"" + new string('x', SyncItemMetadataCodec.MaxBytes) + "\"}") }; // over the byte bound
    }

    [Theory]
    [MemberData(nameof(InvalidSidecars))]
    public void Malformed_or_inconsistent_sidecars_are_rejected(byte[] bytes)
    {
        Assert.Throws<InvalidDataException>(() =>
            SyncItemMetadataCodec.Read(bytes, SyncItemKind.Song, SidecarId));
    }

    [Fact]
    public void Write_rejects_an_incomplete_stamp_pair_or_bad_fingerprint()
    {
        var id = Guid.NewGuid();
        var time = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        Assert.Throws<ArgumentException>(() =>
            SyncItemMetadataCodec.Write(new SyncItemMetadata(SyncItemKind.Song, id, time, null)));
        Assert.Throws<ArgumentException>(() =>
            SyncItemMetadataCodec.Write(new SyncItemMetadata(SyncItemKind.Song, id, null, "fp")));
        Assert.Throws<ArgumentException>(() =>
            SyncItemMetadataCodec.Write(new SyncItemMetadata(SyncItemKind.Song, id, time, "   ")));
        Assert.Throws<ArgumentException>(() => SyncItemMetadataCodec.FileName(Guid.Empty));
    }

    [Fact]
    public void Numeric_only_schema_one_reads_as_format_1_0_and_reencodes_current()
    {
        // the fixture written before formatVersion existed — equivalent to 1.0
        var json = $$$"""{"schemaVersion":1,"kind":"song","itemId":"{{{SidecarId:D}}}","properties":{"mood":"calm"}}""";
        var meta = SyncItemMetadataCodec.Read(Bytes(json), SyncItemKind.Song, SidecarId);
        Assert.Equal("calm", meta.Properties!["mood"].GetString());

        // write always emits the current pair: legacy int + explicit version
        var encoded = Encoding.UTF8.GetString(SyncItemMetadataCodec.Write(meta));
        Assert.Contains("\"schemaVersion\":1", encoded);
        Assert.Contains("\"formatVersion\":\"1.0\"", encoded);
        Assert.Contains("\"mood\":\"calm\"", encoded);
    }

    public static IEnumerable<object[]> BadFormatVersions()
    {
        yield return new object[] { Bytes($$"""{"schemaVersion":1,"formatVersion":null,"kind":"song","itemId":"{{SidecarId:D}}"}""") };   // explicit null ≠ omitted
        yield return new object[] { Bytes($$"""{"schemaVersion":1,"formatVersion":1,"kind":"song","itemId":"{{SidecarId:D}}"}""") };      // numeric, not the string
        yield return new object[] { Bytes($$"""{"schemaVersion":1,"formatVersion":"2.0","kind":"song","itemId":"{{SidecarId:D}}"}""") };  // future
        yield return new object[] { Bytes($$"""{"schemaVersion":0,"formatVersion":"1.0","kind":"song","itemId":"{{SidecarId:D}}"}""") };  // older schema
    }

    [Theory]
    [MemberData(nameof(BadFormatVersions))]
    public void Unknown_or_future_format_versions_are_rejected(byte[] bytes)
    {
        Assert.Throws<InvalidDataException>(() =>
            SyncItemMetadataCodec.Read(bytes, SyncItemKind.Song, SidecarId));
    }

    [Fact]
    public void StampForContent_emits_the_recognized_first_party_shape()
    {
        var stamp = SyncItemMetadataCodec.StampForContent("content"u8);

        Assert.True(SyncItemMetadataCodec.IsContentStamp(stamp));
        Assert.StartsWith("sha256:", stamp);
        Assert.Equal(71, stamp.Length);
        Assert.NotEqual(stamp, SyncItemMetadataCodec.StampForContent("other"u8));

        Assert.False(SyncItemMetadataCodec.IsContentStamp(null));
        Assert.False(SyncItemMetadataCodec.IsContentStamp("fp"));
        Assert.False(SyncItemMetadataCodec.IsContentStamp("sha256:" + new string('a', 63))); // short
        Assert.False(SyncItemMetadataCodec.IsContentStamp("sha256:" + new string('A', 64))); // uppercase
        Assert.False(SyncItemMetadataCodec.IsContentStamp("sha256:" + new string('g', 64))); // not hex
        Assert.False(SyncItemMetadataCodec.IsContentStamp("sha256x" + new string('a', 64))); // wrong prefix
    }

    [Fact]
    public void RecordContent_stamps_the_content_at_the_supplied_utc_instant()
    {
        var meta = new SyncItemMetadata(SyncItemKind.Song, Guid.NewGuid(), null, null,
            new Dictionary<string, JsonElement>
            {
                ["rating"] = JsonDocument.Parse("4").RootElement.Clone(),
            });

        var stamped = SyncItemMetadataCodec.RecordContent(meta, "bytes"u8,
            new DateTimeOffset(2026, 1, 1, 2, 0, 0, TimeSpan.FromHours(2)));

        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), stamped.ChangedAtUtc); // normalized
        Assert.Equal(SyncItemMetadataCodec.StampForContent("bytes"u8), stamped.ContentFingerprint);
        Assert.Equal(4, stamped.Properties!["rating"].GetInt32()); // carried through
        // the result is codec-writable — a complete stamp pair
        var read = SyncItemMetadataCodec.Read(
            SyncItemMetadataCodec.Write(stamped), SyncItemKind.Song, meta.ItemId);
        Assert.Equal(stamped.ChangedAtUtc, read.ChangedAtUtc);
    }

    // ---- resources (songs only — ≤10 safe distinct companion leaves) ----

    [Fact]
    public void Song_resources_round_trip_and_an_absent_key_reads_unknown()
    {
        var id = Guid.NewGuid();
        var when = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var meta = new SyncItemMetadata(SyncItemKind.Song, id, when, "fp",
            Resources: new[] { "riff.png", "audio-0123456789abcdef0123456789abcdef.mp3" });

        var read = SyncItemMetadataCodec.Read(SyncItemMetadataCodec.Write(meta), SyncItemKind.Song, id);
        Assert.Equal(new[] { "riff.png", "audio-0123456789abcdef0123456789abcdef.mp3" }, read.Resources);

        // a legacy sidecar never carries the key — "unknown", not "none"
        var legacy = new SyncItemMetadata(SyncItemKind.Song, id, when, "fp");
        var legacyBytes = SyncItemMetadataCodec.Write(legacy);
        Assert.DoesNotContain("resources", Encoding.UTF8.GetString(legacyBytes), StringComparison.Ordinal);
        Assert.Null(SyncItemMetadataCodec.Read(legacyBytes, SyncItemKind.Song, id).Resources);
        // an explicit JSON null reads the same way
        var nullKey = Bytes($"{{\"schemaVersion\":1,\"formatVersion\":\"1.0\",\"kind\":\"song\",\"itemId\":\"{id:D}\",\"resources\":null}}");
        Assert.Null(SyncItemMetadataCodec.Read(nullKey, SyncItemKind.Song, id).Resources);
    }

    [Theory]
    [InlineData("../escape.png")]    // separators
    [InlineData("my riff.png")]      // space
    [InlineData("riff.gif")]         // not a png/mp3 leaf
    [InlineData("audio-zzzz.mp3")]   // malformed attachment name
    [InlineData(".hidden.png")]      // leading dot
    public void Write_rejects_an_unsafe_resource_leaf(string name)
    {
        var meta = new SyncItemMetadata(SyncItemKind.Song, Guid.NewGuid(), null, null,
            Resources: new[] { "riff.png", name });
        Assert.Throws<ArgumentException>(() => SyncItemMetadataCodec.Write(meta));
    }

    [Fact]
    public void Resources_reject_duplicates_setlists_and_the_cap()
    {
        var id = Guid.NewGuid();
        Assert.Throws<ArgumentException>(() => SyncItemMetadataCodec.Write(
            new SyncItemMetadata(SyncItemKind.Song, id, null, null,
                Resources: new[] { "RIFF.png", "riff.png" }))); // case-insensitive dup
        Assert.Throws<ArgumentException>(() => SyncItemMetadataCodec.Write(
            new SyncItemMetadata(SyncItemKind.Setlist, id, null, null,
                Resources: new[] { "riff.png" }))); // setlists carry none
        var over = Enumerable.Range(0, SyncItemMetadataCodec.MaxResources + 1)
            .Select(i => $"image-{i:D2}.png").ToArray();
        Assert.Throws<ArgumentException>(() => SyncItemMetadataCodec.Write(
            new SyncItemMetadata(SyncItemKind.Song, id, null, null, Resources: over)));
        // exactly the cap is fine
        var atCap = Enumerable.Range(0, SyncItemMetadataCodec.MaxResources)
            .Select(i => $"image-{i:D2}.png").ToArray();
        SyncItemMetadataCodec.Write(new SyncItemMetadata(SyncItemKind.Song, id, null, null, Resources: atCap));
    }

    [Fact]
    public void Read_rejects_an_invalid_resources_block()
    {
        var id = Guid.NewGuid();
        var bad = Bytes($"{{\"schemaVersion\":1,\"formatVersion\":\"1.0\",\"kind\":\"song\",\"itemId\":\"{id:D}\",\"resources\":[\"../evil.png\"]}}");
        Assert.Throws<InvalidDataException>(() =>
            SyncItemMetadataCodec.Read(bad, SyncItemKind.Song, id));
        var dup = Bytes($"{{\"schemaVersion\":1,\"formatVersion\":\"1.0\",\"kind\":\"song\",\"itemId\":\"{id:D}\",\"resources\":[\"a.png\",\"A.png\"]}}");
        Assert.Throws<InvalidDataException>(() =>
            SyncItemMetadataCodec.Read(dup, SyncItemKind.Song, id));
        var setlist = Bytes($"{{\"schemaVersion\":1,\"formatVersion\":\"1.0\",\"kind\":\"setlist\",\"itemId\":\"{id:D}\",\"resources\":[\"a.png\"]}}");
        Assert.Throws<InvalidDataException>(() =>
            SyncItemMetadataCodec.Read(setlist, SyncItemKind.Setlist, id));
    }

    private static byte[] Bytes(string json) => Encoding.UTF8.GetBytes(json);
}
