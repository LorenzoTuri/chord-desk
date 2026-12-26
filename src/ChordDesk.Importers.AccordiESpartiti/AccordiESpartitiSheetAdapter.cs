using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using ChordDesk.Core.Import;
using ChordDesk.Core.Songs;

namespace ChordDesk.Importers.AccordiESpartiti;

/// <summary>
/// accordiespartiti.it adapter. Verified page shape (live inspection):
/// `h1#post-title` holds the song title, `#category-name` the artist link,
/// the aligned chord sheet lives in `pre > .chiave`, and `#credits` carries a
/// labeled credit block. Whitespace inside `pre` is preserved; the aligned
/// text goes through the shared aligned parser, keeping Italian chord
/// spellings (SOL/SI), chord-only/instrumental rows and section labels.
/// `name="DO"` is NOT imported as the song key — it is not an established
/// key field. Site terms have not been verified for automated use: the
/// adapter stays behind the same user-initiated single-page policy as every
/// other host and does not assert permission.
/// </summary>
public sealed class AccordiESpartitiSheetAdapter : ISheetSourceAdapter
{
    private const string Host = "accordiespartiti.it";

    /// <summary>Scope is the exact domain plus www only — subdomains are NOT accordi pages.</summary>
    public bool Matches(Uri uri) => IsAccordiHost(uri);

    /// <summary>Canonical host test shared with the search provider —
    /// absolute URI on the exact domain or its www alias.</summary>
    internal static bool IsAccordiHost(Uri uri)
    {
        if (!uri.IsAbsoluteUri)
            return false;
        var host = uri.IdnHost.TrimEnd('.');
        return host.Equals(Host, StringComparison.OrdinalIgnoreCase)
            || host.Equals("www." + Host, StringComparison.OrdinalIgnoreCase);
    }

    public AdapterResult TryExtract(FetchedPage page)
    {
        var document = new HtmlParser().ParseDocument(page.Html);

        var sheet = document.QuerySelector("pre > .chiave") ?? document.QuerySelector(".chiave");
        if (sheet is null)
            return new AdapterResult(AdapterMatch.NoMatch, Reason: "No `pre > .chiave` sheet block found.");

        var warnings = new List<string>();
        var title = document.QuerySelector("h1#post-title")?.TextContent.Trim();
        var artist = document.QuerySelector("#category-name")?.TextContent.Trim();
        var credits = document.QuerySelector("#credits")?.TextContent.Trim();

        var sb = new StringBuilder();
        AppendSheetText(sheet, sb);
        var body = AlignedSheetParser.ToChordProBody(sb.ToString(), warnings, mergePaddedLyricRows: false);

        if (body.Trim().Length == 0)
            return new AdapterResult(AdapterMatch.NoMatch, Reason: "The sheet block was empty.");

        var metadata = new SongMetadata
        {
            Title = string.IsNullOrWhiteSpace(title) ? null : title,
            Artist = string.IsNullOrWhiteSpace(artist) ? null : artist,
            Credits = string.IsNullOrWhiteSpace(credits)
                ? Array.Empty<string>()
                : credits.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            SourceUrl = page.FinalUri.ToString(),
        };

        if (metadata.Title is null)
            warnings.Add("No `h1#post-title` title found — set one before saving.");
        // Deliberately NOT imported: `name="DO"` is not an established key field.

        var doc = new SongDocument(Guid.NewGuid(), metadata, body, Array.Empty<string>());
        var confidence = warnings.Count == 0 ? ImportConfidence.High : ImportConfidence.Review;
        var provenance = new Dictionary<string, string>
        {
            ["source_url"] = page.FinalUri.ToString(),
            ["adapter"] = "accordiespartiti",
        };

        return new AdapterResult(AdapterMatch.Draft,
            new ImportDraft(doc, confidence, warnings, provenance));
    }

    /// <summary>
    /// DOM-aware text extraction for the sheet block: literal text preserved
    /// untrimmed, scripts/styles skipped, &lt;br&gt; becomes a newline, and
    /// block boundaries guarantee at least one LF when the neighboring text
    /// does not already end in one — existing multiple blank lines are kept
    /// as-is. Inline elements (strong, span, a) stay continuous.
    /// </summary>
    private static void AppendSheetText(INode node, StringBuilder output)
    {
        foreach (var child in node.ChildNodes)
        {
            switch (child)
            {
                case IText text:
                    output.Append(text.Data);
                    break;
                case IElement el when el.LocalName is "script" or "style":
                    break;
                case IElement el when el.LocalName == "br":
                    output.Append('\n');
                    break;
                case IElement el when el.LocalName is
                    "div" or "p" or "pre" or "li" or "tr" or "blockquote"
                    or "h1" or "h2" or "h3" or "h4" or "h5" or "h6"
                    or "section" or "article" or "header" or "footer":
                    EnsureNewline(output);
                    AppendSheetText(el, output);
                    EnsureNewline(output);
                    break;
                default:
                    AppendSheetText(child, output);
                    break;
            }
        }
    }

    /// <summary>Appends one LF only when the tail isn't already at a line
    /// boundary — multiple physical blank lines from the source survive.</summary>
    private static void EnsureNewline(StringBuilder output)
    {
        if (output.Length > 0 && output[^1] != '\n')
            output.Append('\n');
    }
}
