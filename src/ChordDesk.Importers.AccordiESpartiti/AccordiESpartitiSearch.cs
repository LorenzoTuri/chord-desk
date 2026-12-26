using AngleSharp.Html.Parser;
using ChordDesk.Core.Import;

namespace ChordDesk.Importers.AccordiESpartiti;

/// <summary>
/// accordiespartiti.it site search — one bounded GET on the public
/// <c>?s=</c> endpoint, then the <c>ul.risultati a[rel=bookmark]</c> result
/// links are normalized into source-scoped suggestions. The response's final
/// URI must stay on the canonical host over HTTPS on the default port before
/// anything is parsed; each accepted link keeps the same host, lives under
/// <c>/accordi/</c>, drops fragment/query and is de-duplicated (cap 12,
/// server order kept). Results are only links — nothing is fetched,
/// imported or saved from here.
/// </summary>
public sealed class AccordiESpartitiSearch : ISheetSourceSearch
{
    private const string Endpoint = "https://www.accordiespartiti.it/?s=";
    private const int MaxQueryLength = 160;
    private const int MaxResults = 12;

    private readonly IHtmlSheetFetcher _fetcher;

    public AccordiESpartitiSearch(IHtmlSheetFetcher fetcher) => _fetcher = fetcher;

    public async Task<IReadOnlyList<SheetSearchResult>> SearchAsync(
        string query, CancellationToken cancellationToken = default)
    {
        var trimmed = (query ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return Array.Empty<SheetSearchResult>();
        if (trimmed.Length > MaxQueryLength)
            trimmed = trimmed[..MaxQueryLength];

        var page = await _fetcher.FetchAsync(
            new Uri(Endpoint + Uri.EscapeDataString(trimmed)), cancellationToken)
            .ConfigureAwait(false);

        var final = page.FinalUri;
        if (!IsAcceptable(final))
            throw new SheetFetchException("The search response did not stay on accordiespartiti.it — refusing to parse it.");

        var document = await new HtmlParser().ParseDocumentAsync(page.Html, cancellationToken).ConfigureAwait(false);
        var results = new List<SheetSearchResult>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var anchor in document.QuerySelectorAll("ul.risultati a[rel=bookmark]"))
        {
            var href = anchor.GetAttribute("href");
            if (href is null || !Uri.TryCreate(final, href, out var link) || !IsAcceptable(link))
                continue;
            if (!link.AbsolutePath.StartsWith("/accordi/", StringComparison.OrdinalIgnoreCase))
                continue;

            var clean = new UriBuilder(link) { Fragment = string.Empty, Query = string.Empty }.Uri;
            if (!seen.Add(clean.AbsoluteUri))
                continue;

            var title = anchor.GetAttribute("title")?.Trim();
            if (title is not null && title.StartsWith("Visualizza ", StringComparison.OrdinalIgnoreCase))
                title = title["Visualizza ".Length..].Trim();
            if (string.IsNullOrEmpty(title))
                title = anchor.QuerySelector(".left-side")?.TextContent.Trim();
            if (string.IsNullOrEmpty(title))
                title = anchor.TextContent.Trim();
            if (string.IsNullOrEmpty(title))
                continue;

            results.Add(new SheetSearchResult(title, clean));
            if (results.Count >= MaxResults)
                break;
        }
        return results;
    }

    /// <summary>Canonical accordi host over plain HTTPS — default port, no
    /// embedded credentials.</summary>
    private static bool IsAcceptable(Uri uri) =>
        uri.IsAbsoluteUri
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.IsDefaultPort
        && string.IsNullOrEmpty(uri.UserInfo)
        && AccordiESpartitiSheetAdapter.IsAccordiHost(uri);
}
