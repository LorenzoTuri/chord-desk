using ChordDesk.Core.Import;
using ChordDesk.Importers.AccordiESpartiti;
using ChordDesk.Importers.Web;

namespace ChordDesk.Tests;

/// <summary>
/// accordiespartiti.it adapter: host scope (exact domain + www only) and the
/// synthetic page fixture. Adapter composition lives in the app — these tests
/// instantiate it directly. No live web content or licensed fixtures.
/// </summary>
public class AccordiESpartitiSheetAdapterTests
{
    private static readonly AccordiESpartitiSheetAdapter Adapter = new();

    [Theory]
    [InlineData("https://accordiespartiti.it/x", true)]
    [InlineData("https://www.accordiespartiti.it/x", true)]
    [InlineData("https://accordiespartiti.it./x", true)]    // root dot normalizes away
    [InlineData("https://blog.accordiespartiti.it/x", false)] // adapter scope is exact + www only
    [InlineData("https://accordiespartiti.it.evil.example/x", false)]
    [InlineData("https://example.com/x", false)]
    public void Scope_is_exact_domain_plus_www(string url, bool expected)
    {
        Assert.Equal(expected, Adapter.Matches(new Uri(url)));
    }

    private const string AccordiFixture = """
        <!DOCTYPE html><html><body>
        <h1 id="post-title">Bella Ciao</h1>
        <div id="category-name">Traditional</div>
        <pre><span class="chiave">Intro:
        SOL          DO
        Una mattina mi son svegliato
        </span></pre>
        <div id="credits">Arr. Demo</div>
        </body></html>
        """;

    [Fact]
    public void Fixture_extracts_metadata_and_aligned_body()
    {
        var page = new FetchedPage(new Uri("https://www.accordiespartiti.it/bella-ciao"), AccordiFixture);
        var result = Adapter.TryExtract(page);

        Assert.Equal(AdapterMatch.Draft, result.Match);
        var draft = result.Draft!;
        Assert.Equal("Bella Ciao", draft.Document.Metadata.Title);
        Assert.Equal("Traditional", draft.Document.Metadata.Artist);
        Assert.Equal("accordiespartiti", draft.Provenance["adapter"]);
        Assert.Null(draft.Document.Metadata.Key); // name="DO" is not the key
        Assert.Contains("[SOL]", draft.Document.Body);
        Assert.Contains("{section: Intro}", draft.Document.Body);
        Assert.Contains("Demo", draft.Document.Metadata.Credits[0]);
    }

    // The live first row: a blank, "Intro:", four tokens at columns 0/4/8/11
    // inside `pre > div.chiave`, and the lyric starting at column 21 — past
    // every chord anchor. Column preservation keeps the leading lyric gap.
    private const string ChordsBeyondLyricFixture = """
        <!DOCTYPE html><html><body>
        <h1 id="post-title">Synthetic Row</h1>
        <div id="category-name">Traditional</div>
        <pre><div class="chiave">
        Intro:
        MIm LAm RE SOL
                             Two words
        </div></pre>
        <div id="credits">Arr. Demo</div>
        </body></html>
        """;

    [Fact]
    public void Chord_row_merges_onto_lyric_that_starts_beyond_all_chords()
    {
        var page = new FetchedPage(new Uri("https://www.accordiespartiti.it/synthetic"), ChordsBeyondLyricFixture);
        var result = Adapter.TryExtract(page);

        Assert.Equal(AdapterMatch.Draft, result.Match);
        var body = result.Draft!.Document.Body;
        Assert.Contains("{section: Intro}", body);
        // anchors at 0/4/8/11, lyric offset 21 → gap after [SOL] is preserved verbatim
        Assert.Contains("[MIm]    [LAm]    [RE]   [SOL]          Two words", body);
        Assert.DoesNotContain("[Two", body); // no lyric text misread as a chord
    }

    // Live Leggero shape (synthetic text): a direct chord/lyric pair, then
    // chord rows and lyric rows separated by REAL blank lines — plus a
    // standalone instrumental row and a FA7+ quality. The DOM carries true
    // stanza breaks, so the padded-paste merge heuristic must stay off even
    // though this layout would satisfy it (2 padded pairs > 1 direct pair).
    private const string StanzaFixture = """
        <!DOCTYPE html><html><body>
        <h1 id="post-title">Stanza Shape</h1>
        <div id="category-name">Demo Artist</div>
        <pre><div class="chiave">Intro:
        FA7+   MIm
        primo  <strong>secondo</strong>
        SOL  DO

        one two three four
        MIm  RE

        coda qui
        </div></pre>
        <div id="credits">Arr. Demo</div>
        </body></html>
        """;

