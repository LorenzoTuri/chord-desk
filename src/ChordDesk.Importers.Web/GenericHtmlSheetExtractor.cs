using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using ChordDesk.Core.Import;
using ChordDesk.Core.Songs;

namespace ChordDesk.Importers.Web;

/// <summary>
/// Best-effort generic extraction for allowed hosts without a site adapter.
/// Candidates: elements with real bracketed chord tokens, `pre` blocks with
/// conservative chord rows, and dense chord/lyric alternation inside
/// article/main content. Navigation/ads/comments/scripts are excluded before
/// scoring. Candidates are ranked by chord-token ratio, alternating
/// chord/lyric rows, line count and isolation; prose is rejected and
/// plausible ambiguity is warned rather than silently resolved.
/// </summary>
public static class GenericHtmlSheetExtractor
{
    private const int MinBracketedChords = 3;
    private const int MinScore = 6;

    public static AdapterResult Extract(FetchedPage page)
    {
        var document = new HtmlParser().ParseDocument(page.Html);
        var warnings = new List<string>();

        var best = FindBestCandidate(document, warnings);
        if (best is null)
        {
            return new AdapterResult(AdapterMatch.NoMatch,
                Reason: "No credible chord content found — paste the sheet text instead.");
        }

        var (text, bracketed, chordRows) = best.Value;
        var outcome = PasteSheetImporter.Parse(text, page.FinalUri);
        if (outcome.Draft is null)
            return new AdapterResult(AdapterMatch.NoMatch, Reason: outcome.Reason);

        var draft = outcome.Draft;
        var merged = warnings.Concat(draft.Warnings).ToList();
        if (bracketed < MinBracketedChords && chordRows < 2)
            merged.Add("Few chord markers found — review carefully.");

        var provenance = new Dictionary<string, string>(draft.Provenance) { ["adapter"] = "generic-html" };
        var confidence = bracketed >= MinBracketedChords ? draft.Confidence : ImportConfidence.Review;
        var meta = draft.Document.Metadata;
        var (title, artist) = Metadata(document);
        if (meta.Title is null && title is not null)
            meta = meta with { Title = title };
        if (meta.Artist is null && artist is not null)
            meta = meta with { Artist = artist };

        var doc = draft.Document with { Metadata = meta };
        return new AdapterResult(AdapterMatch.Draft,
            new ImportDraft(doc, confidence, merged, provenance));
    }

    // ---- candidates --------------------------------------------------------

    private static (string Text, int Bracketed, int ChordRows)? FindBestCandidate(
        IHtmlDocument document, List<string> warnings)
    {
        (string Text, int Bracketed, int ChordRows)? best = null;
        var bestScore = 0;

        foreach (var el in document.QuerySelectorAll("pre, div, section, article, td, p"))
        {
            if (IsExcluded(el))
                continue;
            var text = el.TextContent;
            if (string.IsNullOrWhiteSpace(text) || text.Length > 200_000)
                continue;

            var bracketed = PasteSheetImporter.CountBracketedChords(text);
            var chordRows = CountChordRows(text);
            var lyricRows = CountLyricRows(text);
            if (bracketed == 0 && chordRows == 0)
                continue;

            // Chord density + alternation + size; penalize prose-heavy blocks.
            var alternating = Math.Min(chordRows, lyricRows);
            var score = bracketed * 2 + chordRows * 3 + alternating * 2;
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
            if (lines < 4)
                score -= 4; // tiny fragments are probably stray snippets
            if (el.Children.Length > 12)
                score -= 2; // container soup rather than one sheet
            if (IsNestedInCandidate(el))
                score -= 3; // prefer the outer block that contains it — handled below
            if (HasAncestorCandidate(el))
                score -= 5;

            if (score > bestScore)
            {
                bestScore = score;
                best = (text, bracketed, chordRows);
            }
        }

        if (bestScore < MinScore)
            return null;

        if (best is { } b && b.Bracketed > 0 && b.ChordRows > 0)
            warnings.Add("The page mixes bracketed and aligned chord styles — review the draft.");
        return best;
    }

    private static int CountChordRows(string text) =>
        text.Split('\n').Count(l => AlignedSheetParser.IsChordRow(l));

    private static int CountLyricRows(string text) =>
        text.Split('\n').Count(l =>
        {
            var t = l.Trim();
            return t.Length > 3 && !AlignedSheetParser.IsChordRow(l) && !AlignedSheetParser.IsSectionLabel(t, out _);
        });

    private static bool IsExcluded(IElement el)
    {
        for (var e = el; e is not null; e = e.ParentElement)
        {
            var tag = e.TagName;
            if (tag is "SCRIPT" or "STYLE" or "NAV" or "FOOTER" or "FORM"
                or "ASIDE" or "NOSCRIPT" or "TEMPLATE" or "SELECT")
                return true;
            var ident = (e.Id + " " + e.ClassName).ToLowerInvariant();
            if (ident.Contains("nav") || ident.Contains("menu") || ident.Contains("comment")
                || ident.Contains("advert") || ident.Contains("cookie") || ident.Contains("sidebar")
                || ident.Contains("breadcrumb"))
                return true;
        }
        return false;
    }

    private static bool IsNestedInCandidate(IElement el) =>
        el.ParentElement is { TagName: "PRE" or "TD" };

    // Prefer the innermost strong match but not a trivially small fragment:
    // a parent that contains several candidate children scores a little worse
    // so a whole-sheet container beats a lone line inside it.
    private static bool HasAncestorCandidate(IElement el)
    {
        for (var e = el.ParentElement; e is not null; e = e.ParentElement)
        {
            var t = e.TextContent;
            if (t.Length > 400 && (PasteSheetImporter.CountBracketedChords(t) >= MinBracketedChords || CountChordRows(t) >= 2))
                return true;
        }
        return false;
    }

    // ---- metadata ----------------------------------------------------------

    private static (string? Title, string? Artist) Metadata(IHtmlDocument document)
    {
        // JSON-LD first — only when clearly about the song.
        foreach (var script in document.QuerySelectorAll("script[type='application/ld+json']"))
        {
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(script.TextContent);
                var root = json.RootElement;
                if (root.ValueKind == System.Text.Json.JsonValueKind.Array && root.GetArrayLength() > 0)
                    root = root[0];
                var type = root.TryGetProperty("@type", out var t) ? t.GetString() : null;
                if (type is not ("MusicRecording" or "MusicComposition" or "MusicGroup"))
                    continue;
                var title = root.TryGetProperty("name", out var n) ? n.GetString() : null;
                string? artist = null;
                if (root.TryGetProperty("byArtist", out var a))
                {
                    if (a.ValueKind == System.Text.Json.JsonValueKind.Object && a.TryGetProperty("name", out var an))
                        artist = an.GetString();
                    else if (a.ValueKind == System.Text.Json.JsonValueKind.String)
                        artist = a.GetString();
                }
                if (!string.IsNullOrWhiteSpace(title))
                    return (title, artist);
            }
            catch (System.Text.Json.JsonException)
            {
            }
        }

        var ogTitle = document.QuerySelector("meta[property='og:title']")?.GetAttribute("content");
        if (!string.IsNullOrWhiteSpace(ogTitle))
            return (ogTitle, null);
        var h1 = document.QuerySelector("h1")?.TextContent.Trim();
        return (string.IsNullOrWhiteSpace(h1) ? null : h1, null);
    }
}
