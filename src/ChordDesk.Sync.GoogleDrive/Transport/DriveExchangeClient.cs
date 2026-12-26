using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace ChordDesk.Sync.GoogleDrive.Transport;

/// <summary>
/// The exact-accessible <c>ChordDesk.zip</c> exchange transport: locate the
/// one matching archive anywhere under My Drive, bounded binary download
/// into caller-owned scratch, revision/ETag re-reads, an If-Match-bound v2
/// media update, and a generated-id create only when no file exists.
///
/// Requests go only to the fixed <c>googleapis.com</c> metadata and upload
/// hosts. No write is ever retried, never unconditional, and never delete
/// + create — a remote change between preview and write fails closed. Error
/// paths carry status codes and authored text only — never the token or
/// response bodies.
/// </summary>
internal sealed class DriveExchangeClient(HttpClient httpClient)
{
    private static readonly Uri Api = new("https://www.googleapis.com/drive/v3/");
    private static readonly Uri ApiV2 = new("https://www.googleapis.com/drive/v2/");
    private static readonly Uri UploadApi = new("https://www.googleapis.com/upload/drive/v3/");
    private static readonly Uri UploadApiV2 = new("https://www.googleapis.com/upload/drive/v2/");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string[] ArchiveMimeTypes =
    {
        "application/zip",
        "application/x-zip-compressed",
        "application/octet-stream",
    };

    /// <summary>Largest compressed archive downloaded or uploaded — the
    /// 100 MiB expanded library plus ZIP overhead.</summary>
    internal const long MaxArchiveBytes = 105L * 1024 * 1024;

    private const int MaxResponseBytes = 1024 * 1024;
    private const int MaxPages = 100;
    private const int MaxFileIdLength = 256;
    internal const string ArchiveName = "ChordDesk.zip";
    private const string ArchiveFields =
        "nextPageToken,incompleteSearch,files(id,name,trashed,mimeType,version,size,capabilities(canDownload,canEdit))";
    // Documented v2 file-resource fields — `version` exists on v2 too (a
    // numeric string), and `labels(trashed)` is the v2 trash flag.
    private const string V2Fields = "id,etag,title,version,labels(trashed)";

    /// <summary>One verified remote <c>ChordDesk.zip</c>: id + version bind
    /// the exact revision the preview saw; capabilities gate what the plan
    /// may claim it can do.</summary>
    internal sealed record RemoteArchive(
        string Id, long Version, long SizeBytes, bool CanDownload, bool CanEdit);

    /// <summary>The v2 view of a remote file: version plus the strong ETag an
    /// update must present as <c>If-Match</c> — null when Drive did not
    /// provide one usable for preconditions.</summary>
    internal sealed record RemoteRevision(long Version, string? StrongEtag);

    /// <summary>Exactly one accessible <c>ChordDesk.zip</c> across all of My
    /// Drive — null when none. Duplicate matches, incomplete searches,
    /// runaway pagination, or any malformed entry refuse the whole call:
    /// ambiguity is never resolved by picking one.</summary>
    public async Task<RemoteArchive?> FindArchiveAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        var query = "q=" + Uri.EscapeDataString($"trashed = false and name = '{ArchiveName}'")
            + "&fields=" + Uri.EscapeDataString(ArchiveFields)
            + "&spaces=drive&corpora=user&pageSize=100";

