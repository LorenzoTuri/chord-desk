using System.Text;
using ChordDesk.Core.Library;
using ChordDesk.Core.Sync;
using ChordDesk.Storage.FileSystem.Repositories;
using ChordDesk.Sync.FileSystem;
using Microsoft.Extensions.DependencyInjection;

namespace ChordDesk.Tests;

public class FolderLibraryExchangeTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly IFolderLibraryExchange Exchange = CreateExchange();

    // The provider is a stateless singleton — resolving it inside a disposed
    // provider is safe and keeps no ServiceProvider alive for the run.
    private static IFolderLibraryExchange CreateExchange()
    {
        using var provider = new ServiceCollection()
            .AddFileSystemSync()
            .BuildServiceProvider();
        return provider.GetRequiredService<IFolderLibraryExchange>();
    }

    private static string NewParent()
    {
        var parent = Path.Combine(Path.GetTempPath(), "chorddesk-xchg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(parent);
        return parent;
    }

    private static string PartnerOf(string parent) => Path.Combine(parent, "ChordDesk Sync");

    private static string SongSource(Guid id, string title, string? body = null) =>
        $"{{title: {title}}}\n{{meta: chorddesk_id {id:D}}}\n\n{body ?? "lyrics\n"}";

    private static byte[] Png(byte seed) => new byte[]
    {
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,             // PNG signature
        0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R',  // IHDR length + type
        0, 0, 0, 1, 0, 0, 0, 1, 8, 6, 0, 0, seed,                 // 1x1 image data
        0, 0, 0, 0,                                               // CRC
    };

    private static string SetlistJson(Guid id, string name, Guid? songId = null) =>
        $"{{\"id\":\"{id:D}\",\"name\":\"{name}\",\"entries\":["
        + (songId is { } s ? $"{{\"id\":\"{Guid.NewGuid():D}\",\"songId\":\"{s:D}\"}}" : "")
        + "]}";

    private static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private static void InitRemote(string dest)
    {
        Directory.CreateDirectory(Path.Combine(dest, "Songs"));
        Directory.CreateDirectory(Path.Combine(dest, "Setlists"));
        File.WriteAllText(Path.Combine(dest, "library.json"),
            $"{{\"version\":1,\"chordDeskExchangeId\":\"{Guid.NewGuid():D}\"}}\n", Utf8NoBom);
    }

    [Fact]
    public async Task Exchange_copies_song_image_sidecar_and_setlist_both_ways_with_exact_bytes()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            var setlistId = Guid.NewGuid();
            var png = Png(7);
            var song = SongSource(songId, "Local Song", "{image: src=\"shared.png\"}\nlyrics\n");
            var sidecar = SyncItemMetadataCodec.Write(
                new SyncItemMetadata(SyncItemKind.Song, songId, null, null));
            var setlist = SetlistJson(setlistId, "Friday", songId);
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{songId:D}.cho"), song, Utf8NoBom);
            File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, "shared.png"), png);
            File.WriteAllBytes(
                Path.Combine(lib.Repo.SongsPath, SyncItemMetadataCodec.FileName(songId)), sidecar);
            File.WriteAllText(
                Path.Combine(lib.Repo.SetlistsPath, $"{setlistId:D}.json"), setlist, Utf8NoBom);

            var dest = PartnerOf(parent);
            InitRemote(dest);
            var remoteSongId = Guid.NewGuid();
            var remoteSetlistId = Guid.NewGuid();
            var remoteSong = SongSource(remoteSongId, "Remote Song");
            var remoteSetlist = SetlistJson(remoteSetlistId, "Remote Set");
            File.WriteAllText(Path.Combine(dest, "Songs", $"{remoteSongId:D}.cho"), remoteSong, Utf8NoBom);
            File.WriteAllText(Path.Combine(dest, "Setlists", $"{remoteSetlistId:D}.json"), remoteSetlist, Utf8NoBom);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.Equal(Path.GetFullPath(dest), preview.DestinationPath);
            Assert.Equal(4, preview.Entries.Count);
            Assert.Equal(FolderExchangeDirection.ToSharedFolder,
                preview.Entries.Single(e => e.ItemId == songId).Direction);
            Assert.Equal(FolderExchangeDirection.ToSharedFolder,
                preview.Entries.Single(e => e.ItemId == setlistId).Direction);
            Assert.Equal(FolderExchangeDirection.ToDevice,
                preview.Entries.Single(e => e.ItemId == remoteSongId).Direction);
            Assert.Equal(FolderExchangeDirection.ToDevice,
                preview.Entries.Single(e => e.ItemId == remoteSetlistId).Direction);
            Assert.DoesNotContain(preview.Entries, e => e.Direction == FolderExchangeDirection.Conflict);

            var applied = await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview);
            Assert.Equal(4, applied);

            Assert.Equal(Utf8NoBom.GetBytes(song),
                File.ReadAllBytes(Path.Combine(dest, "Songs", $"{songId:D}.cho")));
            Assert.Equal(png, File.ReadAllBytes(Path.Combine(dest, "Songs", "shared.png")));
            Assert.Equal(sidecar,
                File.ReadAllBytes(Path.Combine(dest, "Songs", SyncItemMetadataCodec.FileName(songId))));
            Assert.Equal(Utf8NoBom.GetBytes(setlist),
                File.ReadAllBytes(Path.Combine(dest, "Setlists", $"{setlistId:D}.json")));
            Assert.Equal(Utf8NoBom.GetBytes(remoteSong),
                File.ReadAllBytes(Path.Combine(lib.Repo.SongsPath, $"{remoteSongId:D}.cho")));
            Assert.Equal(Utf8NoBom.GetBytes(remoteSetlist),
                File.ReadAllBytes(Path.Combine(lib.Repo.SetlistsPath, $"{remoteSetlistId:D}.json")));

            // No archives anywhere in the exchange format.
            Assert.Empty(Directory.EnumerateFiles(parent, "*.zip", SearchOption.AllDirectories));
            Assert.Empty(Directory.EnumerateFiles(lib.Root, "*.zip", SearchOption.AllDirectories));
        }
        finally
        {
            TryDelete(parent);
        }
    }

    [Fact]
    public async Task Preview_creates_no_folder_lock_or_marker()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{songId:D}.cho"),
                SongSource(songId, "Solo"), Utf8NoBom);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);

            Assert.Single(preview.Entries, e => e.ItemId == songId);
            Assert.False(Directory.Exists(PartnerOf(parent)));
            Assert.False(File.Exists(PartnerOf(parent) + ".lock"));
            Assert.False(File.Exists(Path.Combine(parent, "library.json")));
        }
        finally
        {
            TryDelete(parent);
        }
    }

    [Fact]
    public async Task Same_id_with_different_content_is_a_conflict_and_nothing_moves()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var id = Guid.NewGuid();
            var local = SongSource(id, "Local Version");
            var remote = SongSource(id, "Remote Version");
            var dest = PartnerOf(parent);
            InitRemote(dest);
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{id:D}.cho"), local, Utf8NoBom);
            File.WriteAllText(Path.Combine(dest, "Songs", $"{id:D}.cho"), remote, Utf8NoBom);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            var entry = Assert.Single(preview.Entries);
            Assert.Equal(FolderExchangeDirection.Conflict, entry.Direction);
            Assert.Equal(id, entry.ItemId);

            var applied = await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview);
            Assert.Equal(0, applied);
            Assert.Equal(local, File.ReadAllText(Path.Combine(lib.Repo.SongsPath, $"{id:D}.cho")));
            Assert.Equal(remote, File.ReadAllText(Path.Combine(dest, "Songs", $"{id:D}.cho")));
        }
        finally
        {
            TryDelete(parent);
        }
    }

    [Fact]
    public async Task Apply_refuses_after_a_third_party_write_on_either_side()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{songId:D}.cho"),
                SongSource(songId, "First"), Utf8NoBom);

            // Remote write between preview and apply → refused before anything moves.
            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            var dest = PartnerOf(parent);
            Assert.False(Directory.Exists(dest));
            var sibling = Path.Combine(parent, "sibling.txt");
            await File.WriteAllTextAsync(sibling, "planted while previewed");
            // A third party creating the partner itself must not be treated as absent.
            InitRemote(dest);
            var foreign = Path.Combine(dest, "Songs", "foreign.cho");
            File.WriteAllText(foreign, "{title: Foreign}\n\nx\n", Utf8NoBom);
            await Assert.ThrowsAsync<LibraryConflictException>(
                () => Exchange.ApplyFolderExchangeAsync(lib.Repo, preview));
            Assert.Equal("{title: Foreign}\n\nx\n", File.ReadAllText(foreign));

            // Local write between preview and apply → refused, remote untouched.
            var preview2 = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            File.AppendAllText(Path.Combine(lib.Repo.SongsPath, $"{songId:D}.cho"), "extra\n");
            await Assert.ThrowsAsync<LibraryConflictException>(
                () => Exchange.ApplyFolderExchangeAsync(lib.Repo, preview2));
            Assert.Equal("{title: Foreign}\n\nx\n", File.ReadAllText(foreign));
        }
        finally
        {
            TryDelete(parent);
        }
    }

    [Fact]
    public async Task Missing_or_vanished_parent_is_an_error_never_an_absent_partner()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        Directory.Delete(parent);

        await Assert.ThrowsAsync<IOException>(() => Exchange.PreviewFolderExchangeAsync(lib.Repo, parent));
        Directory.CreateDirectory(parent);
        try
        {
            var songId = Guid.NewGuid();
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{songId:D}.cho"),
                SongSource(songId, "Alive"), Utf8NoBom);
            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Directory.Delete(parent, recursive: true); // "unplugged" between preview and apply
            await Assert.ThrowsAnyAsync<IOException>( // DirectoryNotFoundException from the lock open
                () => Exchange.ApplyFolderExchangeAsync(lib.Repo, preview));
        }
        finally
        {
            TryDelete(parent);
        }
    }

    [Fact]
    public async Task Overlap_with_the_open_library_is_rejected()
    {
        using var lib = new TempLibrary();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Exchange.PreviewFolderExchangeAsync(lib.Repo, lib.Root));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Exchange.PreviewFolderExchangeAsync(lib.Repo, lib.Repo.SongsPath));
    }

    [Fact]
    public async Task Reparse_point_parent_is_rejected()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var real = Path.Combine(parent, "real");
            Directory.CreateDirectory(real);
            var link = Path.Combine(parent, "link");
            try
            {
                Directory.CreateSymbolicLink(link, real);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return; // symlinks need a privilege this sandbox lacks — nothing to assert
            }

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => Exchange.PreviewFolderExchangeAsync(lib.Repo, link));
        }
        finally
        {
            TryDelete(parent);
        }
    }

    [Fact]
    public async Task Occupied_target_path_becomes_a_conflict_not_an_overwrite()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            var localPng = Png(1);
            var remotePng = Png(2); // same name, different bytes
            File.WriteAllText(
                Path.Combine(lib.Repo.SongsPath, $"{songId:D}.cho"),
                SongSource(songId, "With Image", "{image: src=\"shared.png\"}\nlyrics\n"), Utf8NoBom);
            File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, "shared.png"), localPng);

            var dest = PartnerOf(parent);
            InitRemote(dest);
            File.WriteAllBytes(Path.Combine(dest, "Songs", "shared.png"), remotePng);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            var entry = Assert.Single(preview.Entries, e => e.ItemId == songId);
            Assert.Equal(FolderExchangeDirection.Conflict, entry.Direction);

            var applied = await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview);
            Assert.Equal(0, applied);
            Assert.Equal(remotePng, File.ReadAllBytes(Path.Combine(dest, "Songs", "shared.png")));
            Assert.Equal(localPng, File.ReadAllBytes(Path.Combine(lib.Repo.SongsPath, "shared.png")));
        }
        finally
        {
            TryDelete(parent);
        }
    }

    [Fact]
    public async Task Existing_partner_folder_without_the_marker_is_refused()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var dest = PartnerOf(parent);
            Directory.CreateDirectory(dest);
            File.WriteAllText(Path.Combine(dest, "readme.txt"), "not ours", Utf8NoBom);

            await Assert.ThrowsAsync<InvalidDataException>(
                () => Exchange.PreviewFolderExchangeAsync(lib.Repo, parent));
        }
        finally
        {
            TryDelete(parent);
        }
    }

    [Fact]
    public async Task An_ordinary_library_at_the_partner_path_is_never_claimed()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            // A plain library (no exchange id in the marker) must not be
            // adopted as the managed partner — even at the reserved name.
            var dest = PartnerOf(parent);
            Directory.CreateDirectory(Path.Combine(dest, "Songs"));
            File.WriteAllText(Path.Combine(dest, "library.json"), "{\"version\":1}\n", Utf8NoBom);
            File.WriteAllText(Path.Combine(dest, "Songs", "plain.cho"),
                "{title: Plain}\n\nx\n", Utf8NoBom);

            await Assert.ThrowsAsync<InvalidDataException>(
                () => Exchange.PreviewFolderExchangeAsync(lib.Repo, parent));
            Assert.Equal("{title: Plain}\n\nx\n",
                File.ReadAllText(Path.Combine(dest, "Songs", "plain.cho")));
        }
        finally
        {
            TryDelete(parent);
        }
    }

    [Fact]
    public async Task Duplicate_ids_block_the_key_and_neither_side_is_adopted()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var dest = PartnerOf(parent);
            InitRemote(dest);

            // Local: two .cho files claim one song id → the id is conflicted
            // and must not let the remote's clean copy in, even under a
            // free file name.
            var dupSongId = Guid.NewGuid();
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{dupSongId:D}.cho"),
                SongSource(dupSongId, "First Claimant"), Utf8NoBom);
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, "legacy-dup.cho"),
                SongSource(dupSongId, "Second Claimant"), Utf8NoBom);
            File.WriteAllText(Path.Combine(dest, "Songs", "remote-copy.cho"),
                SongSource(dupSongId, "Remote Copy"), Utf8NoBom);

            // Remote: two setlist files resolve to one id — D-format and
            // B-format (braced) names both parse via ParseSetlist.
            var dupSetlistId = Guid.NewGuid();
            File.WriteAllText(Path.Combine(dest, "Setlists", $"{dupSetlistId:D}.json"),
                SetlistJson(dupSetlistId, "Dup A"), Utf8NoBom);
            File.WriteAllText(Path.Combine(dest, "Setlists", $"{{{dupSetlistId:D}}}.json"),
                SetlistJson(dupSetlistId, "Dup B"), Utf8NoBom);
            // Local has the same setlist id under the free N-format name —
            // the blocked id must stop it crossing anyway.
            File.WriteAllText(Path.Combine(lib.Repo.SetlistsPath, $"{dupSetlistId:N}.json"),
                SetlistJson(dupSetlistId, "Local Copy"), Utf8NoBom);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.Equal(2, preview.Entries.Count);
            Assert.All(preview.Entries,
                e => Assert.Equal(FolderExchangeDirection.Conflict, e.Direction));
            Assert.Contains(preview.Entries, e => e.ItemId == dupSongId);
            Assert.Contains(preview.Entries, e => e.ItemId == dupSetlistId);

            var applied = await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview);
            Assert.Equal(0, applied);
            Assert.False(File.Exists(Path.Combine(lib.Repo.SongsPath, "remote-copy.cho")));
            Assert.False(File.Exists(Path.Combine(dest, "Setlists", $"{dupSetlistId:N}.json")));
        }
        finally
        {
            TryDelete(parent);
        }
    }

    [Fact]
    public async Task A_titleless_song_blocks_its_id_without_becoming_an_item()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var dest = PartnerOf(parent);
            InitRemote(dest);

            var id = Guid.NewGuid();
            var local = $"{{meta: chorddesk_id {id:D}}}\n\nlyrics\n"; // parses, but has no title
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, "untitled.cho"), local, Utf8NoBom);
            var remote = SongSource(id, "Titled Copy");
            File.WriteAllText(Path.Combine(dest, "Songs", "peer.cho"), remote, Utf8NoBom);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            var entry = Assert.Single(preview.Entries);
            Assert.Equal(FolderExchangeDirection.Conflict, entry.Direction);
            Assert.Equal(id, entry.ItemId);

            var applied = await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview);
            Assert.Equal(0, applied);
            Assert.Equal(local, File.ReadAllText(Path.Combine(lib.Repo.SongsPath, "untitled.cho")));
            Assert.False(File.Exists(Path.Combine(lib.Repo.SongsPath, "peer.cho")));
        }
        finally
        {
            TryDelete(parent);
        }
    }

    [Fact]
    public async Task A_preview_belongs_only_to_the_repository_that_made_it()
    {
        using var libA = new TempLibrary();
        using var libB = new TempLibrary();
        var parent = NewParent();
        try
        {
            var preview = await Exchange.PreviewFolderExchangeAsync(libA.Repo, parent);
            await Assert.ThrowsAsync<ArgumentException>(
                () => Exchange.ApplyFolderExchangeAsync(libB.Repo, preview));
        }
        finally
        {
            TryDelete(parent);
        }
    }

    [Fact]
    public async Task A_partner_opened_as_a_live_library_blocks_the_exchange()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var dest = PartnerOf(parent);
            InitRemote(dest);
            var songId = Guid.NewGuid();
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{songId:D}.cho"),
                SongSource(songId, "Held"), Utf8NoBom);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);

            // The exchange coordinates on the partner's repository lock
            // path — a live FileLibraryRepository there must refuse us.
            using var peer = new FileLibraryRepository(dest);
            peer.Initialize();

            var ex = await Assert.ThrowsAsync<IOException>(
                () => Exchange.ApplyFolderExchangeAsync(lib.Repo, preview));
            Assert.Contains("in use", ex.Message);
            Assert.False(File.Exists(Path.Combine(dest, "Songs", $"{songId:D}.cho")));
        }
        finally
        {
            TryDelete(parent);
        }
    }

    [Fact]
    public async Task A_parent_swapped_for_a_symlink_blocks_the_apply_without_a_stray_lock()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        var real = Path.Combine(Path.GetTempPath(), "chorddesk-xchg-real-" + Guid.NewGuid().ToString("N"));
        try
        {
            var songId = Guid.NewGuid();
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{songId:D}.cho"),
                SongSource(songId, "Swap"), Utf8NoBom);
            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);

            // Swap the verified parent for a symlink between preview and
            // apply — the lock file must never be created through it.
            Directory.Delete(parent);
            Directory.CreateDirectory(real);
            try
            {
                Directory.CreateSymbolicLink(parent, real);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Directory.CreateDirectory(parent); // restore for cleanup
                return; // symlinks need a privilege this sandbox lacks
            }

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => Exchange.ApplyFolderExchangeAsync(lib.Repo, preview));
            Assert.False(File.Exists(Path.Combine(real, "ChordDesk Sync.lock")));
            Assert.False(Directory.Exists(Path.Combine(real, "ChordDesk Sync")));
        }
        finally
        {
            TryDelete(parent);
            TryDelete(real);
        }
    }

    [Fact]
    public async Task Idempotent_second_apply_writes_nothing_twice()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{songId:D}.cho"),
                SongSource(songId, "Again"), Utf8NoBom);

            var preview1 = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.Equal(1, await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview1));

            var preview2 = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.DoesNotContain(preview2.Entries,
                e => e.Direction != FolderExchangeDirection.Conflict);
            Assert.Equal(0, await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview2));
        }
        finally
        {
            TryDelete(parent);
        }
    }

    [Fact]
    public async Task An_export_generated_sidecar_on_one_side_alone_is_no_conflict()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            // same chart on both sides; the generated minimal sidecar lives
            // on the REMOTE copy for one item and on the LOCAL copy for the
            // other — neither asymmetry is a difference
            var remoteSidecarId = Guid.NewGuid();
            var localSidecarId = Guid.NewGuid();
            var remoteSong = SongSource(remoteSidecarId, "Remote Sidecar");
            var localSong = SongSource(localSidecarId, "Local Sidecar");
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{remoteSidecarId:D}.cho"), remoteSong, Utf8NoBom);
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{localSidecarId:D}.cho"), localSong, Utf8NoBom);
            File.WriteAllBytes(
                Path.Combine(lib.Repo.SongsPath, SyncItemMetadataCodec.FileName(localSidecarId)),
                SyncItemMetadataCodec.Write(new SyncItemMetadata(SyncItemKind.Song, localSidecarId, null, null)));

            var dest = PartnerOf(parent);
            InitRemote(dest);
            File.WriteAllText(Path.Combine(dest, "Songs", $"{remoteSidecarId:D}.cho"), remoteSong, Utf8NoBom);
            File.WriteAllText(Path.Combine(dest, "Songs", $"{localSidecarId:D}.cho"), localSong, Utf8NoBom);
            File.WriteAllBytes(
                Path.Combine(dest, "Songs", SyncItemMetadataCodec.FileName(remoteSidecarId)),
                SyncItemMetadataCodec.Write(new SyncItemMetadata(SyncItemKind.Song, remoteSidecarId, null, null)));

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.Empty(preview.Entries); // identical items — nothing copies, nothing conflicts
        }
        finally { TryDelete(parent); }
    }

    [Fact]
    public async Task Dated_sidecars_with_identical_content_are_no_conflict()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            // same chart on both sides; both sidecars are first-party
            // stamped but the instants differ — dates are bookkeeping,
            // never a difference
            var songId = Guid.NewGuid();
            var song = SongSource(songId, "Dated");
            var songBytes = Utf8NoBom.GetBytes(song);
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{songId:D}.cho"), song, Utf8NoBom);
            File.WriteAllBytes(
                Path.Combine(lib.Repo.SongsPath, SyncItemMetadataCodec.FileName(songId)),
                SyncItemMetadataCodec.Write(SyncItemMetadataCodec.RecordContent(
                    new SyncItemMetadata(SyncItemKind.Song, songId, null, null), songBytes,
                    new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero))));

            var dest = PartnerOf(parent);
            InitRemote(dest);
            File.WriteAllText(Path.Combine(dest, "Songs", $"{songId:D}.cho"), song, Utf8NoBom);
            File.WriteAllBytes(
                Path.Combine(dest, "Songs", SyncItemMetadataCodec.FileName(songId)),
                SyncItemMetadataCodec.Write(SyncItemMetadataCodec.RecordContent(
                    new SyncItemMetadata(SyncItemKind.Song, songId, null, null), songBytes,
                    new DateTimeOffset(2026, 2, 3, 4, 5, 0, TimeSpan.Zero))));

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.Empty(preview.Entries);
        }
        finally { TryDelete(parent); }
    }

    [Fact]
    public async Task A_generated_stamped_sidecar_on_one_side_alone_is_no_conflict()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            // the export-synthesized shape: dated first-party stub on one
            // side, nothing on the other — still not a difference
            var songId = Guid.NewGuid();
            var song = SongSource(songId, "Stub");
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{songId:D}.cho"), song, Utf8NoBom);

            var dest = PartnerOf(parent);
            InitRemote(dest);
            File.WriteAllText(Path.Combine(dest, "Songs", $"{songId:D}.cho"), song, Utf8NoBom);
            File.WriteAllBytes(
                Path.Combine(dest, "Songs", SyncItemMetadataCodec.FileName(songId)),
                SyncItemMetadataCodec.Write(SyncItemMetadataCodec.RecordContent(
                    new SyncItemMetadata(SyncItemKind.Song, songId, null, null),
                    Utf8NoBom.GetBytes(song), DateTimeOffset.UtcNow)));

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.Empty(preview.Entries);
        }
        finally { TryDelete(parent); }
    }

    [Fact]
    public async Task A_conflict_carries_the_recorded_dates_of_both_copies()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{songId:D}.cho"),
                SongSource(songId, "Same", "local body\n"), Utf8NoBom);
            File.WriteAllBytes(
                Path.Combine(lib.Repo.SongsPath, SyncItemMetadataCodec.FileName(songId)),
                SyncItemMetadataCodec.Write(new SyncItemMetadata(SyncItemKind.Song, songId,
                    new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero), "fp-local")));

            var dest = PartnerOf(parent);
            InitRemote(dest);
            File.WriteAllText(Path.Combine(dest, "Songs", $"{songId:D}.cho"),
                SongSource(songId, "Same", "remote body\n"), Utf8NoBom);
            File.WriteAllBytes(
                Path.Combine(dest, "Songs", SyncItemMetadataCodec.FileName(songId)),
                SyncItemMetadataCodec.Write(new SyncItemMetadata(SyncItemKind.Song, songId,
                    new DateTimeOffset(2026, 2, 3, 4, 5, 0, TimeSpan.Zero), "fp-remote")));

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            var entry = Assert.Single(preview.Entries);
            Assert.Equal(FolderExchangeDirection.Conflict, entry.Direction);
            Assert.Contains("This device: 2026-01-01 12:00 UTC", entry.Warning);
            Assert.Contains("Other copy: 2026-02-03 04:05 UTC", entry.Warning);
        }
        finally { TryDelete(parent); }
    }

    [Fact]
    public async Task A_stale_first_party_stamp_reports_an_unknown_date()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            // the local sidecar's stamp describes OTHER bytes (the chart
            // was edited externally after stamping) — its date is stale
            // and must not be shown; the remote's honest date still is
            var songId = Guid.NewGuid();
            var localBody = SongSource(songId, "Same", "local body\n");
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{songId:D}.cho"), localBody, Utf8NoBom);
            File.WriteAllBytes(
                Path.Combine(lib.Repo.SongsPath, SyncItemMetadataCodec.FileName(songId)),
                SyncItemMetadataCodec.Write(SyncItemMetadataCodec.RecordContent(
                    new SyncItemMetadata(SyncItemKind.Song, songId, null, null),
                    Utf8NoBom.GetBytes("other bytes"), // stamped for different content
                    new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero))));

            var dest = PartnerOf(parent);
            InitRemote(dest);
            File.WriteAllText(Path.Combine(dest, "Songs", $"{songId:D}.cho"),
                SongSource(songId, "Same", "remote body\n"), Utf8NoBom);
            File.WriteAllBytes(
                Path.Combine(dest, "Songs", SyncItemMetadataCodec.FileName(songId)),
                SyncItemMetadataCodec.Write(new SyncItemMetadata(SyncItemKind.Song, songId,
                    new DateTimeOffset(2026, 2, 3, 4, 5, 0, TimeSpan.Zero), "fp-remote")));

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            var entry = Assert.Single(preview.Entries);
            Assert.Equal(FolderExchangeDirection.Conflict, entry.Direction);
            Assert.Contains("This device: unknown", entry.Warning);
            Assert.Contains("Other copy: 2026-02-03 04:05 UTC", entry.Warning);
        }
        finally { TryDelete(parent); }
    }

    [Fact]
    public async Task Differing_real_sidecars_still_conflict()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            var song = SongSource(songId, "Same Song");
            var stamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{songId:D}.cho"), song, Utf8NoBom);
            File.WriteAllBytes(
                Path.Combine(lib.Repo.SongsPath, SyncItemMetadataCodec.FileName(songId)),
                SyncItemMetadataCodec.Write(new SyncItemMetadata(SyncItemKind.Song, songId, stamp, "fp-local")));

            var dest = PartnerOf(parent);
            InitRemote(dest);
            File.WriteAllText(Path.Combine(dest, "Songs", $"{songId:D}.cho"), song, Utf8NoBom);
            // a genuinely different sidecar — stamps are compared, not tolerated
            File.WriteAllBytes(
                Path.Combine(dest, "Songs", SyncItemMetadataCodec.FileName(songId)),
                SyncItemMetadataCodec.Write(new SyncItemMetadata(SyncItemKind.Song, songId, stamp, "fp-remote")));

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            var entry = Assert.Single(preview.Entries);
            Assert.Equal(FolderExchangeDirection.Conflict, entry.Direction);
            Assert.Equal(songId, entry.ItemId);
        }
        finally { TryDelete(parent); }
    }

    // ---- deletion tombstones ------------------------------------------------

    private static void WriteTombstone(string songsDir, Guid id, DateTimeOffset when) =>
        File.WriteAllBytes(Path.Combine(songsDir, SongDeletionCodec.FileName(id)),
            SongDeletionCodec.Write(new SongDeletion(id, when)));

    /// <summary>A live chart + a TRUSTED sidecar — first-party stamp that
    /// matches the chart bytes, the only date tombstone arbitration accepts.</summary>
    private static void WriteLiveSong(string songsDir, Guid id, string title,
        DateTimeOffset when, string? body = null)
    {
        var chart = Utf8NoBom.GetBytes(SongSource(id, title, body));
        File.WriteAllBytes(Path.Combine(songsDir, $"{id:D}.cho"), chart);
        File.WriteAllBytes(Path.Combine(songsDir, SyncItemMetadataCodec.FileName(id)),
            SyncItemMetadataCodec.Write(SyncItemMetadataCodec.RecordContent(
                new SyncItemMetadata(SyncItemKind.Song, id, null, null), chart, when)));
    }

    private static string RemoteSongs(string dest) => Path.Combine(dest, "Songs");

    [Fact]
    public async Task Tombstone_soft_deletes_the_stale_remote_copy_and_records_the_marker()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            var deleted = DateTimeOffset.UtcNow;
            WriteTombstone(lib.Repo.SongsPath, songId, deleted);

            var dest = PartnerOf(parent);
            InitRemote(dest);
            WriteLiveSong(RemoteSongs(dest), songId, "Gone", deleted.AddHours(-1));

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            var entry = Assert.Single(preview.Entries);
            Assert.Equal(FolderExchangeDirection.DeleteOnSharedFolder, entry.Direction);
            Assert.Equal(songId, entry.ItemId);

            var applied = await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview);
            Assert.Equal(1, applied);

            // marker recorded on the shared side; stale copy moved to its Trash
            var markerPath = Path.Combine(RemoteSongs(dest), SongDeletionCodec.FileName(songId));
            Assert.Equal(deleted, SongDeletionCodec.Read(File.ReadAllBytes(markerPath), songId).DeletedAtUtc);
            Assert.Empty(Directory.EnumerateFiles(RemoteSongs(dest), "*.cho"));
            Assert.Equal(2, Directory.GetFiles(Path.Combine(dest, "Trash")).Length);

            // the device's own tombstone is untouched; a fresh preview is clean
            Assert.Equal(deleted, SongDeletionCodec.Read(
                File.ReadAllBytes(Path.Combine(lib.Repo.SongsPath, SongDeletionCodec.FileName(songId))),
                songId).DeletedAtUtc);
            var next = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.Empty(next.Entries);
        }
        finally { TryDelete(parent); }
    }

    [Fact]
    public async Task Tombstone_soft_deletes_a_stale_copy_on_this_device_too()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            var deleted = DateTimeOffset.UtcNow;
            var fresh = deleted.AddHours(1);
            // this device carries the tombstone AND a stale live copy;
            // the shared side carries a strictly newer copy.
            WriteTombstone(lib.Repo.SongsPath, songId, deleted);
            WriteLiveSong(lib.Repo.SongsPath, songId, "Stale Local", deleted.AddHours(-2));

            var dest = PartnerOf(parent);
            InitRemote(dest);
            WriteLiveSong(RemoteSongs(dest), songId, "Newer Remote", fresh);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.Equal(2, preview.Entries.Count);
            Assert.Contains(preview.Entries,
                e => e.Direction == FolderExchangeDirection.DeleteOnDevice && e.ItemId == songId);
            Assert.Contains(preview.Entries,
                e => e.Direction == FolderExchangeDirection.RecordDeletionOnSharedFolder && e.ItemId == songId);

            var applied = await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview);
            Assert.Equal(2, applied);
            Assert.Empty(Directory.EnumerateFiles(lib.Repo.SongsPath, "*.cho"));
            Assert.Equal(2, Directory.GetFiles(lib.Repo.TrashPath).Length);
            Assert.True(File.Exists(Path.Combine(RemoteSongs(dest), SongDeletionCodec.FileName(songId))));
            Assert.Single(Directory.EnumerateFiles(RemoteSongs(dest), "*.cho")); // newer copy stays

            // the soft-delete was reviewed only — the NEXT preview restores
            // the newer remote copy to this device (the tombstone still governs).
            var next = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            var restore = Assert.Single(next.Entries);
            Assert.Equal(FolderExchangeDirection.ToDevice, restore.Direction);
        }
        finally { TryDelete(parent); }
    }

    [Fact]
    public async Task A_live_copy_with_no_trusted_date_conflicts_and_nothing_moves()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            WriteTombstone(lib.Repo.SongsPath, songId, DateTimeOffset.UtcNow);

            var dest = PartnerOf(parent);
            InitRemote(dest);
            // live chart with NO sidecar at all → the change date is unknowable
            File.WriteAllText(Path.Combine(RemoteSongs(dest), $"{songId:D}.cho"),
                SongSource(songId, "Mystery"), Utf8NoBom);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            var entry = Assert.Single(preview.Entries);
            Assert.Equal(FolderExchangeDirection.Conflict, entry.Direction);

            var applied = await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview);
            Assert.Equal(0, applied);
            Assert.Single(Directory.EnumerateFiles(RemoteSongs(dest), "*.cho"));
            Assert.Empty(Directory.EnumerateFiles(RemoteSongs(dest), "*.deleted.json")); // no marker written either
        }
        finally { TryDelete(parent); }
    }

    [Fact]
    public async Task An_opaque_stamped_live_copy_also_conflicts()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            WriteTombstone(lib.Repo.SongsPath, songId, DateTimeOffset.UtcNow);

            var dest = PartnerOf(parent);
            InitRemote(dest);
            var chart = Utf8NoBom.GetBytes(SongSource(songId, "Imported"));
            File.WriteAllBytes(Path.Combine(RemoteSongs(dest), $"{songId:D}.cho"), chart);
            // imported stamp — dated, but not a verifiable first-party stamp
            File.WriteAllBytes(Path.Combine(RemoteSongs(dest), SyncItemMetadataCodec.FileName(songId)),
                SyncItemMetadataCodec.Write(new SyncItemMetadata(
                    SyncItemKind.Song, songId, DateTimeOffset.UtcNow.AddYears(-3), "opaque:xyz")));

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.Equal(FolderExchangeDirection.Conflict, Assert.Single(preview.Entries).Direction);
            Assert.Equal(0, await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview));
        }
        finally { TryDelete(parent); }
    }

    [Fact]
    public async Task A_newer_live_copy_restores_to_the_missing_side_and_keeps_the_tombstone()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            var deleted = DateTimeOffset.UtcNow;
            WriteTombstone(lib.Repo.SongsPath, songId, deleted);

            var dest = PartnerOf(parent);
            InitRemote(dest);
            var chart = Utf8NoBom.GetBytes(SongSource(songId, "Edited after delete"));
            WriteLiveSong(RemoteSongs(dest), songId, "Edited after delete", deleted.AddHours(2));

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.Equal(2, preview.Entries.Count);
            Assert.Contains(preview.Entries, e => e.Direction == FolderExchangeDirection.ToDevice);
            Assert.Contains(preview.Entries, e => e.Direction == FolderExchangeDirection.RecordDeletionOnSharedFolder);

            var applied = await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview);
            Assert.Equal(2, applied);
            Assert.Equal(chart, File.ReadAllBytes(Path.Combine(lib.Repo.SongsPath, $"{songId:D}.cho")));
            // both sides now carry the tombstone alongside the newer song
            Assert.True(File.Exists(Path.Combine(lib.Repo.SongsPath, SongDeletionCodec.FileName(songId))));
            Assert.True(File.Exists(Path.Combine(RemoteSongs(dest), SongDeletionCodec.FileName(songId))));

            var next = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.Empty(next.Entries); // converged — nothing left to do
        }
        finally { TryDelete(parent); }
    }

    [Fact]
    public async Task Equal_tombstones_plan_nothing()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            var deleted = DateTimeOffset.UtcNow;
            WriteTombstone(lib.Repo.SongsPath, songId, deleted);

            var dest = PartnerOf(parent);
            InitRemote(dest);
            WriteTombstone(RemoteSongs(dest), songId, deleted);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.Empty(preview.Entries);
        }
        finally { TryDelete(parent); }
    }

    [Fact]
    public async Task A_newer_remote_tombstone_is_recorded_on_this_device()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            var earlier = DateTimeOffset.UtcNow.AddDays(-1);
            var later = DateTimeOffset.UtcNow;
            WriteTombstone(lib.Repo.SongsPath, songId, earlier);

            var dest = PartnerOf(parent);
            InitRemote(dest);
            WriteTombstone(RemoteSongs(dest), songId, later);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            var entry = Assert.Single(preview.Entries);
            Assert.Equal(FolderExchangeDirection.RecordDeletionOnDevice, entry.Direction);

            var applied = await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview);
            Assert.Equal(1, applied);
            Assert.Equal(later, SongDeletionCodec.Read(File.ReadAllBytes(
                Path.Combine(lib.Repo.SongsPath, SongDeletionCodec.FileName(songId))), songId).DeletedAtUtc);
        }
        finally { TryDelete(parent); }
    }

    [Fact]
    public async Task A_malformed_tombstone_fails_the_whole_preview()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{Guid.NewGuid():D}.cho"),
                SongSource(Guid.NewGuid(), "Fine"), Utf8NoBom); // unrelated content never compensates
            var dest = PartnerOf(parent);
            InitRemote(dest);
            File.WriteAllText(Path.Combine(RemoteSongs(dest), $"{Guid.NewGuid():D}.deleted.json"),
                "garbage", Utf8NoBom);

            await Assert.ThrowsAsync<InvalidDataException>(
                () => Exchange.PreviewFolderExchangeAsync(lib.Repo, parent));
        }
        finally { TryDelete(parent); }
    }

    [Fact]
    public async Task Tombstone_exchange_leaves_setlists_and_dangling_refs_alone()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            var setlistId = Guid.NewGuid();
            WriteTombstone(lib.Repo.SongsPath, songId, DateTimeOffset.UtcNow);
            var setlist = SetlistJson(setlistId, "Friday", songId); // refs the deleted song
            File.WriteAllText(Path.Combine(lib.Repo.SetlistsPath, $"{setlistId:D}.json"), setlist, Utf8NoBom);

            var dest = PartnerOf(parent);
            InitRemote(dest);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.Equal(2, preview.Entries.Count);
            Assert.Contains(preview.Entries,
                e => e.ItemId == setlistId && e.Direction == FolderExchangeDirection.ToSharedFolder);
            Assert.Contains(preview.Entries,
                e => e.ItemId == songId && e.Direction == FolderExchangeDirection.RecordDeletionOnSharedFolder);

            var applied = await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview);
            Assert.Equal(2, applied);
            Assert.Equal(Utf8NoBom.GetBytes(setlist),
                File.ReadAllBytes(Path.Combine(dest, "Setlists", $"{setlistId:D}.json")));
            Assert.True(File.Exists(Path.Combine(RemoteSongs(dest), SongDeletionCodec.FileName(songId))));
        }
        finally { TryDelete(parent); }
    }

    [Fact]
    public async Task Apply_refuses_when_a_tombstone_changed_since_preview()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            WriteTombstone(lib.Repo.SongsPath, songId, DateTimeOffset.UtcNow.AddDays(-1));

            var dest = PartnerOf(parent);
            InitRemote(dest);
            WriteTombstone(RemoteSongs(dest), songId, DateTimeOffset.UtcNow);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            File.WriteAllBytes(Path.Combine(RemoteSongs(dest), SongDeletionCodec.FileName(songId)),
                SongDeletionCodec.Write(new SongDeletion(songId, DateTimeOffset.UtcNow.AddDays(1))));

            await Assert.ThrowsAsync<LibraryConflictException>(
                () => Exchange.ApplyFolderExchangeAsync(lib.Repo, preview));
        }
        finally { TryDelete(parent); }
    }

    // ---- audio attachments (referenced Songs/audio-*.mp3) ----------------

    private static string SongSourceWithAudio(Guid id, string title,
        string? original, string? recorded) =>
        $"{{title: {title}}}\n{{meta: chorddesk_id {id:D}}}\n"
        + (original is not null ? $"{{meta: chorddesk_audio_original {original}}}\n" : "")
        + (recorded is not null ? $"{{meta: chorddesk_audio_recorded {recorded}}}\n" : "")
        + "\nlyrics\n";

    [Fact]
    public async Task Exchange_sends_both_referenced_mp3s_and_never_orphans()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            var original = SongAudioReferenceTests.Name(41);
            var recorded = SongAudioReferenceTests.Name(42);
            var mp3A = SongAudioReferenceTests.Mp3(fill: 0x61);
            var mp3B = SongAudioReferenceTests.Mp3WithId3();
            var song = SongSourceWithAudio(songId, "With Audio", original, recorded);
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{songId:D}.cho"), song, Utf8NoBom);
            File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, original), mp3A);
            File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, recorded), mp3B);
            // an orphan MP3 no chart references — must never travel
            var orphan = SongAudioReferenceTests.Name(43);
            File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, orphan), SongAudioReferenceTests.Mp3());

            var dest = PartnerOf(parent);
            InitRemote(dest);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.Equal(FolderExchangeDirection.ToSharedFolder,
                preview.Entries.Single(e => e.ItemId == songId).Direction);

            var applied = await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview);
            Assert.Equal(1, applied);

            Assert.Equal(Utf8NoBom.GetBytes(song),
                File.ReadAllBytes(Path.Combine(dest, "Songs", $"{songId:D}.cho")));
            Assert.Equal(mp3A, File.ReadAllBytes(Path.Combine(dest, "Songs", original)));
            Assert.Equal(mp3B, File.ReadAllBytes(Path.Combine(dest, "Songs", recorded)));
            Assert.False(File.Exists(Path.Combine(dest, "Songs", orphan)));
        }
        finally
        {
            TryDelete(parent);
        }
    }

    [Fact]
    public async Task Exchange_receives_a_referenced_mp3_from_the_remote_side()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            var audio = SongAudioReferenceTests.Name(44);
            var mp3 = SongAudioReferenceTests.Mp3(fill: 0x62);
            var dest = PartnerOf(parent);
            InitRemote(dest);
            File.WriteAllText(Path.Combine(dest, "Songs", $"{songId:D}.cho"),
                SongSourceWithAudio(songId, "Remote Audio", audio, null), Utf8NoBom);
            File.WriteAllBytes(Path.Combine(dest, "Songs", audio), mp3);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.Equal(FolderExchangeDirection.ToDevice,
                preview.Entries.Single(e => e.ItemId == songId).Direction);

            var applied = await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview);
            Assert.Equal(1, applied);

            Assert.Equal(mp3, File.ReadAllBytes(Path.Combine(lib.Repo.SongsPath, audio)));
        }
        finally
        {
            TryDelete(parent);
        }
    }

    [Fact]
    public async Task Exchange_does_not_travel_a_corrupt_referenced_mp3()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            var audio = SongAudioReferenceTests.Name(45);
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{songId:D}.cho"),
                SongSourceWithAudio(songId, "Corrupt Audio", audio, null), Utf8NoBom);
            File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, audio),
                "this is not an mp3"u8.ToArray());

            var dest = PartnerOf(parent);
            InitRemote(dest);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            var applied = await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview);
            Assert.Equal(1, applied);

            // the chart still travels — a bad payload never silently substitutes
            Assert.True(File.Exists(Path.Combine(dest, "Songs", $"{songId:D}.cho")));
            Assert.False(File.Exists(Path.Combine(dest, "Songs", audio)));
        }
        finally
        {
            TryDelete(parent);
        }
    }

    // ---- exclusive resources follow a tombstone soft-delete -------------

    /// <summary>A live chart + trusted stamped sidecar, optionally claiming
    /// resource leaves the chart does not reference — only the chart's own
    /// references may authorize a companion move.</summary>
    private static void WriteRemoteSongWithResources(
        string songsDir, Guid id, string title, DateTimeOffset when,
        string? imageLeaf, string? audioLeaf, string[]? claimedResources = null)
    {
        var chart = Utf8NoBom.GetBytes(
            $"{{title: {title}}}\n{{meta: chorddesk_id {id:D}}}\n"
            + (audioLeaf is not null ? $"{{meta: chorddesk_audio_original {audioLeaf}}}\n" : "")
            + "\n"
            + (imageLeaf is not null ? $"{{image: {imageLeaf}}}\n" : "")
            + "lyrics\n");
        File.WriteAllBytes(Path.Combine(songsDir, $"{id:D}.cho"), chart);
        var meta = SyncItemMetadataCodec.RecordContent(
            new SyncItemMetadata(SyncItemKind.Song, id, null, null, Resources: claimedResources),
            chart, when);
        File.WriteAllBytes(Path.Combine(songsDir, SyncItemMetadataCodec.FileName(id)),
            SyncItemMetadataCodec.Write(meta));
    }

    [Fact]
    public async Task Tombstone_delete_moves_the_chart_with_its_exclusive_resources()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            var deleted = DateTimeOffset.UtcNow;
            WriteTombstone(lib.Repo.SongsPath, songId, deleted);

            var audio = SongAudioReferenceTests.Name(46);
            var mp3 = SongAudioReferenceTests.Mp3(fill: 0x63);
            var png = Png(0x71);
            var dest = PartnerOf(parent);
            InitRemote(dest);
            WriteRemoteSongWithResources(RemoteSongs(dest), songId, "Gone",
                deleted.AddHours(-1), "riff.png", audio);
            File.WriteAllBytes(Path.Combine(RemoteSongs(dest), "riff.png"), png);
            File.WriteAllBytes(Path.Combine(RemoteSongs(dest), audio), mp3);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            var entry = Assert.Single(preview.Entries);
            Assert.Equal(FolderExchangeDirection.DeleteOnSharedFolder, entry.Direction);

            var applied = await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview);
            Assert.Equal(1, applied);

            // chart + sidecar + both exclusive companions land in ONE
            // Trash/<id>.<guid>/ group under their original leaf names
            var remoteTrash = Path.Combine(dest, "Trash");
            var group = Assert.Single(Directory.GetDirectories(remoteTrash));
            Assert.StartsWith($"{songId:D}.", Path.GetFileName(group), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(
                new[] { audio, "riff.png", $"{songId:D}.cho", SyncItemMetadataCodec.FileName(songId) }
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase),
                Directory.EnumerateFiles(group).Select(Path.GetFileName)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
            Assert.Equal(mp3, File.ReadAllBytes(Path.Combine(group, audio)));
            Assert.Equal(png, File.ReadAllBytes(Path.Combine(group, "riff.png")));
            Assert.Empty(Directory.EnumerateFiles(RemoteSongs(dest), "*.png"));
            Assert.Empty(Directory.EnumerateFiles(RemoteSongs(dest), "*.mp3"));

            var next = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.Empty(next.Entries);
        }
        finally
        {
            TryDelete(parent);
        }
    }

    [Fact]
    public async Task Tombstone_delete_keeps_a_resource_an_incoming_song_needs()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            var keeperId = Guid.NewGuid();
            var deleted = DateTimeOffset.UtcNow;
            WriteTombstone(lib.Repo.SongsPath, songId, deleted);
            // a live local chart references shared.png — it is PLANNED for
            // the remote in the same apply, so the remote's stale copy must
            // not take the file with it into Trash
            WriteRemoteSongWithResources(lib.Repo.SongsPath, keeperId, "Keeper",
                deleted, "shared.png", audioLeaf: null);
            File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, "shared.png"), Png(0x72));

            var dest = PartnerOf(parent);
            InitRemote(dest);
            WriteRemoteSongWithResources(RemoteSongs(dest), songId, "Gone",
                deleted.AddHours(-1), "shared.png", audioLeaf: null);
            File.WriteAllBytes(Path.Combine(RemoteSongs(dest), "shared.png"), Png(0x72));

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.Contains(preview.Entries,
                e => e.Direction == FolderExchangeDirection.DeleteOnSharedFolder && e.ItemId == songId);
            Assert.Contains(preview.Entries,
                e => e.Direction == FolderExchangeDirection.ToSharedFolder && e.ItemId == keeperId);

            var applied = await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview);
            Assert.Equal(2, applied);

            // shared.png is protected: the deleted chart left it behind —
            // flat unique-name moves only, no group folder
            var remoteTrash = Path.Combine(dest, "Trash");
            Assert.Empty(Directory.GetDirectories(remoteTrash));
            Assert.Equal(2, Directory.GetFiles(remoteTrash).Length);
            Assert.Equal(Png(0x72), File.ReadAllBytes(
                Path.Combine(RemoteSongs(dest), "shared.png")));
        }
        finally
        {
            TryDelete(parent);
        }
    }

    [Fact]
    public async Task Tombstone_delete_ignores_a_forged_remote_sidecar_claim()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            var deleted = DateTimeOffset.UtcNow;
            WriteTombstone(lib.Repo.SongsPath, songId, deleted);

            var dest = PartnerOf(parent);
            InitRemote(dest);
            // the chart references NOTHING but its sidecar claims stray.png —
            // sidecar declarations never authorize a move
            WriteRemoteSongWithResources(RemoteSongs(dest), songId, "Gone",
                deleted.AddHours(-1), imageLeaf: null, audioLeaf: null,
                claimedResources: new[] { "stray.png" });
            File.WriteAllBytes(Path.Combine(RemoteSongs(dest), "stray.png"), Png(0x73));

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            var applied = await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview);
            Assert.Equal(1, applied);

            Assert.True(File.Exists(Path.Combine(RemoteSongs(dest), "stray.png")));
            Assert.Empty(Directory.GetDirectories(Path.Combine(dest, "Trash")));
            Assert.Equal(2, Directory.GetFiles(Path.Combine(dest, "Trash")).Length);
        }
        finally
        {
            TryDelete(parent);
        }
    }

    // ---- line endings / BOM ----------------------------------------------

    [Fact]
    public async Task Same_chart_with_only_bom_or_line_ending_differences_is_no_conflict()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            // local: LF without BOM; remote: the same chart re-saved by a
            // foreign editor as BOM + CRLF. Identical decoded text → no
            // entry at all, and neither copy's bytes are rewritten for it.
            var lf = SongSource(songId, "Line Endings", "[Am]lyrics\nmore words\n");
            var lfBytes = Utf8NoBom.GetBytes(lf);
            var crlfBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)
                .GetBytes(lf.Replace("\n", "\r\n"));
            var localPath = Path.Combine(lib.Repo.SongsPath, $"{songId:D}.cho");
            var dest = PartnerOf(parent);
            InitRemote(dest);
            var remotePath = Path.Combine(RemoteSongs(dest), $"{songId:D}.cho");
            File.WriteAllBytes(localPath, lfBytes);
            File.WriteAllBytes(remotePath, crlfBytes);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.Empty(preview.Entries);
            Assert.Equal(lfBytes, File.ReadAllBytes(localPath));
            Assert.Equal(crlfBytes, File.ReadAllBytes(remotePath));
        }
        finally { TryDelete(parent); }
    }

    [Theory]
    [InlineData("[Am]local lyric\n", "[Am]remote lyric\n")] // a lyric change
    [InlineData("[Am]lyrics\n", "[Em]lyrics\n")]            // a chord change
    public async Task A_real_difference_still_conflicts_across_line_ending_styles(
        string localBody, string remoteBody)
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            var local = SongSource(songId, "Same", localBody);
            var remote = SongSource(songId, "Same", remoteBody);
            var localPath = Path.Combine(lib.Repo.SongsPath, $"{songId:D}.cho");
            var dest = PartnerOf(parent);
            InitRemote(dest);
            var remotePath = Path.Combine(RemoteSongs(dest), $"{songId:D}.cho");
            // LF local vs BOM+CRLF remote — the REAL text difference must
            // survive the line-ending equivalence
            File.WriteAllText(localPath, local, Utf8NoBom);
            File.WriteAllBytes(remotePath,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)
                    .GetBytes(remote.Replace("\n", "\r\n")));

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            var entry = Assert.Single(preview.Entries);
            Assert.Equal(FolderExchangeDirection.Conflict, entry.Direction);
            Assert.Equal(songId, entry.ItemId);

            Assert.Equal(0, await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview));
            Assert.Equal(local, File.ReadAllText(localPath));
        }
        finally { TryDelete(parent); }
    }

    // ---- score companions (Songs/score-<id>-<guid>.<ext>) ------------------

    private static string ScoreSongSource(Guid id, string title, string leaf) =>
        $"{{chorddesk_score_v1 {leaf}\n{{title: {title}}}\n{{meta: chorddesk_id {id:D}}}\n\nlyrics\n";

    [Fact]
    public async Task Score_companion_travels_with_its_chart_both_ways()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var localId = Guid.NewGuid();
            var localLeaf = ScoreFileReferenceTests.Name(localId);
            var localScore = ScoreFileReferenceTests.Gp(3);
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{localId:D}.cho"),
                ScoreSongSource(localId, "Local Score", localLeaf), Utf8NoBom);
            File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, localLeaf), localScore);

            var dest = PartnerOf(parent);
            InitRemote(dest);
            var remoteId = Guid.NewGuid();
            var remoteLeaf = ScoreFileReferenceTests.Name(remoteId);
            var remoteScore = ScoreFileReferenceTests.Gp(5);
            File.WriteAllText(Path.Combine(RemoteSongs(dest), $"{remoteId:D}.cho"),
                ScoreSongSource(remoteId, "Remote Score", remoteLeaf), Utf8NoBom);
            File.WriteAllBytes(Path.Combine(RemoteSongs(dest), remoteLeaf), remoteScore);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.Equal(2, preview.Entries.Count);
            Assert.DoesNotContain(preview.Entries, e => e.Direction == FolderExchangeDirection.Conflict);

            var applied = await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview);
            Assert.Equal(2, applied);

            Assert.Equal(localScore,
                File.ReadAllBytes(Path.Combine(RemoteSongs(dest), localLeaf)));
            Assert.Equal(remoteScore,
                File.ReadAllBytes(Path.Combine(lib.Repo.SongsPath, remoteLeaf)));
            // the chart's envelope line travels verbatim
            Assert.Equal(Utf8NoBom.GetBytes(ScoreSongSource(localId, "Local Score", localLeaf)),
                File.ReadAllBytes(Path.Combine(RemoteSongs(dest), $"{localId:D}.cho")));
        }
        finally { TryDelete(parent); }
    }

    [Fact]
    public async Task Identical_score_songs_on_both_sides_are_no_conflict()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var id = Guid.NewGuid();
            var leaf = ScoreFileReferenceTests.Name(id);
            var score = ScoreFileReferenceTests.Gp();
            var chart = ScoreSongSource(id, "Same Score", leaf);
            var dest = PartnerOf(parent);
            InitRemote(dest);
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{id:D}.cho"), chart, Utf8NoBom);
            File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, leaf), score);
            File.WriteAllText(Path.Combine(RemoteSongs(dest), $"{id:D}.cho"), chart, Utf8NoBom);
            File.WriteAllBytes(Path.Combine(RemoteSongs(dest), leaf), score);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            Assert.Empty(preview.Entries);
        }
        finally { TryDelete(parent); }
    }

    [Fact]
    public async Task Same_id_with_a_different_score_payload_conflicts()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var id = Guid.NewGuid();
            var leaf = ScoreFileReferenceTests.Name(id);
            var chart = ScoreSongSource(id, "Diverged Score", leaf);
            var localScore = ScoreFileReferenceTests.Gp(3);
            var remoteScore = ScoreFileReferenceTests.Gp(5); // same leaf, different bytes
            var dest = PartnerOf(parent);
            InitRemote(dest);
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{id:D}.cho"), chart, Utf8NoBom);
            File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, leaf), localScore);
            File.WriteAllText(Path.Combine(RemoteSongs(dest), $"{id:D}.cho"), chart, Utf8NoBom);
            File.WriteAllBytes(Path.Combine(RemoteSongs(dest), leaf), remoteScore);

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            var entry = Assert.Single(preview.Entries);
            Assert.Equal(FolderExchangeDirection.Conflict, entry.Direction);
            Assert.Equal(id, entry.ItemId);

            Assert.Equal(0, await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview));
            Assert.Equal(localScore, File.ReadAllBytes(Path.Combine(lib.Repo.SongsPath, leaf)));
            Assert.Equal(remoteScore, File.ReadAllBytes(Path.Combine(RemoteSongs(dest), leaf)));
        }
        finally { TryDelete(parent); }
    }

    [Theory]
    [InlineData(true)]  // score file missing entirely
    [InlineData(false)] // score file present but fails the preflight
    public async Task Missing_or_invalid_referenced_score_conflicts_both_directions(bool missing)
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var localId = Guid.NewGuid();
            var localLeaf = ScoreFileReferenceTests.Name(localId);
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{localId:D}.cho"),
                ScoreSongSource(localId, "Broken Score", localLeaf), Utf8NoBom);
            if (!missing)
                File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, localLeaf), "junk"u8.ToArray());

            var dest = PartnerOf(parent);
            InitRemote(dest);
            var remoteId = Guid.NewGuid();
            var remoteLeaf = ScoreFileReferenceTests.Name(remoteId);
            File.WriteAllText(Path.Combine(RemoteSongs(dest), $"{remoteId:D}.cho"),
                ScoreSongSource(remoteId, "Healthy", remoteLeaf), Utf8NoBom);
            File.WriteAllBytes(Path.Combine(RemoteSongs(dest), remoteLeaf), ScoreFileReferenceTests.Gp());

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            var broken = Assert.Single(preview.Entries, e => e.ItemId == localId);
            Assert.Equal(FolderExchangeDirection.Conflict, broken.Direction);
            // the healthy remote song still publishes — the conflict is
            // scoped to its own id
            Assert.Single(preview.Entries,
                e => e.ItemId == remoteId && e.Direction == FolderExchangeDirection.ToDevice);

            // nothing for the conflicted id crosses in either direction
            await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview);
            Assert.False(File.Exists(Path.Combine(RemoteSongs(dest), $"{localId:D}.cho")));
            Assert.False(File.Exists(Path.Combine(RemoteSongs(dest), localLeaf)));
        }
        finally { TryDelete(parent); }
    }

    [Fact]
    public async Task An_unreferenced_score_file_never_travels()
    {
        using var lib = new TempLibrary();
        var parent = NewParent();
        try
        {
            var songId = Guid.NewGuid();
            File.WriteAllText(Path.Combine(lib.Repo.SongsPath, $"{songId:D}.cho"),
                SongSource(songId, "Plain"), Utf8NoBom);
            // a stray score companion no chart references — stays behind,
            // still occupying its path
            var stray = ScoreFileReferenceTests.Name(Guid.NewGuid());
            File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, stray), ScoreFileReferenceTests.Gp());

            var preview = await Exchange.PreviewFolderExchangeAsync(lib.Repo, parent);
            await Exchange.ApplyFolderExchangeAsync(lib.Repo, preview);

            Assert.False(File.Exists(Path.Combine(PartnerOf(parent), "Songs", stray)));
        }
        finally { TryDelete(parent); }
    }
}
