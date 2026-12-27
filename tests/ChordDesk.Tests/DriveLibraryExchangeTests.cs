using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text;
using ChordDesk.Core.Library;
using ChordDesk.Core.Sync;
using ChordDesk.Storage.FileSystem;
using ChordDesk.Storage.FileSystem.Repositories;
using ChordDesk.Sync.FileSystem;
using ChordDesk.Sync.GoogleDrive;
using ChordDesk.Sync.GoogleDrive.Authentication;
using Microsoft.Extensions.DependencyInjection;

namespace ChordDesk.Tests;

/// <summary>
/// Drive ZIP exchange against a fully synthetic remote — a stateful
/// <see cref="HttpMessageHandler"/> plays Drive, a real file repository
/// plays the local library, and the remote archive is a real export zip.
/// No live Drive request ever happens.
/// </summary>
public class DriveLibraryExchangeTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private const string ArchiveId = "file-abc123";

    // ---- synthetic Drive --------------------------------------------------

    /// <summary>A stateful fake Drive keyed off request URIs — archives
    /// listed/downloaded/updated/created all hit this table; every request
    /// is recorded for assertions.</summary>
    private sealed class FakeDrive : HttpMessageHandler
    {
        public string PermissionId = "acct-1";
        public string DisplayName = "Ada";
        public int ArchiveCount = 1;          // how many ChordDesk.zip entries exist
        public long ArchiveVersion = 5;
        public bool CanDownload = true;
        public bool CanEdit = true;
        public byte[]? ArchiveBytes;
        public string? Etag = "\"etag-9\"";
        public bool IncompleteSearch;
        public HttpStatusCode? ForcedPutStatus;
        public string GeneratedId = "gen-file-1";

        public List<(string Method, string Path, string? IfMatch)> Requests { get; } = new();
        public byte[]? UploadedBytes;

        private string ArchiveJson(string id) =>
            $"{{\"id\":\"{id}\",\"name\":\"ChordDesk.zip\",\"trashed\":false,"
            + "\"mimeType\":\"application/zip\",\"version\":\"" + ArchiveVersion
            + "\",\"size\":\"" + (ArchiveBytes?.Length ?? 0)
            + "\",\"capabilities\":{\"canDownload\":" + (CanDownload ? "true" : "false")
            + ",\"canEdit\":" + (CanEdit ? "true" : "false") + "}}";

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            var ifMatch = request.Headers.TryGetValues("If-Match", out var values)
                ? string.Join(",", values)
                : null;
            Requests.Add((request.Method.Method, path, ifMatch));

            if (request.Method == HttpMethod.Get && path.StartsWith("/drive/v3/about"))
                return Json($"{{\"user\":{{\"permissionId\":\"{PermissionId}\",\"displayName\":\"{DisplayName}\"}}}}");
            if (request.Method == HttpMethod.Get && path.Contains("alt=media"))
            {
                var bytes = ArchiveBytes ?? throw new InvalidOperationException("No archive bytes canned.");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            }
            if (request.Method == HttpMethod.Get && path.StartsWith("/drive/v3/files/generateIds"))
                return Json($"{{\"ids\":[\"{GeneratedId}\"],\"space\":\"drive\"}}");
            if (request.Method == HttpMethod.Get && path.StartsWith("/drive/v3/files"))
            {
                var files = string.Join(",", Enumerable.Range(0, ArchiveCount)
                    .Select(i => ArchiveJson(i == 0 ? ArchiveId : $"dup-{i}")));
                return Json("{" + (IncompleteSearch ? "\"incompleteSearch\":true," : "")
                    + $"\"files\":[{files}]}}");
            }
            if (request.Method == HttpMethod.Get && path.StartsWith("/drive/v2/files/"))
            {
                return Json($"{{\"id\":\"{ArchiveId}\",\"etag\":" + JsonSerializer.Serialize(Etag)
                    + $",\"title\":\"ChordDesk.zip\",\"version\":\"{ArchiveVersion}\",\"labels\":{{\"trashed\":false}}}}");
            }
            if (request.Method == HttpMethod.Put && path.StartsWith("/upload/drive/v2/files/"))
            {
                UploadedBytes = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                if (ForcedPutStatus is { } status)
                    return new HttpResponseMessage(status) { Content = new StringContent("{}") };
                ArchiveVersion++;
                return Json($"{{\"id\":\"{ArchiveId}\",\"title\":\"ChordDesk.zip\",\"etag\":\"\\\"after-{ArchiveVersion}\\\"\"}}");
            }
            if (request.Method == HttpMethod.Post && path.StartsWith("/upload/drive/v3/files"))
            {
                UploadedBytes = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                // the reported size is the media part — not the whole envelope
                var size = MediaPartLength(request, UploadedBytes);
                return Json($"{{\"id\":\"{GeneratedId}\",\"name\":\"ChordDesk.zip\",\"mimeType\":\"application/zip\",\"trashed\":false,\"version\":\"1\",\"size\":\"{size}\"}}");
            }
            throw new InvalidOperationException("Unexpected request: " + request.Method + " " + path);
        }

        /// <summary>Length of the last part inside a multipart/related body —
        /// from the PK local header to the CRLF before the closing boundary.</summary>
        private static int MediaPartLength(HttpRequestMessage request, byte[] body)
        {
            var contentType = request.Content!.Headers.ContentType!.ToString();
            var boundary = contentType[(contentType.IndexOf("boundary=", StringComparison.Ordinal) + 9)..].Trim('"', ' ', ';');
            var text = Encoding.Latin1.GetString(body);
            var start = text.IndexOf("PK\x03\x04", StringComparison.Ordinal);
            var closing = text.LastIndexOf("--" + boundary, StringComparison.Ordinal);
            return closing - 2 - start; // minus the CRLF preceding the closing boundary
        }
    }

    private sealed class FakeTokens : IGoogleDriveAccessTokenSource
    {
        public int Calls { get; private set; }

        public Task<GoogleDriveAccessToken> GetAccessTokenAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new GoogleDriveAccessToken("tok", TimeSpan.FromMinutes(30)));
        }
    }

    private sealed class TestStorageFactory : ILibraryStorageFactory
    {
        public ILibraryStorage Create(string root) => new FileLibraryRepository(root);
    }

    private static GoogleDriveLibraryExchange CreateHost(FakeDrive drive, FakeTokens? tokens = null)
    {
        using var provider = new ServiceCollection()
            .AddFileSystemSync()
            .BuildServiceProvider();
        return new GoogleDriveLibraryExchange(
            new HttpClient(drive), tokens ?? new FakeTokens(), new TestStorageFactory(),
            provider.GetRequiredService<IFolderLibraryExchange>(),
            provider.GetRequiredService<IStagedFolderLibraryExchange>());
    }

    // ---- fixtures ----------------------------------------------------------

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "chorddesk-dxchg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private static string SongSource(Guid id, string title, string? body = null) =>
        $"{{title: {title}}}\n{{meta: chorddesk_id {id:D}}}\n\n{body ?? "lyrics\n"}";

    private static string SetlistJson(Guid id, string name) =>
        $"{{\"id\":\"{id:D}\",\"name\":\"{name}\",\"entries\":[]}}";

    /// <summary>A real export of a small library — exactly what another
    /// device would have uploaded. File names are leaf names; .cho goes to
    /// Songs/, everything else to Setlists/.</summary>
    private static byte[] ExportLibrary(string root, IEnumerable<(string Name, string Text)> files)
    {
        using (var repo = new FileLibraryRepository(root))
        {
            repo.Initialize();
            foreach (var (name, text) in files)
                File.WriteAllText(name.EndsWith(".cho", StringComparison.OrdinalIgnoreCase)
                    ? Path.Combine(repo.SongsPath, name)
                    : Path.Combine(repo.SetlistsPath, name), text, Utf8NoBom);
            using var memory = new MemoryStream();
            repo.ExportArchiveAsync(memory).GetAwaiter().GetResult();
            return memory.ToArray();
        }
    }

    private static FileLibraryRepository LocalLibrary(string root, IEnumerable<(string Name, string Text)> files)
    {
        var repo = new FileLibraryRepository(root);
        repo.Initialize();
        foreach (var (name, text) in files)
            File.WriteAllText(name.EndsWith(".cho", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(repo.SongsPath, name)
                : Path.Combine(repo.SetlistsPath, name), text, Utf8NoBom);
        return repo;
    }

    // ---- tests --------------------------------------------------------------

    [Fact]
    public async Task Exchange_merges_missing_items_both_ways_keeps_conflicts_apart_and_uploads_with_etag()
    {
        var localDir = NewDir(); var remoteDir = NewDir(); var temp = NewDir();
        try
        {
            var localSongId = Guid.NewGuid();
            var remoteSongId = Guid.NewGuid();
            var conflictId = Guid.NewGuid();
            var localSong = SongSource(localSongId, "Local Song");
            var remoteSong = SongSource(remoteSongId, "Remote Song");
            var localConflict = SongSource(conflictId, "Conflict", "local version\n");
            var remoteConflict = SongSource(conflictId, "Conflict", "remote version\n");

            using var local = LocalLibrary(localDir,
                new[] { ($"{localSongId:D}.cho", localSong), ($"{conflictId:D}.cho", localConflict) });
            var drive = new FakeDrive
            {
                ArchiveBytes = ExportLibrary(remoteDir,
                    new[] { (remoteSongId + ".cho", remoteSong), (conflictId + ".cho", remoteConflict) }),
            };
            var host = CreateHost(drive);

            using var preview = await host.PreviewAsync(local, temp);
            Assert.True(preview.ArchiveExists);
            Assert.Equal("Ada", preview.AccountDisplayName);
            Assert.Equal(FolderExchangeDirection.ToSharedFolder,
                preview.Entries.Single(e => e.ItemId == localSongId).Direction);
            Assert.Equal(FolderExchangeDirection.ToDevice,
                preview.Entries.Single(e => e.ItemId == remoteSongId).Direction);
            Assert.Equal(FolderExchangeDirection.Conflict,
                preview.Entries.Single(e => e.ItemId == conflictId).Direction);

            var result = await host.ApplyAsync(local, preview);
            Assert.Equal(2, result.AddedItems);
            Assert.True(result.Uploaded);
            Assert.Null(result.UploadWarning);

            // Local gained the remote song; its conflicted copy is untouched.
            Assert.Equal(Utf8NoBom.GetBytes(remoteSong),
                File.ReadAllBytes(Path.Combine(local.SongsPath, $"{remoteSongId:D}.cho")));
            Assert.Equal(Utf8NoBom.GetBytes(localConflict),
                File.ReadAllBytes(Path.Combine(local.SongsPath, $"{conflictId:D}.cho")));

            // The upload was one conditional PUT bound to the preview ETag.
            var puts = drive.Requests.Where(r => r.Method == "PUT").ToList();
            var put = Assert.Single(puts);
            Assert.Equal("\"etag-9\"", put.IfMatch);
            Assert.NotNull(drive.UploadedBytes);
            using var merged = new ZipArchive(new MemoryStream(drive.UploadedBytes!), ZipArchiveMode.Read);
            var mergedNames = merged.Entries.Select(e => e.FullName).ToList();
            Assert.Contains($"Songs/{localSongId:D}.cho", mergedNames);          // outbound added
            Assert.Contains($"Songs/{remoteSongId:D}.cho", mergedNames);         // inbound kept
            var conflictEntry = merged.GetEntry($"Songs/{conflictId:D}.cho")!;
            using var reader = new StreamReader(conflictEntry.Open());
            Assert.Equal(remoteConflict, reader.ReadToEnd()); // conflict keeps remote bytes
        }
        finally { TryDelete(localDir); TryDelete(remoteDir); TryDelete(temp); }
    }

    [Fact]
    public async Task Inbound_only_exchange_never_uploads()
    {
        var localDir = NewDir(); var remoteDir = NewDir(); var temp = NewDir();
        try
        {
            var remoteSongId = Guid.NewGuid();
            using var local = LocalLibrary(localDir, Array.Empty<(string, string)>());
            var drive = new FakeDrive
            {
                ArchiveBytes = ExportLibrary(remoteDir,
                    new[] { (remoteSongId + ".cho", SongSource(remoteSongId, "Remote Song")) }),
            };
            var host = CreateHost(drive);

            using var preview = await host.PreviewAsync(local, temp);
            var result = await host.ApplyAsync(local, preview);
            Assert.Equal(1, result.AddedItems);
            Assert.False(result.Uploaded);
            Assert.DoesNotContain(drive.Requests, r => r.Method is "PUT" or "POST");
            Assert.True(File.Exists(Path.Combine(local.SongsPath, $"{remoteSongId:D}.cho")));
        }
        finally { TryDelete(localDir); TryDelete(remoteDir); TryDelete(temp); }
    }

    [Fact]
    public async Task Missing_archive_creates_exactly_one_on_reviewed_apply()
    {
        var localDir = NewDir(); var temp = NewDir();
        try
        {
            var songId = Guid.NewGuid();
            using var local = LocalLibrary(localDir,
                new[] { ($"{songId:D}.cho", SongSource(songId, "First Song")) });
            var drive = new FakeDrive { ArchiveCount = 0 };
            var host = CreateHost(drive);

            using var preview = await host.PreviewAsync(local, temp);
            Assert.False(preview.ArchiveExists);
            Assert.All(preview.Entries, e => Assert.Equal(FolderExchangeDirection.ToSharedFolder, e.Direction));

            var result = await host.ApplyAsync(local, preview);
            Assert.Equal(1, result.AddedItems);
            Assert.True(result.Uploaded);

            var posts = drive.Requests.Where(r => r.Method == "POST").ToList();
            Assert.Single(posts);
            Assert.DoesNotContain(drive.Requests, r => r.Method == "PUT");
            Assert.NotNull(drive.UploadedBytes);
            // the body is a multipart envelope — the embedded archive's entry
            // names stay literal inside it
            var haystack = Encoding.Latin1.GetString(drive.UploadedBytes!);
            Assert.Contains($"Songs/{songId:D}.cho", haystack);
            Assert.Contains("ChordDesk.zip", haystack); // metadata part
        }
        finally { TryDelete(localDir); TryDelete(temp); }
    }

    [Fact]
    public async Task Duplicate_matching_archives_refuse_the_preview()
    {
        var localDir = NewDir(); var remoteDir = NewDir(); var temp = NewDir();
        try
        {
            using var local = LocalLibrary(localDir, Array.Empty<(string, string)>());
            var drive = new FakeDrive
            {
                ArchiveCount = 2,
                ArchiveBytes = ExportLibrary(remoteDir, Array.Empty<(string, string)>()),
            };
            var host = CreateHost(drive);
            await Assert.ThrowsAsync<InvalidDataException>(() => host.PreviewAsync(local, temp));
        }
        finally { TryDelete(localDir); TryDelete(remoteDir); TryDelete(temp); }
    }

    [Fact]
    public async Task Incomplete_search_refuses_the_preview()
    {
        var localDir = NewDir(); var remoteDir = NewDir(); var temp = NewDir();
        try
        {
            using var local = LocalLibrary(localDir, Array.Empty<(string, string)>());
            var drive = new FakeDrive
            {
                IncompleteSearch = true,
                ArchiveBytes = ExportLibrary(remoteDir, Array.Empty<(string, string)>()),
            };
            var host = CreateHost(drive);
            await Assert.ThrowsAsync<InvalidDataException>(() => host.PreviewAsync(local, temp));
        }
        finally { TryDelete(localDir); TryDelete(remoteDir); TryDelete(temp); }
    }

    [Fact]
    public async Task Remote_revision_change_before_apply_blocks_all_local_writes()
    {
        var localDir = NewDir(); var remoteDir = NewDir(); var temp = NewDir();
        try
        {
            var remoteSongId = Guid.NewGuid();
            using var local = LocalLibrary(localDir, Array.Empty<(string, string)>());
            var drive = new FakeDrive
            {
                ArchiveBytes = ExportLibrary(remoteDir,
                    new[] { (remoteSongId + ".cho", SongSource(remoteSongId, "Remote Song")) }),
            };
            var host = CreateHost(drive);

            using var preview = await host.PreviewAsync(local, temp);
            drive.ArchiveVersion++; // the remote moved on before Apply

            await Assert.ThrowsAsync<InvalidDataException>(() => host.ApplyAsync(local, preview));
            Assert.False(File.Exists(Path.Combine(local.SongsPath, $"{remoteSongId:D}.cho")));
        }
        finally { TryDelete(localDir); TryDelete(remoteDir); TryDelete(temp); }
    }

    [Fact]
    public async Task A_412_on_upload_reports_uncertain_without_retry_after_local_apply()
    {
        var localDir = NewDir(); var remoteDir = NewDir(); var temp = NewDir();
        try
        {
            var localSongId = Guid.NewGuid();
            using var local = LocalLibrary(localDir,
                new[] { ($"{localSongId:D}.cho", SongSource(localSongId, "Local Song")) });
            var drive = new FakeDrive
            {
                ArchiveBytes = ExportLibrary(remoteDir, Array.Empty<(string, string)>()),
                ForcedPutStatus = HttpStatusCode.PreconditionFailed,
            };
            var host = CreateHost(drive);

            using var preview = await host.PreviewAsync(local, temp);
            var result = await host.ApplyAsync(local, preview);

            // The local staging merge is real — the upload failure is a warning.
            Assert.Equal(1, result.AddedItems);
            Assert.False(result.Uploaded);
            Assert.Contains("Preview exchange again", result.UploadWarning);
            var puts = drive.Requests.Where(r => r.Method == "PUT").ToList();
            Assert.Single(puts);                     // never retried
            Assert.Equal("\"etag-9\"", puts[0].IfMatch); // exact strong ETag from preview
        }
        finally { TryDelete(localDir); TryDelete(remoteDir); TryDelete(temp); }
    }

    [Fact]
    public async Task A_401_on_upload_reports_local_apply_drops_the_grant_and_never_retries()
    {
        var localDir = NewDir(); var remoteDir = NewDir(); var temp = NewDir();
        try
        {
            var localSongId = Guid.NewGuid();
            using var local = LocalLibrary(localDir,
                new[] { ($"{localSongId:D}.cho", SongSource(localSongId, "Local Song")) });
            var drive = new FakeDrive
            {
                ArchiveBytes = ExportLibrary(remoteDir, Array.Empty<(string, string)>()),
                ForcedPutStatus = HttpStatusCode.Unauthorized,
            };
            var tokens = new FakeTokens();
            var host = CreateHost(drive, tokens);

            using var preview = await host.PreviewAsync(local, temp);
            var result = await host.ApplyAsync(local, preview);

            Assert.Equal(1, result.AddedItems); // the staged merge really happened
            Assert.False(result.Uploaded);
            Assert.Contains("sign-in expired", result.UploadWarning);
            Assert.Single(drive.Requests, r => r.Method == "PUT"); // never retried
            Assert.Equal(1, tokens.Calls); // one grant covered preview + apply

            using var again = await host.PreviewAsync(local, temp); // rejected grant was dropped
            Assert.True(again.ArchiveExists);
            Assert.Equal(2, tokens.Calls);
        }
        finally { TryDelete(localDir); TryDelete(remoteDir); TryDelete(temp); }
    }

    [Fact]
    public async Task A_traversal_entry_in_the_zip_is_rejected_and_workspace_cleaned()
    {
        var localDir = NewDir(); var temp = NewDir();
        try
        {
            using var local = LocalLibrary(localDir, Array.Empty<(string, string)>());
            using var memory = new MemoryStream();
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            {
                zip.CreateEntry("library.json");
                zip.CreateEntry("../evil.cho"); // archive validator must refuse
            }
            var drive = new FakeDrive { ArchiveBytes = memory.ToArray() };
            var host = CreateHost(drive);

            var before = Directory.GetDirectories(temp).Length;
            await Assert.ThrowsAsync<InvalidDataException>(() => host.PreviewAsync(local, temp));
            Assert.Equal(before, Directory.GetDirectories(temp).Length); // workspace was deleted
        }
        finally { TryDelete(localDir); TryDelete(temp); }
    }

    [Fact]
    public async Task Disposing_a_preview_removes_its_workspace()
    {
        var localDir = NewDir(); var remoteDir = NewDir(); var temp = NewDir();
        try
        {
            using var local = LocalLibrary(localDir, Array.Empty<(string, string)>());
            var drive = new FakeDrive
            {
                ArchiveBytes = ExportLibrary(remoteDir, Array.Empty<(string, string)>()),
            };
            var host = CreateHost(drive);

            var preview = await host.PreviewAsync(local, temp);
            var workspace = Assert.Single(Directory.GetDirectories(temp));
            preview.Dispose();
            Assert.False(Directory.Exists(workspace));

            preview.Dispose(); // double-dispose is a no-op, not a second delete
            var recreated = Path.Combine(workspace, "left-behind.txt");
            Directory.CreateDirectory(workspace);
            File.WriteAllText(recreated, "not ours");
            preview.Dispose(); // a path recreated after disposal is never touched
            Assert.True(File.Exists(recreated));

            // a disposed preview can no longer be applied
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.ApplyAsync(local, preview));
        }
        finally { TryDelete(localDir); TryDelete(remoteDir); TryDelete(temp); }
    }

    [Fact]
    public async Task An_export_sidecar_on_the_remote_alone_creates_no_conflict()
    {
        var localDir = NewDir(); var remoteDir = NewDir(); var temp = NewDir();
        try
        {
            var songId = Guid.NewGuid();
            var song = SongSource(songId, "Same Song");
            using var local = LocalLibrary(localDir, new[] { ($"{songId:D}.cho", song) });
            // ExportLibrary now writes a generated minimal sidecar into the
            // ZIP — the local library has none, and that is NOT a difference.
            var drive = new FakeDrive
            {
                ArchiveBytes = ExportLibrary(remoteDir, new[] { ($"{songId:D}.cho", song) }),
            };
            var host = CreateHost(drive);

            using var preview = await host.PreviewAsync(local, temp);
            Assert.Empty(preview.Entries);
        }
        finally { TryDelete(localDir); TryDelete(remoteDir); TryDelete(temp); }
    }

    [Fact]
    public async Task A_weak_etag_blocks_apply_before_any_mutation()
    {
        var localDir = NewDir(); var remoteDir = NewDir(); var temp = NewDir();
        try
        {
            var localSongId = Guid.NewGuid();
            using var local = LocalLibrary(localDir,
                new[] { ($"{localSongId:D}.cho", SongSource(localSongId, "Local Song")) });
            var drive = new FakeDrive
            {
                ArchiveBytes = ExportLibrary(remoteDir, Array.Empty<(string, string)>()),
                Etag = "W/\"weak-1\"", // weak — never usable as a precondition
            };
            var host = CreateHost(drive);

            using var preview = await host.PreviewAsync(local, temp);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => host.ApplyAsync(local, preview));
            Assert.Contains("strong ETag", ex.Message);
            Assert.DoesNotContain(drive.Requests, r => r.Method is "PUT" or "POST");
        }
        finally { TryDelete(localDir); TryDelete(remoteDir); TryDelete(temp); }
    }

    [Fact]
    public async Task Deletion_only_exchange_uploads_a_zip_with_the_marker_and_no_song()
    {
        var localDir = NewDir(); var remoteDir = NewDir(); var temp = NewDir();
        try
        {
            var songId = Guid.NewGuid();
            var deleted = DateTimeOffset.UtcNow;

            // local: only the tombstone — the song is already gone.
            using var local = LocalLibrary(localDir, Array.Empty<(string, string)>());
            File.WriteAllBytes(Path.Combine(local.SongsPath, SongDeletionCodec.FileName(songId)),
                SongDeletionCodec.Write(new SongDeletion(songId, deleted)));

            // remote: a live copy stamped BEFORE the deletion — trusted, stale.
            byte[] remoteArchive;
            using (var remote = new FileLibraryRepository(remoteDir))
            {
                remote.Initialize();
                var chart = Utf8NoBom.GetBytes(SongSource(songId, "Old Song"));
                File.WriteAllBytes(Path.Combine(remote.SongsPath, $"{songId:D}.cho"), chart);
                File.WriteAllBytes(Path.Combine(remote.SongsPath, SyncItemMetadataCodec.FileName(songId)),
                    SyncItemMetadataCodec.Write(SyncItemMetadataCodec.RecordContent(
                        new SyncItemMetadata(SyncItemKind.Song, songId, null, null),
                        chart, deleted.AddHours(-2))));
                using var memory = new MemoryStream();
                await remote.ExportArchiveAsync(memory);
                remoteArchive = memory.ToArray();
            }

            var drive = new FakeDrive { ArchiveBytes = remoteArchive };
            var host = CreateHost(drive);

            using var preview = await host.PreviewAsync(local, temp);
            Assert.Contains(preview.Entries, e => e.ItemId == songId
                && e.Direction == FolderExchangeDirection.DeleteOnSharedFolder);

            var result = await host.ApplyAsync(local, preview);
            Assert.True(result.Uploaded);
            Assert.Single(drive.Requests, r => r.Method == "PUT");

            // the uploaded ZIP carries the tombstone and the stale song is
            // gone — Trash contents never leave the staging dir.
            Assert.NotNull(drive.UploadedBytes);
            using var merged = new ZipArchive(new MemoryStream(drive.UploadedBytes!), ZipArchiveMode.Read);
            var names = merged.Entries.Select(e => e.FullName).ToList();
            Assert.Contains($"Songs/{songId:D}.deleted.json", names);
            Assert.DoesNotContain($"Songs/{songId:D}.cho", names);
            Assert.DoesNotContain(names, n => n.Contains("Trash", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(deleted, SongDeletionCodec.Read(
                ReadEntry(merged, $"Songs/{songId:D}.deleted.json"), songId).DeletedAtUtc);
        }
        finally { TryDelete(localDir); TryDelete(remoteDir); TryDelete(temp); }
    }

    private static byte[] ReadEntry(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"missing entry {name}");
        using var memory = new MemoryStream();
        entry.Open().CopyTo(memory);
        return memory.ToArray();
    }
}
