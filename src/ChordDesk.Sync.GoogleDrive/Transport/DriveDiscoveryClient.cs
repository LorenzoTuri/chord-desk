using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChordDesk.Core.Sync;
using ChordDesk.Sync.GoogleDrive.Authentication;

namespace ChordDesk.Sync.GoogleDrive.Transport;

/// <summary>The Drive account behind an access token.</summary>
internal sealed record DriveAccount(string PermissionId, string? DisplayName);

/// <summary>
/// A live Drive folder the token can see. <see cref="ParentId"/> is the
/// single visible parent when the provider reports one.
/// <see cref="InitialArchiveId"/> is the pre-generated file id reserved for
/// the folder's future archive — present only on ChordDesk-marked folders
/// that carry a well-formed reservation, and the only way an initial upload
/// is ever allowed.
/// </summary>
internal sealed record DriveLibraryFolder(string Id, string Name, string? ParentId, string? InitialArchiveId);

/// <summary>
/// Drive discovery + setup: account identity, the folders visible to the
/// token, explicit folder creates (root or inside a verified parent),
/// metadata-only inspection of the archive inside a folder, and one
/// create-only initial archive upload against a pre-reserved file id.
/// Requests go only to the fixed <c>googleapis.com</c> metadata and upload
/// hosts — this client never overwrites an existing file, never retries a
/// request, and never lets an oversized or malformed response through:
/// bounded buffering first, strict shape checks, and any defect fails the
/// whole call. Error messages never include the token or response bodies.
/// </summary>
internal sealed class DriveDiscoveryClient(HttpClient httpClient)
{
    private static readonly Uri Api = new("https://www.googleapis.com/drive/v3/");
    private static readonly Uri UploadApi = new("https://www.googleapis.com/upload/drive/v3/");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string[] ArchiveMimeTypes =
    {
        "application/zip",
        "application/x-zip-compressed",
        "application/octet-stream",
    };

    private const int MaxResponseBytes = 1024 * 1024;
    private const int MaxPages = 100;
    private const int MaxFolderNameLength = 100;
    private const int MaxDestinationIdLength = 256;
    private const string FolderMimeType = "application/vnd.google-apps.folder";
    private const string FolderMarker = "chordDeskLibrary";
    private const string ArchiveIdProperty = "chordDeskArchiveId";
    private const string ArchiveName = "ChordDesk.zip";
    private const string FolderFields = "id,name,mimeType,trashed,parents,appProperties";
    private const string ListFields = "nextPageToken,incompleteSearch,files(" + FolderFields + ")";
    private const string ArchiveFields =
        "nextPageToken,incompleteSearch,files(id,name,mimeType,trashed,parents,version,size)";

