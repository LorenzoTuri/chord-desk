using System.Text;
using ChordDesk.Core.Sync;

namespace ChordDesk.Tests;

/// <summary>
/// The deletion tombstone codec: canonical write, strict read, name↔id
/// binding and every malformed-input rejection — pure bytes, no provider.
/// </summary>
public class SongDeletionCodecTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    [Fact]
    public void Tombstone_roundtrips_id_and_instant_normalized_to_utc()
    {
        var id = Guid.NewGuid();
        var when = new DateTimeOffset(2026, 2, 3, 10, 30, 0, TimeSpan.FromHours(-5));

        var bytes = SongDeletionCodec.Write(new SongDeletion(id, when));
        Assert.EndsWith($"{id:D}.deleted.json", SongDeletionCodec.FileName(id));
        Assert.Contains("\"formatVersion\":\"1.0\"", Encoding.UTF8.GetString(bytes));

        var read = SongDeletionCodec.Read(bytes, id);
        Assert.Equal(id, read.SongId);
        Assert.Equal(when.ToUniversalTime(), read.DeletedAtUtc);
        Assert.Equal(TimeSpan.Zero, read.DeletedAtUtc.Offset);
    }

    [Theory]
    [InlineData("01234567-89ab-cdef-0123-456789abcdef.deleted.json", true)]
    [InlineData("01234567-89AB-CDEF-0123-456789ABCDEF.DELETED.JSON", true)]
    [InlineData("0123456789abcdef0123456789abcdef.deleted.json", false)] // N format is not bound
    [InlineData("01234567-89ab-cdef-0123-456789abcdef.metadata.json", false)]
    [InlineData("01234567-89ab-cdef-0123-456789abcdef.deleted.json.bak", false)]
    [InlineData("song.deleted.json", false)]
    [InlineData(".deleted.json", false)]
    [InlineData("not-a-guid.deleted.json", false)]
    public void TryGetId_binds_only_canonical_d_format_names(string leaf, bool expected)
    {
        var ok = SongDeletionCodec.TryGetId(leaf, out var id);
        Assert.Equal(expected, ok);
        if (expected)
            Assert.Equal(Guid.Parse("01234567-89ab-cdef-0123-456789abcdef"), id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"formatVersion\":\"2.0\",\"songId\":\"ID\",\"deletedAtUtc\":\"2026-01-01T00:00:00Z\"}")]
    [InlineData("{\"songId\":\"ID\",\"deletedAtUtc\":\"2026-01-01T00:00:00Z\"}")]     // no version
    [InlineData("{\"formatVersion\":\"1.0\",\"songId\":\"ID\"}")]                    // no date
    [InlineData("{\"formatVersion\":\"1.0\",\"deletedAtUtc\":\"2026-01-01T00:00:00Z\"}")] // no id
    public void Read_rejects_malformed_or_wrong_version_tombstones(string json)
    {
        var id = Guid.NewGuid();
        var bytes = Utf8NoBom.GetBytes(json.Replace("ID", $"{id:D}", StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => SongDeletionCodec.Read(bytes, id));
    }

    [Fact]
    public void Read_rejects_a_tombstone_for_a_different_song()
    {
        var written = SongDeletionCodec.Write(new SongDeletion(Guid.NewGuid(), DateTimeOffset.UtcNow));
        Assert.Throws<InvalidDataException>(() => SongDeletionCodec.Read(written, Guid.NewGuid()));
    }

    [Fact]
    public void Read_rejects_an_oversized_tombstone()
    {
        var id = Guid.NewGuid();
        var bytes = new byte[SongDeletionCodec.MaxBytes + 1];
        Assert.Throws<InvalidDataException>(() => SongDeletionCodec.Read(bytes, id));
    }

    [Fact]
    public void Write_and_file_name_reject_an_empty_id()
    {
        Assert.Throws<ArgumentException>(() => SongDeletionCodec.Write(new SongDeletion(Guid.Empty, DateTimeOffset.UtcNow)));
        Assert.Throws<ArgumentException>(() => SongDeletionCodec.FileName(Guid.Empty));
        Assert.Throws<ArgumentException>(() => SongDeletionCodec.Read(new byte[] { 1 }, Guid.Empty));
    }
}
