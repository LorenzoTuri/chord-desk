namespace ChordDesk.Core.Import;

/// <summary>
/// One labeled search hit from a sheet source: a display title plus the page
/// URL the user can review and choose to import. Sources never import or
/// save anything themselves — a search result is only a suggested link.
/// </summary>
public sealed record SheetSearchResult(string Title, Uri Url);

/// <summary>
/// User-initiated, single-query search over a sheet source. Implementations
/// fetch exactly one bounded search page via <see cref="IHtmlSheetFetcher"/>
/// and return normalized, source-scoped links — never import the results.
/// </summary>
public interface ISheetSourceSearch
{
    Task<IReadOnlyList<SheetSearchResult>> SearchAsync(string query, CancellationToken cancellationToken = default);
}
