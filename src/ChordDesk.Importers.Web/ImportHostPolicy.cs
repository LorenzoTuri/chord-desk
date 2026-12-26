using System.Globalization;
using ChordDesk.Core.Import;

namespace ChordDesk.Importers.Web;

/// <summary>What the pipeline may do with a host.</summary>
public enum HostDisposition
{
    /// <summary>Public fetch + extraction allowed (adapter or generic).</summary>
    Fetch,

    /// <summary>Terms restrict automated extraction — paste path only, never fetch.</summary>
    PasteRequired,
}

/// <summary>
/// Per-host policy checked BEFORE any fetch and at every redirect decision
/// point in the importer. Unknown hosts default to the generic extractor.
/// Adapter selection is the adapter's own concern (its `Matches`), not host
/// policy. Callers must validate the request URI first
/// (<see cref="ImportUrlPolicy"/>) — Classify guards against relative URIs
/// anyway because Uri.Host throws for them.
/// </summary>
public static class ImportHostPolicy
{
    private static readonly IdnMapping Idn = new();

    /// <summary>ASCII lowercase host with a single trailing dot removed ("EXAMPLE.COM." → "example.com").</summary>
    public static string NormalizeHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return string.Empty;
        try
        {
            host = Idn.GetAscii(host.TrimEnd('.'));
        }
        catch (ArgumentException)
        {
            host = host.TrimEnd('.');
        }
        return host.ToLowerInvariant();
    }

    public static HostDisposition Classify(Uri uri)
    {
        if (!uri.IsAbsoluteUri)
            return HostDisposition.Fetch; // validation rejects these before Classify runs
        // ultimate-guitar.com ToS §5.4 restricts automated extraction:
        // PasteRequired for the whole domain, including after any redirect.
        if (PasteSheetImporter.IsUltimateGuitarHost(NormalizeHost(uri.Host)))
            return HostDisposition.PasteRequired;
        return HostDisposition.Fetch;
    }
}
