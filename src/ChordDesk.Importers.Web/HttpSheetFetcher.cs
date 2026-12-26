using System.Net;
using System.Net.Sockets;
using System.Text;
using ChordDesk.Core.Import;

namespace ChordDesk.Importers.Web;

/// <summary>
/// Bounded transport for sheet imports. Redirects are followed manually so
/// every hop re-validates destination policy; plaintext HTTP is only ever a
/// redirect trampoline to HTTPS and is never parsed. The default transport is
/// a <see cref="SocketsHttpHandler"/> with auto-redirect, cookies and proxy
/// off, and a ConnectCallback that connects only to validated public
/// addresses. A handler/validator pair can be injected for tests.
/// </summary>
public sealed class HttpSheetFetcher : IHtmlSheetFetcher
{
    public const int MaxRedirects = 5;
    public const int MaxDecodedBytes = 2 * 1024 * 1024;
    public static readonly TimeSpan OverallTimeout = TimeSpan.FromSeconds(15);

    private static readonly string[] AcceptHeaders = { "text/html,application/xhtml+xml" };
    private static readonly string[] AgentHeaders = { "ChordDesk/1.0 (user-requested single-page sheet import)" };

    private readonly HttpMessageHandler? _handler;
    private readonly Func<IPAddress, bool> _addressValidator;

    public HttpSheetFetcher(HttpMessageHandler? handler = null, Func<IPAddress, bool>? addressValidator = null)
    {
        _handler = handler;
        _addressValidator = addressValidator ?? ImportUrlPolicy.IsPublicAddress;
    }

    public async Task<FetchedPage> FetchAsync(Uri uri, CancellationToken cancellationToken = default)
    {
        if (!ImportUrlPolicy.TryValidateRequestUri(uri, out var reason))
            throw new SheetFetchException(reason!);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(OverallTimeout);

        var handler = _handler ?? CreateSocketsHandler();
        using var client = new HttpClient(handler, disposeHandler: _handler is null)
        {
            Timeout = Timeout.InfiniteTimeSpan, // overall budget lives on the token
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", AcceptHeaders);
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", AgentHeaders);

        var current = uri;
        try
        {
            for (var hop = 0; ; hop++)
            {
                using var response = await client.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);

                var location = RedirectLocation(response);
                if (location is not null)
                {
                    if (hop >= MaxRedirects)
                        throw new SheetFetchException("The page redirected too many times.");

                    var next = new Uri(current, location);
                    if (!ImportUrlPolicy.TryValidateRequestUri(next, out var redirectReason))
                        throw new SheetFetchException($"Redirect rejected: {redirectReason}");
                    if (next.Scheme != Uri.UriSchemeHttps)
                        throw new SheetFetchException("Redirect rejected: only redirects to HTTPS are followed.");

                    current = next;
                    continue;
                }

                if (current.Scheme != Uri.UriSchemeHttps)
                    throw new SheetFetchException("The server did not redirect to HTTPS — refusing a plaintext response.");

                if (!response.IsSuccessStatusCode)
                    throw new SheetFetchException($"The server returned HTTP {(int)response.StatusCode}.");

                var mediaType = response.Content.Headers.ContentType?.MediaType;
                if (mediaType is not null
                    && !mediaType.Contains("html", StringComparison.OrdinalIgnoreCase)
                    && !mediaType.Contains("text/", StringComparison.OrdinalIgnoreCase))
                {
                    throw new SheetFetchException($"Unsupported content type '{mediaType}' — a sheet page is expected.");
                }

                var bytes = await ReadBoundedAsync(response, timeout.Token).ConfigureAwait(false);
                var encoding = Encoding.UTF8;
                var charset = response.Content.Headers.ContentType?.CharSet;
                if (!string.IsNullOrWhiteSpace(charset))
                {
                    try { encoding = Encoding.GetEncoding(charset.Trim('"')); }
                    catch (ArgumentException) { /* keep UTF-8 */ }
                }

                return new FetchedPage(current, encoding.GetString(bytes));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SheetFetchException("The page took too long to answer (15 s limit).");
        }
        catch (HttpRequestException ex)
        {
            throw new SheetFetchException($"The page could not be reached: {ex.Message}", ex);
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is > MaxDecodedBytes)
            throw new SheetFetchException("The page is larger than the 2 MiB limit.");

        var buffer = new byte[Math.Min(81920, MaxDecodedBytes)];
        using var ms = new MemoryStream();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;
            if (ms.Length + read > MaxDecodedBytes)
                throw new SheetFetchException("The page is larger than the 2 MiB limit.");
            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    private static string? RedirectLocation(HttpResponseMessage response) =>
        (int)response.StatusCode is 301 or 302 or 303 or 307 or 308
            ? response.Headers.Location?.ToString()
            : null;

    private SocketsHttpHandler CreateSocketsHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        // Bound applies to DECODED bytes, so decompression must run first.
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        ConnectCallback = ConnectToPublicAddress,
    };

    /// <summary>
    /// Resolve and connect only to validated public addresses — DNS answers
    /// are checked here, not trusted from a preflight lookup.
    /// </summary>
    private async ValueTask<Stream> ConnectToPublicAddress(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = await Dns.GetHostAddressesAsync(endpoint.Host, cancellationToken).ConfigureAwait(false);
        var publics = addresses.Where(_addressValidator).ToList();
        if (publics.Count == 0)
            throw new SheetFetchException($"Host '{endpoint.Host}' does not resolve to a public address.");

        Exception? last = null;
        foreach (var address in publics)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex)
            {
                last = ex;
                socket.Dispose();
            }
        }

        throw new SheetFetchException($"Could not connect to '{endpoint.Host}': {last?.Message}", last!);
    }
}
