using ChordDesk.Core.Identity;
using ChordDesk.Core.Library;
using ChordDesk.Core.Setlists;
using ChordDesk.Core.Songs;
using ChordDesk.Storage.FileSystem.Repositories;

namespace ChordDesk.Tests;

/// <summary>Regression coverage for the Stage 1 review fixes.</summary>
public class ReviewFixTests
{
    // ---- codec: body-start directives ------------------------------------

    [Theory]
    [InlineData("{start_of_verse}")]
    [InlineData("{start_of_chorus}")]
    [InlineData("{soc}")]
    [InlineData("{start_of_bridge}")]
    [InlineData("{section: Instrumental}")]
    [InlineData("{comment: play twice}")]
    [InlineData("{verse}")]
    [InlineData("{chorus}")]
    public void Body_start_directive_before_first_lyric_goes_to_body_not_unknown(string directive)
    {
        var source = $"{{title: T}}\n{directive}\nSing a line\n";
        var doc = ChordProCodec.Parse(source, "t.cho");

        Assert.Equal("T", doc.Metadata.Title);
        Assert.Equal($"{directive}\nSing a line\n", doc.Body);
        Assert.Empty(doc.UnknownHeader);
    }

    [Fact]
    public void Unterminated_header_directive_is_rejected_loudly()
    {
        var ex = Assert.Throws<InvalidDataException>(() =>
            ChordProCodec.Parse("{title: a broken header\nmore text\n", "bad.cho"));
        Assert.Contains("Unterminated", ex.Message);
    }

    [Fact]
    public void Guid_empty_embedded_id_is_rejected_and_falls_back()
    {
        var source = "{meta: chorddesk_id 00000000-0000-0000-0000-000000000000}\n{title: T}\n\nBody\n";
        var doc = ChordProCodec.Parse(source, "Named.cho");

        Assert.Equal(SongIdentity.FromFileName("Named.cho"), doc.Id);
        Assert.Contains("{meta: chorddesk_id 00000000-0000-0000-0000-000000000000}", doc.UnknownHeader);
    }

    // ---- repository: reads verify identity --------------------------------

    [Fact]
    public async Task Open_returns_null_when_the_file_was_replaced_by_a_different_id()
    {
        using var lib = new TempLibrary();
        var path = lib.WriteSong("swap.cho", "{title: First}\n\nx\n");
        var scan = await lib.Repo.ScanAsync();
        var id = scan.Songs[0].Id;
        Assert.NotNull(await lib.Repo.OpenSongAsync(id));

        // Replace the bytes under the same file name with a different song.
        File.WriteAllText(path, $"{{meta: chorddesk_id {Guid.NewGuid():D}}}\n{{title: Impostor}}\n\ny\n");

        Assert.Null(await lib.Repo.OpenSongAsync(id));
    }

    // ---- repository: setlist files ----------------------------------------

    [Fact]
    public async Task Setlist_file_name_must_match_the_embedded_id()
    {
        using var lib = new TempLibrary();
        var fileId = Guid.NewGuid();
        var json = $$"""{"id":"{{Guid.NewGuid():D}}","name":"Mismatch","entries":[]}""";
        File.WriteAllText(Path.Combine(lib.Repo.SetlistsPath, $"{fileId:D}.json"), json);

        var snapshot = await lib.Repo.ScanAsync();

        Assert.Empty(snapshot.Setlists);
        Assert.Contains(snapshot.Issues, i => i.Kind == LibraryIssueKind.InvalidSetlist);
    }

    [Fact]
    public async Task Setlist_with_null_entry_is_rejected()
    {
        using var lib = new TempLibrary();
        var id = Guid.NewGuid();
        var json = $$"""{"id":"{{id:D}}","name":"Nulls","entries":[null]}""";
        File.WriteAllText(Path.Combine(lib.Repo.SetlistsPath, $"{id:D}.json"), json);

        var snapshot = await lib.Repo.ScanAsync();

        Assert.Empty(snapshot.Setlists);
        Assert.Contains(snapshot.Issues, i => i.Kind == LibraryIssueKind.InvalidSetlist);
    }