        RemoteArchive? found = null;
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);
        string? token = null;

        for (var page = 0; page < MaxPages; page++)
        {
            var path = "files?" + query
                + (token is null ? "" : "&pageToken=" + Uri.EscapeDataString(token));
            var list = await GetAsync<FileListDto>(Api, path, accessToken, cancellationToken);
            if (list.Files is null)
                throw new InvalidDataException("The Drive file list carried no files array.");
            if (list.IncompleteSearch)
                throw new InvalidDataException("Drive reported an incomplete archive search.");

            foreach (var file in list.Files)
            {
                var candidate = ReadArchive(file);
                if (found is not null)
                    throw new InvalidDataException(
                        $"More than one {ArchiveName} is accessible — refusing to pick one. Keep a single copy and preview again.");
                found = candidate;
            }

            if (list.NextPageToken is null)
                return found;
            if (string.IsNullOrWhiteSpace(list.NextPageToken))
                throw new InvalidDataException("The Drive file list carried an empty page token.");
            if (!seenTokens.Add(list.NextPageToken))
                throw new InvalidDataException("The Drive file list repeated a page token.");
            token = list.NextPageToken;
        }

        throw new InvalidDataException($"The Drive file list exceeded {MaxPages} pages.");
    }

    /// <summary>Bounded binary download into a fresh scratch file the caller
    /// owns — never appended, never larger than the compressed cap, and the
    /// byte count must equal the listed size or the copy is rejected. On any
    /// failure the partial file is deleted.</summary>
    public async Task DownloadAsync(
        RemoteArchive archive, string scratchPath, string accessToken, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scratchPath);
        // One linked deadline covers headers AND the streamed body — a caller
        // without its own timeout must not hang on a stalled ~100 MiB copy.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        cancellationToken = timeout.Token;
        using var request = new HttpRequestMessage(
            HttpMethod.Get, new Uri(Api, "files/" + archive.Id + "?alt=media"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        var created = false;
        try
        {
            long total = 0;
            await using (var sink = new FileStream(scratchPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    total += read;
                    if (total > MaxArchiveBytes)
                        throw new InvalidDataException("The Drive archive is larger than the supported library size.");
                    await sink.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
                await sink.FlushAsync(cancellationToken);
            }
            if (total != archive.SizeBytes)
                throw new InvalidDataException(
                    "The downloaded archive size did not match its Drive metadata — refusing it.");
        }
        catch
        {
            if (created)
            {
                try { if (File.Exists(scratchPath)) File.Delete(scratchPath); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    /// <summary>The v2 revision view of an archive file — id, title, live
    /// state, numeric version, and the ETag used for conditional writes.
    /// A missing, weak, or wildcard ETag yields <see cref="RemoteRevision"/>
    /// with a null <see cref="RemoteRevision.StrongEtag"/> — callers treat
    /// that as "upload unavailable", never as a reason to send an
    /// unconditional write.</summary>
    public async Task<RemoteRevision> GetRevisionAsync(
        string fileId, string accessToken, CancellationToken cancellationToken = default)
    {
        if (!IsDriveId(fileId))
            throw new ArgumentException("The file id is not a Drive file id.", nameof(fileId));
        var dto = await GetAsync<V2FileDto>(
            ApiV2, "files/" + fileId + "?fields=" + Uri.EscapeDataString(V2Fields),
            accessToken, cancellationToken);
        if (dto.Id != fileId || dto.Title != ArchiveName || dto.Labels?.Trashed == true
            || !long.TryParse(dto.Version, NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            || version <= 0)
        {
            throw new InvalidDataException("The Drive archive entry is incomplete or malformed.");
        }
        return new RemoteRevision(version, StrongEtagOf(dto.Etag));
    }

    /// <summary>One conditional media update: the v2 binary PUT bound to the
    /// exact strong ETag the preview acquired. Never falls back to an
    /// unconditional write and never retries — 409/412 surface as the HTTP
    /// status for the caller to turn into a re-preview. The response must
    /// echo the same file id and a strong ETag or the write counts as
    /// unconfirmed.</summary>
    public async Task UploadArchiveAsync(
        string fileId, string strongEtag, string packagePath, string accessToken,
        CancellationToken cancellationToken)
    {
        if (!IsDriveId(fileId))
            throw new ArgumentException("The file id is not a Drive file id.", nameof(fileId));
        ArgumentException.ThrowIfNullOrWhiteSpace(strongEtag);
        if (!EntityTagHeaderValue.TryParse(strongEtag, out var etag) || etag.IsWeak || etag.Tag == "*")
            throw new ArgumentException("The upload precondition is not a strong ETag.", nameof(strongEtag));
        if (new FileInfo(packagePath).Length is <= 0 or > MaxArchiveBytes)
            throw new ArgumentException("The merged archive is empty or exceeds the upload size limit.", nameof(packagePath));

        await using var input = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var request = new HttpRequestMessage(
            HttpMethod.Put,
            new Uri(UploadApiV2, "files/" + fileId
                + "?uploadType=media&newRevision=true&fields=" + Uri.EscapeDataString("id,title,etag")));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.IfMatch.Add(etag); // the exact precondition — no wildcard fallback
        request.Content = new StreamContent(input);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        using var response = await httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        var dto = await ReadJsonAsync<V2FileDto>(response, cancellationToken);
        if (dto.Id != fileId || dto.Title != ArchiveName || StrongEtagOf(dto.Etag) is null)
            throw new InvalidDataException("The Drive upload response did not confirm the archive write.");
    }

    /// <summary>The only remote create: a provider-generated id plus one
    /// multipart POST placing <c>ChordDesk.zip</c> at the My Drive root.
    /// Callers re-list immediately before this — a file that appeared since
    /// the preview must never be silently replaced. The response is checked
    /// against the reserved id and the exact byte count before it counts.</summary>
    public async Task CreateArchiveAsync(
        string packagePath, string accessToken, CancellationToken cancellationToken)
    {
        var generated = await GetAsync<GeneratedIdsDto>(
            Api, "files/generateIds?count=1&space=drive&type=files", accessToken, cancellationToken);
        if (generated.Space != "drive" || generated.Ids is not { Count: 1 }
            || !IsDriveId(generated.Ids[0]))
        {
            throw new InvalidDataException("Drive did not return a usable generated id.");
        }
        var fileId = generated.Ids[0];

        var length = new FileInfo(packagePath).Length;
        if (length is <= 0 or > MaxArchiveBytes)
            throw new ArgumentException("The merged archive is empty or exceeds the upload size limit.", nameof(packagePath));

        FileDto file;
        await using (var input = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            // StringContent + StreamContent give MultipartContent a computable
            // Content-Length — a deferred JsonContent does not.
            using var metadata = new StringContent(
                JsonSerializer.Serialize(new
                {
                    id = fileId,
                    name = ArchiveName,
                    mimeType = "application/zip",
                }, JsonOptions), Encoding.UTF8, "application/json");
            using var bytes = new StreamContent(input);
            bytes.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            using var multipart = new MultipartContent("related") { metadata, bytes };
            file = await SendAsync<FileDto>(
                HttpMethod.Post,
                new Uri(UploadApi, "files?uploadType=multipart&fields="
                    + Uri.EscapeDataString("id,name,mimeType,trashed,version,size")),
                accessToken, multipart, cancellationToken);
        }

        if (file.Id != fileId || file.Name != ArchiveName || file.Trashed
            || !ArchiveMimeTypes.Contains(file.MimeType)
            || !long.TryParse(file.Size, NumberStyles.None, CultureInfo.InvariantCulture, out var size)
            || size != length)
        {
            throw new InvalidDataException("The Drive response did not match the archive that was sent.");
        }
    }

    /// <summary>The strict archive-entry predicate: valid opaque id, exact
    /// name, not trashed, a known ZIP/generic MIME type, positive numeric
    /// version and size — a malformed matching file fails the listing
    /// rather than being silently skipped or chosen anyway.</summary>
    private static RemoteArchive ReadArchive(FileDto? file)
    {
        if (file is null || !IsDriveId(file.Id)
            || file.Name != ArchiveName
            || file.Trashed
            || !ArchiveMimeTypes.Contains(file.MimeType)
            || !long.TryParse(file.Version, NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            || version <= 0
            || !long.TryParse(file.Size, NumberStyles.None, CultureInfo.InvariantCulture, out var size)
            || size <= 0)
        {
            throw new InvalidDataException("A matching Drive entry is incomplete or malformed.");
        }
        return new RemoteArchive(
            file.Id!, version, size,
            file.Capabilities?.CanDownload == true,
            file.Capabilities?.CanEdit == true);
    }

    /// <summary>Only a strong, non-wildcard ETag can precondition a write.</summary>
    private static string? StrongEtagOf(string? raw) =>
        raw is not null
        && EntityTagHeaderValue.TryParse(raw, out var etag)
        && !etag.IsWeak
        && etag.Tag != "*"
            ? raw
            : null;

    /// <summary>Plain Drive file-id shape — the only form ever interpolated
    /// into a request URI.</summary>
    private static bool IsDriveId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= MaxFileIdLength
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>Authenticated GET with a hard response cap. Neither the
    /// token nor the response body ever lands in an exception.</summary>
    private Task<T> GetAsync<T>(Uri api, string path, string accessToken, CancellationToken cancellationToken)
        where T : class
        => SendAsync<T>(HttpMethod.Get, new Uri(api, path), accessToken, null, cancellationToken);

    private async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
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
            throw new InvalidDataException("The Drive response was not valid JSON.");
        }
    }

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
        return await ReadJsonAsync<T>(response, cancellationToken);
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
        public string? Version { get; set; }
        public string? Size { get; set; }
        public CapabilitiesDto? Capabilities { get; set; }
    }

    private sealed class CapabilitiesDto
    {
        public bool CanDownload { get; set; }
        public bool CanEdit { get; set; }
    }

    private sealed class V2FileDto
    {
        public string? Id { get; set; }
        public string? Etag { get; set; }
        public string? Title { get; set; }
        public string? Version { get; set; }
        public LabelsDto? Labels { get; set; }
    }

    private sealed class LabelsDto
    {
        public bool Trashed { get; set; }
    }
}
