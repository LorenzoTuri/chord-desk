using System.Net;
using ChordDesk.Core.Import;
using ChordDesk.Core.Songs;
using ChordDesk.Importers.Web;

namespace ChordDesk.Tests;

/// <summary>Synthetic import tests — no live web content or licensed fixtures.</summary>
public class ImportTests
{
    // ---- paste shapes -------------------------------------------------------

    [Fact]
    public void ChordPro_paste_parses_metadata_and_keeps_body()
    {
        var outcome = PasteSheetImporter.Parse("{title: Pasted}\n{artist: Someone}\n\n[G]Sing [C]along\n");

        var draft = outcome.Draft!;
        Assert.NotNull(draft);
        Assert.Equal("Pasted", draft.Document.Metadata.Title);
        Assert.Equal("Someone", draft.Document.Metadata.Artist);
        Assert.Contains("[G]Sing [C]along", draft.Document.Body);
        Assert.Equal(ImportConfidence.High, draft.Confidence);
    }

    [Fact]
    public void Bracketed_paste_without_title_needs_review()
    {
        var outcome = PasteSheetImporter.Parse("[Am]Words [G]go here\n");

        var draft = outcome.Draft!;
        Assert.Equal(ImportConfidence.Review, draft.Confidence);
        Assert.Contains(draft.Warnings, w => w.Contains("title"));
        Assert.Contains("[Am]Words", draft.Document.Body);
    }

    [Fact]
    public void Aligned_paste_merges_chords_onto_lyric_columns()
    {
        var text = "Intro:\nSOL          DO\nLine of lyrics here\n";
        var outcome = PasteSheetImporter.Parse(text);

        var body = outcome.Draft!.Document.Body;
        Assert.Contains("{section: Intro}", body);
        Assert.Contains("[SOL]Line of lyric", body); // [DO] lands mid-word at its true column
        Assert.Contains("[DO]", body);
        Assert.Equal(ImportConfidence.Review, outcome.Draft.Confidence);
    }

    [Fact]
    public void Consecutive_chord_rows_stay_chord_only()
    {
        var text = "C    G\nD    A\nlyric\n";
        var body = PasteSheetImporter.Parse(text).Draft!.Document.Body;

        Assert.Contains("[C]", body);
        Assert.Contains("[G]", body);
        Assert.Contains("[D]lyri", body); // second row merged with the lyric line at its columns
        Assert.Contains("[A]", body);
    }

    [Fact]
    public void Lyric_looking_lines_are_not_chord_rows()
    {
        var text = "A horse is a horse\nOf course of course\n";
        var outcome = PasteSheetImporter.Parse(text);

        Assert.Contains("plain lyrics", outcome.Draft!.Warnings[0]);
        Assert.DoesNotContain("[", outcome.Draft.Document.Body);
    }

    [Fact]
    public void Plain_text_imports_with_warning_and_review_confidence()
    {
        var outcome = PasteSheetImporter.Parse("Just some lyrics\nMore words here\n");

        var draft = outcome.Draft!;
        Assert.Equal(ImportConfidence.Review, draft.Confidence);
        Assert.Contains(draft.Warnings, w => w.Contains("plain lyrics"));
        Assert.Equal("Just some lyrics\nMore words here\n", draft.Document.Body);
    }

    [Fact]
    public void Empty_paste_returns_a_reason_not_a_draft()
    {
        var outcome = PasteSheetImporter.Parse("   \n  ");
        Assert.Null(outcome.Draft);
        Assert.NotNull(outcome.Reason);
    }

