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
}
