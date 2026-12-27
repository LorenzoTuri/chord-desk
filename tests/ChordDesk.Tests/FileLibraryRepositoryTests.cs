using System.Text;
using System.Text.Json;
using ChordDesk.Core.Library;
using ChordDesk.Core.Setlists;
using ChordDesk.Core.Songs;
using ChordDesk.Core.Sync;
using ChordDesk.Storage.FileSystem.Archive;
using ChordDesk.Storage.FileSystem.Repositories;

namespace ChordDesk.Tests;

internal sealed class TempLibrary : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public TempLibrary()
    {
        Root = Path.Combine(Path.GetTempPath(), "chorddesk-test-" + Guid.NewGuid().ToString("N"));
        Repo = new FileLibraryRepository(Root);
        Repo.Initialize();
    }

    public string Root { get; }
    public FileLibraryRepository Repo { get; }

    public string WriteSong(string fileName, string source)
    {
        var path = Path.Combine(Repo.SongsPath, fileName);
        File.WriteAllText(path, source, Utf8NoBom);
        return path;
    }

    public void Dispose()
    {
        Repo.Dispose();
        try
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }

        try
        {
            if (File.Exists(Repo.LockPath))
                File.Delete(Repo.LockPath);
        }
        catch (IOException)
        {
        }
    }
}

public class FileLibraryRepositoryTests
{
    private static SongDocument NewDoc(string title, string body = "Body\n") =>
        ChordProCodec.Parse($"{{title: {title}}}\n\n{body}", "generated.cho");

    [Fact]
    public void Initialize_creates_layout_marker_and_beside_root_lock()
    {
        using var lib = new TempLibrary();

        Assert.True(Directory.Exists(lib.Repo.SongsPath));
        Assert.True(Directory.Exists(lib.Repo.SetlistsPath));
        Assert.True(Directory.Exists(lib.Repo.TrashPath));
        Assert.True(File.Exists(Path.Combine(lib.Root, "library.json")));
        Assert.Equal(lib.Root + ".lock", lib.Repo.LockPath); // beside the root, not inside it
        Assert.True(File.Exists(lib.Repo.LockPath));
    }

    [Fact]
    public void Second_instance_cannot_take_the_lock()
    {
        using var lib = new TempLibrary();
        using var second = new FileLibraryRepository(lib.Root);
        Assert.Throws<LibraryLockException>(second.Initialize);
    }

    [Fact]
    public async Task Scan_lists_song_summaries_sorted()
    {
        using var lib = new TempLibrary();
        lib.WriteSong("b.cho", "{title: Beta}\n{artist: X}\n\nx\n");
        lib.WriteSong("a.cho", "{title: Alpha}\n\nx\n");

        var snapshot = await lib.Repo.ScanAsync();

        Assert.Equal(new[] { "Alpha", "Beta" }, snapshot.Songs.Select(s => s.Title));
        Assert.Equal("X", snapshot.Songs[1].Artist);
        Assert.Empty(snapshot.Issues);
    }

    [Fact]
    public async Task Missing_title_loads_with_a_repair_issue()
    {
        using var lib = new TempLibrary();
        lib.WriteSong("noname.cho", "{artist: Someone}\n\nbody\n");

        var snapshot = await lib.Repo.ScanAsync();

        Assert.Single(snapshot.Songs);
        Assert.Contains(snapshot.Issues, i => i.Kind == LibraryIssueKind.MissingTitle && i.RelativePath == "Songs/noname.cho");
    }

