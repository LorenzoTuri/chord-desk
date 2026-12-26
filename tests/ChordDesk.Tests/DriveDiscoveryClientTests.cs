using System.Net;
using System.Text;
using ChordDesk.Core.Sync;
using ChordDesk.Sync.GoogleDrive;
using ChordDesk.Sync.GoogleDrive.Authentication;
using ChordDesk.Sync.GoogleDrive.Transport;

namespace ChordDesk.Tests;

/// <summary>
/// Read-only discovery against a fake transport — every assertion works off
/// recorded requests and canned JSON; no live Drive call ever happens.
/// </summary>
public class DriveDiscoveryClientTests
{
    private const string FolderMime = "application/vnd.google-apps.folder";

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();
        public List<(string Method, string Host, string PathAndQuery, string? Authorization, string? ContentType, long? ContentLength, string? Body)> Requests { get; } = new();

        public void Enqueue(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Content-Length must be read before the body — for the multipart
            // upload it proves the message carries a computable fixed length.
            var contentLength = request.Content?.Headers.ContentLength;
            var requestBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method.Method, request.RequestUri!.Host,
                request.RequestUri.PathAndQuery, request.Headers.Authorization?.ToString(),
                request.Content?.Headers.ContentType?.ToString(), contentLength, requestBody));
            if (_responses.Count == 0)
                throw new InvalidOperationException("Unexpected request — no canned response left.");
            var (status, body) = _responses.Dequeue();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }

    private static DriveDiscoveryClient Client(FakeHandler handler) => new(new HttpClient(handler));

    private static string FolderJson(string id, string name = "ChordDesk", bool marker = true,
        bool trashed = false, string? mimeType = FolderMime, string? parent = null, string? archiveId = null)
    {
        var props = marker
            ? archiveId is null
                ? "{\"chordDeskLibrary\":\"true\"}"
                : "{\"chordDeskLibrary\":\"true\",\"chordDeskArchiveId\":\"" + archiveId + "\"}"
            : "{}";
        return "{\"id\":\"" + id + "\",\"name\":\"" + name + "\",\"mimeType\":"
            + (mimeType is null ? "null" : "\"" + mimeType + "\"")
            + ",\"trashed\":" + (trashed ? "true" : "false")
            + (parent is null ? "" : ",\"parents\":[\"" + parent + "\"]")
            + ",\"appProperties\":" + props + "}";
    }

    [Fact]
    public async Task GetAccount_requests_about_and_returns_the_stable_permission_id()
    {
        var handler = new FakeHandler();
        handler.Enqueue("""{"user":{"permissionId":"pid-42","displayName":"Ada"}}""");

        var account = await Client(handler).GetAccountAsync("tok");

        Assert.Equal("pid-42", account.PermissionId);
        Assert.Equal("Ada", account.DisplayName);
        var (method, host, pathAndQuery, authorization, _, _, _) = Assert.Single(handler.Requests);
        Assert.Equal("GET", method);
        Assert.Equal("www.googleapis.com", host);
        Assert.Equal("/drive/v3/about?fields=user%28permissionId%2CdisplayName%29", pathAndQuery);
        Assert.Equal("Bearer tok", authorization);
    }

    [Theory]
    [InlineData("""{"user":{"displayName":"Ada"}}""")] // missing entirely
    [InlineData("""{"user":{"permissionId":"  ","displayName":"Ada"}}""")] // whitespace is not an id
    public async Task GetAccount_fails_when_the_permission_id_is_missing_or_blank(string body)
    {
        var handler = new FakeHandler();
        handler.Enqueue(body);
        await Assert.ThrowsAsync<InvalidDataException>(() => Client(handler).GetAccountAsync("tok"));
    }

    [Fact]
    public async Task Same_named_marked_folders_across_pages_stay_distinct_and_tokens_escape()
    {
        var handler = new FakeHandler();
        handler.Enqueue($$"""{"nextPageToken":"tok 1&x","files":[{{FolderJson("f1")}}]}""");
        handler.Enqueue($$"""{"files":[{{FolderJson("f2")}}]}""");

        var folders = await Client(handler).ListLibrariesAsync("tok");

        Assert.Equal(2, folders.Count);
        Assert.Equal(new[] { "f1", "f2" }, folders.Select(f => f.Id));
        Assert.All(folders, f => Assert.Equal("ChordDesk", f.Name));

        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("pageToken=tok%201%26x", handler.Requests[1].PathAndQuery); // escaped, never raw
        Assert.DoesNotContain("pageToken=tok 1&x", handler.Requests[1].PathAndQuery);
        Assert.Equal("Bearer tok", handler.Requests[0].Authorization);
        Assert.Contains("files?q=", handler.Requests[0].PathAndQuery);
    }

    [Fact]
    public async Task An_incomplete_second_page_fails_the_whole_list()
    {
        var handler = new FakeHandler();
        handler.Enqueue($$"""{"nextPageToken":"p2","files":[{{FolderJson("f1")}}]}""");
        handler.Enqueue($$"""{"incompleteSearch":true,"files":[{{FolderJson("f2")}}]}""");

        await Assert.ThrowsAsync<InvalidDataException>(() => Client(handler).ListLibrariesAsync("tok"));
    }

    [Fact]
    public async Task A_forbidden_response_remains_an_http_failure()
    {
        var handler = new FakeHandler();
        handler.Enqueue("""{"error":{"code":403}}""", HttpStatusCode.Forbidden);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Client(handler).ListLibrariesAsync("tok"));
        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
    }

    [Fact]
    public async Task An_unmarked_folder_is_browsable_but_offers_no_archive_slot()
    {
        var handler = new FakeHandler();
        handler.Enqueue($$"""{"files":[{{FolderJson("f1", marker: false)}}]}""");

        var folders = await Client(handler).ListLibrariesAsync("tok");

        var folder = Assert.Single(folders);
        Assert.Equal("f1", folder.Id);
        Assert.Null(folder.InitialArchiveId); // browsable, never writable
    }

    [Fact]
    public async Task A_malformed_archive_reservation_fails_the_whole_list()
    {
        var handler = new FakeHandler();
        handler.Enqueue($$"""{"files":[{{FolderJson("f1", archiveId: "bad id!")}}]}""");

        await Assert.ThrowsAsync<InvalidDataException>(() => Client(handler).ListLibrariesAsync("tok"));
    }

    [Fact]
    public async Task Folder_parents_and_slots_round_trip_for_the_tree()
    {
        var handler = new FakeHandler();
        handler.Enqueue($$"""{"files":[{{FolderJson("root", "Root")}},{{FolderJson("child", "Child", parent: "root")}},{{FolderJson("lib", "Lib", parent: "child", archiveId: "res-9")}}]}""");

        var folders = await Client(handler).ListLibrariesAsync("tok");

        Assert.Equal(3, folders.Count);
        Assert.Null(folders[0].ParentId);
        Assert.Equal("root", folders[1].ParentId);
        Assert.Equal("child", folders[2].ParentId);
        Assert.Equal("res-9", folders[2].InitialArchiveId);
    }

    [Fact]
    public async Task Trashed_wrong_type_missing_fields_or_duplicate_ids_are_rejected()
    {
        foreach (var file in new[]
        {
            FolderJson("f1", trashed: true),
            FolderJson("f1", mimeType: null),
            FolderJson(" ", name: "ChordDesk"),     // whitespace id
            FolderJson("f1", name: "  "),           // whitespace name
            "null",                                 // a null files entry
            """{"id":"","name":"ChordDesk","mimeType":"application/vnd.google-apps.folder","trashed":false,"appProperties":{"chordDeskLibrary":"true"}}""",
        })
        {
            var handler = new FakeHandler();
            handler.Enqueue($$"""{"files":[{{file}}]}""");
            await Assert.ThrowsAsync<InvalidDataException>(() => Client(handler).ListLibrariesAsync("tok"));
        }

        var dup = new FakeHandler();
        dup.Enqueue($$"""{"files":[{{FolderJson("f1")}},{{FolderJson("f1")}}]}""");
        await Assert.ThrowsAsync<InvalidDataException>(() => Client(dup).ListLibrariesAsync("tok"));
    }

    [Fact]
    public async Task A_response_over_the_buffer_cap_fails()
    {
        var handler = new FakeHandler();
        // one byte past the 1 MiB cap — a plain giant JSON document
        var body = "{\"files\":[],\"pad\":\"" + new string('x', 1024 * 1024) + "\"}";
        handler.Enqueue(body);

        await Assert.ThrowsAsync<HttpRequestException>(() => Client(handler).ListLibrariesAsync("tok"));
    }

    [Fact]
    public async Task A_null_json_envelope_is_rejected()
    {
        var handler = new FakeHandler();
        handler.Enqueue("null");
        await Assert.ThrowsAsync<InvalidDataException>(() => Client(handler).ListLibrariesAsync("tok"));
    }

    [Fact]
    public async Task A_repeated_page_token_fails()
    {
        var handler = new FakeHandler();
        handler.Enqueue($$"""{"nextPageToken":"loop","files":[{{FolderJson("f1")}}]}""");
        handler.Enqueue($$"""{"nextPageToken":"loop","files":[{{FolderJson("f2")}}]}""");
        handler.Enqueue($$"""{"files":[{{FolderJson("f3")}}]}""");

        await Assert.ThrowsAsync<InvalidDataException>(() => Client(handler).ListLibrariesAsync("tok"));
    }

    [Fact]
    public async Task A_blank_page_token_fails()
    {
        var handler = new FakeHandler();
        handler.Enqueue($$"""{"nextPageToken":"  ","files":[{{FolderJson("f1")}}]}""");

        await Assert.ThrowsAsync<InvalidDataException>(() => Client(handler).ListLibrariesAsync("tok"));
    }

    [Fact]
    public async Task Malformed_json_fails_without_leaking_the_body()
    {
        var handler = new FakeHandler();
        handler.Enqueue("{\"files\": [oops not json");

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => Client(handler).ListLibrariesAsync("tok"));
        Assert.Null(ex.InnerException);
    }

    [Fact]
    public async Task A_missing_access_token_is_rejected_before_any_request()
    {
        var handler = new FakeHandler();
        await Assert.ThrowsAnyAsync<ArgumentException>(() => Client(handler).GetAccountAsync(" "));
        Assert.Empty(handler.Requests);
    }

    // the provider-neutral seam: same fake transport, but the caller only
    // ever sees ISyncDestinationDiscovery — opaque ids, no OAuth details
    private sealed class TestTokenSource : IGoogleDriveAccessTokenSource
    {
        public int Calls { get; private set; }
        public string PickedFolder { get; set; } = "f-picked";

        public Task<GoogleDriveAccessToken> GetAccessTokenAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new GoogleDriveAccessToken("tok", TimeSpan.FromMinutes(10)));
        }

        public Task<GoogleDriveFolderGrant> PickFolderAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new GoogleDriveFolderGrant(
                new GoogleDriveAccessToken("tok", TimeSpan.FromMinutes(10)), PickedFolder));
        }
    }

    [Fact]
    public async Task Check_uses_one_token_and_only_gets()
    {
        var handler = new FakeHandler();
        handler.Enqueue("""{"user":{"permissionId":"pid-7","displayName":"Ada"}}""");
        handler.Enqueue($$"""{"files":[{{FolderJson("f1", "Library")}}]}""");
        var tokens = new TestTokenSource();
        ISyncDestinationDiscovery discovery = new GoogleDriveDestinationDiscovery(new HttpClient(handler), tokens);

        var connection = await discovery.CheckAsync();

        Assert.Equal(1, tokens.Calls); // one sign-in covers both reads
        Assert.Equal("pid-7", connection.Account.Id);
        var destination = Assert.Single(connection.Destinations);
        Assert.Equal("f1", destination.Id);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
        Assert.All(handler.Requests, r => Assert.Equal("Bearer tok", r.Authorization));
    }

    [Fact]
    public async Task Destination_discovery_exposes_opaque_ids_over_the_neutral_interface()
    {
        var handler = new FakeHandler();
        handler.Enqueue("""{"user":{"permissionId":"pid-9","displayName":"Ada"}}""");
        handler.Enqueue($$"""{"files":[{{FolderJson("f1", "Library")}},{{FolderJson("f2", "Library")}}]}""");
        ISyncDestinationDiscovery discovery = new GoogleDriveDestinationDiscovery(new HttpClient(handler), new TestTokenSource());

        var account = await discovery.GetAccountAsync();
        var destinations = await discovery.ListDestinationsAsync();

        Assert.Equal("pid-9", account.Id);
        Assert.Equal("Ada", account.DisplayName);
        Assert.Equal(2, destinations.Count);
        Assert.Equal(new[] { "f1", "f2" }, destinations.Select(d => d.Id)); // same name, distinct ids
        Assert.All(destinations, d => Assert.Equal("Library", d.Name));
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
    }

    // ---- setup: folder create + archive inspection -------------------------

    private static string ArchiveJson(string id = "z1", string parent = "f1",
        string name = "ChordDesk.zip", string? version = "3", string? size = "1234",
        string mime = "application/zip", bool trashed = false) =>
        "{\"id\":\"" + id + "\",\"name\":\"" + name + "\",\"mimeType\":\"" + mime
        + "\",\"trashed\":" + (trashed ? "true" : "false")
        + ",\"parents\":[\"" + parent + "\"]"
        + (version is null ? "" : ",\"version\":\"" + version + "\"")
        + (size is null ? "" : ",\"size\":\"" + size + "\"") + "}";

    private static void EnqueueGeneratedId(FakeHandler handler, string id = "res-1") =>
        handler.Enqueue("{\"kind\":\"drive#generatedIds\",\"space\":\"drive\",\"ids\":[\"" + id + "\"]}");

    [Fact]
    public async Task CreateLibrary_reserves_an_archive_id_then_posts_a_marked_folder()
    {
        var handler = new FakeHandler();
        EnqueueGeneratedId(handler);
        handler.Enqueue(FolderJson("f-new", archiveId: "res-1"));

        var folder = await Client(handler).CreateLibraryAsync("  ChordDesk  ", "tok");

        Assert.Equal("f-new", folder.Id);
        Assert.Equal("ChordDesk", folder.Name);
        Assert.Equal("res-1", folder.InitialArchiveId);
        Assert.Equal(2, handler.Requests.Count);
        var reservation = handler.Requests[0];
        Assert.Equal("GET", reservation.Method);
        Assert.Equal("/drive/v3/files/generateIds?count=1&space=drive&type=files", reservation.PathAndQuery);
        var request = handler.Requests[1];
        Assert.Equal("POST", request.Method);
        Assert.StartsWith("/drive/v3/files?fields=", request.PathAndQuery);
        Assert.Equal("Bearer tok", request.Authorization);
        Assert.NotNull(request.Body);
        Assert.Contains("\"name\":\"ChordDesk\"", request.Body);           // trimmed
        Assert.Contains("\"mimeType\":\"application/vnd.google-apps.folder\"", request.Body);
        Assert.Contains("\"chordDeskLibrary\":\"true\"", request.Body);
        Assert.Contains("\"chordDeskArchiveId\":\"res-1\"", request.Body); // reserved slot
        Assert.DoesNotContain("upload", request.PathAndQuery);             // metadata-only create
    }

    [Fact]
    public async Task CreateLibrary_posts_the_requested_parent()
    {
        var handler = new FakeHandler();
        EnqueueGeneratedId(handler);
        handler.Enqueue(FolderJson("f-new", parent: "f-parent", archiveId: "res-1"));

        var folder = await Client(handler).CreateLibraryAsync("ChordDesk", "tok", parentId: "f-parent");

        Assert.Equal("f-parent", folder.ParentId);
        var request = handler.Requests[1];
        Assert.Contains("\"parents\":[\"f-parent\"]", request.Body);
    }

    [Fact]
    public async Task CreateLibrary_rejects_an_invalid_parent_id_before_any_request()
    {
        var handler = new FakeHandler();
        await Assert.ThrowsAsync<ArgumentException>(
            () => Client(handler).CreateLibraryAsync("ChordDesk", "tok", parentId: "not an id!"));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task CreateLibrary_fails_when_the_reservation_is_not_echoed()
    {
        var handler = new FakeHandler();
        EnqueueGeneratedId(handler);
        handler.Enqueue(FolderJson("f-new", archiveId: "res-2")); // different than requested

        await Assert.ThrowsAsync<InvalidDataException>(() => Client(handler).CreateLibraryAsync("ChordDesk", "tok"));
    }

    [Fact]
    public async Task CreateLibrary_fails_when_generateIds_returns_junk()
    {
        foreach (var body in new[]
        {
            """{"space":"drive","ids":[]}""",
            """{"space":"drive","ids":["a","b"]}""",
            """{"space":"drive","ids":["bad id!"]}""",
            """{"space":"shared","ids":["res-1"]}""",
        })
        {
            var handler = new FakeHandler();
            handler.Enqueue(body);
            await Assert.ThrowsAsync<InvalidDataException>(() => Client(handler).CreateLibraryAsync("ChordDesk", "tok"));
            Assert.Single(handler.Requests); // the POST never fired
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CreateLibrary_rejects_blank_names(string name)
    {
        var handler = new FakeHandler();
        await Assert.ThrowsAsync<ArgumentException>(() => Client(handler).CreateLibraryAsync(name, "tok"));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task CreateLibrary_rejects_overlong_names()
    {
        var handler = new FakeHandler();
        await Assert.ThrowsAsync<ArgumentException>(
            () => Client(handler).CreateLibraryAsync(new string('x', 101), "tok"));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task CreateLibrary_rejects_an_unmarked_create_response()
    {
        var handler = new FakeHandler();
        handler.Enqueue(FolderJson("f-new", marker: false));
        await Assert.ThrowsAsync<InvalidDataException>(() => Client(handler).CreateLibraryAsync("ChordDesk", "tok"));
    }

    [Fact]
    public async Task CreateDestination_refuses_a_mismatched_account_before_any_write()
    {
        var handler = new FakeHandler();
        handler.Enqueue("""{"user":{"permissionId":"other-account","displayName":"Ada"}}""");
        ISyncDestinationSetup setup = new GoogleDriveDestinationDiscovery(new HttpClient(handler), new TestTokenSource());

        await Assert.ThrowsAsync<InvalidDataException>(
            () => setup.CreateDestinationAsync("pid-7", "ChordDesk"));

        var request = Assert.Single(handler.Requests); // about only — the POST never fired
        Assert.Equal("GET", request.Method);
    }

    private static ISyncDestinationSetup Setup(FakeHandler handler) =>
        new GoogleDriveDestinationDiscovery(new HttpClient(handler), new TestTokenSource());

    // account verify + the direct files.get RequireFolderAsync now performs
    private static void EnqueueAccountAndFolder(FakeHandler handler, string accountId, string folderJson)
    {
        handler.Enqueue("{\"user\":{\"permissionId\":\"" + accountId + "\",\"displayName\":\"Ada\"}}");
        handler.Enqueue(folderJson);
    }

    [Fact]
    public async Task InspectArchive_returns_metadata_for_the_one_zip()
    {
        var handler = new FakeHandler();
        EnqueueAccountAndFolder(handler, "pid-7", FolderJson("f1"));
        handler.Enqueue($$"""{"files":[{{ArchiveJson(id: "z9", parent: "f1", version: "17", size: "5432")}}]}""");

        var info = await Setup(handler).InspectArchiveAsync("pid-7", "f1");

        Assert.NotNull(info);
        Assert.Equal("z9:17", info.Revision); // file id + version — a replacement reads as different
        Assert.Equal(5432, info.SizeBytes);
        Assert.Equal(3, handler.Requests.Count); // about + files.get + archive query
        Assert.All(handler.Requests, r => Assert.Equal("Bearer tok", r.Authorization));
        var archiveRequest = handler.Requests[2];
        Assert.Equal("GET", archiveRequest.Method);
        Assert.Contains("q=%27f1%27%20in%20parents%20and%20trashed%20%3D%20false%20and%20name%20%3D%20%27ChordDesk.zip%27",
            archiveRequest.PathAndQuery);
    }

    [Fact]
    public async Task InspectArchive_returns_null_only_for_a_verified_empty_folder()
    {
        var handler = new FakeHandler();
        EnqueueAccountAndFolder(handler, "pid-7", FolderJson("f1"));
        handler.Enqueue("""{"files":[]}""");

        var info = await Setup(handler).InspectArchiveAsync("pid-7", "f1");

        Assert.Null(info);
    }

    [Fact]
    public async Task InspectArchive_fails_for_an_unlisted_folder_before_the_archive_query()
    {
        var handler = new FakeHandler();
        handler.Enqueue("""{"user":{"permissionId":"pid-7","displayName":"Ada"}}""");
        handler.Enqueue("""{"error":{"code":404,"message":"File not found."}}""", HttpStatusCode.NotFound);

        await Assert.ThrowsAsync<HttpRequestException>(() => Setup(handler).InspectArchiveAsync("pid-7", "f1"));

        Assert.Equal(2, handler.Requests.Count); // about + files.get — the archive search never ran
        Assert.Equal("/drive/v3/files/f1", handler.Requests[1].PathAndQuery.Split('?')[0]);
    }

    [Fact]
    public async Task GetFolder_rejects_an_item_that_is_not_a_live_folder()
    {
        foreach (var file in new[]
        {
            FolderJson("f1", mimeType: "application/zip"), // not a folder
            FolderJson("f1", trashed: true),
            FolderJson("other"),                           // id mismatch
        })
        {
            var handler = new FakeHandler();
            handler.Enqueue(file);
            await Assert.ThrowsAsync<DriveConnectionSetupException>(
                () => Client(handler).GetFolderAsync("f1", "tok"));
        }

        var missing = new FakeHandler();
        missing.Enqueue("""{"error":{"code":404}}""", HttpStatusCode.NotFound);
        await Assert.ThrowsAsync<HttpRequestException>(() => Client(missing).GetFolderAsync("f1", "tok"));
    }

    [Fact]
    public async Task InspectArchive_fails_for_a_mismatched_account()
    {
        var handler = new FakeHandler();
        handler.Enqueue("""{"user":{"permissionId":"other","displayName":"Ada"}}""");

        await Assert.ThrowsAsync<InvalidDataException>(() => Setup(handler).InspectArchiveAsync("pid-7", "f1"));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task InspectArchive_fails_on_duplicate_or_incomplete_results()
    {
        foreach (var body in new[]
        {
            $$"""{"files":[{{ArchiveJson(id: "z1")}},{{ArchiveJson(id: "z2")}}]}""",
            $$"""{"incompleteSearch":true,"files":[{{ArchiveJson()}}]}""",
            $$"""{"nextPageToken":"more","files":[{{ArchiveJson()}}]}""",
            """{"files":null}""",
        })
        {
            var handler = new FakeHandler();
            EnqueueAccountAndFolder(handler, "pid-7", FolderJson("f1"));
            handler.Enqueue(body);
            await Assert.ThrowsAsync<InvalidDataException>(() => Setup(handler).InspectArchiveAsync("pid-7", "f1"));
        }
    }

    [Fact]
    public async Task InspectArchive_fails_on_a_malformed_archive_entry()
    {
        foreach (var file in new[]
        {
            ArchiveJson(name: "other.zip"),
            ArchiveJson(mime: "application/json"),
            ArchiveJson(trashed: true),
            ArchiveJson(parent: "elsewhere"),
            ArchiveJson(version: null),
            ArchiveJson(version: "not-a-number"),
            ArchiveJson(version: "0"),
            ArchiveJson(size: null),
            ArchiveJson(size: "-5"),
            "null",
        })
        {
            var handler = new FakeHandler();
            EnqueueAccountAndFolder(handler, "pid-7", FolderJson("f1"));
            handler.Enqueue("{\"files\":[" + file + "]}");
            await Assert.ThrowsAsync<InvalidDataException>(() => Setup(handler).InspectArchiveAsync("pid-7", "f1"));
        }
    }

    [Fact]
    public async Task Session_reuses_one_grant_across_check_and_create()
    {
        var handler = new FakeHandler();
        handler.Enqueue("""{"user":{"permissionId":"pid-7","displayName":"Ada"}}""");
        handler.Enqueue($$"""{"files":[{{FolderJson("f1")}}]}""");
        var tokens = new TestTokenSource();
        var discovery = new GoogleDriveDestinationDiscovery(new HttpClient(handler), tokens);

        await discovery.CheckAsync(); // about + folder list on grant #1

        handler.Enqueue("""{"user":{"permissionId":"pid-7","displayName":"Ada"}}"""); // account re-verify
        EnqueueGeneratedId(handler);
        handler.Enqueue(FolderJson("f-new", archiveId: "res-1"));
        var created = await discovery.CreateDestinationAsync("pid-7", "ChordDesk");

        Assert.Equal(1, tokens.Calls); // cached grant — no second sign-in prompt
        Assert.Equal("f-new", created.Id);
        Assert.True(created.CanCreateInitialArchive);
        Assert.Equal(5, handler.Requests.Count); // about + list + verify + generateIds + POST
        Assert.All(handler.Requests, r => Assert.Equal("Bearer tok", r.Authorization));
    }

    [Fact]
    public async Task FindArchive_rejects_a_destination_id_that_is_not_a_drive_id()
    {
        var handler = new FakeHandler();
        await Assert.ThrowsAsync<ArgumentException>(
            () => Client(handler).FindArchiveAsync("f1' or name='x", "tok"));
        Assert.Empty(handler.Requests); // rejected before the query was built
    }

    // ---- initial archive write: create-only, fixed reserved id ------------

    private static ISyncInitialArchiveWriter Writer(FakeHandler handler) =>
        new GoogleDriveDestinationDiscovery(new HttpClient(handler), new TestTokenSource());

    private static DriveLibraryFolder ReservedFolder(string id = "f1", string? parent = "root",
        string archiveId = "res-1") => new(id, "ChordDesk", parent, archiveId);

    [Fact]
    public async Task InitialArchive_uploads_once_to_the_reserved_slot()
    {
        var handler = new FakeHandler();
        EnqueueAccountAndFolder(handler, "pid-7", FolderJson("f1", archiveId: "res-1"));
        handler.Enqueue("""{"files":[]}""");                       // archive check: empty
        handler.Enqueue(ArchiveJson(id: "res-1", parent: "f1", version: "1", size: "5"));
        var bytes = new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x00 };   // fake zip bytes

        var info = await Writer(handler).CreateInitialArchiveAsync("pid-7", "f1", bytes);

        Assert.Equal("res-1:1", info.Revision);
        Assert.Equal(5, info.SizeBytes);
        Assert.Equal(4, handler.Requests.Count); // about + files.get + archive query + ONE post
        var upload = handler.Requests[3];
        Assert.Equal("POST", upload.Method);
        Assert.Equal("www.googleapis.com", upload.Host);
        Assert.Equal("/upload/drive/v3/files?uploadType=multipart&fields=id%2Cname%2CmimeType%2Ctrashed%2Cparents%2Cversion%2Csize",
            upload.PathAndQuery);
        Assert.StartsWith("multipart/related", upload.ContentType!);
        Assert.True(upload.ContentLength > bytes.Length); // fixed length covers metadata part + zip bytes
        Assert.Contains("\"id\":\"res-1\"", upload.Body);
        Assert.Contains("\"name\":\"ChordDesk.zip\"", upload.Body);
        Assert.Contains("\"parents\":[\"f1\"]", upload.Body);
        Assert.All(handler.Requests, r => Assert.Equal("Bearer tok", r.Authorization));
    }

    [Fact]
    public async Task InitialArchive_conflict_maps_to_authored_message_without_retry()
    {
        var handler = new FakeHandler();
        EnqueueAccountAndFolder(handler, "pid-7", FolderJson("f1", archiveId: "res-1"));
        handler.Enqueue("""{"files":[]}""");
        handler.Enqueue("""{"error":{"code":409}}""", HttpStatusCode.Conflict);

        var ex = await Assert.ThrowsAsync<DriveConnectionSetupException>(
            () => Writer(handler).CreateInitialArchiveAsync("pid-7", "f1", new byte[] { 1, 2, 3 }));

        Assert.Contains("already occupied", ex.Message);
        Assert.Equal(4, handler.Requests.Count); // never retried
        Assert.Equal("POST", handler.Requests[3].Method);
    }

    [Fact]
    public async Task InitialArchive_never_posts_when_an_archive_is_already_visible()
    {
        var handler = new FakeHandler();
        EnqueueAccountAndFolder(handler, "pid-7", FolderJson("f1", archiveId: "res-1"));
        handler.Enqueue($$"""{"files":[{{ArchiveJson(id: "z-old", parent: "f1")}}]}""");

        var ex = await Assert.ThrowsAsync<DriveConnectionSetupException>(
            () => Writer(handler).CreateInitialArchiveAsync("pid-7", "f1", new byte[] { 1 }));

        Assert.Contains("already visible", ex.Message);
        Assert.Equal(3, handler.Requests.Count); // about + list + archive query — no POST
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact]
    public async Task InitialArchive_refuses_a_folder_without_a_reserved_slot()
    {
        var handler = new FakeHandler();
        EnqueueAccountAndFolder(handler, "pid-7", FolderJson("f1", marker: false)); // browsable only

        await Assert.ThrowsAsync<DriveConnectionSetupException>(
            () => Writer(handler).CreateInitialArchiveAsync("pid-7", "f1", new byte[] { 1 }));

        Assert.Equal(2, handler.Requests.Count); // about + list — the archive check never ran
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact]
    public async Task InitialArchive_refuses_a_folder_the_account_cannot_see()
    {
        var handler = new FakeHandler();
        handler.Enqueue("""{"user":{"permissionId":"pid-7","displayName":"Ada"}}""");
        handler.Enqueue("""{"error":{"code":404}}""", HttpStatusCode.NotFound);

        await Assert.ThrowsAsync<HttpRequestException>(
            () => Writer(handler).CreateInitialArchiveAsync("pid-7", "f1", new byte[] { 1 }));

        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task InitialArchive_refuses_a_mismatched_account()
    {
        var handler = new FakeHandler();
        handler.Enqueue("""{"user":{"permissionId":"other","displayName":"Ada"}}""");

        await Assert.ThrowsAsync<InvalidDataException>(
            () => Writer(handler).CreateInitialArchiveAsync("pid-7", "f1", new byte[] { 1 }));
        Assert.Single(handler.Requests); // about only
    }

    [Fact]
    public async Task InitialArchive_size_is_bounded_before_any_request()
    {
        var handler = new FakeHandler();
        var oversized = new byte[DriveDefaults.MaxArchiveBytes + 1];
        var client = Client(handler);

        await Assert.ThrowsAsync<ArgumentException>(
            () => client.CreateInitialArchiveAsync(ReservedFolder(), ReadOnlyMemory<byte>.Empty, "tok", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => client.CreateInitialArchiveAsync(ReservedFolder(), oversized, "tok", CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task InitialArchive_rejects_a_response_that_does_not_match_the_slot()
    {
        foreach (var mismatch in new[]
        {
            ArchiveJson(id: "res-2"),                          // different file id
            ArchiveJson(parent: "elsewhere"),                  // different parent
            ArchiveJson(version: null),                        // missing revision
            ArchiveJson(size: "9999"),                         // wrong byte count
        })
        {
            var handler = new FakeHandler();
            EnqueueAccountAndFolder(handler, "pid-7", FolderJson("f1", archiveId: "res-1"));
            handler.Enqueue("""{"files":[]}""");
            handler.Enqueue($$"""{"files":[{{mismatch}}]}""");
            await Assert.ThrowsAsync<InvalidDataException>(
                () => Writer(handler).CreateInitialArchiveAsync("pid-7", "f1", new byte[] { 1, 2, 3 }));
        }
    }

    [Fact]
    public async Task AuthorizeFolder_returns_the_picked_destination_and_adopts_the_grant()
    {
        var handler = new FakeHandler();
        var source = new TestTokenSource { PickedFolder = "f9" };
        handler.Enqueue("""{"user":{"permissionId":"pid-7","displayName":"Ada"}}"""); // account verify
        handler.Enqueue(FolderJson("f9"));                                          // files.get on the pick
        handler.Enqueue("""{"user":{"permissionId":"pid-7","displayName":"Ada"}}"""); // next check reuses the grant
        handler.Enqueue("""{"files":[]}""");

        var discovery = new GoogleDriveDestinationDiscovery(new HttpClient(handler), source);
        var picked = await discovery.AuthorizeFolderAsync("pid-7");
        await discovery.CheckAsync();

        Assert.Equal("f9", picked.Id);
        Assert.Equal("/drive/v3/files/f9", handler.Requests[1].PathAndQuery.Split('?')[0]);
        Assert.Equal(1, source.Calls); // the adopted picker grant served the check — no second token request
    }

    [Fact]
    public async Task AuthorizeFolder_fails_on_a_mismatched_account_before_touching_the_folder()
    {
        var handler = new FakeHandler();
        var source = new TestTokenSource();
        handler.Enqueue("""{"user":{"permissionId":"other","displayName":"Ada"}}""");

        var discovery = new GoogleDriveDestinationDiscovery(new HttpClient(handler), source);
        await Assert.ThrowsAsync<InvalidDataException>(() => discovery.AuthorizeFolderAsync("pid-7"));

        Assert.Single(handler.Requests); // the folder id was never queried
    }

    [Fact]
    public async Task AuthorizeFolder_failure_keeps_the_existing_cached_grant()
    {
        var handler = new FakeHandler();
        var source = new TestTokenSource();
        handler.Enqueue("""{"user":{"permissionId":"pid-7","displayName":"Ada"}}"""); // first check caches a grant
        handler.Enqueue("""{"files":[]}""");
        handler.Enqueue("""{"user":{"permissionId":"pid-7","displayName":"Ada"}}"""); // picker flow: account ok…
        handler.Enqueue("""{"error":{"code":404}}""", HttpStatusCode.NotFound);      // …but the folder is gone
        handler.Enqueue("""{"user":{"permissionId":"pid-7","displayName":"Ada"}}"""); // next check still uses the first grant
        handler.Enqueue("""{"files":[]}""");

        var discovery = new GoogleDriveDestinationDiscovery(new HttpClient(handler), source);
        await discovery.CheckAsync();
        await Assert.ThrowsAsync<HttpRequestException>(() => discovery.AuthorizeFolderAsync("pid-7"));
        await discovery.CheckAsync();

        Assert.Equal(2, source.Calls); // first grant + failed pick — the failed pick never displaced the cache
    }
}