    /// <summary>
    /// Synthetic paste shaped like a UG copy: bracketed headings, one-blank
    /// copy padding between chord rows and lyrics, instrumental repeat
    /// suffixes (x2, ad libitum) and an F7+ quality. Made-up words only —
    /// no real sheet content.
    /// </summary>
    [Fact]
    public void Branded_paste_converts_headings_repeats_and_padded_pairs()
    {
        var text = """
            [Intro]

            C      G      Em     F    x2


            [Verse 1]

            Am     F7+    C      G

            Wibbly words go round again
            Am     F7+    C      G

            Second made up lyric line

            [Chorus]
            C      G      Am     F
            Doo doo doo a made up chorus

            [Outro]
            C      G      Em     F    ad libitum
            """;

        var outcome = PasteSheetImporter.Parse(text);
        var draft = outcome.Draft!;
        var body = draft.Document.Body;

        // bracketed headings become {section:} directives
        Assert.Contains("{section: Intro}", body);
        Assert.Contains("{section: Verse 1}", body);
        Assert.Contains("{section: Chorus}", body);
        Assert.Contains("{section: Outro}", body);

        // instrumental rows keep their chords + repeat annotations
        Assert.Contains("{comment: x2}", body);
        Assert.Contains("{comment: ad libitum}", body);
        Assert.Contains("[F]", body);
        Assert.Contains("[Em]", body);

        // the padded pairs merged — F7+ is a valid quality and lands as a chord
        Assert.Contains("[F7+]", body);
        Assert.Contains("[Am]Wibbly", body);
        Assert.Contains("[G] again", body);
        Assert.Contains("[Am]Second", body);

        // direct adjacency still merges; no title was invented
        Assert.Contains("[C]Doo", body);
        Assert.Null(draft.Document.Metadata.Title);
        Assert.Contains(draft.Warnings, w => w.Contains("Aligned"));
    }

    [Fact]
    public void Single_padded_pair_does_not_trigger_blank_merging()
    {
        var text = "C    G\n\nLonely lyric line\n";
        var body = PasteSheetImporter.Parse(text).Draft!.Document.Body;

        // One padded pair is not demonstrable copy padding — the chord row
        // stays chord-only and the lyric line stays untouched.
        Assert.Contains("[C]", body);
        Assert.Contains("Lonely lyric line", body);
        Assert.DoesNotContain("[C]Lonely", body);
    }

    [Fact]
    public void Chord_row_before_a_heading_stays_instrumental()
    {
        var text = "C   G   F\n\n[Bridge]\n";
        var body = PasteSheetImporter.Parse(text).Draft!.Document.Body;

        Assert.Contains("[F]", body);
        Assert.Contains("{section: Bridge}", body);
        Assert.DoesNotContain("[C]Bridge", body);
    }

    [Fact]
    public void Padded_paste_does_not_merge_directives_or_bracketed_rows()
    {
        // Two padded chord/lyric pairs make the paste demonstrably padded;
        // the directive and the already-converted chord row that follow must
        // stay literal — they are not lyrics to anchor chords onto.
        var text =
            "C    G\n\nFirst lyric line\nF    Am\n\nSecond lyric line\n\n" +
            "{comment: break}\n\n[C]   [G]   [Am]\n";
        var body = PasteSheetImporter.Parse(text).Draft!.Document.Body;

        Assert.Contains("[C]First", body);
        Assert.Contains("[F]Secon", body);
        Assert.Contains("{comment: break}", body);
        Assert.Contains("[C]   [G]   [Am]", body);
        Assert.DoesNotContain("[F]{comment", body);
    }

    [Fact]
    public void Mixed_paste_keeps_header_metadata_and_converts_aligned_rows()
    {
        var text = "{title: Mixed Up}\n{artist: Fixture Band}\n\nAm   G\nWibbly words here\n";
        var draft = PasteSheetImporter.Parse(text).Draft!;

        Assert.Equal("Mixed Up", draft.Document.Metadata.Title);
        Assert.Equal("Fixture Band", draft.Document.Metadata.Artist);
        Assert.Contains("[Am]Wibbl", draft.Document.Body);
        Assert.Contains("[G]", draft.Document.Body);
    }

    [Fact]
    public void Inline_chordpro_lines_stay_verbatim_in_mixed_pastes()
    {
        var text = "{title: Blend}\n\nAm   G\nWibbly words here\n[G]Sing [C]along inline\n";
        var draft = PasteSheetImporter.Parse(text).Draft!;

        Assert.Equal("Blend", draft.Document.Metadata.Title);
        Assert.Contains("[Am]Wibbl", draft.Document.Body);
        Assert.Contains("[G]Sing [C]along inline", draft.Document.Body);
    }

    [Fact]
    public void Paste_keeps_duration_and_custom_fields()
    {
        var text = "{title: Fields}\n{duration: 225}\n{meta: chorddesk_field [\"strum\",\"D-DU\"]}\n\n[C]Sing along\n";
        var doc = PasteSheetImporter.Parse(text).Draft!.Document;

        Assert.Equal(225, doc.Metadata.DurationSeconds);
        Assert.Equal(new[] { new CustomSongField("strum", "D-DU") }, doc.Metadata.CustomFields);
    }

    // ---- Ultimate Guitar paste cleanup ---------------------------------------