    /// <summary>The stable Drive permission id for the token's account —
    /// the identity sync binding keys on; display name is cosmetic only.</summary>
    public async Task<DriveAccount> GetAccountAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        var about = await GetAsync<AboutDto>(
            "about?fields=" + Uri.EscapeDataString("user(permissionId,displayName)"),
            accessToken, cancellationToken);
        var permissionId = about.User?.PermissionId;
        if (string.IsNullOrWhiteSpace(permissionId))
            throw new InvalidDataException("The Drive account response carried no stable permission id.");
        return new DriveAccount(permissionId, about.User?.DisplayName);
    }

    /// <summary>Every live folder visible to this token — marked ChordDesk
    /// folders and ordinary browsable ones alike, so the tree can show real
    /// Drive structure. Any untrusted page (incomplete search, trashed or
    /// malformed entry, duplicate id, repeated or runaway page token, a bad
    /// archive reservation) fails the whole enumeration.</summary>
    public async Task<IReadOnlyList<DriveLibraryFolder>> ListLibrariesAsync(
        string accessToken, CancellationToken cancellationToken = default)
    {
        var query = "q=" + Uri.EscapeDataString("trashed = false and mimeType = '" + FolderMimeType + "'")
            + "&fields=" + Uri.EscapeDataString(ListFields)
            + "&spaces=drive&corpora=user&pageSize=100";

        var folders = new List<DriveLibraryFolder>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);
        string? token = null;

        for (var page = 0; page < MaxPages; page++)
        {
            var path = "files?" + query
                + (token is null ? "" : "&pageToken=" + Uri.EscapeDataString(token));
            var list = await GetAsync<FileListDto>(path, accessToken, cancellationToken);
            if (list.Files is null)
                throw new InvalidDataException("The Drive file list carried no files array.");
            if (list.IncompleteSearch)
                throw new InvalidDataException("Drive reported an incomplete folder search.");

            foreach (var file in list.Files)
            {
                var folder = ReadFolder(file);
                if (!seenIds.Add(folder.Id))
                    throw new InvalidDataException("The Drive file list repeated a folder id.");
                folders.Add(folder);
            }

            if (list.NextPageToken is null)
                return folders;
            if (string.IsNullOrWhiteSpace(list.NextPageToken))
                throw new InvalidDataException("The Drive file list carried an empty page token.");
            if (!seenTokens.Add(list.NextPageToken))
                throw new InvalidDataException("The Drive file list repeated a page token.");
            token = list.NextPageToken;
        }

        throw new InvalidDataException($"The Drive file list exceeded {MaxPages} pages.");
    }

    /// <summary>Creates one ChordDesk-marked folder — under a verified
    /// parent when given, at the Drive root otherwise. A provider-generated
    /// id is reserved for the folder's future archive up front, so the later
    /// archive upload can target a fixed slot. Always explicit, never
    /// retried; the response must echo the marker, the reservation, and the
    /// expected parent or it fails closed.</summary>
    public async Task<DriveLibraryFolder> CreateLibraryAsync(
        string name, string accessToken, CancellationToken cancellationToken = default, string? parentId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var trimmed = name.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxFolderNameLength)
            throw new ArgumentException(
                $"Folder name must be 1–{MaxFolderNameLength} characters.", nameof(name));
        if (parentId is not null && !IsDriveId(parentId))
            throw new ArgumentException("The parent id is not a Drive file id.", nameof(parentId));

        var reserved = await ReserveFileIdAsync(accessToken, cancellationToken);

        var file = await SendAsync<FileDto>(
            HttpMethod.Post,
            new Uri(Api, "files?fields=" + Uri.EscapeDataString(FolderFields)),
            accessToken,
            JsonContent.Create(new
            {
                name = trimmed,
                mimeType = FolderMimeType,
                parents = parentId is null ? null : new[] { parentId },
                appProperties = new Dictionary<string, string>
                {
                    [FolderMarker] = "true",
                    [ArchiveIdProperty] = reserved,
                },
            }, options: new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            }),
            cancellationToken);

        var folder = ReadFolder(file);
        // A create must echo the reservation exactly — a marked folder whose
        // slot did not land cannot accept the initial upload later.
        if (folder.InitialArchiveId != reserved)
            throw new InvalidDataException("The created folder did not carry its reserved archive id.");
        // Root creates report the account's real My Drive parent — only a
        // requested parent must match exactly.
        if (parentId is not null && folder.ParentId != parentId)
            throw new InvalidDataException("The created folder landed under a different parent.");
        return folder;
    }

    /// <summary>A single folder by id — used right after a picker grant
    /// where list-propagation lag could hide a folder the account just
    /// gained access to. Not-a-folder or trashed is an authored refusal.</summary>
    public async Task<DriveLibraryFolder> GetFolderAsync(
        string folderId, string accessToken, CancellationToken cancellationToken = default)
    {
        if (!IsDriveId(folderId))
            throw new ArgumentException("The folder id is not a Drive file id.", nameof(folderId));
        var dto = await GetAsync<FileDto>(
            "files/" + folderId + "?fields=" + Uri.EscapeDataString(FolderFields),
            accessToken, cancellationToken);
        if (dto.Id != folderId || dto.MimeType != FolderMimeType || dto.Trashed)
            throw new DriveConnectionSetupException(
                "The selected item is not an available Google Drive folder. Choose a folder.");
        return ReadFolder(dto);
    }

    /// <summary>Metadata-only look at <c>ChordDesk.zip</c> inside a folder —
    /// never downloads or mutates it. Exactly one well-formed entry yields
    /// info; an empty folder yields null; duplicates, pagination hints, or a
    /// malformed entry all fail rather than guess.</summary>
    public async Task<SyncArchiveInfo?> FindArchiveAsync(
        string destinationId, string accessToken, CancellationToken cancellationToken = default)
    {
        // interpolated into a query literal — only the plain Drive id shape
        if (!IsDriveId(destinationId))
            throw new ArgumentException("The destination id is not a Drive file id.", nameof(destinationId));

        var query = $"'{destinationId}' in parents and trashed = false and name = '{ArchiveName}'";
        var path = "files?q=" + Uri.EscapeDataString(query)
            + "&fields=" + Uri.EscapeDataString(ArchiveFields)
            + "&spaces=drive&corpora=user&pageSize=100";

        var list = await GetAsync<FileListDto>(path, accessToken, cancellationToken);
        if (list.Files is null)
            throw new InvalidDataException("The Drive file list carried no files array.");
        if (list.IncompleteSearch)
            throw new InvalidDataException("Drive reported an incomplete archive search.");
        if (list.NextPageToken is not null)
            throw new InvalidDataException("The Drive archive search reported more results than requested.");
        if (list.Files.Count > 1)
            throw new InvalidDataException($"The folder contains more than one {ArchiveName} — refusing to pick one.");
        if (list.Files.Count == 0)
            return null;

        return ReadArchive(list.Files[0], destinationId);
    }

    /// <summary>The only upload this client ever performs: the archive bytes
    /// as one multipart create against the folder's pre-reserved file id.
    /// Drive returns 409 when the id is already taken, which makes the call
    /// race-safe without a precondition — there is still no retry and never
    /// an overwrite. The response is checked against the exact slot, parent,
    /// and byte count before it counts as a write.</summary>
    public async Task<SyncArchiveInfo> CreateInitialArchiveAsync(
        DriveLibraryFolder folder, ReadOnlyMemory<byte> archive, string accessToken,
        CancellationToken cancellationToken)
    {
        if (folder.InitialArchiveId is null)
            throw new DriveConnectionSetupException(
                "This folder has no reserved archive slot. Create a sync folder and link that instead.");
        if (archive.Length is <= 0 or > DriveDefaults.MaxArchiveBytes)
            throw new ArgumentException(
                $"The archive must be 1–{DriveDefaults.MaxArchiveBytes} bytes.", nameof(archive));

        // Fail fast when an archive is already visible — the fixed id would
        // reject the create anyway, but the visible check gives the clearer
        // authored message and never races a listing.
        if (await FindArchiveAsync(folder.Id, accessToken, cancellationToken) is not null)
            throw new DriveConnectionSetupException(
                "A ChordDesk.zip is already visible in this folder. It was not replaced.");

        FileDto file;
        try
        {
            // StringContent + ByteArrayContent give MultipartContent a
            // computable Content-Length — a deferred JsonContent does not.
            using var metadata = new StringContent(
                JsonSerializer.Serialize(new
                {
                    id = folder.InitialArchiveId,
                    name = ArchiveName,
                    mimeType = "application/zip",
                    parents = new[] { folder.Id },
                }, JsonOptions), Encoding.UTF8, "application/json");
            using var bytes = new ByteArrayContent(archive.ToArray());
            bytes.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            using var multipart = new MultipartContent("related") { metadata, bytes };
            file = await SendAsync<FileDto>(
                HttpMethod.Post,
                new Uri(UploadApi, "files?uploadType=multipart&fields="
                    + Uri.EscapeDataString("id,name,mimeType,trashed,parents,version,size")),
                accessToken,
                multipart,
                cancellationToken);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            throw new DriveConnectionSetupException(
                "This folder's archive slot is already occupied. Check the remote ZIP; nothing was replaced.");
        }

        var info = ReadArchive(file, folder.Id);
        if (file.Id != folder.InitialArchiveId || info.SizeBytes != archive.Length)
            throw new InvalidDataException("The Drive response did not match the archive that was sent.");
        return info;
    }

    /// <summary>One provider-generated file id, validated to the plain id
    /// shape — anything else means the reservation cannot be trusted.</summary>
    private async Task<string> ReserveFileIdAsync(string accessToken, CancellationToken cancellationToken)
    {
        var generated = await GetAsync<GeneratedIdsDto>(
            "files/generateIds?count=1&space=drive&type=files", accessToken, cancellationToken);
        if (generated.Space != "drive" || generated.Ids is not { Count: 1 }
            || !IsDriveId(generated.Ids[0]))
        {
            throw new InvalidDataException("Drive did not return a usable generated id.");
        }
        return generated.Ids[0];
    }

    /// <summary>The strict archive-entry predicate shared by search results
    /// and the create response — one well-formed entry or the call fails.
    /// id+version identifies the file AND its revision: a replacement under
    /// a different file id reads as a different archive.</summary>
    private static SyncArchiveInfo ReadArchive(FileDto? file, string destinationId)
    {
        if (file is null || string.IsNullOrWhiteSpace(file.Id)
            || file.Name != ArchiveName
            || !ArchiveMimeTypes.Contains(file.MimeType)
            || file.Trashed
            || file.Parents is null || !file.Parents.Contains(destinationId)
            || !long.TryParse(file.Version, NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            || version <= 0
            || !long.TryParse(file.Size, NumberStyles.None, CultureInfo.InvariantCulture, out var size)
            || size <= 0)
        {
            throw new InvalidDataException("The Drive archive entry is incomplete or malformed.");
        }
        return new SyncArchiveInfo(file.Id + ":" + file.Version, size);
    }

    /// <summary>The live-folder predicate shared by listing and create:
    /// a folder id and name, at most one non-blank parent, and — only on
    /// ChordDesk-marked folders — a well-formed reserved archive id. A
    /// malformed reservation fails closed rather than silently dropping the
    /// marker.</summary>
    private static DriveLibraryFolder ReadFolder(FileDto? file)
    {
        if (file is null || !IsDriveId(file.Id) || string.IsNullOrWhiteSpace(file.Name)
            || file.MimeType != FolderMimeType || file.Trashed)
        {
            throw new InvalidDataException("The Drive response carried an entry that is not a live folder.");
        }
        if (file.Parents is { Count: > 1 }
            || (file.Parents is { Count: 1 } && string.IsNullOrWhiteSpace(file.Parents[0])))
        {
            throw new InvalidDataException("The Drive folder carried an unexpected parent list.");
        }

        string? archiveId = null;
        if (file.AppProperties is not null
            && file.AppProperties.TryGetValue(FolderMarker, out var marked) && marked == "true")
        {
            if (file.AppProperties.TryGetValue(ArchiveIdProperty, out var reserved))
            {
                if (!IsDriveId(reserved))
                    throw new InvalidDataException("The Drive folder carried a malformed archive reservation.");
                archiveId = reserved;
            }
        }
        return new DriveLibraryFolder(
            file.Id, file.Name, file.Parents?.SingleOrDefault(), archiveId);
    }

    /// <summary>Plain Drive file-id shape — the only form ever interpolated
    /// into a query or accepted as a reservation.</summary>
    private static bool IsDriveId([NotNullWhen(true)] string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= MaxDestinationIdLength
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>Authenticated GET with a hard response cap. Neither the
    /// token nor the response body ever lands in an exception.</summary>
    private Task<T> GetAsync<T>(string path, string accessToken, CancellationToken cancellationToken)
        where T : class
        => SendAsync<T>(HttpMethod.Get, new Uri(Api, path), accessToken, null, cancellationToken);

    /// <summary>Authenticated request with a hard response cap. Neither the
    /// token nor the response body ever lands in an exception.</summary>
    private async Task<T> SendAsync<T>(HttpMethod method, Uri uri, string accessToken,
        HttpContent? content, CancellationToken cancellationToken)
        where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = content;
        using var response = await httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(MaxResponseBytes, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken)
                ?? throw new InvalidDataException("The Drive response carried no JSON object.");
        }
        catch (JsonException)
        {
            // no inner exception — the body must not leak into the message
            throw new InvalidDataException("The Drive response was not valid discovery JSON.");
        }
    }

    private sealed class AboutDto
    {
        public AboutUser? User { get; set; }
    }

    private sealed class AboutUser
    {
        public string? PermissionId { get; set; }
        public string? DisplayName { get; set; }
    }

    private sealed class GeneratedIdsDto
    {
        public List<string>? Ids { get; set; }
        public string? Space { get; set; }
    }

    private sealed class FileListDto
    {
        public string? NextPageToken { get; set; }
        public bool IncompleteSearch { get; set; }
        public List<FileDto?>? Files { get; set; }
    }

    private sealed class FileDto
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? MimeType { get; set; }
        public bool Trashed { get; set; }
        public Dictionary<string, string>? AppProperties { get; set; }
        public string? Version { get; set; }
        public string? Size { get; set; }
        public List<string>? Parents { get; set; }
    }
}
