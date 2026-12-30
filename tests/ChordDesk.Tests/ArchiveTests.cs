using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ChordDesk.Core.Library;
using ChordDesk.Core.Setlists;
using ChordDesk.Core.Songs;
using ChordDesk.Core.Sync;
using ChordDesk.Storage.FileSystem.Archive;
using ChordDesk.Storage.FileSystem.Repositories;

namespace ChordDesk.Tests;

/// <summary>Archive round-trip, rejection and crash-recovery tests — all on temp dirs.</summary>
public class ArchiveTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    // Filename feeds ID derivation — vary it so each doc gets a distinct ID.
    private static SongDocument NewDoc(string title, string body = "[G]Body line\n") =>
        ChordProCodec.Parse($"{{title: {title}}}\n\n{body}", $"{title}-{Guid.NewGuid():N}.cho");

    private static MemoryStream MakeZip(params (string Name, string Content)[] entries)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = zip.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open());
                writer.Write(content);
            }
        }
        ms.Position = 0;
        return ms;
    }

    private static MemoryStream MakeZipWithMarker(params (string Name, string Content)[] entries) =>
        MakeZip(new[] { ("library.json", "{\"version\":1}\n") }.Concat(entries).ToArray());

    private static byte[] ReadEntry(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name) ?? throw new Xunit.Sdk.XunitException($"missing entry {name}");
        using var reader = new MemoryStream();
        entry.Open().CopyTo(reader);
        return reader.ToArray();
    }

    private static void CleanSiblings(TempLibrary lib)
    {
        var parent = Path.GetDirectoryName(lib.Root.TrimEnd(Path.DirectorySeparatorChar))!;
        var rootName = Path.GetFileName(lib.Root.TrimEnd(Path.DirectorySeparatorChar));
        foreach (var dir in Directory.EnumerateDirectories(parent, rootName + ".*"))
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
        foreach (var file in Directory.EnumerateFiles(parent, rootName + ".*"))
        {
            try { File.Delete(file); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Round_trip_preserves_ids_and_repeated_setlist_entries()
    {
        using var source = new TempLibrary();
        var songA = await source.Repo.SaveSongAsync(NewDoc("Alpha"), null);
        var songB = await source.Repo.SaveSongAsync(NewDoc("Beta"), null);
        var setlist = new Setlist(Guid.NewGuid(), "Gig", new[]
        {
            new SetlistEntry(Guid.NewGuid(), songA.Document.Id),
            new SetlistEntry(Guid.NewGuid(), songB.Document.Id),
            new SetlistEntry(Guid.NewGuid(), songA.Document.Id), // repeat allowed
        });
        await source.Repo.SaveSetlistAsync(setlist);

        using var archive = new MemoryStream();
        await LibraryArchive.ExportAsync(source.Repo, archive);
        archive.Position = 0;

        using var target = new TempLibrary();
        ILibraryStorage storage = target.Repo; // exercise the neutral contract path
        using IPreparedLibraryRestore prepared = await storage.PrepareRestoreAsync(archive);
        Assert.Equal(2, prepared.SongCount);
        Assert.Equal(1, prepared.SetlistCount);
        Assert.Empty(prepared.Warnings);

        try
        {
            await storage.ApplyRestoreAsync(prepared);
            var snapshot = await target.Repo.ScanAsync();

            Assert.Equal(new[] { songA.Document.Id, songB.Document.Id }.OrderBy(i => i),
                snapshot.Songs.Select(s => s.Id).OrderBy(i => i));
            var restored = Assert.Single(snapshot.Setlists);
            Assert.Equal(setlist.Id, restored.Id);
            Assert.Equal(setlist.Entries.Select(e => e.Id), restored.Entries.Select(e => e.Id));
            Assert.Equal(setlist.Entries.Select(e => e.SongId), restored.Entries.Select(e => e.SongId));
        }
        finally
        {
            CleanSiblings(target);
        }
    }

    [Fact]
    public async Task Foreign_prepared_restore_is_rejected_before_file_io()
    {
        var root = Path.Combine(Path.GetTempPath(), "chorddesk-missing-" + Guid.NewGuid().ToString("N"));
        using var repo = new FileLibraryRepository(root); // uninitialized — root never created
        using var foreign = new FakePreparedRestore();

        await Assert.ThrowsAsync<ArgumentException>(() => repo.ApplyRestoreAsync(foreign));
        await Assert.ThrowsAsync<ArgumentNullException>(() => repo.ApplyRestoreAsync(null!));
        Assert.False(Directory.Exists(root)); // no staging/lock dirs were created
    }

    private sealed class FakePreparedRestore : IPreparedLibraryRestore
    {
        public int SongCount => 0;
        public int SetlistCount => 0;
        public IReadOnlyList<string> Warnings => Array.Empty<string>();
        public void Dispose() { }
    }

    [Fact]
    public async Task Archive_contains_only_marker_songs_and_setlists()
    {
        using var lib = new TempLibrary();
        await lib.Repo.SaveSongAsync(NewDoc("Only"), null);
        lib.WriteSong("stray.cho", "{title: stray}\n"); // scanned but still a song file
        Directory.CreateDirectory(Path.Combine(lib.Repo.TrashPath, "sub"));
        File.WriteAllText(Path.Combine(lib.Repo.TrashPath, "old.cho"), "x");

        using var archive = new MemoryStream();
        await LibraryArchive.ExportAsync(lib.Repo, archive);
        archive.Position = 0;

        using var zip = new ZipArchive(archive, ZipArchiveMode.Read);
        var names = zip.Entries.Select(e => e.FullName).ToList();
        Assert.Contains("library.json", names);
        // *.metadata.json sidecars (real or export-synthesized) are archive members too
        Assert.All(names, n => Assert.Matches(@"^(library\.json|Songs/[^/]+\.cho|Songs/[^/]+\.png|Songs/audio-[0-9a-f]{32}\.mp3|Songs/score-[0-9a-f]{32}-[0-9a-f]{32}\.[a-z0-9]+|Songs/[^/]+\.metadata\.json|Setlists/[^/]+\.json)$", n));
        Assert.DoesNotContain(names, n => n.Contains("Trash"));
    }

    [Fact]
    public async Task Deletion_tombstones_roundtrip_byte_exact_alongside_songs()
    {
        using var source = new TempLibrary();
        var song = await source.Repo.SaveSongAsync(NewDoc("Real"), null);
        var deletedId = Guid.NewGuid();
        var tombstone = SongDeletionCodec.Write(
            new SongDeletion(deletedId, new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero)));
        File.WriteAllBytes(
            Path.Combine(source.Repo.SongsPath, SongDeletionCodec.FileName(deletedId)), tombstone);
        // a tombstone may also coexist with a newer restored chart
        var coexistId = Guid.NewGuid();
        File.WriteAllText(
            Path.Combine(source.Repo.SongsPath, $"{coexistId:D}.cho"),
            $"{{title: Restored}}\n{{meta: chorddesk_id {coexistId:D}}}\n\nagain\n", Utf8NoBom);
        File.WriteAllBytes(
            Path.Combine(source.Repo.SongsPath, SongDeletionCodec.FileName(coexistId)),
            SongDeletionCodec.Write(new SongDeletion(coexistId, DateTimeOffset.UtcNow.AddDays(-2))));

        using var archive = new MemoryStream();
        await LibraryArchive.ExportAsync(source.Repo, archive);
        archive.Position = 0;
        using (var peek = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true))
        {
            Assert.Equal(tombstone,
                ReadEntry(peek, $"Songs/{SongDeletionCodec.FileName(deletedId)}"));
        }

        archive.Position = 0;
        using var target = new TempLibrary();
        using var prepared = await target.Repo.PrepareRestoreAsync(archive);
        try
        {
            await target.Repo.ApplyRestoreAsync(prepared);
            Assert.Equal(tombstone, File.ReadAllBytes(
                Path.Combine(target.Repo.SongsPath, SongDeletionCodec.FileName(deletedId))));
            Assert.True(File.Exists(
                Path.Combine(target.Repo.SongsPath, SongDeletionCodec.FileName(coexistId))));
        }
        finally
        {
            CleanSiblings(target);
        }
    }

    [Fact]
    public async Task A_malformed_tombstone_refuses_the_whole_archive()
    {
        using var lib = new TempLibrary();
        var id = Guid.NewGuid();
        using var zip = MakeZipWithMarker(
            ($"Songs/{id:D}.deleted.json", "{\"formatVersion\":\"9.9\"}"),
            ("Songs/ok.cho", "{title: ok}\n"));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
    }

    [Fact]
    public async Task Corrupt_archive_is_rejected()
    {
        using var lib = new TempLibrary();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, new MemoryStream(Encoding.UTF8.GetBytes("not a zip"))));
    }

    [Theory]
    [InlineData("../escape.cho")]
    [InlineData("Songs/../escape.cho")]
    [InlineData("Songs\\evil.cho")]
    [InlineData("/Songs/abs.cho")]
    [InlineData("Songs/sub/nested.cho")]
    [InlineData("evil.txt")]
    [InlineData("Setlists/x.cho")]          // wrong extension under Setlists
    [InlineData("Songs/x.json")]            // wrong extension under Songs
    [InlineData("C:/Songs/x.cho")]
    public async Task Bad_archive_paths_are_rejected(string badName)
    {
        using var lib = new TempLibrary();
        using var zip = MakeZipWithMarker((badName, "x"), ("Songs/ok.cho", "{title: ok}\n"));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
    }

    [Fact]
    public async Task Duplicate_normalized_paths_are_rejected()
    {
        using var lib = new TempLibrary();
        using var zip = MakeZipWithMarker(
            ("Songs/song.cho", "{title: a}\n"),
            ("Songs/SONG.cho", "{title: b}\n"));
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
        Assert.Contains("duplicate", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Archive_without_marker_is_rejected()
    {
        using var lib = new TempLibrary();
        using var zip = MakeZip(("Songs/ok.cho", "{title: ok}\n"));
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
        Assert.Contains("library.json", ex.Message);
    }

    [Fact]
    public async Task Unsupported_marker_version_is_rejected()
    {
        using var lib = new TempLibrary();
        using var zip = MakeZip(("library.json", "{\"version\":99}\n"), ("Songs/ok.cho", "{title: ok}\n"));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
    }

    [Fact]
    public async Task Oversized_sheet_is_rejected()
    {
        using var lib = new TempLibrary();
        var big = new string('x', (int)(LibraryArchive.MaxSheetBytes + 1));
        using var zip = MakeZipWithMarker(("Songs/huge.cho", "{title: big}\n\n" + big));
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
        Assert.Contains("2 MiB", ex.Message);
    }

    [Fact]
    public async Task Missing_song_reference_restores_with_warning()
    {
        using var lib = new TempLibrary();
        var song = await lib.Repo.SaveSongAsync(NewDoc("Real"), null);
        var missingId = Guid.NewGuid();
        var setlistJson = $$"""{"id":"{{Guid.NewGuid()}}","name":"Has gap","entries":[{"id":"{{Guid.NewGuid()}}","songId":"{{song.Document.Id}}"},{"id":"{{Guid.NewGuid()}}","songId":"{{missingId}}"}]}""";
        var setlistName = $"{Guid.NewGuid():D}.json";
        // setlist filename must equal its embedded id — build both together
        var listId = Guid.NewGuid();
        setlistJson = $$"""{"id":"{{listId}}","name":"Has gap","entries":[{"id":"{{Guid.NewGuid()}}","songId":"{{song.Document.Id}}"},{"id":"{{Guid.NewGuid()}}","songId":"{{missingId}}"}]}""";
        setlistName = $"{listId:D}.json";

        using var zip = MakeZipWithMarker(
            ("Songs/" + Path.GetFileName(song.RelativePath), File.ReadAllText(Path.Combine(lib.Repo.SongsPath, Path.GetFileName(song.RelativePath)))),
            ("Setlists/" + setlistName, setlistJson));

        using var prepared = await LibraryArchive.PrepareRestoreAsync(lib.Repo, zip);
        var warning = Assert.Single(prepared.Warnings);
        Assert.Contains("not in the archive", warning);
    }

    [Fact]
    public async Task Apply_replaces_live_content_and_keeps_a_rollback()
    {
        using var source = new TempLibrary();
        var keep = await source.Repo.SaveSongAsync(NewDoc("Kept"), null);
        using var archive = new MemoryStream();
        await LibraryArchive.ExportAsync(source.Repo, archive);
        archive.Position = 0;

        using var target = new TempLibrary();
        await target.Repo.SaveSongAsync(NewDoc("Doomed"), null);

        using var prepared = await LibraryArchive.PrepareRestoreAsync(target.Repo, archive);
        try
        {
            await LibraryArchive.ApplyRestoreAsync(target.Repo, prepared);
            var snapshot = await target.Repo.ScanAsync();
            Assert.Equal(new[] { keep.Document.Id }, snapshot.Songs.Select(s => s.Id).ToArray());

            var parent = Path.GetDirectoryName(target.Root.TrimEnd(Path.DirectorySeparatorChar))!;
            var rollbacks = Directory.EnumerateDirectories(parent,
                Path.GetFileName(target.Root) + ".rollback-*").ToList();
            Assert.Single(rollbacks);
        }
        finally
        {
            CleanSiblings(target);
        }
    }

    [Fact]
    public async Task Interrupted_restore_recovers_root_from_rollback_on_initialize()
    {
        var root = Path.Combine(Path.GetTempPath(), "chorddesk-test-" + Guid.NewGuid().ToString("N"));
        string rollback;
        {
            var repo = new FileLibraryRepository(root);
            repo.Initialize();
            File.WriteAllText(Path.Combine(repo.SongsPath, "a.cho"), "{title: Survives}\n\nbody\n");
            repo.Dispose();
        }

        // Simulate a crash mid-swap: journal written, root renamed to rollback.
        rollback = root.TrimEnd(Path.DirectorySeparatorChar) + ".rollback-" + Guid.NewGuid().ToString("N");
        Directory.Move(root, rollback);
        File.WriteAllText(root.TrimEnd(Path.DirectorySeparatorChar) + ".restore-journal",
            "{\"phase\":\"swap\",\"rollback\":\"" + Path.GetFileName(rollback) + "\"}\n");

        try
        {
            var repo = new FileLibraryRepository(root);
            repo.Initialize();
            var snapshot = await repo.ScanAsync();
            Assert.Single(snapshot.Songs);
            Assert.Equal("Survives", snapshot.Songs[0].Title);
            Assert.False(File.Exists(root + ".restore-journal"));
            repo.Dispose();
            File.Delete(repo.LockPath);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            try { Directory.Delete(rollback, recursive: true); } catch (IOException) { }
            try { File.Delete(root + ".restore-journal"); } catch (IOException) { }
        }
    }

    [Fact]
    public void Interrupted_restore_with_ambiguous_rollbacks_fails_clearly()
    {
        var root = Path.Combine(Path.GetTempPath(), "chorddesk-test-" + Guid.NewGuid().ToString("N"));
        var a = root + ".rollback-" + Guid.NewGuid().ToString("N");
        var b = root + ".rollback-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        File.WriteAllText(root + ".restore-journal", "{\"phase\":\"swap\"}\n");

        try
        {
            var repo = new FileLibraryRepository(root);
            Assert.Throws<InvalidDataException>(() => repo.Initialize());
            repo.Dispose();
        }
        finally
        {
            Directory.Delete(a, recursive: true);
            Directory.Delete(b, recursive: true);
            File.Delete(root + ".restore-journal");
        }
    }

    [Fact]
    public void Non_guid_rollback_name_is_not_auto_restored()
    {
        var root = Path.Combine(Path.GetTempPath(), "chorddesk-test-" + Guid.NewGuid().ToString("N"));
        var fake = root + ".rollback-backup"; // resembles a rollback but not our naming
        Directory.CreateDirectory(fake);
        File.WriteAllText(root + ".restore-journal", "{\"phase\":\"swap\",\"rollback\":\"x\"}\n");

        try
        {
            var repo = new FileLibraryRepository(root);
            Assert.Throws<InvalidDataException>(() => repo.Initialize());
            repo.Dispose();
            // the impostor folder was never moved into place
            Assert.False(Directory.Exists(root));
            Assert.True(Directory.Exists(fake));
        }
        finally
        {
            Directory.Delete(fake, recursive: true);
            File.Delete(root + ".restore-journal");
        }
    }

    [Fact]
    public async Task Illegal_directory_entries_are_rejected()
    {
        using var lib = new TempLibrary();
        using var zip = new MemoryStream();
        using (var z = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            z.CreateEntry("Songs/");
            z.CreateEntry("evil/");
            WriteEntry(z, "library.json", "{\"version\":1}\n");
            WriteEntry(z, "Songs/ok.cho", "{title: ok}\n");
        }
        zip.Position = 0;
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
        Assert.Contains("directory", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Container_directory_placeholders_are_allowed()
    {
        using var lib = new TempLibrary();
        using var zip = new MemoryStream();
        using (var z = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            z.CreateEntry("Songs/");
            z.CreateEntry("Setlists/");
            WriteEntry(z, "library.json", "{\"version\":1}\n");
            WriteEntry(z, "Songs/ok.cho", "{title: ok}\n\n" + "body\n");
        }
        zip.Position = 0;
        using var prepared = await LibraryArchive.PrepareRestoreAsync(lib.Repo, zip);
        Assert.Equal(1, prepared.SongCount);
    }

    [Theory]
    [InlineData("Songs/CON.cho")]    // DOS device basename
    [InlineData("Songs/LPT1.cho")]   // DOS device basename
    [InlineData("Songs/fi?le.cho")]  // illegal filename char
    [InlineData("Songs/name .cho")]  // stem ends with a space
    [InlineData("Songs/.cho")]       // empty basename
    public async Task Unsafe_entry_file_names_are_rejected(string badName)
    {
        using var lib = new TempLibrary();
        using var zip = MakeZipWithMarker((badName, "{title: x}\n"), ("Songs/ok.cho", "{title: ok}\n\nbody\n"));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
    }

    [Fact]
    public async Task Normalization_colliding_paths_are_rejected()
    {
        using var lib = new TempLibrary();
        var nfc = "Songs/café.cho";              // U+00E9 precomposed
        var nfd = "Songs/café.cho";             // e + U+0301 combining
        using var zip = MakeZipWithMarker(
            (nfc, "{title: a}\n\nbody\n"),
            (nfd, "{title: b}\n\nbody\n"));
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
        Assert.Contains("duplicate", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Symlink_entry_is_rejected()
    {
        using var lib = new TempLibrary();
        using var zip = new MemoryStream();
        bool canMarkSymlink;
        using (var z = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(z, "library.json", "{\"version\":1}\n");
            WriteEntry(z, "Songs/ok.cho", "{title: ok}\n\nbody\n");
            var link = z.CreateEntry("Songs/link.cho");
            try
            {
                link.ExternalAttributes = 0xA1ED << 16; // S_IFLNK | 0755
                canMarkSymlink = true;
            }
            catch (InvalidOperationException)
            {
                canMarkSymlink = false; // platform can't stamp mode bits — skip the assertion
            }
        }
        if (!canMarkSymlink)
            return;
        zip.Position = 0;
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
        Assert.Contains("symbolic link", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Second_instance_cannot_run_recovery_while_first_holds_the_lock()
    {
        var root = Path.Combine(Path.GetTempPath(), "chorddesk-test-" + Guid.NewGuid().ToString("N"));
        var journal = root + ".restore-journal";
        var rollback = root + ".rollback-" + Guid.NewGuid().ToString("N");
        var repo1 = new FileLibraryRepository(root);
        try
        {
            repo1.Initialize(); // first instance holds the sibling lock

            // Crash artifacts planted while instance one is live — a second
            // instance must fail at the lock, BEFORE touching recovery.
            File.WriteAllText(journal, $"{{\"phase\":\"swap\",\"rollback\":\"{Path.GetFileName(rollback)}\"}}\n");
            Directory.CreateDirectory(rollback);

            var repo2 = new FileLibraryRepository(root);
            try
            {
                Assert.Throws<ChordDesk.Core.Library.LibraryLockException>(() => repo2.Initialize());
            }
            finally
            {
                repo2.Dispose();
            }

            Assert.True(File.Exists(journal));      // never consumed
            Assert.True(Directory.Exists(rollback)); // never moved
        }
        finally
        {
            repo1.Dispose();
            try { File.Delete(root + ".lock"); } catch (IOException) { }
            try { File.Delete(journal); } catch (IOException) { }
            try { Directory.Delete(rollback, recursive: true); } catch (IOException) { }
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Journal_designated_rollback_wins_over_extra_siblings()
    {
        var root = Path.Combine(Path.GetTempPath(), "chorddesk-test-" + Guid.NewGuid().ToString("N"));
        string good;
        string junk;
        {
            var repo = new FileLibraryRepository(root);
            repo.Initialize();
            File.WriteAllText(Path.Combine(repo.SongsPath, "a.cho"), "{title: Survives}\n\nbody\n");
            repo.Dispose();
            File.Delete(repo.LockPath);
        }

        good = root + ".rollback-" + Guid.NewGuid().ToString("N");
        Directory.Move(root, good);
        junk = root + ".rollback-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(junk); // an older valid-named sibling must not obstruct recovery
        File.WriteAllText(root + ".restore-journal",
            "{\"phase\":\"swap\",\"rollback\":\"" + Path.GetFileName(good) + "\"}\n");

        try
        {
            var repo = new FileLibraryRepository(root);
            repo.Initialize();
            var snapshot = await repo.ScanAsync();
            var song = Assert.Single(snapshot.Songs);
            Assert.Equal("Survives", song.Title);
            Assert.True(Directory.Exists(junk)); // left alone for manual cleanup
            Assert.False(File.Exists(root + ".restore-journal"));
            repo.Dispose();
            File.Delete(repo.LockPath);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            try { Directory.Delete(good, recursive: true); } catch (IOException) { }
            try { Directory.Delete(junk, recursive: true); } catch (IOException) { }
            try { File.Delete(root + ".restore-journal"); } catch (IOException) { }
        }
    }

    // ---- chart images (flat Songs/*.png) ---------------------------------

    private static byte[] TinyPng(int width, int height)
    {
        var png = new byte[33];
        byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        signature.CopyTo(png, 0);
        png[11] = 13;
        png[12] = (byte)'I'; png[13] = (byte)'H'; png[14] = (byte)'D'; png[15] = (byte)'R';
        png[19] = (byte)width;   // width/height ≤ 255 keeps the tail simple
        png[23] = (byte)height;
        return png;
    }

    private static MemoryStream MakeZipBytes(params (string Name, byte[] Content)[] entries)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = zip.CreateEntry(name);
                using var stream = entry.Open();
                stream.Write(content, 0, content.Length);
            }
        }
        ms.Position = 0;
        return ms;
    }

    [Fact]
    public async Task Song_pngs_export_and_restore_with_their_charts()
    {
        using var source = new TempLibrary();
        var png = TinyPng(4, 4);
        var doc = NewDoc("Imaged", "{image: src=\"riff.png\"}\n[C]x\n");
        await source.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { ["riff.png"] = png });

        using var archive = new MemoryStream();
        await LibraryArchive.ExportAsync(source.Repo, archive);
        archive.Position = 0;

        using (var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true))
            Assert.Contains(zip.Entries, e => e.FullName == "Songs/riff.png");

        using var target = new TempLibrary();
        using var prepared = await LibraryArchive.PrepareRestoreAsync(target.Repo, archive);
        try
        {
            await LibraryArchive.ApplyRestoreAsync(target.Repo, prepared);

            Assert.Equal(png, File.ReadAllBytes(Path.Combine(target.Repo.SongsPath, "riff.png")));
            await target.Repo.ScanAsync(); // restores swap the root — the id map rebuilds on scan
            var reopened = await target.Repo.OpenSongAsync(doc.Id);
            Assert.NotNull(reopened?.Images);
            Assert.Equal(png, reopened!.Images!["riff.png"]);
        }
        finally
        {
            CleanSiblings(target);
        }
    }

    [Fact]
    public async Task Png_entry_with_a_non_png_payload_is_rejected()
    {
        using var lib = new TempLibrary();
        using var zip = MakeZipBytes(
            ("library.json", "{\"version\":1}\n"u8.ToArray()),
            ("Songs/ok.cho", "{title: ok}\n\nbody\n"u8.ToArray()),
            ("Songs/fake.png", "definitely not a png"u8.ToArray()));
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
        Assert.Contains("not a PNG", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Songs/my riff.png")]   // spaces aren't safe leaf names
    [InlineData("Songs/.png")]          // empty stem
    [InlineData("Songs/CON.png")]       // device name
    [InlineData("Songs/naïve.png")]     // non-ASCII
    public async Task Png_entry_with_an_unsafe_leaf_name_is_rejected(string badName)
    {
        using var lib = new TempLibrary();
        using var zip = MakeZipBytes(
            ("library.json", "{\"version\":1}\n"u8.ToArray()),
            ("Songs/ok.cho", "{title: ok}\n\nbody\n"u8.ToArray()),
            (badName, TinyPng(1, 1)));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
    }

    private static void WriteEntry(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(content);
    }

    // ---- sync metadata sidecars (<id>.metadata.json) ---------------------

    [Fact]
    public async Task Sidecars_round_trip_with_their_items()
    {
        using var source = new TempLibrary();
        var song = await source.Repo.SaveSongAsync(NewDoc("Sidecar Song"), null);
        var setlist = new Setlist(Guid.NewGuid(), "Sidecar List",
            new[] { new SetlistEntry(Guid.NewGuid(), song.Document.Id) });
        await source.Repo.SaveSetlistAsync(setlist);

        var stamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var songSidecar = SyncItemMetadataCodec.Write(
            new SyncItemMetadata(SyncItemKind.Song, song.Document.Id, stamp, "song-fp"));
        var setlistSidecar = SyncItemMetadataCodec.Write(
            new SyncItemMetadata(SyncItemKind.Setlist, setlist.Id, stamp, "list-fp"));
        var songSidecarName = SyncItemMetadataCodec.FileName(song.Document.Id);
        var setlistSidecarName = SyncItemMetadataCodec.FileName(setlist.Id);
        File.WriteAllBytes(Path.Combine(source.Repo.SongsPath, songSidecarName), songSidecar);
        File.WriteAllBytes(Path.Combine(source.Repo.SetlistsPath, setlistSidecarName), setlistSidecar);

        using var archive = new MemoryStream();
        await LibraryArchive.ExportAsync(source.Repo, archive);
        archive.Position = 0;
        string[] entryNames;
        using (var inspect = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true))
            entryNames = inspect.Entries.Select(e => e.FullName).ToArray();
        Assert.Contains("Songs/" + songSidecarName, entryNames);
        Assert.Contains("Setlists/" + setlistSidecarName, entryNames);

        using var target = new TempLibrary();
        try
        {
            using var prepared = await LibraryArchive.PrepareRestoreAsync(target.Repo, archive);
            Assert.Equal(1, prepared.SongCount);
            Assert.Equal(1, prepared.SetlistCount);
            await LibraryArchive.ApplyRestoreAsync(target.Repo, prepared);

            // Sidecar bytes are preserved verbatim — never reserialized.
            // (Reads stay inside the try: CleanSiblings' root.* glob removes
            // the swapped-in root on Windows, before assertions would run.)
            Assert.Equal(songSidecar, File.ReadAllBytes(Path.Combine(target.Repo.SongsPath, songSidecarName)));
            Assert.Equal(setlistSidecar, File.ReadAllBytes(Path.Combine(target.Repo.SetlistsPath, setlistSidecarName)));
            var snapshot = await target.Repo.ScanAsync();
            Assert.Empty(snapshot.Issues);
            Assert.Single(snapshot.Songs);
            Assert.Single(snapshot.Setlists); // sidecar is not counted as a setlist
        }
        finally
        {
            CleanSiblings(target);
        }
    }

    [Fact]
    public async Task Orphan_sidecar_is_rejected()
    {
        using var lib = new TempLibrary();
        var id = Guid.NewGuid();
        var sidecar = SyncItemMetadataCodec.Write(new SyncItemMetadata(
            SyncItemKind.Song, id, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "fp"));
        using var zip = MakeZipBytes(
            ("library.json", "{\"version\":1}\n"u8.ToArray()),
            ("Songs/" + SyncItemMetadataCodec.FileName(id), sidecar));
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
        Assert.Contains("no matching item", ex.Message);
    }

    [Fact]
    public async Task Sidecar_with_mismatched_kind_is_rejected()
    {
        using var lib = new TempLibrary();
        var fileName = $"kind-{Guid.NewGuid():N}.cho";
        var doc = ChordProCodec.Parse("{title: Kind}\n\n[G]line\n", fileName);
        // The sidecar name points at the song but its payload says Setlist.
        var sidecar = SyncItemMetadataCodec.Write(new SyncItemMetadata(
            SyncItemKind.Setlist, doc.Id, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "fp"));
        using var zip = MakeZipBytes(
            ("library.json", "{\"version\":1}\n"u8.ToArray()),
            ("Songs/" + fileName, "{title: Kind}\n\n[G]line\n"u8.ToArray()),
            ("Songs/" + SyncItemMetadataCodec.FileName(doc.Id), sidecar));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
    }

    [Fact]
    public async Task Oversized_sidecar_is_rejected_before_apply()
    {
        using var lib = new TempLibrary();
        var big = new byte[SyncItemMetadataCodec.MaxBytes + 1];
        Array.Fill(big, (byte)'x');
        using var zip = MakeZipBytes(
            ("library.json", "{\"version\":1}\n"u8.ToArray()),
            ("Songs/" + SyncItemMetadataCodec.FileName(Guid.NewGuid()), big));
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
        Assert.Contains("64 KiB", ex.Message);
        Assert.Empty(Directory.EnumerateFiles(lib.Repo.SongsPath, "*.metadata.json"));
    }

    [Fact]
    public async Task Non_guid_sidecar_name_is_rejected()
    {
        using var lib = new TempLibrary();
        using var zip = MakeZipBytes(
            ("library.json", "{\"version\":1}\n"u8.ToArray()),
            ("Songs/ok.cho", "{title: ok}\n\nbody\n"u8.ToArray()),
            ("Songs/not-a-guid.metadata.json", "{}"u8.ToArray()));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
    }

    // ---- export-synthesized sidecars (archive only — never live files) ----

    private static byte[] EntryBytes(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    /// <summary>The exact sidecar the export synthesizes for a raw
    /// legacy item file: first-party stamp of the file bytes paired with
    /// the file's own mtime as the best-effort instant.</summary>
    private static byte[] ExpectedSynthesizedSidecar(SyncItemKind kind, Guid id, string path)
    {
        var bytes = File.ReadAllBytes(path);
        return SyncItemMetadataCodec.Write(SyncItemMetadataCodec.RecordContent(
            new SyncItemMetadata(kind, id, null, null), bytes,
            new DateTimeOffset(File.GetLastWriteTimeUtc(path))));
    }

    [Fact]
    public async Task Export_synthesizes_stamped_sidecars_without_touching_the_library()
    {
        using var source = new TempLibrary();
        // legacy items — raw files written before sidecars existed, so the
        // library itself carries none
        const string songSource = "{title: Synth Song}\n\nbody\n";
        var songPath = Path.Combine(source.Repo.SongsPath, "synth-song.cho");
        File.WriteAllText(songPath, songSource, Utf8NoBom);
        var parsed = ChordProCodec.Parse(songSource, "synth-song.cho");
        var setlistId = Guid.NewGuid();
        var setlistSource = $$"""{"id":"{{setlistId:D}}","name":"Synth List","entries":[{"id":"{{Guid.NewGuid():D}}","songId":"{{parsed.Id:D}}"}]}""";
        var setlistPath = Path.Combine(source.Repo.SetlistsPath, $"{setlistId:D}.json");
        File.WriteAllText(setlistPath, setlistSource, Utf8NoBom);

        using var archive = new MemoryStream();
        await LibraryArchive.ExportAsync(source.Repo, archive);
        archive.Position = 0;

        using (var inspect = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true))
        {
            var songSidecar = inspect.GetEntry("Songs/" + SyncItemMetadataCodec.FileName(parsed.Id));
            var setlistSidecar = inspect.GetEntry("Setlists/" + SyncItemMetadataCodec.FileName(setlistId));
            Assert.NotNull(songSidecar);
            Assert.NotNull(setlistSidecar);
            Assert.Equal(ExpectedSynthesizedSidecar(SyncItemKind.Song, parsed.Id, songPath),
                EntryBytes(songSidecar!));
            Assert.Equal(ExpectedSynthesizedSidecar(SyncItemKind.Setlist, setlistId, setlistPath),
                EntryBytes(setlistSidecar!));
            // the stamped pair decodes back — fingerprint of the chart bytes
            var meta = SyncItemMetadataCodec.Read(EntryBytes(songSidecar!), SyncItemKind.Song, parsed.Id);
            Assert.Equal(SyncItemMetadataCodec.StampForContent(Utf8NoBom.GetBytes(songSource)),
                meta.ContentFingerprint);
        }

        // Synthesis is export-only — the live library gains no files.
        Assert.Empty(Directory.EnumerateFiles(source.Repo.SongsPath, "*.metadata.json"));
        Assert.Empty(Directory.EnumerateFiles(source.Repo.SetlistsPath, "*.metadata.json"));
    }

    [Fact]
    public async Task Export_keeps_a_real_sidecar_byte_exact_and_fills_the_rest()
    {
        using var source = new TempLibrary();
        var stamped = await source.Repo.SaveSongAsync(NewDoc("Stamped"), null);
        // a bare legacy chart — raw file, no sidecar on disk
        const string bareSource = "{title: Bare}\n\nbody\n";
        var barePath = Path.Combine(source.Repo.SongsPath, "bare-song.cho");
        File.WriteAllText(barePath, bareSource, Utf8NoBom);
        var bare = ChordProCodec.Parse(bareSource, "bare-song.cho");
        var stamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var real = SyncItemMetadataCodec.Write(
            new SyncItemMetadata(SyncItemKind.Song, stamped.Document.Id, stamp, "fp-1"));
        File.WriteAllBytes(Path.Combine(source.Repo.SongsPath,
            SyncItemMetadataCodec.FileName(stamped.Document.Id)), real);

        using var archive = new MemoryStream();
        await LibraryArchive.ExportAsync(source.Repo, archive);
        archive.Position = 0;
        using var inspect = new ZipArchive(archive, ZipArchiveMode.Read);
        Assert.Equal(real, EntryBytes(
            inspect.GetEntry("Songs/" + SyncItemMetadataCodec.FileName(stamped.Document.Id))!));
        Assert.Equal(ExpectedSynthesizedSidecar(SyncItemKind.Song, bare.Id, barePath),
            EntryBytes(inspect.GetEntry("Songs/" + SyncItemMetadataCodec.FileName(bare.Id))!));
    }

    [Fact]
    public async Task Export_names_the_generated_sidecar_from_the_parsed_id()
    {
        using var source = new TempLibrary();
        // a legacy chart — non-GUID file name, no embedded id directive; the
        // sidecar binds the id the parser derives from the file itself
        const string chartSource = "{title: Old Song}\n\nlyrics\n";
        var parsed = ChordProCodec.Parse(chartSource, "old-song.cho");
        var chartPath = Path.Combine(source.Repo.SongsPath, "old-song.cho");
        File.WriteAllText(chartPath, chartSource, Utf8NoBom);

        using var archive = new MemoryStream();
        await LibraryArchive.ExportAsync(source.Repo, archive);
        archive.Position = 0;
        using var inspect = new ZipArchive(archive, ZipArchiveMode.Read);
        var entry = inspect.GetEntry("Songs/" + SyncItemMetadataCodec.FileName(parsed.Id));
        Assert.NotNull(entry);
        Assert.Equal(ExpectedSynthesizedSidecar(SyncItemKind.Song, parsed.Id, chartPath),
            EntryBytes(entry!));
    }

    [Fact]
    public async Task Export_invents_no_metadata_for_invalid_or_untitled_items()
    {
        using var source = new TempLibrary();
        // parses fine but has no title — unsaveable, so no stub
        File.WriteAllText(Path.Combine(source.Repo.SongsPath, "untitled.cho"),
            "plain words only\n", Utf8NoBom);
        // not even UTF-8 — parse fails outright
        File.WriteAllBytes(Path.Combine(source.Repo.SongsPath, "broken.cho"),
            new byte[] { 0xFF, 0xFE, 0x41, 0x00 });
        // setlist-shaped name but no GUID stem / valid payload
        File.WriteAllText(Path.Combine(source.Repo.SetlistsPath, "not-a-setlist.json"),
            "{}", Utf8NoBom);

        using var archive = new MemoryStream();
        await LibraryArchive.ExportAsync(source.Repo, archive); // invalid content still exports raw
        archive.Position = 0;
        using var inspect = new ZipArchive(archive, ZipArchiveMode.Read);
        Assert.DoesNotContain(inspect.Entries,
            e => e.FullName.EndsWith(SyncItemMetadataCodec.FileSuffix, StringComparison.OrdinalIgnoreCase));
    }

    // ---- audio attachments (flat Songs/audio-<guidN>.mp3) ---------------

    private static SongDocument DocWithAudio(string title, string? original, string? recorded)
    {
        var doc = NewDoc(title);
        return doc with
        {
            Metadata = doc.Metadata with { OriginalAudio = original, RecordedAudio = recorded },
        };
    }

    [Fact]
    public async Task Referenced_mp3s_export_and_restore_orphans_do_not()
    {
        using var source = new TempLibrary();
        var original = SongAudioReferenceTests.Name(21);
        var recorded = SongAudioReferenceTests.Name(22);
        var mp3A = SongAudioReferenceTests.Mp3(fill: 0x51);
        var mp3B = SongAudioReferenceTests.Mp3WithId3();
        var doc = DocWithAudio("Soundtracked", original, recorded);
        await source.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { [original] = mp3A, [recorded] = mp3B });
        // an orphan MP3 in Songs/ — no chart references it
        var orphan = SongAudioReferenceTests.Name(23);
        File.WriteAllBytes(Path.Combine(source.Repo.SongsPath, orphan), SongAudioReferenceTests.Mp3());

        using var archive = new MemoryStream();
        await LibraryArchive.ExportAsync(source.Repo, archive);
        archive.Position = 0;

        using (var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true))
        {
            Assert.Contains(zip.Entries, e => e.FullName == "Songs/" + original);
            Assert.Contains(zip.Entries, e => e.FullName == "Songs/" + recorded);
            Assert.DoesNotContain(zip.Entries, e => e.FullName == "Songs/" + orphan);
            Assert.Equal(2, zip.Entries.Count(e => e.FullName.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)));
        }

        using var target = new TempLibrary();
        using var prepared = await LibraryArchive.PrepareRestoreAsync(target.Repo, archive);
        try
        {
            await LibraryArchive.ApplyRestoreAsync(target.Repo, prepared);

            Assert.Equal(mp3A, File.ReadAllBytes(Path.Combine(target.Repo.SongsPath, original)));
            Assert.Equal(mp3B, File.ReadAllBytes(Path.Combine(target.Repo.SongsPath, recorded)));
            Assert.False(File.Exists(Path.Combine(target.Repo.SongsPath, orphan)));
            await target.Repo.ScanAsync();
            var reopened = await target.Repo.OpenSongAsync(doc.Id);
            Assert.Equal(original, reopened!.Document.Metadata.OriginalAudio);
            Assert.Equal(recorded, reopened.Document.Metadata.RecordedAudio);
        }
        finally
        {
            CleanSiblings(target);
        }
    }

    [Fact]
    public async Task Referenced_but_absent_mp3_does_not_block_export()
    {
        using var source = new TempLibrary();
        var missing = SongAudioReferenceTests.Name(24);
        await source.Repo.SaveSongAsync(DocWithAudio("Dangling Ref", missing, null), null); // no attachment bytes

        using var archive = new MemoryStream();
        await LibraryArchive.ExportAsync(source.Repo, archive);
        archive.Position = 0;
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read);
        Assert.DoesNotContain(zip.Entries, e => e.FullName.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Export_refuses_a_referenced_mp3_corrupted_after_save()
    {
        using var source = new TempLibrary();
        var audio = SongAudioReferenceTests.Name(26);
        var doc = DocWithAudio("Corrupt On Disk", audio, null);
        await source.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { [audio] = SongAudioReferenceTests.Mp3() });

        // the bytes no longer match what a restore would accept — the export
        // must refuse rather than ship a ZIP its own importer rejects
        File.WriteAllBytes(Path.Combine(source.Repo.SongsPath, audio),
            "corrupted after save"u8.ToArray());

        using var archive = new MemoryStream();
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.ExportAsync(source.Repo, archive));
        Assert.Contains("is not a valid MP3", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Mp3_entry_with_a_non_mp3_payload_is_rejected()
    {
        using var lib = new TempLibrary();
        using var zip = MakeZipBytes(
            ("library.json", "{\"version\":1}\n"u8.ToArray()),
            ("Songs/ok.cho", "{title: ok}\n\nbody\n"u8.ToArray()),
            ("Songs/" + SongAudioReferenceTests.Name(25), "definitely not an mp3"u8.ToArray()));
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
        Assert.Contains("not an MP3", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Songs/riff.mp3")]                                    // not the generated shape
    [InlineData("Songs/audio-0123456789abcdef0123456789abcd.mp3")]    // 31 hex digits
    [InlineData("Elsewhere/audio-0123456789abcdef0123456789abcdef.mp3")] // outside Songs/
    public async Task Mp3_entry_with_an_unsafe_path_is_rejected(string badName)
    {
        using var lib = new TempLibrary();
        using var zip = MakeZipBytes(
            ("library.json", "{\"version\":1}\n"u8.ToArray()),
            ("Songs/ok.cho", "{title: ok}\n\nbody\n"u8.ToArray()),
            (badName, SongAudioReferenceTests.Mp3()));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
    }

    // ---- resource lists on real legacy sidecars (ZIP-only enrichment) ---

    [Fact]
    public async Task Export_enriches_a_legacy_sidecar_resource_list_without_touching_the_source()
    {
        using var source = new TempLibrary();
        var audio = SongAudioReferenceTests.Name(7);
        var songSource = $"{{title: Res}}\n{{meta: chorddesk_audio_original {audio}}}\n\n{{image: src=\"riff.png\"}}\nbody\n";
        var songPath = Path.Combine(source.Repo.SongsPath, "res.cho");
        File.WriteAllText(songPath, songSource, Utf8NoBom);
        var parsed = ChordProCodec.Parse(songSource, "res.cho");
        File.WriteAllBytes(Path.Combine(source.Repo.SongsPath, "riff.png"), TinyPng(3, 3));
        File.WriteAllBytes(Path.Combine(source.Repo.SongsPath, audio), SongAudioReferenceTests.Mp3());
        // a real legacy sidecar — predates the resources key; its own stamp,
        // instant and properties must survive the enrichment verbatim
        var stamp = new DateTimeOffset(2025, 5, 5, 5, 5, 5, TimeSpan.Zero);
        var props = new Dictionary<string, JsonElement>
        {
            ["origin"] = JsonDocument.Parse("\"legacy\"").RootElement.Clone(),
        };
        var legacyBytes = SyncItemMetadataCodec.Write(new SyncItemMetadata(
            SyncItemKind.Song, parsed.Id, stamp, "fp-legacy", props));
        var sidecarPath = Path.Combine(source.Repo.SongsPath, SyncItemMetadataCodec.FileName(parsed.Id));
        File.WriteAllBytes(sidecarPath, legacyBytes);

        using var archive = new MemoryStream();
        await LibraryArchive.ExportAsync(source.Repo, archive);
        archive.Position = 0;

        using (var inspect = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true))
        {
            var entry = inspect.GetEntry("Songs/" + SyncItemMetadataCodec.FileName(parsed.Id));
            Assert.NotNull(entry);
            var meta = SyncItemMetadataCodec.Read(EntryBytes(entry!), SyncItemKind.Song, parsed.Id);
            Assert.Equal(new[] { audio, "riff.png" },
                meta.Resources!.OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
            Assert.Equal(stamp, meta.ChangedAtUtc);          // preserved verbatim
            Assert.Equal("fp-legacy", meta.ContentFingerprint);
            Assert.Equal("legacy", meta.Properties!["origin"].GetString());
        }

        // enrichment is archive-only — the library's sidecar is byte-identical
        Assert.Equal(legacyBytes, File.ReadAllBytes(sidecarPath));
    }

    // ---- score companions (flat Songs/score-<id>-<guid>.<ext>) -----------

    private static SongDocument ScoredDoc(string title, string? leaf = null)
    {
        var doc = NewDoc(title);
        return doc with { ScoreFile = leaf ?? ScoreFileReference.Create(doc.Id, ".gp5") };
    }

    private static string ScoreChart(Guid id, string title, string leaf) =>
        $"{{chorddesk_score_v1 {leaf}\n{{title: {title}}}\n{{meta: chorddesk_id {id:D}}}\n\nnotes\n";

    [Fact]
    public async Task Score_companion_round_trips_through_the_archive()
    {
        using var source = new TempLibrary();
        var doc = ScoredDoc("Scored");
        var payload = ScoreFileReferenceTests.Gp();
        await source.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { [doc.ScoreFile!] = payload });
        var chartLeaf = Path.GetFileName(
            (await source.Repo.OpenSongAsync(doc.Id))!.RelativePath);

        using var archive = new MemoryStream();
        await LibraryArchive.ExportAsync(source.Repo, archive);
        archive.Position = 0;
        using (var peek = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true))
        {
            Assert.Equal(payload, ReadEntry(peek, $"Songs/{doc.ScoreFile}"));
            var chart = Utf8NoBom.GetString(ReadEntry(peek, $"Songs/{chartLeaf}"));
            Assert.StartsWith($"{{chorddesk_score_v1 {doc.ScoreFile}\n", chart);
        }

        archive.Position = 0;
        using var target = new TempLibrary();
        using var prepared = await target.Repo.PrepareRestoreAsync(archive);
        try
        {
            await target.Repo.ApplyRestoreAsync(prepared);
            var snapshot = await target.Repo.ScanAsync();
            Assert.Empty(snapshot.Issues);
            var summary = Assert.Single(snapshot.Songs);
            Assert.Equal(doc.ScoreFile, summary.ScoreFile);
            Assert.Equal(payload, await target.Repo.OpenSongScoreAsync(doc.Id));
            Assert.Equal(payload, File.ReadAllBytes(
                Path.Combine(target.Repo.SongsPath, doc.ScoreFile!)));
        }
        finally
        {
            CleanSiblings(target);
        }
    }

    [Fact]
    public async Task Unreferenced_score_companions_do_not_export()
    {
        using var source = new TempLibrary();
        var doc = ScoredDoc("Scored");
        var payload = ScoreFileReferenceTests.Gp();
        await source.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { [doc.ScoreFile!] = payload });
        var orphan = ScoreFileReferenceTests.Name(Guid.NewGuid());
        File.WriteAllBytes(Path.Combine(source.Repo.SongsPath, orphan), payload);

        using var archive = new MemoryStream();
        await LibraryArchive.ExportAsync(source.Repo, archive);
        archive.Position = 0;
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read);
        Assert.Contains(zip.Entries, e => e.FullName == "Songs/" + doc.ScoreFile);
        Assert.DoesNotContain(zip.Entries, e => e.FullName == "Songs/" + orphan);
    }

    [Fact]
    public async Task Export_fails_when_a_referenced_score_is_missing()
    {
        using var lib = new TempLibrary();
        var id = Guid.NewGuid();
        var leaf = ScoreFileReferenceTests.Name(id);
        lib.WriteSong($"{id:D}.cho", ScoreChart(id, "Half Song", leaf));

        using var archive = new MemoryStream();
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.ExportAsync(lib.Repo, archive));
        Assert.Contains(leaf, ex.Message);
    }

    [Fact]
    public async Task Export_fails_when_a_referenced_score_is_corrupted_after_save()
    {
        using var source = new TempLibrary();
        var doc = ScoredDoc("Corrupt On Disk");
        await source.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { [doc.ScoreFile!] = ScoreFileReferenceTests.Gp() });
        File.WriteAllBytes(Path.Combine(source.Repo.SongsPath, doc.ScoreFile!),
            "corrupted after save"u8.ToArray());

        using var archive = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.ExportAsync(source.Repo, archive));
    }

    [Fact]
    public async Task Restore_rejects_a_score_payload_that_fails_the_preflight()
    {
        using var lib = new TempLibrary();
        var id = Guid.NewGuid();
        var leaf = ScoreFileReferenceTests.Name(id);
        using var zip = MakeZipBytes(
            ("library.json", "{\"version\":1}\n"u8.ToArray()),
            ($"Songs/{id:D}.cho", Utf8NoBom.GetBytes(ScoreChart(id, "Bad Score", leaf))),
            ($"Songs/{leaf}", "not a guitar pro file"u8.ToArray()));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
    }

    [Fact]
    public async Task Restore_rejects_a_chart_whose_score_is_not_in_the_archive()
    {
        using var lib = new TempLibrary();
        var id = Guid.NewGuid();
        var leaf = ScoreFileReferenceTests.Name(id);
        using var zip = MakeZipBytes(
            ("library.json", "{\"version\":1}\n"u8.ToArray()),
            ($"Songs/{id:D}.cho", Utf8NoBom.GetBytes(ScoreChart(id, "Orphaned", leaf))));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
    }

    [Theory]
    [InlineData("Songs/score-not-a-name.gp5")]                                       // not the generated shape
    [InlineData("Songs/score-0123456789abcdef0123456789abcdef-0123456789abcdef0123456789abcdef.GP5")] // not lowercase
    [InlineData("Elsewhere/score-0123456789abcdef0123456789abcdef-0123456789abcdef0123456789abcdef.gp5")] // outside Songs/
    public async Task Score_entry_with_an_unsafe_path_is_rejected(string badName)
    {
        using var lib = new TempLibrary();
        using var zip = MakeZipBytes(
            ("library.json", "{\"version\":1}\n"u8.ToArray()),
            ("Songs/ok.cho", "{title: ok}\n\nbody\n"u8.ToArray()),
            (badName, ScoreFileReferenceTests.Gp()));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LibraryArchive.PrepareRestoreAsync(lib.Repo, zip));
    }

    [Fact]
    public async Task Restore_accepts_a_wellformed_score_companion()
    {
        using var lib = new TempLibrary();
        var id = Guid.NewGuid();
        var leaf = ScoreFileReferenceTests.Name(id);
        using var zip = MakeZipBytes(
            ("library.json", "{\"version\":1}\n"u8.ToArray()),
            ($"Songs/{id:D}.cho", Utf8NoBom.GetBytes(ScoreChart(id, "Packed", leaf))),
            ($"Songs/{leaf}", ScoreFileReferenceTests.Gp()));
        var prepared = await LibraryArchive.PrepareRestoreAsync(lib.Repo, zip);
        try
        {
            Assert.Equal(1, prepared.SongCount);
        }
        finally
        {
            prepared.Dispose();
            CleanSiblings(lib);
        }
    }
}