    private static readonly Uri UgUri = new("https://www.ultimate-guitar.com/tab/song");

    [Fact]
    public void Ug_paste_strips_chrome_markup_and_claims_labeled_metadata()
    {
        var text = """
            ULTIMATE GUITAR TABS
            Capo: 3
            Key: Am
            [ch]Am[/ch]First line [ch]G[/ch]here
            """;
        var outcome = PasteSheetImporter.Parse(text, UgUri);

        var draft = outcome.Draft!;
        Assert.Equal(3, draft.Document.Metadata.Capo);
        Assert.Equal("Am", draft.Document.Metadata.Key);
        Assert.Equal(UgUri.ToString(), draft.Document.Metadata.SourceUrl);
        Assert.DoesNotContain("ULTIMATE", draft.Document.Body);
        Assert.Contains("[Am]First line", draft.Document.Body);
        Assert.DoesNotContain("[/ch]", draft.Document.Body);
    }

    [Fact]
    public void Ug_tab_wrappers_drop_without_fake_brackets()
    {
        var text = """
            ULTIMATE GUITAR TABS
            [tab]
            [ch]C[/ch] first lyric [ch]G[/ch] more words
            [/tab]
            """;
        var draft = PasteSheetImporter.Parse(text, UgUri).Draft!;

        Assert.Contains("[C] first lyric [G] more words", draft.Document.Body);
        Assert.DoesNotContain("[tab", draft.Document.Body);
    }

    [Fact]
    public void Ug_ch_tags_with_nonchord_inner_text_lose_brackets()
    {
        var text = "[ch]Am[/ch] word [ch]nonsense[/ch] tail";
        var draft = PasteSheetImporter.Parse(text, UgUri).Draft!;

        Assert.Contains("[Am] word nonsense tail", draft.Document.Body);
        Assert.DoesNotContain("[nonsense]", draft.Document.Body);
    }

    [Fact]
    public void Ug_url_is_detected_for_paste_cleanup()
    {
        Assert.True(PasteSheetImporter.IsUltimateGuitar(UgUri));
        Assert.True(PasteSheetImporter.IsUltimateGuitarHost("tabs.ultimate-guitar.com"));
        Assert.False(PasteSheetImporter.IsUltimateGuitarHost("example.com"));
    }

    [Theory]
    [InlineData("https://ultimate-guitar.com./tab/x")]   // trailing root dot must not dodge the policy
    [InlineData("https://ULTIMATE-GUITAR.COM/tab/x")]
    [InlineData("https://xn--ultimateguitar-vpb.com./tab/x")] // IDN that still isn't ug → fetched host
    public void Trailing_dot_or_case_never_skips_paste_policy(string url)
    {
        var expected = url.Contains("xn--")
            ? HostDisposition.Fetch
            : HostDisposition.PasteRequired;
        Assert.Equal(expected, ImportHostPolicy.Classify(new Uri(url)));
    }

    [Fact]
    public async Task Trailing_dot_ug_url_still_returns_paste_required_without_fetch()
    {
        var fetcher = new StubFetcher();
        var outcome = await new WebSheetImporter(fetcher, [])
            .ImportAsync(new Uri("https://tabs.ultimate-guitar.com./tab/x"));

        Assert.True(outcome.PasteRequired);
        Assert.Null(fetcher.Requested);
    }

    // ---- file import ----------------------------------------------------------

    [Fact]
    public void File_import_gets_a_fresh_id_and_keeps_metadata()
    {
        var embedded = Guid.NewGuid();
        var text = $"{{meta: chorddesk_id {embedded:D}}}\n{{title: File Song}}\n\n[G]body\n";
        var draft = PasteSheetImporter.FromChordPro(text, "file song.cho");

        Assert.NotEqual(embedded, draft.Document.Id); // imports never reuse identity
        Assert.Equal("File Song", draft.Document.Metadata.Title);
        Assert.Equal(ImportConfidence.High, draft.Confidence);
        Assert.Equal("file song.cho", draft.Provenance["file"]);
    }

    // ---- web pipeline ----------------------------------------------------------

    private sealed class StubFetcher : IHtmlSheetFetcher
    {
        public Func<Uri, FetchedPage>? Fn;
        public Uri? Requested;

        public Task<FetchedPage> FetchAsync(Uri uri, CancellationToken cancellationToken = default)
        {
            Requested = uri;
            if (Fn is null)
                throw new InvalidOperationException("No fetch should happen for this URL.");
            return Task.FromResult(Fn(uri));
        }
    }

