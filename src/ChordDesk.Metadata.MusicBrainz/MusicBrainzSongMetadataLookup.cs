using System.Net;
using System.Text;
using System.Text.Json;
using ChordDesk.Core.Songs;

namespace ChordDesk.Metadata.MusicBrainz;

/// <summary>
/// Opt-in MusicBrainz recording lookup. One request per explicit user
/// action, serialized at one request per second on a monotonic clock, with a
/// 10 s budget and a 1 MiB decoded cap. Only submitted title/artist are sent;
/// lyrics, key and tuning are never looked up. The injected
/// <see cref="HttpClient"/> keeps the transport (and tests) under the
/// caller's control.
/// </summary>
public sealed class MusicBrainzSongMetadataLookup : ISongMetadataLookup, IDisposable
{
    public const string Endpoint = "https://musicbrainz.org/ws/2/recording";
    public const string UserAgent = "ChordDesk/1.0 (ChordDesk offline songbook; optional recording lookup)";
    public const int MaxResults = 8;
    public const int MaxResponseBytes = 1024 * 1024;
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(3);

    private readonly HttpClient _client;
    private readonly bool _ownsClient;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _lastRequestTick;

    /// <summary>Self-owned transport for DI registrations.</summary>
    public MusicBrainzSongMetadataLookup()
        : this(new HttpClient())
    {
        _ownsClient = true;
    }

    /// <summary>Caller-owned transport — tests inject a stub handler this way.</summary>
    public MusicBrainzSongMetadataLookup(HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        client.Timeout = Timeout.InfiniteTimeSpan; // the budget lives on the token
        _client = client;
    }

    /// <summary>Disposes the HttpClient only when this instance created it; the
    /// request gate is left undisposed so an in-flight call can release it.</summary>
    public void Dispose()
    {
        if (_ownsClient)
            _client.Dispose();
    }

    public async Task<IReadOnlyList<RecordingSuggestion>> FindAsync(
        string title, string? artist, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);

        var hasArtist = !string.IsNullOrWhiteSpace(artist);
        var query = $"recording:{LucenePhrase(title)}";
        if (hasArtist)
            query += $" AND artist:{LucenePhrase(artist!)}";

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // One linked budget covers every attempt and the fallback query.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);