    /// <summary>Body as trimmed lines with the parser's trailing blank
    /// terminator dropped — internal blanks are asserted verbatim.</summary>
    private static List<string> BodyLines(AdapterResult result)
    {
        var lines = result.Draft!.Document.Body
            .Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        while (lines.Count > 0 && lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    [Fact]
    public void Real_stanza_blanks_are_never_merged_across()
    {
        var page = new FetchedPage(new Uri("https://www.accordiespartiti.it/stanza"), StanzaFixture);
        var result = Adapter.TryExtract(page);

        Assert.Equal(AdapterMatch.Draft, result.Match);
        var lines = BodyLines(result);

        Assert.Equal(new[]
        {
            "{section: Intro}",
            "[FA7+]primo  [MIm]secondo",  // adjacent pair merges; FA7+ and inline strong are fine
            "[SOL]  [DO]",                // standalone chord row kept as chords
            "",                           // the stanza break survives
            "one two three four",         // lyric row NOT pulled onto the chord row
            "[MIm]  [RE]",
            "",
            "coda qui",
        }, lines);

        // the padded heuristic must never have merged across the blanks
        Assert.DoesNotContain(lines, l => l.Contains("[SOL]") && l.Contains("one"));
        Assert.DoesNotContain(lines, l => l.Contains("[RE]") && l.Contains("coda"));
    }

    // <br> tags become real line boundaries — TextContent used to drop them.
    private const string BreakFixture = """
        <!DOCTYPE html><html><body>
        <h1 id="post-title">Break Shape</h1>
        <div id="category-name">Demo</div>
        <pre><div class="chiave">Verse:
        SOL   MIm<br/>testo con tag<br/>RE    DO<br/>altra riga</div></pre>
        <div id="credits">Arr. Demo</div>
        </body></html>
        """;

    [Fact]
    public void Br_tags_become_line_boundaries()
    {
        var page = new FetchedPage(new Uri("https://www.accordiespartiti.it/break"), BreakFixture);
        var result = Adapter.TryExtract(page);

        Assert.Equal(AdapterMatch.Draft, result.Match);
        Assert.Equal(new[]
        {
            "{section: Verse}",
            "[SOL]testo [MIm]con tag",
            "[RE]altra [DO]riga",
        }, BodyLines(result));
    }

    // Nested block elements guarantee a line boundary each — TextContent
    // used to glue neighbouring divs into one mangled line.
    private const string NestedWrapperFixture = """
        <!DOCTYPE html><html><body>
        <h1 id="post-title">Wrapper Shape</h1>
        <div id="category-name">Demo</div>
        <pre><div class="chiave"><div>SOL   MIm</div><div>testo con tag</div><div>RE    DO</div><div>altra riga</div></div></pre>
        <div id="credits">Arr. Demo</div>
        </body></html>
        """;

    [Fact]
    public void Nested_block_boundaries_produce_separate_lines()
    {
        var page = new FetchedPage(new Uri("https://www.accordiespartiti.it/wrapper"), NestedWrapperFixture);
        var result = Adapter.TryExtract(page);

        Assert.Equal(AdapterMatch.Draft, result.Match);
        Assert.Equal(new[]
        {
            "[SOL]testo [MIm]con tag",
            "[RE]altra [DO]riga",
        }, BodyLines(result));
    }

    [Fact]
    public void Page_without_the_sheet_block_is_no_match()
    {
        var page = new FetchedPage(new Uri("https://accordiespartiti.it/x"), "<html><body><p>article</p></body></html>");
        var result = Adapter.TryExtract(page);
        Assert.Equal(AdapterMatch.NoMatch, result.Match);
    }

    [Fact]
    public async Task Importer_uses_the_adapter_when_composed_with_it()
    {
        var fetcher = new StubFetcher
        {
            Fn = u => new FetchedPage(u, AccordiFixture),
        };
        var outcome = await new WebSheetImporter(fetcher, [Adapter])
            .ImportAsync(new Uri("https://www.accordiespartiti.it/bella-ciao"));

        Assert.NotNull(outcome.Draft);
        Assert.Equal("accordiespartiti", outcome.Draft.Provenance["adapter"]);
    }

    private sealed class StubFetcher : IHtmlSheetFetcher
    {
        public Func<Uri, FetchedPage>? Fn;

        public Task<FetchedPage> FetchAsync(Uri uri, CancellationToken cancellationToken = default) =>
            Task.FromResult(Fn!(uri));
    }
}