    [Fact]
    public async Task Ultimate_guitar_url_returns_paste_required_without_any_fetch()
    {
        var fetcher = new StubFetcher();
        var importer = new WebSheetImporter(fetcher, []);

        var outcome = await importer.ImportAsync(UgUri);

        Assert.True(outcome.PasteRequired);
        Assert.Null(outcome.Draft);
        Assert.Null(fetcher.Requested); // no network touch, ever
    }

    [Fact]
    public async Task Redirect_to_ultimate_guitar_is_paste_required_too()
    {
        var fetcher = new StubFetcher
        {
            Fn = u => new FetchedPage(new Uri("https://tabs.ultimate-guitar.com/tab/x"), "<html/>"),
        };
        var outcome = await new WebSheetImporter(fetcher, []).ImportAsync(new Uri("https://shrink.example/x"));

        Assert.True(outcome.PasteRequired);
        Assert.Null(outcome.Draft);
    }

    [Fact]
    public async Task Generic_page_with_bracketed_chords_yields_a_draft()
    {
        const string html = """
            <!DOCTYPE html><html><body>
            <nav>menu</nav>
            <article><h1>Folk Tune</h1>
            <div class="song">[G]Way down [C]south in the [G]land of [D]cotton<br>
            [Em]Old times [C]there are [D]not for[G]gotten</div>
            </article></body></html>
            """;
        var fetcher = new StubFetcher { Fn = u => new FetchedPage(u, html) };
        var outcome = await new WebSheetImporter(fetcher, []).ImportAsync(new Uri("https://songs.example/tune"));

        var draft = outcome.Draft!;
        Assert.NotNull(draft);
        Assert.Contains("[G]Way down", draft.Document.Body);
        Assert.Equal("Folk Tune", draft.Document.Metadata.Title);
        Assert.Equal("generic-html", draft.Provenance["adapter"]);
    }

    [Fact]
    public async Task Page_without_chord_content_returns_a_reason()
    {
        var fetcher = new StubFetcher { Fn = u => new FetchedPage(u, "<html><body><p>Just an article.</p></body></html>") };
        var outcome = await new WebSheetImporter(fetcher, []).ImportAsync(new Uri("https://blog.example/post"));

        Assert.Null(outcome.Draft);
        Assert.NotNull(outcome.Reason);
        Assert.False(outcome.PasteRequired);
    }

    [Fact]
    public async Task Fetch_failure_is_a_reason_with_paste_option()
    {
        var fetcher = new StubFetcher { Fn = _ => throw new SheetFetchException("The server returned HTTP 404.") };
        var outcome = await new WebSheetImporter(fetcher, []).ImportAsync(new Uri("https://songs.example/gone"));

        Assert.Null(outcome.Draft);
        Assert.Contains("404", outcome.Reason);
    }

    /// <summary>The generic pipeline never reaches for a default adapter —
    /// adapters are only what the composition injects.</summary>
    [Fact]
    public async Task Generic_path_runs_without_any_adapter()
    {
        const string html = """
            <!DOCTYPE html><html><body>
            <article><h1>Tune</h1>
            <div class="song">[G]Way down [C]south in the [G]land of [D]cotton<br>
            [Em]Old times [C]there are [D]not for[G]gotten</div>
            </article></body></html>
            """;
        var fetcher = new StubFetcher { Fn = u => new FetchedPage(u, html) };
        var outcome = await new WebSheetImporter(fetcher, []).ImportAsync(new Uri("https://accordiespartiti.it/x"));

        // No adapter claimed the host — the generic extractor answers alone.
        Assert.Equal("generic-html", outcome.Draft!.Provenance["adapter"]);
    }

    /// <summary>Adapters are matched against the FINAL post-redirect URI, not the requested one.</summary>
    [Fact]
    public async Task Injected_adapter_is_selected_by_the_final_host()
    {
        var fake = new FakeAdapter("chosen.example");
        var fetcher = new StubFetcher
        {
            Fn = _ => new FetchedPage(new Uri("https://chosen.example/page"), "<html/>"),
        };
        var outcome = await new WebSheetImporter(fetcher, [fake])
            .ImportAsync(new Uri("https://shrink.example/x"));

        Assert.True(fake.Extracted);
        Assert.Equal("fake-adapter", outcome.Draft!.Provenance["adapter"]);
    }

