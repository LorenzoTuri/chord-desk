namespace ChordDesk.Core.Import;

/// <summary>
/// Bounded, transport-only page fetch. Implementations apply destination
/// policy (public hosts, HTTPS, redirect limits, size/time bounds) and never
/// load page assets or run page scripts. The contract lives in Core so source
/// adapters and search providers can consume it without depending on a
/// specific transport.
/// </summary>
public interface IHtmlSheetFetcher
{
    Task<FetchedPage> FetchAsync(Uri uri, CancellationToken cancellationToken = default);
}

/// <summary>Fetch failed for a reason that is safe to show to the user.</summary>
public sealed class SheetFetchException : Exception
{
    public SheetFetchException(string reason) : base(reason)
    {
        Reason = reason;
    }

    public SheetFetchException(string reason, Exception inner) : base(reason, inner)
    {
        Reason = reason;
    }

    public string Reason { get; }
}
