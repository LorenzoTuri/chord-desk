using ChordDesk.Core.Import;

namespace ChordDesk.Importers.Web;

/// <summary>
/// URL import pipeline. Host policy is checked before ANY fetch and again on
/// the final post-redirect URI — a host registered as PasteRequired never
/// reaches the network, including via redirects. Pages on adapter-registered
/// hosts go through their adapter first; the generic extractor handles
/// NoMatch and unknown hosts. All outcomes are editable drafts or visible
/// reasons — nothing is saved automatically.
/// </summary>
public sealed class WebSheetImporter : IWebSheetImporter
{
    private readonly IHtmlSheetFetcher _fetcher;
    private readonly ISheetSourceAdapter[] _adapters;

    public WebSheetImporter(IHtmlSheetFetcher fetcher, IEnumerable<ISheetSourceAdapter> adapters)
    {
        _fetcher = fetcher;
        _adapters = adapters.ToArray();
    }

    public async Task<ImportOutcome> ImportAsync(Uri uri, CancellationToken cancellationToken = default)
    {
        // Validate the request URI BEFORE host classification — Uri.Host
        // throws on relative URIs, so policy lookups only see valid targets.
        if (!ImportUrlPolicy.TryValidateRequestUri(uri, out var reason))
            return new ImportOutcome(null, reason);

        // Host policy before any network: ultimate-guitar.com (and any other
        // PasteRequired host) never produces a request — not even redirects.
        if (ImportHostPolicy.Classify(uri) == HostDisposition.PasteRequired)
        {
            return new ImportOutcome(null,
                "ultimate-guitar.com terms restrict automated extraction. Paste the sheet text instead.",
                PasteRequired: true);
        }

        FetchedPage page;
        try
        {
            page = await _fetcher.FetchAsync(uri, cancellationToken).ConfigureAwait(false);
        }
        catch (SheetFetchException ex)
        {
            return new ImportOutcome(null, ex.Reason + " — you can paste the sheet text instead.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            var msg = cancellationToken.IsCancellationRequested
                ? "Import cancelled."
                : $"The page could not be fetched ({ex.Message}).";
            return new ImportOutcome(null, msg + " You can paste the sheet text instead.");
        }

        // Policy again on the FINAL host — a redirect may have landed on a
        // paste-only domain.
        if (ImportHostPolicy.Classify(page.FinalUri) == HostDisposition.PasteRequired)
        {
            return new ImportOutcome(null,
                "The URL redirected to ultimate-guitar.com, whose terms restrict automated extraction. Paste the sheet text instead.",
                PasteRequired: true);
        }

        var adapter = _adapters.FirstOrDefault(a => a.Matches(page.FinalUri));
        if (adapter is not null)
        {
            var result = adapter.TryExtract(page);
            if (result.Match == AdapterMatch.Draft && result.Draft is not null)
                return new ImportOutcome(result.Draft, null);
            if (result.Match == AdapterMatch.PasteRequired)
                return new ImportOutcome(null, result.Reason ?? "This source requires pasting.", PasteRequired: true);
            // NoMatch: host policy allowed the fetch, so the generic extractor
            // gets a turn at the same page.
        }

        var generic = GenericHtmlSheetExtractor.Extract(page);
        if (generic.Match == AdapterMatch.Draft && generic.Draft is not null)
            return new ImportOutcome(generic.Draft, null);

        return new ImportOutcome(null,
            generic.Reason ?? "No usable sheet found on that page — paste the sheet text instead.");
    }
}