            var results = await FetchAsync(BuildUri(query), timeout.Token).ConfigureAwait(false);
            if (results.Count == 0 && hasArtist)
            {
                // Exact title+artist matched nothing — one title-only pass;
                // results may name a different artist, so the UI must keep
                // presenting them as suggestions, never auto-applied.
                results = await FetchAsync(BuildUri($"recording:{LucenePhrase(title)}"), timeout.Token)
                    .ConfigureAwait(false);
            }
            return results;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MetadataLookupException("The lookup took too long (10 s limit).");
        }
        catch (HttpRequestException ex)
        {
            throw new MetadataLookupException($"The lookup could not be reached: {ex.Message}", ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string BuildUri(string query) =>
        $"{Endpoint}?query={Uri.EscapeDataString(query)}&limit={MaxResults}&fmt=json";

    /// <summary>Total attempts per query — the initial request plus bounded
    /// retries; every attempt shares the caller's 10 s budget.</summary>
    private const int MaxAttempts = 3;

    /// <summary>One GET honoring the 1 req/s serialization, with bounded
    /// retries for transient failures only — transport errors, 408/429 and
    /// 5xx. Delay is 1 s then 2 s, raised to Retry-After (never beyond
    /// <see cref="MaxRetryDelay"/>). Permanent statuses, cancellation and
    /// unparseable bodies never retry; any failure surfaces as a clear
    /// <see cref="MetadataLookupException"/>.</summary>
    private async Task<IReadOnlyList<RecordingSuggestion>> FetchAsync(string uri, CancellationToken cancellationToken)
    {
        HttpResponseMessage? response = null;
        for (var attempt = 1; ; attempt++)
        {
            // Serialize at one request per second on a monotonic clock —
            // MusicBrainz rate-limits anonymous callers. Every network
            // attempt (including retries) passes through here.
            var wait = Math.Min(
                _lastRequestTick + (long)MinInterval.TotalMilliseconds - Environment.TickCount64,
                (long)MinInterval.TotalMilliseconds);
            if (wait > 0)
                await Task.Delay((int)wait, cancellationToken).ConfigureAwait(false);

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");

            _lastRequestTick = Environment.TickCount64;
            try
            {
                response = await _client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (attempt < MaxAttempts && IsTransient(ex.StatusCode))
            {
                // transport failure (DNS, reset, timeout) — no response or a
                // transient status surfaced as an exception; back off once more
                await Task.Delay(Backoff(attempt), cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (attempt >= MaxAttempts || !IsTransient(response.StatusCode))
                break;

            var delay = RetryDelay(response, attempt);
            if (delay is null)
                break; // service asked for longer than our cap — surface busy
            response.Dispose();
            response = null;
            await Task.Delay(delay.Value, cancellationToken).ConfigureAwait(false);
        }

        using (response)
        {
            if (!response!.IsSuccessStatusCode)
            {
                var code = (int)response.StatusCode;
                throw new MetadataLookupException(
                    IsTransient(response.StatusCode)
                        ? $"MusicBrainz is busy right now (HTTP {code}) — try again in a moment."
                        : $"MusicBrainz returned HTTP {code}.");
            }

            var bytes = await ReadBoundedAsync(response, cancellationToken).ConfigureAwait(false);
            try
            {
                return Parse(bytes);
            }
            catch (JsonException ex)
            {
                throw new MetadataLookupException("The lookup response could not be understood.", ex);
            }
        }
    }

    /// <summary>Transient = worth one more attempt: no response at all
    /// (transport error), 408, 429 or any 5xx. Anything else — 4xx,
    /// cancellation — is permanent and never retried.</summary>
    private static bool IsTransient(HttpStatusCode? status) =>
        status is null
        || status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
        || (int)status >= 500;

    /// <summary>Retry backoff: 1 s after the first failure, 2 s after the second.</summary>
    private static TimeSpan Backoff(int attempt) =>
        attempt <= 1 ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(2);

    /// <summary>Bounded backoff: honor Retry-After (delta or HTTP-date) when
    /// it exceeds the plain backoff, only up to <see cref="MaxRetryDelay"/> —
    /// a longer requested wait returns <see langword="null"/>; we never
    /// retry earlier than the service asked.</summary>
    private static TimeSpan? RetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        var delta = retryAfter?.Delta
            ?? (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null);
        if (delta is { } d)
        {
            if (d > MaxRetryDelay)
                return null;
            if (d > TimeSpan.Zero && d > Backoff(attempt))
                return d;
        }
        return Backoff(attempt);
    }

    /// <summary>Quoted Lucene phrase — backslashes and quotes are escaped so
    /// arbitrary titles cannot break out of the phrase.</summary>
    private static string LucenePhrase(string term) =>
        "\"" + term.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is > MaxResponseBytes)
            throw new MetadataLookupException("The response is larger than the 1 MiB limit.");

        var buffer = new byte[81920];
        using var ms = new MemoryStream();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;
            if (ms.Length + read > MaxResponseBytes)
                throw new MetadataLookupException("The response is larger than the 1 MiB limit.");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static IReadOnlyList<RecordingSuggestion> Parse(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("recordings", out var recordings)
            || recordings.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<RecordingSuggestion>();
        }

        var results = new List<RecordingSuggestion>();
        foreach (var rec in recordings.EnumerateArray())
        {
            var id = rec.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            var title = rec.TryGetProperty("title", out var titleEl) ? titleEl.GetString() : null;
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(title))
                continue;

            string? artistName = null;
            if (rec.TryGetProperty("artist-credit", out var credits)
                && credits.ValueKind == JsonValueKind.Array)
            {
                artistName = ArtistCredit(credits);
            }

            int? duration = null;
            if (rec.TryGetProperty("length", out var length)
                && length.ValueKind == JsonValueKind.Number
                && length.TryGetInt32(out var ms)
                && ms > 0)
            {
                duration = (int)Math.Round(ms / 1000.0);
            }

            string? album = null, year = null;
            if (rec.TryGetProperty("releases", out var releases)
                && releases.ValueKind == JsonValueKind.Array)
            {
                foreach (var release in releases.EnumerateArray())
                {
                    // First release is a hint, not a canonical album claim.
                    if (album is null
                        && release.TryGetProperty("title", out var albumEl)
                        && albumEl.GetString() is { Length: > 0 } albumTitle)
                    {
                        album = albumTitle;
                    }
                    if (year is null
                        && release.TryGetProperty("date", out var dateEl)
                        && dateEl.GetString() is { Length: >= 4 } date
                        && int.TryParse(date[..4], out var y)
                        && y is > 1500 and <= 2100)
                    {
                        year = date[..4];
                    }
                    if (album is not null && year is not null)
                        break;
                }
            }

            results.Add(new RecordingSuggestion(id, title, artistName, album, year, duration));
        }
        return results;
    }

    /// <summary>MusicBrainz artist-credit: each entry contributes a display
    /// name plus its join phrase (" feat. ", " & ", …).</summary>
    private static string? ArtistCredit(JsonElement credits)
    {
        var sb = new StringBuilder();
        foreach (var credit in credits.EnumerateArray())
        {
            if (credit.TryGetProperty("name", out var name))
                sb.Append(name.GetString());
            if (credit.TryGetProperty("joinphrase", out var join))
                sb.Append(join.GetString());
        }
        var text = sb.ToString().Trim();
        return text.Length == 0 ? null : text;
    }
}
