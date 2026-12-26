using ChordDesk.Core.Identity;

namespace ChordDesk.Tests;

public class SongIdentityTests
{
    [Fact]
    public void Uuid5_matches_rfc_vector()
    {
        // RFC 9562 example: uuid5(DNS namespace, "python.org")
        var dns = new Guid("6ba7b810-9dad-11d1-80b4-00c04fd430c8");
        var result = SongIdentity.CreateVersion5(dns, "python.org");
        Assert.Equal(new Guid("886313e1-3b8a-5372-9b90-0c9aee199e5d"), result);
        Assert.Equal(5, result.Version);
    }

    [Fact]
    public void Guid_file_name_wins_directly()
    {
        var id = Guid.NewGuid();
        Assert.Equal(id, SongIdentity.FromFileName($"{id:D}.cho"));
    }

    [Fact]
    public void Named_files_get_deterministic_case_insensitive_ids()
    {
        var a = SongIdentity.FromFileName("My Song.cho");
        var b = SongIdentity.FromFileName("MY SONG.cho");
        var c = SongIdentity.FromFileName("my song.cho");
        var other = SongIdentity.FromFileName("Other Song.cho");

        Assert.Equal(a, b);
        Assert.Equal(b, c);
        Assert.NotEqual(a, other);
        Assert.Equal(5, a.Version);
    }
}