    // ---- repository: trash ------------------------------------------------

    [Fact]
    public async Task Every_delete_gets_a_unique_trash_destination()
    {
        using var lib = new TempLibrary();
        var path = lib.WriteSong("comeback.cho", "{title: Again}\n\nx\n");
        var scan = await lib.Repo.ScanAsync();
        var first = await lib.Repo.OpenSongAsync(scan.Songs[0].Id);
        await lib.Repo.DeleteSongAsync(first!);

        // recreate the same file name and delete it again
        lib.WriteSong("comeback.cho", "{title: Again 2}\n\nx\n");
        var rescan = await lib.Repo.ScanAsync();
        var second = await lib.Repo.OpenSongAsync(rescan.Songs[0].Id);
        await lib.Repo.DeleteSongAsync(second!);

        var trashed = Directory.GetFiles(lib.Repo.TrashPath, "comeback.*.cho");
        Assert.Equal(2, trashed.Length);
        Assert.Equal(2, trashed.Distinct().Count());
    }

    // ---- repository: alias ordering ----------------------------------------

    [Fact]
    public async Task Alias_group_is_excluded_before_duplicate_id_filtering()
    {
        using var lib = new TempLibrary();
        var sharedId = Guid.NewGuid();
        // NFC and NFD spellings of "Café" normalize to the same name → alias
        // group (case-only differences can't coexist on Windows).
        lib.WriteSong("Caf\u00e9.cho", $"{{meta: chorddesk_id {sharedId:D}}}\n{{title: Alias A}}\n\nx\n");
        lib.WriteSong("Cafe\u0301.cho", "{title: Alias B}\n\nx\n");
        // Unrelated file that happens to share Alias A's embedded id.
        lib.WriteSong("other.cho", $"{{meta: chorddesk_id {sharedId:D}}}\n{{title: Other}}\n\nx\n");

        var snapshot = await lib.Repo.ScanAsync();

        // Alias filtering runs first: only "other" survives and its duplicate
        // partner was already excluded as an alias, so it stays usable.
        var titles = snapshot.Songs.Select(s => s.Title).ToList();
        Assert.Equal(new[] { "Other" }, titles);
        Assert.Equal(2, snapshot.Issues.Count(i => i.Kind == LibraryIssueKind.DuplicateAlias));
        Assert.DoesNotContain(snapshot.Issues, i => i.Kind == LibraryIssueKind.DuplicateId);
    }

    // ---- repository: version marker ----------------------------------------

    [Fact]
    public void Malformed_or_wrong_version_marker_is_rejected()
    {
        var root = Path.Combine(Path.GetTempPath(), "chorddesk-marker-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "library.json"), "{\"version\":99}");
            using var repo = new FileLibraryRepository(root);
            Assert.Throws<InvalidDataException>(repo.Initialize);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException) { }
            try { File.Delete(root + ".lock"); } catch (IOException) { }
        }

        var root2 = Path.Combine(Path.GetTempPath(), "chorddesk-marker-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root2);
            File.WriteAllText(Path.Combine(root2, "library.json"), "not json at all");
            using var repo = new FileLibraryRepository(root2);
            Assert.Throws<InvalidDataException>(repo.Initialize);
        }
        finally
        {
            try { if (Directory.Exists(root2)) Directory.Delete(root2, true); } catch (IOException) { }
            try { File.Delete(root2 + ".lock"); } catch (IOException) { }
        }
    }

    // ---- repository: fresh _songPaths after mutation -----------------------

    [Fact]
    public async Task Scan_and_mutation_stay_serialized_so_saved_song_opens_without_rescan()
    {
        using var lib = new TempLibrary();
        var doc = ChordProCodec.Parse("{title: Serialized}\n\nx\n", "gen.cho");

        var saved = await lib.Repo.SaveSongAsync(doc, expected: null);
        var opened = await lib.Repo.OpenSongAsync(doc.Id); // no rescan

        Assert.NotNull(opened);
        Assert.Equal(saved.Revision, opened!.Revision);
    }
}