    private sealed class FakeAdapter : ISheetSourceAdapter
    {
        private readonly string _host;
        public bool Extracted;

        public FakeAdapter(string host) => _host = host;

        public bool Matches(Uri uri) =>
            uri.IsAbsoluteUri && uri.IdnHost.Equals(_host, StringComparison.OrdinalIgnoreCase);

        public AdapterResult TryExtract(FetchedPage page)
        {
            Extracted = true;
            var doc = new SongDocument(Guid.NewGuid(), new SongMetadata { Title = "Fake" }, "[G]body\n", []);
            return new AdapterResult(AdapterMatch.Draft,
                new ImportDraft(doc, ImportConfidence.High, [],
                    new Dictionary<string, string> { ["adapter"] = "fake-adapter" }));
        }
    }

    // ---- fetcher transport policy ------------------------------------------------

    private sealed class QueuedHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _steps;
        private Func<HttpRequestMessage, HttpResponseMessage>? _repeat;
        public int Calls;

        public QueuedHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] steps) =>
            _steps = new(steps);

        /// <summary>When the queue is drained, keep answering with this step.</summary>
        public QueuedHandler ThenRepeat(Func<HttpRequestMessage, HttpResponseMessage> step)
        {
            _repeat = step;
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(_steps.Count > 0
                ? _steps.Dequeue()(request)
                : _repeat?.Invoke(request)
                    ?? new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
        }
    }

    private static HttpResponseMessage Redirect(string location) =>
        new(HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri(location) } };

    private static HttpResponseMessage Html(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "text/html") };

    [Fact]
    public async Task Http_url_may_redirect_to_https_once()
    {
        var handler = new QueuedHandler(
            _ => Redirect("https://songs.example/page"),
            _ => Html("<html><body>sheet</body></html>"));
        var fetcher = new HttpSheetFetcher(handler);

        var page = await fetcher.FetchAsync(new Uri("http://songs.example/start"));

        Assert.Equal("https://songs.example/page", page.FinalUri.ToString());
        Assert.Contains("sheet", page.Html);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task Plaintext_final_response_is_rejected()
    {
        var handler = new QueuedHandler(_ => Html("<html/>"));
        var fetcher = new HttpSheetFetcher(handler);

        var ex = await Assert.ThrowsAsync<SheetFetchException>(
            () => fetcher.FetchAsync(new Uri("http://songs.example/no-redirect")));
        Assert.Contains("plaintext", ex.Reason);
    }

    [Fact]
    public async Task Https_to_http_redirect_is_rejected()
    {
        var handler = new QueuedHandler(_ => Redirect("http://songs.example/downgrade"));
        var fetcher = new HttpSheetFetcher(handler);

        await Assert.ThrowsAsync<SheetFetchException>(
            () => fetcher.FetchAsync(new Uri("https://songs.example/start")));
    }

    [Fact]
    public async Task Redirect_loop_is_bounded()
    {
        var handler = new QueuedHandler().ThenRepeat(_ => Redirect("https://songs.example/loop"));
        var fetcher = new HttpSheetFetcher(handler);

        var ex = await Assert.ThrowsAsync<SheetFetchException>(
            () => fetcher.FetchAsync(new Uri("https://songs.example/start")));
        Assert.Contains("redirect", ex.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(6, handler.Calls); // initial + 5 followed
    }

    [Theory]
    [InlineData("https://user:pass@songs.example/x", "credentials")]
    [InlineData("https://songs.example:8443/x", "port")]
    [InlineData("ftp://songs.example/x", "http")]
    [InlineData("https://127.0.0.1/x", "address")]
    [InlineData("https://192.168.0.1/x", "address")]
    [InlineData("https://10.1.2.3/x", "address")]
    public async Task Bad_destinations_are_rejected_before_any_request(string url, string reasonPart)
    {
        var handler = new QueuedHandler();
        var fetcher = new HttpSheetFetcher(handler);

        var ex = await Assert.ThrowsAsync<SheetFetchException>(() => fetcher.FetchAsync(new Uri(url)));
        Assert.Contains(reasonPart, ex.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("10.0.0.1", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("100.64.1.1", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("1.1.1.1", true)]
    [InlineData("::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("2606:4700:4700::1111", true)]
    public void Public_address_classification(string ip, bool expected)
    {
        Assert.Equal(expected, ImportUrlPolicy.IsPublicAddress(IPAddress.Parse(ip)));
    }
}