    [Fact]
    public async Task Invalid_utf8_file_is_reported_without_blocking_others()
    {
        using var lib = new TempLibrary();
        File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, "bad.cho"), new byte[] { 0xFF, 0xD8, 0x41 });
        lib.WriteSong("good.cho", "{title: Good}\n\nx\n");

        var snapshot = await lib.Repo.ScanAsync();

        Assert.Single(snapshot.Songs);
        Assert.Contains(snapshot.Issues, i => i.Kind == LibraryIssueKind.Invalid && i.RelativePath == "Songs/bad.cho");
    }

    [Fact]
    public async Task Malformed_chordpro_is_reported_without_blocking_other_songs()
    {
        using var lib = new TempLibrary();
        lib.WriteSong("bad.cho", "{title: broken header\n[C]Lyrics\n");
        lib.WriteSong("good.cho", "{title: Good}\n\nx\n");

        var snapshot = await lib.Repo.ScanAsync();

        Assert.Equal("Good", Assert.Single(snapshot.Songs).Title);
        Assert.Contains(snapshot.Issues, i => i.Kind == LibraryIssueKind.Invalid && i.RelativePath == "Songs/bad.cho");
    }

    [Fact]
    public async Task Duplicate_ids_exclude_every_copy_and_report_conflict()
    {
        using var lib = new TempLibrary();
        var id = Guid.NewGuid();
        lib.WriteSong("one.cho", $"{{meta: chorddesk_id {id:D}}}\n{{title: One}}\n\nx\n");
        lib.WriteSong("two.cho", $"{{meta: chorddesk_id {id:D}}}\n{{title: Two}}\n\nx\n");

        var snapshot = await lib.Repo.ScanAsync();

        Assert.Empty(snapshot.Songs);
        Assert.Equal(2, snapshot.Issues.Count(i => i.Kind == LibraryIssueKind.DuplicateId));
        Assert.Null(await lib.Repo.OpenSongAsync(id));
    }

    [Fact]
    public async Task Save_new_writes_guid_file_with_embedded_id()
    {
        using var lib = new TempLibrary();
        var doc = NewDoc("Fresh Song", "[C]la la\n");

        var saved = await lib.Repo.SaveSongAsync(doc, expected: null);

        Assert.Equal($"Songs/{doc.Id:D}.cho", saved.RelativePath);
        var text = File.ReadAllText(Path.Combine(lib.Root, saved.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
        Assert.Contains($"{{meta: chorddesk_id {doc.Id:D}}}", text);
        Assert.Contains("{title: Fresh Song}", text);
        Assert.EndsWith("[C]la la\n", text);

        var reopened = await lib.Repo.OpenSongAsync(doc.Id);
        Assert.NotNull(reopened);
        Assert.Equal("Fresh Song", reopened!.Document.Metadata.Title);
        Assert.Equal(saved.Revision, reopened.Revision);
    }

    [Fact]
    public async Task Save_expected_keeps_external_path_and_embeds_stable_id()
    {
        using var lib = new TempLibrary();
        lib.WriteSong("Hand Named.cho", "{title: Old Title}\n\nline\n");
        var snapshot = await lib.Repo.ScanAsync();
        var opened = await lib.Repo.OpenSongAsync(snapshot.Songs[0].Id);
        Assert.NotNull(opened);

        var edited = opened!.Document with { Metadata = opened.Document.Metadata with { Title = "New Title" } };
        var saved = await lib.Repo.SaveSongAsync(edited, opened);

        Assert.Equal("Songs/Hand Named.cho", saved.RelativePath); // path preserved
        var text = File.ReadAllText(Path.Combine(lib.Repo.SongsPath, "Hand Named.cho"));
        Assert.Contains("{meta: chorddesk_id", text); // gets the stable ID on save
        Assert.Contains("{title: New Title}", text);
    }

    [Fact]
    public async Task External_edit_invalidates_expected_save()
    {
        using var lib = new TempLibrary();
        var path = lib.WriteSong("ext.cho", "{title: T}\n\noriginal\n");
        var snapshot = await lib.Repo.ScanAsync();
        var opened = await lib.Repo.OpenSongAsync(snapshot.Songs[0].Id);

        File.WriteAllText(path, "{title: T}\n\nchanged outside\n", new UTF8Encoding(false));

        var edited = opened!.Document with { Metadata = opened.Document.Metadata with { Title = "T2" } };
        await Assert.ThrowsAsync<LibraryConflictException>(() => lib.Repo.SaveSongAsync(edited, opened));
    }

    [Fact]
    public async Task External_delete_invalidates_save_and_delete()
    {
        using var lib = new TempLibrary();
        var path = lib.WriteSong("gone.cho", "{title: T}\n\nx\n");
        var snapshot = await lib.Repo.ScanAsync();
        var opened = await lib.Repo.OpenSongAsync(snapshot.Songs[0].Id);

        File.Delete(path);

        var edited = opened!.Document with { Metadata = opened.Document.Metadata with { Title = "T2" } };
        await Assert.ThrowsAsync<LibraryConflictException>(() => lib.Repo.SaveSongAsync(edited, opened));
        await Assert.ThrowsAsync<LibraryConflictException>(() => lib.Repo.DeleteSongAsync(opened));
    }

    [Fact]
    public async Task Create_never_clobbers_an_existing_file()
    {
        using var lib = new TempLibrary();
        var doc = NewDoc("Collision");
        var existing = lib.WriteSong($"{doc.Id:D}.cho", "{title: Occupied}\n\nkeep me\n");
        var original = File.ReadAllBytes(existing);

        await Assert.ThrowsAsync<LibraryConflictException>(() => lib.Repo.SaveSongAsync(doc, expected: null));
        Assert.Equal(original, File.ReadAllBytes(existing));
    }

    [Fact]
    public async Task Explicit_id_change_saves_as_a_new_arrangement()
    {
        using var lib = new TempLibrary();
        var saved = await lib.Repo.SaveSongAsync(NewDoc("First"), null);
        var changed = saved.Document with { Id = Guid.NewGuid() };

        var second = await lib.Repo.SaveSongAsync(changed, saved);

        Assert.Equal($"Songs/{changed.Id:D}.cho", second.RelativePath);
        Assert.True(File.Exists(Path.Combine(lib.Root, saved.RelativePath.Replace('/', Path.DirectorySeparatorChar)))); // original untouched
    }

    [Fact]
    public async Task Rename_with_embedded_id_keeps_the_reference()
    {
        using var lib = new TempLibrary();
        var saved = await lib.Repo.SaveSongAsync(NewDoc("Stable"), null);
        var oldPath = Path.Combine(lib.Repo.SongsPath, Path.GetFileName(saved.RelativePath));
        var newPath = Path.Combine(lib.Repo.SongsPath, "Renamed Sheet.cho");
        File.Move(oldPath, newPath);

        var snapshot = await lib.Repo.ScanAsync();
        var reopened = await lib.Repo.OpenSongAsync(saved.Document.Id);

        Assert.NotNull(reopened);
        Assert.Equal("Songs/Renamed Sheet.cho", reopened!.RelativePath);
        Assert.Equal("Stable", reopened.Document.Metadata.Title);
    }

    [Fact]
    public async Task Rename_of_named_file_changes_id_and_breaks_setlist_reference()
    {
        using var lib = new TempLibrary();
        lib.WriteSong("Old Name.cho", "{title: T}\n\nx\n");
        var firstScan = await lib.Repo.ScanAsync();
        var songId = firstScan.Songs[0].Id;

        var setlist = new Setlist(Guid.NewGuid(), "Gig", new[] { new SetlistEntry(Guid.NewGuid(), songId) });
        await lib.Repo.SaveSetlistAsync(setlist);

        File.Move(Path.Combine(lib.Repo.SongsPath, "Old Name.cho"), Path.Combine(lib.Repo.SongsPath, "New Name.cho"));

        var rescan = await lib.Repo.ScanAsync();
        Assert.Null(await lib.Repo.OpenSongAsync(songId)); // old filename-derived id is gone
        var loaded = Assert.Single(rescan.Setlists);
        Assert.Equal(songId, loaded.Entries[0].SongId); // missing reference stays visible
    }

    [Fact]
    public async Task Copy_with_embedded_id_becomes_a_visible_duplicate_conflict()
    {
        using var lib = new TempLibrary();
        var saved = await lib.Repo.SaveSongAsync(NewDoc("Original"), null);
        File.Copy(
            Path.Combine(lib.Repo.SongsPath, Path.GetFileName(saved.RelativePath)),
            Path.Combine(lib.Repo.SongsPath, "copy.cho"));

        var snapshot = await lib.Repo.ScanAsync();

        Assert.Empty(snapshot.Songs);
        Assert.Equal(2, snapshot.Issues.Count(i => i.Kind == LibraryIssueKind.DuplicateId));
    }

    [Fact]
    public async Task Delete_moves_to_trash_excluded_from_scans()
    {
        using var lib = new TempLibrary();
        var saved = await lib.Repo.SaveSongAsync(NewDoc("Doomed"), null);
        var sourcePath = Path.Combine(lib.Repo.SongsPath, Path.GetFileName(saved.RelativePath));
        var content = File.ReadAllText(sourcePath);

        await lib.Repo.DeleteSongAsync(saved);

        // Trash destinations are unique per delete — find the moved copy by content.
        var trashed = Directory.GetFiles(lib.Repo.TrashPath, "*.cho");
        var moved = Assert.Single(trashed);
        Assert.Equal(content, File.ReadAllText(moved));

        var snapshot = await lib.Repo.ScanAsync();
        Assert.Empty(snapshot.Songs);
        Assert.Null(await lib.Repo.OpenSongAsync(saved.Document.Id));
    }

    [Fact]
    public async Task Save_rejects_relative_paths_escaping_the_root()
    {
        using var lib = new TempLibrary();
        var doc = NewDoc("T");
        var forged = new SongSnapshot(doc, "../escape.cho", "any");

        await Assert.ThrowsAsync<ArgumentException>(() => lib.Repo.SaveSongAsync(doc, forged));
    }

    [Fact]
    public async Task Setlist_round_trip_preserves_order_repeats_and_missing_refs()
    {
        using var lib = new TempLibrary();
        var song = (await lib.Repo.SaveSongAsync(NewDoc("In Set"), null)).Document.Id;
        var missing = Guid.NewGuid();
        var setlist = new Setlist(Guid.NewGuid(), "Friday", new[]
        {
            new SetlistEntry(Guid.NewGuid(), song),
            new SetlistEntry(Guid.NewGuid(), missing),
            new SetlistEntry(Guid.NewGuid(), song), // repeat with its own entry id
        });

        await lib.Repo.SaveSetlistAsync(setlist);

        var json = File.ReadAllText(Path.Combine(lib.Repo.SetlistsPath, $"{setlist.Id:D}.json"));
        Assert.Contains("\"songId\"", json); // camelCase on disk

        var snapshot = await lib.Repo.ScanAsync();
        var loaded = Assert.Single(snapshot.Setlists);
        Assert.Equal(setlist.Id, loaded.Id);
        Assert.Equal("Friday", loaded.Name);
        Assert.Equal(new[] { song, missing, song }, loaded.Entries.Select(e => e.SongId));
        Assert.Equal(3, loaded.Entries.Select(e => e.Id).Distinct().Count());
    }

    [Fact]
    public async Task Setlist_with_duplicate_entry_ids_is_reported_invalid()
    {
        using var lib = new TempLibrary();
        var entryId = Guid.NewGuid();
        var setlistId = Guid.NewGuid();
        var json = $$"""
            {"id":"{{setlistId:D}}","name":"Bad","entries":[
              {"id":"{{entryId:D}}","songId":"{{Guid.NewGuid():D}}"},
              {"id":"{{entryId:D}}","songId":"{{Guid.NewGuid():D}}"}
            ]}
            """;
        File.WriteAllText(Path.Combine(lib.Repo.SetlistsPath, $"{setlistId:D}.json"), json);

        var snapshot = await lib.Repo.ScanAsync();

        Assert.Empty(snapshot.Setlists);
        Assert.Contains(snapshot.Issues, i => i.Kind == LibraryIssueKind.InvalidSetlist && i.RelativePath == $"Setlists/{setlistId:D}.json");
    }

    [Fact]
    public async Task Stale_setlist_cannot_overwrite_or_delete_external_edits()
    {
        using var lib = new TempLibrary();
        var setlist = new Setlist(Guid.NewGuid(), "Mine", new[] { new SetlistEntry(Guid.NewGuid(), Guid.NewGuid()) });
        await lib.Repo.SaveSetlistAsync(setlist);
        var stale = Assert.Single((await lib.Repo.ScanAsync()).Setlists);

        // someone else rewrites the file underneath the loaded snapshot
        var path = Path.Combine(lib.Repo.SetlistsPath, $"{stale.Id:D}.json");
        File.WriteAllText(path, $$"""{"id":"{{stale.Id:D}}","name":"External","entries":[]}""");

        await Assert.ThrowsAsync<LibraryConflictException>(
            () => lib.Repo.SaveSetlistAsync(stale with { Name = "Stale edit" }));
        await Assert.ThrowsAsync<LibraryConflictException>(
            () => lib.Repo.DeleteSetlistAsync(stale));

        var rescan = await lib.Repo.ScanAsync();
        Assert.Equal("External", Assert.Single(rescan.Setlists).Name);
    }

    [Fact]
    public async Task Setlist_save_returns_revision_for_next_edit_and_create_does_not_overwrite()
    {
        using var lib = new TempLibrary();
        var setlist = new Setlist(Guid.NewGuid(), "One", new[] { new SetlistEntry(Guid.NewGuid(), Guid.NewGuid()) });

        var saved = await lib.Repo.SaveSetlistAsync(setlist);
        Assert.NotNull(saved.Revision);

        // a fresh object with the same id is create-only — it cannot
        // overwrite the file the first save produced
        await Assert.ThrowsAsync<LibraryConflictException>(
            () => lib.Repo.SaveSetlistAsync(new Setlist(setlist.Id, "Clone", setlist.Entries)));

        var updated = await lib.Repo.SaveSetlistAsync(saved with { Name = "Updated" });
        Assert.NotEqual(saved.Revision, updated.Revision);
        Assert.Equal(updated.Revision, Assert.Single((await lib.Repo.ScanAsync()).Setlists).Revision);
    }

    [Fact]
    public async Task Malformed_setlist_json_is_reported_invalid()
    {
        using var lib = new TempLibrary();
        File.WriteAllText(Path.Combine(lib.Repo.SetlistsPath, $"{Guid.NewGuid():D}.json"), "{not json");

        var snapshot = await lib.Repo.ScanAsync();

        Assert.Contains(snapshot.Issues, i => i.Kind == LibraryIssueKind.InvalidSetlist);
    }

    [Fact]
    public async Task Reparse_point_entries_are_skipped_and_reported()
    {
        using var lib = new TempLibrary();
        var target = lib.WriteSong("real.cho", "{title: Real}\n\nx\n");
        var link = Path.Combine(lib.Repo.SongsPath, "link.cho");
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception)
        {
            return; // cannot create links without privilege on this machine
        }

        var snapshot = await lib.Repo.ScanAsync();

        Assert.Single(snapshot.Songs);
        Assert.Contains(snapshot.Issues, i => i.Kind == LibraryIssueKind.ReparsePoint && i.RelativePath == "Songs/link.cho");
    }

    // ---- imported *.metadata.json sidecars --------------------------------

    private static SyncItemMetadata SidecarFor(Guid id) =>
        new(SyncItemKind.Song, id, ChangedAtUtc: null, ContentFingerprint: null,
            Properties: new Dictionary<string, JsonElement>
            {
                ["rating"] = JsonDocument.Parse("4").RootElement.Clone(),
            });

    [Fact]
    public async Task New_song_writes_the_imported_sidecar_beside_the_chart()
    {
        using var lib = new TempLibrary();
        var doc = NewDoc("Side");
        var metadata = SidecarFor(doc.Id);

        var before = DateTimeOffset.UtcNow;
        await lib.Repo.SaveSongAsync(doc, expected: null, initialMetadata: metadata);
        var after = DateTimeOffset.UtcNow;

        var sidecarPath = Path.Combine(lib.Repo.SongsPath, SyncItemMetadataCodec.FileName(doc.Id));
        var chartPath = Path.Combine(lib.Repo.SongsPath, $"{doc.Id:D}.cho");
        Assert.True(File.Exists(sidecarPath));
        var stored = SyncItemMetadataCodec.Read(
            await File.ReadAllBytesAsync(sidecarPath), SyncItemKind.Song, doc.Id);
        Assert.Equal(SyncItemKind.Song, stored.Kind);
        Assert.Equal(doc.Id, stored.ItemId);
        // no imported stamp → the save supplies a first-party one; the
        // imported properties are kept verbatim
        Assert.Equal(SyncItemMetadataCodec.StampForContent(File.ReadAllBytes(chartPath)),
            stored.ContentFingerprint);
        Assert.InRange(stored.ChangedAtUtc!.Value, before, after);
        Assert.Equal(4, stored.Properties!["rating"].GetInt32());
        Assert.True(File.Exists(chartPath));
    }

    [Fact]
    public async Task An_imported_stamped_sidecar_is_written_byte_exact()
    {
        using var lib = new TempLibrary();
        var doc = NewDoc("Stamped Import");
        var imported = SidecarFor(doc.Id) with
        {
            ChangedAtUtc = new DateTimeOffset(2025, 3, 2, 1, 0, 0, TimeSpan.Zero),
            ContentFingerprint = "imported-fp",
        };
        var expected = SyncItemMetadataCodec.Write(imported);

        await lib.Repo.SaveSongAsync(doc, expected: null, initialMetadata: imported);

        // stamp + date + properties all preserved verbatim — never re-stamped
        Assert.Equal(expected, File.ReadAllBytes(
            Path.Combine(lib.Repo.SongsPath, SyncItemMetadataCodec.FileName(doc.Id))));
    }

    [Fact]
    public async Task A_normal_save_writes_a_stamped_sidecar_and_keeps_its_date_when_unchanged()
    {
        using var lib = new TempLibrary();
        var before = DateTimeOffset.UtcNow;
        var saved = await lib.Repo.SaveSongAsync(NewDoc("Stamped"), null);
        var after = DateTimeOffset.UtcNow;

        var sidecarPath = Path.Combine(lib.Repo.SongsPath, SyncItemMetadataCodec.FileName(saved.Document.Id));
        var chartBytes = File.ReadAllBytes(
            Path.Combine(lib.Repo.SongsPath, Path.GetFileName(saved.RelativePath)));
        var stored = SyncItemMetadataCodec.Read(
            File.ReadAllBytes(sidecarPath), SyncItemKind.Song, saved.Document.Id);
        Assert.Equal(SyncItemMetadataCodec.StampForContent(chartBytes), stored.ContentFingerprint);
        Assert.InRange(stored.ChangedAtUtc!.Value, before, after);
        var firstBytes = File.ReadAllBytes(sidecarPath);

        // re-saving identical content is not a change — the recorded
        // instant (and thus the physical sidecar bytes) is retained
        var resaved = await lib.Repo.SaveSongAsync(saved.Document, saved);
        Assert.Equal(firstBytes, File.ReadAllBytes(sidecarPath));

        // a real change re-stamps with a new instant
        var edited = resaved.Document with { Body = resaved.Document.Body + "more\n" };
        var editStart = DateTimeOffset.UtcNow;
        var updated = await lib.Repo.SaveSongAsync(edited, resaved);
        var stamped = SyncItemMetadataCodec.Read(
            File.ReadAllBytes(sidecarPath), SyncItemKind.Song, updated.Document.Id);
        Assert.Equal(SyncItemMetadataCodec.StampForContent(
            File.ReadAllBytes(Path.Combine(lib.Repo.SongsPath, Path.GetFileName(updated.RelativePath)))),
            stamped.ContentFingerprint);
        Assert.InRange(stamped.ChangedAtUtc!.Value, editStart, DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task An_update_restamps_the_sidecar_keeping_its_properties()
    {
        using var lib = new TempLibrary();
        var saved = await lib.Repo.SaveSongAsync(NewDoc("Rated"), null);
        var sidecarPath = Path.Combine(lib.Repo.SongsPath, SyncItemMetadataCodec.FileName(saved.Document.Id));
        File.WriteAllBytes(sidecarPath, SyncItemMetadataCodec.Write(SidecarFor(saved.Document.Id)));

        var before = DateTimeOffset.UtcNow;
        var updated = await lib.Repo.SaveSongAsync(
            saved.Document with { Body = saved.Document.Body + "chorus\n" }, saved);
        var after = DateTimeOffset.UtcNow;

        var stored = SyncItemMetadataCodec.Read(
            File.ReadAllBytes(sidecarPath), SyncItemKind.Song, saved.Document.Id);
        Assert.Equal(4, stored.Properties!["rating"].GetInt32()); // properties kept
        Assert.Equal(SyncItemMetadataCodec.StampForContent(File.ReadAllBytes(
            Path.Combine(lib.Repo.SongsPath, Path.GetFileName(updated.RelativePath)))),
            stored.ContentFingerprint);
        Assert.InRange(stored.ChangedAtUtc!.Value, before, after);
    }

    [Fact]
    public async Task A_malformed_sidecar_is_left_untouched_by_an_update()
    {
        using var lib = new TempLibrary();
        var saved = await lib.Repo.SaveSongAsync(NewDoc("Gunk"), null);
        var sidecarPath = Path.Combine(lib.Repo.SongsPath, SyncItemMetadataCodec.FileName(saved.Document.Id));
        File.WriteAllBytes(sidecarPath, "{not valid metadata"u8.ToArray());

        var updated = await lib.Repo.SaveSongAsync(
            saved.Document with { Body = saved.Document.Body + "x\n" }, saved);

        Assert.Equal("{not valid metadata"u8.ToArray(), File.ReadAllBytes(sidecarPath));
        Assert.True(File.Exists(Path.Combine(lib.Repo.SongsPath, Path.GetFileName(updated.RelativePath))));
    }

    [Fact]
    public async Task A_fresh_save_refuses_an_occupied_sidecar_path()
    {
        using var lib = new TempLibrary();
        var doc = NewDoc("Blocked");
        var sidecarPath = lib.WriteSong(SyncItemMetadataCodec.FileName(doc.Id), "{\"foreign\":true}");

        await Assert.ThrowsAsync<LibraryConflictException>(() =>
            lib.Repo.SaveSongAsync(doc, expected: null));

        Assert.Equal("{\"foreign\":true}", File.ReadAllText(sidecarPath));
        Assert.False(File.Exists(Path.Combine(lib.Repo.SongsPath, $"{doc.Id:D}.cho")));
    }

    [Fact]
    public async Task Delete_moves_the_sidecar_to_trash_with_the_chart()
    {
        using var lib = new TempLibrary();
        var saved = await lib.Repo.SaveSongAsync(NewDoc("Doomed"), null);
        var sidecarBytes = File.ReadAllBytes(
            Path.Combine(lib.Repo.SongsPath, SyncItemMetadataCodec.FileName(saved.Document.Id)));

        await lib.Repo.DeleteSongAsync(saved);

        // the trashed sidecar keeps its ".metadata." stem inside the
        // unique trash name (<id>.metadata.<guid>.json)
        var moved = Assert.Single(Directory.GetFiles(lib.Repo.TrashPath),
            p => Path.GetFileName(p).Contains(".metadata.", StringComparison.Ordinal));
        Assert.Equal(sidecarBytes, File.ReadAllBytes(moved));
        Assert.Single(Directory.GetFiles(lib.Repo.TrashPath, "*.cho"));
        // only the deletion tombstone remains — no orphan sidecar or chart
        Assert.Equal(new[] { SongDeletionCodec.FileName(saved.Document.Id) },
            Directory.EnumerateFiles(lib.Repo.SongsPath).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Delete_writes_a_permanent_tombstone_before_trashing_the_chart()
    {
        using var lib = new TempLibrary();
        var saved = await lib.Repo.SaveSongAsync(NewDoc("Doomed"), null);
        var before = DateTimeOffset.UtcNow;

        await lib.Repo.DeleteSongAsync(saved);
        var after = DateTimeOffset.UtcNow;

        var markerPath = Path.Combine(lib.Repo.SongsPath, SongDeletionCodec.FileName(saved.Document.Id));
        Assert.True(File.Exists(markerPath));
        var tombstone = SongDeletionCodec.Read(File.ReadAllBytes(markerPath), saved.Document.Id);
        Assert.Equal(saved.Document.Id, tombstone.SongId);
        Assert.InRange(tombstone.DeletedAtUtc, before, after);
        // chart + sidecar left for Trash; the marker stays in Songs/
        Assert.Empty(Directory.EnumerateFiles(lib.Repo.SongsPath, "*.cho"));
        Assert.Empty(Directory.EnumerateFiles(lib.Repo.SongsPath, "*.metadata.json"));
        Assert.Equal(2, Directory.GetFiles(lib.Repo.TrashPath).Length);
    }

    [Fact]
    public async Task Delete_keeps_the_later_instant_of_an_existing_tombstone()
    {
        using var lib = new TempLibrary();
        var saved = await lib.Repo.SaveSongAsync(NewDoc("Restored then doomed"), null);
        var markerPath = Path.Combine(lib.Repo.SongsPath, SongDeletionCodec.FileName(saved.Document.Id));
        var later = DateTimeOffset.UtcNow.AddDays(1);
        File.WriteAllBytes(markerPath,
            SongDeletionCodec.Write(new SongDeletion(saved.Document.Id, later)));

        await lib.Repo.DeleteSongAsync(saved);

        var tombstone = SongDeletionCodec.Read(File.ReadAllBytes(markerPath), saved.Document.Id);
        Assert.Equal(later, tombstone.DeletedAtUtc); // monotonic — never backwards
    }

    [Theory]
    [InlineData("{\"formatVersion\":\"1.0\",\"songId\":\"other\",\"deletedAtUtc\":\"2026-01-01T00:00:00Z\"}")] // wrong id
    [InlineData("garbage")]                                                                                  // malformed
    [InlineData("{\"formatVersion\":\"2.0\"}")]                                                              // wrong version
    public async Task Delete_refuses_to_replace_a_marker_it_cannot_verify(string marker)
    {
        using var lib = new TempLibrary();
        var saved = await lib.Repo.SaveSongAsync(NewDoc("Guarded"), null);
        var markerPath = Path.Combine(lib.Repo.SongsPath, SongDeletionCodec.FileName(saved.Document.Id));
        var original = marker.Replace("other", $"{Guid.NewGuid():D}", StringComparison.Ordinal);
        File.WriteAllText(markerPath, original);

        await Assert.ThrowsAsync<InvalidDataException>(() => lib.Repo.DeleteSongAsync(saved));

        Assert.Equal(original, File.ReadAllText(markerPath)); // marker untouched
        Assert.Single(Directory.EnumerateFiles(lib.Repo.SongsPath, "*.cho")); // song still live
        Assert.Empty(Directory.GetFiles(lib.Repo.TrashPath));
    }

    [Fact]
    public async Task Setlist_saves_stamp_a_sidecar_and_delete_moves_it()
    {
        using var lib = new TempLibrary();
        var setlist = new Setlist(Guid.NewGuid(), "List",
            new[] { new SetlistEntry(Guid.NewGuid(), Guid.NewGuid()) });
        var before = DateTimeOffset.UtcNow;
        var saved = await lib.Repo.SaveSetlistAsync(setlist);
        var after = DateTimeOffset.UtcNow;

        var sidecarPath = Path.Combine(lib.Repo.SetlistsPath, SyncItemMetadataCodec.FileName(setlist.Id));
        var stored = SyncItemMetadataCodec.Read(
            File.ReadAllBytes(sidecarPath), SyncItemKind.Setlist, setlist.Id);
        Assert.Equal(SyncItemMetadataCodec.StampForContent(
            File.ReadAllBytes(Path.Combine(lib.Repo.SetlistsPath, $"{setlist.Id:D}.json"))),
            stored.ContentFingerprint);
        Assert.InRange(stored.ChangedAtUtc!.Value, before, after);

        // byte-identical save keeps the instant; a rename re-stamps
        var same = await lib.Repo.SaveSetlistAsync(saved);
        var firstBytes = File.ReadAllBytes(sidecarPath);
        var renamed = await lib.Repo.SaveSetlistAsync(same with { Name = "Renamed" });
        Assert.NotEqual(firstBytes, File.ReadAllBytes(sidecarPath));

        await lib.Repo.DeleteSetlistAsync(renamed);
        var moved = Assert.Single(Directory.GetFiles(lib.Repo.TrashPath),
            p => Path.GetFileName(p).Contains(".metadata.", StringComparison.Ordinal));
        Assert.Single(Directory.GetFiles(lib.Repo.TrashPath, "*.json"),
            p => !Path.GetFileName(p).Contains(".metadata.", StringComparison.Ordinal));
        Assert.Empty(Directory.EnumerateFiles(lib.Repo.SetlistsPath));
    }

    [Fact]
    public async Task Chart_collision_keeps_the_original_and_removes_the_new_sidecar()
    {
        using var lib = new TempLibrary();
        var doc = NewDoc("Collide");
        var chartPath = lib.WriteSong($"{doc.Id:D}.cho", "{title: Occupant}\n\nstay\n");

        await Assert.ThrowsAsync<LibraryConflictException>(() =>
            lib.Repo.SaveSongAsync(doc, expected: null, initialMetadata: SidecarFor(doc.Id)));

        Assert.Equal("{title: Occupant}\n\nstay\n", File.ReadAllText(chartPath));
        Assert.False(File.Exists(Path.Combine(
            lib.Repo.SongsPath, SyncItemMetadataCodec.FileName(doc.Id))));
    }

    [Fact]
    public async Task Preexisting_foreign_sidecar_is_never_replaced_and_blocks_the_chart()
    {
        using var lib = new TempLibrary();
        var doc = NewDoc("Blocked");
        var sidecarPath = lib.WriteSong(SyncItemMetadataCodec.FileName(doc.Id), "{\"foreign\":true}");

        await Assert.ThrowsAsync<LibraryConflictException>(() =>
            lib.Repo.SaveSongAsync(doc, expected: null, initialMetadata: SidecarFor(doc.Id)));

        Assert.Equal("{\"foreign\":true}", File.ReadAllText(sidecarPath));
        Assert.False(File.Exists(Path.Combine(lib.Repo.SongsPath, $"{doc.Id:D}.cho")));
    }

    [Fact]
    public async Task Sidecar_that_mismatches_the_document_is_rejected_before_writes()
    {
        using var lib = new TempLibrary();
        var doc = NewDoc("Guard");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            lib.Repo.SaveSongAsync(doc, expected: null,
                initialMetadata: SidecarFor(doc.Id) with { ItemId = Guid.NewGuid() }));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            lib.Repo.SaveSongAsync(doc, expected: null,
                initialMetadata: SidecarFor(doc.Id) with { Kind = SyncItemKind.Setlist }));
        Assert.False(File.Exists(Path.Combine(lib.Repo.SongsPath, $"{doc.Id:D}.cho")));

        // an update never accepts a sidecar at all
        var saved = await lib.Repo.SaveSongAsync(doc, expected: null);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            lib.Repo.SaveSongAsync(doc, expected: saved, initialMetadata: SidecarFor(doc.Id)));
    }

    // ---- exclusive-resource Trash cleanup ------------------------------

    private static byte[] TinyPng()
    {
        var png = new byte[33];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(png, 0);
        png[11] = 13;
        png[12] = (byte)'I'; png[13] = (byte)'H'; png[14] = (byte)'D'; png[15] = (byte)'R';
        png[19] = 2; png[23] = 2;
        return png;
    }

    [Fact]
    public async Task Delete_groups_exclusive_png_and_mp3_with_the_chart()
    {
        using var lib = new TempLibrary();
        var audio = SongAudioReferenceTests.Name(1);
        var mp3 = SongAudioReferenceTests.Mp3(fill: 0x5A);
        var png = TinyPng();
        var doc = ChordProCodec.Parse(
            $"{{title: Attached}}\n{{meta: chorddesk_audio_original {audio}}}\n\n{{image: src=\"riff.png\"}}\nbody\n",
            "attached.cho");
        var saved = await lib.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { ["riff.png"] = png, [audio] = mp3 });

        await lib.Repo.DeleteSongAsync(saved);

        Assert.Empty(Directory.EnumerateFiles(lib.Repo.SongsPath, "*.cho"));
        Assert.Empty(Directory.EnumerateFiles(lib.Repo.SongsPath, "*.png"));
        Assert.Empty(Directory.EnumerateFiles(lib.Repo.SongsPath, "*.mp3"));
        Assert.Empty(Directory.GetFiles(lib.Repo.TrashPath)); // nothing flat
        var group = Assert.Single(Directory.GetDirectories(lib.Repo.TrashPath));
        Assert.StartsWith($"{saved.Document.Id:D}.", Path.GetFileName(group), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            new[]
            {
                audio, "riff.png", $"{saved.Document.Id:D}.cho",
                SyncItemMetadataCodec.FileName(saved.Document.Id),
            }.OrderBy(n => n, StringComparer.OrdinalIgnoreCase),
            Directory.EnumerateFiles(group).Select(Path.GetFileName)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
        Assert.Equal(mp3, File.ReadAllBytes(Path.Combine(group, audio)));
        Assert.Equal(png, File.ReadAllBytes(Path.Combine(group, "riff.png")));
    }

    [Fact]
    public async Task Delete_keeps_a_resource_until_the_last_chart_referencing_it()
    {
        using var lib = new TempLibrary();
        var png = TinyPng();
        var first = await lib.Repo.SaveSongAsync(
            ChordProCodec.Parse("{title: First}\n\n{image: riff.png}\nx\n", "first.cho"), null,
            attachments: new Dictionary<string, byte[]> { ["riff.png"] = png });
        var second = await lib.Repo.SaveSongAsync(
            ChordProCodec.Parse("{title: Second}\n\n{image: riff.png}\nx\n", "second.cho"), null);

        await lib.Repo.DeleteSongAsync(first);
        // still referenced by Second — stays, and the delete is a plain flat move
        Assert.True(File.Exists(Path.Combine(lib.Repo.SongsPath, "riff.png")));
        Assert.Empty(Directory.GetDirectories(lib.Repo.TrashPath));
        Assert.Equal(2, Directory.GetFiles(lib.Repo.TrashPath).Length);

        await lib.Repo.DeleteSongAsync(second);
        // the last referencing chart is gone — now the image joins the group
        Assert.False(File.Exists(Path.Combine(lib.Repo.SongsPath, "riff.png")));
        var group = Assert.Single(Directory.GetDirectories(lib.Repo.TrashPath));
        Assert.Contains(Directory.EnumerateFiles(group),
            p => Path.GetFileName(p) == "riff.png");
    }

    [Fact]
    public async Task An_unprovable_sibling_keeps_every_referenced_file()
    {
        using var lib = new TempLibrary();
        var png = TinyPng();
        var saved = await lib.Repo.SaveSongAsync(
            ChordProCodec.Parse("{title: First}\n\n{image: riff.png}\nx\n", "first.cho"), null,
            attachments: new Dictionary<string, byte[]> { ["riff.png"] = png });
        // a sibling chart too large to prove exclusivity over — the scan
        // refuses to guess and every referenced file stays put
        File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, "huge.cho"),
            new byte[(int)(LibraryArchive.MaxSheetBytes + 1)]);

        await lib.Repo.DeleteSongAsync(saved);

        Assert.True(File.Exists(Path.Combine(lib.Repo.SongsPath, "riff.png")));
        Assert.Empty(Directory.GetDirectories(lib.Repo.TrashPath));
        Assert.Equal(2, Directory.GetFiles(lib.Repo.TrashPath).Length); // chart + sidecar, flat
    }

    [Fact]
    public async Task A_forged_sidecar_resource_claim_moves_no_unrelated_file()
    {
        using var lib = new TempLibrary();
        var png = TinyPng();
        var strayPath = Path.Combine(lib.Repo.SongsPath, "stray.png");
        File.WriteAllBytes(strayPath, png);
        var saved = await lib.Repo.SaveSongAsync(
            ChordProCodec.Parse("{title: Plain}\n\nbody\n", "plain.cho"), null);
        // forge the sidecar to claim the stray — the chart is the authority
        File.WriteAllBytes(
            Path.Combine(lib.Repo.SongsPath, SyncItemMetadataCodec.FileName(saved.Document.Id)),
            SyncItemMetadataCodec.Write(new SyncItemMetadata(SyncItemKind.Song, saved.Document.Id,
                DateTimeOffset.UtcNow, "sha256:forged", Resources: new[] { "stray.png" })));

        await lib.Repo.DeleteSongAsync(saved);

        Assert.True(File.Exists(strayPath)); // unreferenced by the chart — untouched
        Assert.Empty(Directory.GetDirectories(lib.Repo.TrashPath)); // no group — flat move
        Assert.Equal(2, Directory.GetFiles(lib.Repo.TrashPath).Length);
    }
}
