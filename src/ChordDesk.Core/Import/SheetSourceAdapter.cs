namespace ChordDesk.Core.Import;

/// <summary>One fetched page: the final post-redirect URI and decoded HTML.</summary>
public sealed record FetchedPage(Uri FinalUri, string Html);

/// <summary>What an adapter made of a fetched page.</summary>
public enum AdapterMatch
{
    /// <summary>Adapter produced a draft.</summary>
    Draft,

    /// <summary>Host matched but the page structure didn't — generic may try.</summary>
    NoMatch,

    /// <summary>Terms require the paste path.</summary>
    PasteRequired,
}

public sealed record AdapterResult(AdapterMatch Match, ImportDraft? Draft = null, string? Reason = null);

/// <summary>
/// Site-specific extractor registered by exact approved host. Adapters see
/// only the fetched HTML — all network policy is handled by the importer.
/// </summary>
public interface ISheetSourceAdapter
{
    /// <summary>Does this adapter claim pages served from this final URI?</summary>
    bool Matches(Uri uri);

    AdapterResult TryExtract(FetchedPage page);
}
