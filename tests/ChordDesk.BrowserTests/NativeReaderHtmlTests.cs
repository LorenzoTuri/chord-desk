using System.Text;
using ChordDesk.App.Features.Printing;
using ChordDesk.App.Features.Sheets;
using ChordDesk.App.Native.Sheets;
using ChordDesk.Core.Songs;
using Microsoft.Playwright;

namespace ChordDesk.BrowserTests;

/// <summary>
/// Regression tests against the actual native reader HTML — the real
/// RenderSheet emitter + ReaderEngine document + embedded production
/// reader.js — not mirrored fixtures. The standalone visual fixtures remain
/// as supplementary coverage of the engine in isolation; they are not proof
/// of the native chrome.
/// </summary>
public class NativeReaderHtmlTests : IClassFixture<BrowserFixture>
{
    private readonly BrowserFixture _fx;
    public NativeReaderHtmlTests(BrowserFixture fx) => _fx = fx;

    private static SongDocument Doc(string? title, string? artist, string body) =>
        new(Guid.NewGuid(), new SongMetadata { Title = title, Artist = artist },
            body, Array.Empty<string>());

    /// <summary>
    /// Disables the adapter's sentinel navigations so the fixture document
    /// survives; state is read from window.chordDeskState instead.
    /// </summary>
    private async Task<IPage> OpenReaderAsync(SongDocument doc, int preferredPages, int width = 1400, int height = 800,
        IReadOnlyDictionary<string, byte[]>? images = null, int transpose = 0, bool continuous = false,
        bool simplify = false, double fontScale = 1.0, string? metaLine = null,
        string? tone = null, int? capo = null)
    {
        var chart = SheetParser.ForDocument(doc, images);
        var html = ReaderEngine.BuildHtml(
            chart, doc.Metadata.Title, doc.Metadata.Artist, metaLine,
            transpose: transpose, preferFlats: false, ChordNaming.Original,
            fontScale: fontScale, preferredPages, continuous: continuous,
            subtitle: doc.Metadata.Subtitle, simplify: simplify,
            tone: tone, capo: capo);
        var page = await _fx.Browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = width, Height = height },
        });
        await page.EvaluateAsync("window.chordDeskNoNav = true");
        await page.SetContentAsync(html);
        await page.WaitForSelectorAsync(continuous ? ".sheet-scroll" : ".sheet-page");
        return page;
    }

    private static Task<string> VisibleBidsAsync(IPage page) => page.EvaluateAsync<string>("""
        JSON.stringify(
            Array.from(document.querySelectorAll('.sheet-page'))
                .filter(p => p.style.display !== 'none')
                .map(p => {
                    const el = p.querySelector('[data-bid]');
                    return el ? el.getAttribute('data-bid') : '';
                }))
        """);

    [Fact]
    public async Task Paged_step_advances_retaining_shared_page_and_boxes_stay_in_viewport()
    {
        var lines = string.Join('\n', Enumerable.Range(0, 60).Select(i => $"[C]line {i}"));
        var page = await OpenReaderAsync(Doc("Song", "Artist", $"{{section: Verse}}\n{lines}"), preferredPages: 2);
        try
        {
            // wait for pagination to report at least 3 pages
            await page.WaitForFunctionAsync(
                "window.chordDeskState && chordDeskState.layout && chordDeskState.layout[2] >= 3");

            var before = await VisibleBidsAsync(page);
            var layout0 = await page.EvaluateAsync<int>("chordDeskState.layout[0]");
            Assert.Equal(0, layout0);

            await page.EvaluateAsync("chordDesk.step(1)");
            await page.WaitForFunctionAsync("chordDeskState.layout[0] === 1");

            var after = await VisibleBidsAsync(page);
            // "1+2 -> 2+3": the trailing page of the old range leads the new one
            var beforeIds = System.Text.Json.JsonSerializer.Deserialize<string[]>(before)!;
            var afterIds = System.Text.Json.JsonSerializer.Deserialize<string[]>(after)!;
            Assert.True(beforeIds.Length >= 2 && afterIds.Length >= 2);
            Assert.Equal(beforeIds[1], afterIds[0]);

            // every visible page box stays inside the viewport bounds
            var clipped = await page.EvaluateAsync<int>("""
                (function () {
                    const vp = document.querySelector('.pages-viewport').getBoundingClientRect();
                    let n = 0;
                    document.querySelectorAll('.sheet-page').forEach(p => {
                        if (p.style.display === 'none') return;
                        const r = p.getBoundingClientRect();
                        if (r.left < vp.left - 1 || r.right > vp.right + 1 ||
                            r.top < vp.top - 1 || r.bottom > vp.bottom + 1) n++;
                    });
                    return n;
                })()
                """);
            Assert.Equal(0, clipped);
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    // Manual navigation — toolbar step, PageDown key, section-chip jump —
    // must stop an in-flight timed page turn, not just move once.
    [Theory]
    [InlineData("chordDesk.step(1)")]
    [InlineData("document.dispatchEvent(new KeyboardEvent('keydown', { key: 'PageDown' }))")]
    // a .sheet-line bid — the section wrapper clone also carries data-bid,
    // but it anchors to the page where the section started, not this one
    [InlineData("chordDesk.jumpToBlock(document.querySelector('.sheet-page:nth-child(2) .sheet-line[data-bid]').dataset.bid)")]
    public async Task Manual_navigation_stops_timed_page_turns(string action)
    {
        var lines = string.Join('\n', Enumerable.Range(0, 160).Select(i => $"[C]line {i}"));
        var page = await OpenReaderAsync(Doc("Song", "Artist", lines), preferredPages: 1);
        try
        {
            await page.WaitForFunctionAsync(
                "window.chordDeskState && chordDeskState.layout && chordDeskState.layout[2] >= 4");

            // fake clock after pagination: the auto interval + the manual
            // action register atomically, then virtual time runs 3.5 s —
            // if the gesture hadn't stopped the timer it would have ticked
            await page.Clock.InstallAsync();
            await page.EvaluateAsync($"chordDesk.startPagedAuto(1000); {action}");
            Assert.True(await page.EvaluateAsync<bool>("chordDeskState.autoStopped"));
            Assert.Equal(1, await page.EvaluateAsync<int>("chordDeskState.layout[0]"));
            await page.Clock.RunForAsync(3500);
            Assert.Equal(1, await page.EvaluateAsync<int>("chordDeskState.layout[0]"));
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    [Fact]
    public async Task Malicious_text_renders_escaped_and_no_script_executes()
    {
        var doc = Doc(
            "<script>window.__pwned=1</script>", "<img src=x onerror=window.__pwned=1>",
            "[C]<img src=x onerror=window.__pwned=1>");
        var page = await OpenReaderAsync(doc, preferredPages: 1);
        try
        {
            // user text becomes text nodes — no injected elements or handlers exist
            Assert.Equal(0, await page.EvaluateAsync<int>("document.querySelectorAll('img').length"));
            Assert.Equal(0, await page.EvaluateAsync<int>(
                "Array.from(document.querySelectorAll('script')).filter(s => s.textContent.includes('__pwned')).length"));
            Assert.True(await page.EvaluateAsync<bool>("window.__pwned === undefined"));
            // the literal markup is visible as text (escaped), not interpreted
            Assert.True(await page.EvaluateAsync<bool>(
                "document.querySelector('.sheet-title').textContent.includes('<script>')"));
            Assert.True(await page.EvaluateAsync<bool>(
                "document.body.innerHTML.includes('&lt;img')"));
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    // Real 1×1 PNG — decodes in the browser so the load-driven repagination
    // path is exercised, not just the DOM shape.
    private const string TinyPng =
        "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    [Fact]
    public async Task Embedded_png_renders_as_its_own_anchored_image_block()
    {
        var doc = Doc("Song", "Artist", "{image: src=\"" + TinyPng + "\"}\n[C]lyric");
        var page = await OpenReaderAsync(doc, preferredPages: 1);
        try
        {
            // .measure holds the source copy; page clones duplicate it, so
            // every assertion scopes to the hidden measure sheet
            Assert.Equal(1, await page.EvaluateAsync<int>(
                "document.querySelectorAll('.measure .sheet-image img').length"));
            var src = await page.EvaluateAsync<string>(
                "document.querySelector('.measure .sheet-image img').getAttribute('src')");
            Assert.StartsWith("data:image/png;base64,", src);
            Assert.Equal("1", await page.EvaluateAsync<string>(
                "document.querySelector('.measure .sheet-image img').getAttribute('width')"));
            Assert.Equal("1", await page.EvaluateAsync<string>(
                "document.querySelector('.measure .sheet-image img').getAttribute('height')"));
            // own block carries its stable pagination anchor
            Assert.True(await page.EvaluateAsync<bool>(
                "document.querySelector('.measure .sheet-image').hasAttribute('data-bid')"));
            // the decode completes and pagination produces real pages
            await page.WaitForFunctionAsync(
                "document.querySelector('.measure .sheet-image img').complete === true");
            Assert.True(await page.EvaluateAsync<int>(
                "document.querySelectorAll('.sheet-page').length") >= 1);
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    private static byte[] TinyPngBytes =>
        Convert.FromBase64String(TinyPng["data:image/png;base64,".Length..]);

    [Fact]
    public async Task Relative_png_renders_from_snapshot_bytes_as_a_data_uri()
    {
        var doc = Doc("Song", "Artist", "{image: src=\"riff.png\"}\n[C]lyric");
        var images = new Dictionary<string, byte[]> { ["riff.png"] = TinyPngBytes };
        var page = await OpenReaderAsync(doc, preferredPages: 1, images: images);
        try
        {
            Assert.Equal(1, await page.EvaluateAsync<int>(
                "document.querySelectorAll('.measure .sheet-image img').length"));
            var src = await page.EvaluateAsync<string>(
                "document.querySelector('.measure .sheet-image img').getAttribute('src')");
            // disk bytes become a bounded data URI — the WebView never sees a path
            Assert.StartsWith("data:image/png;base64,", src);
            await page.WaitForFunctionAsync(
                "document.querySelector('.measure .sheet-image img').complete === true");
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    [Fact]
    public async Task Relative_png_without_snapshot_bytes_degrades_to_a_comment()
    {
        var doc = Doc("Song", "Artist", "{image: src=\"riff.png\"}\n[C]lyric");
        var page = await OpenReaderAsync(doc, preferredPages: 1); // no images
        try
        {
            Assert.Equal(0, await page.EvaluateAsync<int>(
                "document.querySelectorAll('img').length"));
            Assert.Equal(1, await page.EvaluateAsync<int>(
                "Array.from(document.querySelectorAll('.measure .sheet-line.comment'))"
                + ".filter(l => l.textContent.includes('Image unavailable')).length"));
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    [Fact]
    public async Task Unsafe_relative_refs_never_render_elements()
    {
        var doc = Doc("Song", "Artist",
            "{image: src=\"../escape.png\"}\n"
            + "{image: src=\"sub/dir.png\"}\n"
            + "{image: src=\"file:///c:/x.png\"}\n"
            + "[C]lyric");
        var images = new Dictionary<string, byte[]>
        {
            ["../escape.png"] = TinyPngBytes, // even a planted key can't resolve
            ["dir.png"] = TinyPngBytes,
        };
        var page = await OpenReaderAsync(doc, preferredPages: 1, images: images);
        try
        {
            Assert.Equal(0, await page.EvaluateAsync<int>(
                "document.querySelectorAll('img').length"));
            Assert.Equal(3, await page.EvaluateAsync<int>(
                "Array.from(document.querySelectorAll('.measure .sheet-line.comment'))"
                + ".filter(l => l.textContent.includes('Image unavailable')).length"));
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    [Fact]
    public void Print_html_resolves_relative_images_from_the_snapshot()
    {
        var doc = Doc("Song", "Artist",
            "{image: src=\"riff.png\"}\n{image: src=\"gone.png\"}\n[C]lyric");
        var snapshot = new SongSnapshot(doc, "song.cho", "rev1",
            new Dictionary<string, byte[]> { ["riff.png"] = TinyPngBytes });
        var request = new PrintRequest(snapshot, Transpose: 0, CapoOverride: null, PreferFlats: false, ReturnPath: null);

        var html = PrintHtmlBuilder.Build(request, useReaderSettings: false);

        Assert.Equal(1, html.Split("<img").Length - 1); // missing file degrades, resolved one renders
        Assert.Contains("src=\"data:image/png;base64,", html);
        Assert.Contains("Image unavailable", html);
    }

    [Fact]
    public async Task Remote_svg_and_invalid_image_directives_never_render_elements()
    {
        var doc = Doc("Song", "Artist",
            "{image: src=\"https://evil.example/x.png\"}\n"
            + "{image: src=\"data:image/svg+xml;base64,PHN2Zy8+\"}\n"
            + "{image: src=\"data:image/png;base64,AAAA\"}\n"
            + "[C]lyric");
        var page = await OpenReaderAsync(doc, preferredPages: 1);
        try
        {
            // no img elements at all — invalid directives degrade to a comment
            Assert.Equal(0, await page.EvaluateAsync<int>(
                "document.querySelectorAll('img').length"));
            var fallbacks = await page.EvaluateAsync<int>(
                "Array.from(document.querySelectorAll('.measure .sheet-line.comment'))"
                + ".filter(l => l.textContent.includes('Image unavailable')).length");
            Assert.Equal(3, fallbacks);
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    [Fact]
    public void Print_html_embeds_valid_images_and_drops_invalid_ones()
    {
        var doc = Doc("Song", "Artist",
            "{image: src=\"" + TinyPng + "\"}\n"
            + "{image: src=\"https://evil.example/x.png\"}\n"
            + "[C]lyric");
        var snapshot = new SongSnapshot(doc, "song.cho", "rev1");
        var request = new PrintRequest(snapshot, Transpose: 0, CapoOverride: null, PreferFlats: false, ReturnPath: null);

        var html = PrintHtmlBuilder.Build(request, useReaderSettings: false);

        Assert.Contains("sheet-line sheet-image", html);
        Assert.Contains("src=\"data:image/png;base64,", html);
        Assert.Contains("width=\"1\" height=\"1\"", html);
        Assert.Equal(1, html.Split("<img").Length - 1); // the remote directive emitted nothing
        Assert.Contains("Image unavailable", html);
        Assert.DoesNotContain("evil.example", html);
    }

    [Fact]
    public void Print_html_has_no_reader_script_and_honors_transpose_flag()
    {
        var doc = Doc("Song", "Artist", "[A]lyric");
        var snapshot = new SongSnapshot(doc, "song.cho", "rev1");
        var request = new PrintRequest(snapshot, Transpose: 2, CapoOverride: null, PreferFlats: false, ReturnPath: null);

        var original = PrintHtmlBuilder.Build(request, useReaderSettings: false);
        var transposed = PrintHtmlBuilder.Build(request, useReaderSettings: true);

        // static output: the reader engine is never embedded in print documents
        Assert.DoesNotContain("<script", original);
        Assert.DoesNotContain("chordDesk", original);
        Assert.DoesNotContain("<script", transposed);
        Assert.DoesNotContain("chordDesk", transposed);

        // flag off: source chord as written; flag on: reader transpose applied
        Assert.Contains("<span class=\"ch\">A</span>", original);
        Assert.DoesNotContain("<span class=\"ch\">B</span>", original);
        Assert.Contains("<span class=\"ch\">B</span>", transposed);
        Assert.DoesNotContain("<span class=\"ch\">A</span>", transposed);
    }

    [Fact]
    public async Task Cr_only_body_renders_section_image_and_lyrics()
    {
        // charts saved by WinUI's CR-delimited TextBox must still parse
        var doc = Doc("Song", "Artist",
            "{section: Intro}\r[C]Demo\r\r{image: src=\"riff.png\"}\rNext line");
        var images = new Dictionary<string, byte[]> { ["riff.png"] = TinyPngBytes };
        var page = await OpenReaderAsync(doc, preferredPages: 1, images: images);
        try
        {
            Assert.Equal(1, await page.EvaluateAsync<int>(
                "document.querySelectorAll('.measure .sheet-image img').length"));
            var text = await page.EvaluateAsync<string>(
                "document.querySelector('.measure').textContent");
            Assert.Contains("Demo", text);
            Assert.Contains("Next line", text);
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    [Fact]
    public async Task Joined_generated_directive_renders_prefix_chord_and_image()
    {
        // the old paste bug glued a generated directive onto a chord row —
        // the prefix line still parses and the image still resolves
        var name = "image-" + new string('a', 32) + ".png";
        var doc = Doc("Song", "Artist",
            "{section: Intro}\r[C]foo{image: src=\"" + name + "\"}\rnext");
        var images = new Dictionary<string, byte[]> { [name] = TinyPngBytes };
        var page = await OpenReaderAsync(doc, preferredPages: 1, images: images);
        try
        {
            Assert.Equal(1, await page.EvaluateAsync<int>(
                "document.querySelectorAll('.measure .sheet-image img').length"));
            Assert.Equal(1, await page.EvaluateAsync<int>(
                "Array.from(document.querySelectorAll('.measure .ch'))"
                + ".filter(c => c.textContent === 'C').length"));
            var text = await page.EvaluateAsync<string>(
                "document.querySelector('.measure').textContent");
            Assert.Contains("foo", text);
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    [Fact]
    public async Task Theme_switch_recolors_pages_without_moving_position()
    {
        var lines = string.Join('\n', Enumerable.Range(0, 60).Select(i => $"[C]line {i}"));
        var page = await OpenReaderAsync(Doc("Song", "Artist", lines), preferredPages: 1);
        try
        {
            await page.WaitForFunctionAsync(
                "window.chordDeskState && chordDeskState.layout && chordDeskState.layout[2] >= 2");
            await page.EvaluateAsync("chordDesk.step(1)");
            await page.WaitForFunctionAsync("chordDeskState.layout[0] === 1");

            // built without the dark flag — light document, white paper
            Assert.Equal("light", await page.EvaluateAsync<string>(
                "document.documentElement.dataset.theme"));
            var lightPaper = await page.EvaluateAsync<string>(
                "getComputedStyle(document.querySelector('.sheet-page')).backgroundColor");
            Assert.Equal("rgb(255, 255, 255)", lightPaper);

            await page.EvaluateAsync(ReaderEngine.ThemeScript(true));

            Assert.Equal("dark", await page.EvaluateAsync<string>(
                "document.documentElement.dataset.theme"));
            Assert.Equal("rgb(32, 42, 54)", await page.EvaluateAsync<string>(
                "getComputedStyle(document.querySelector('.sheet-page')).backgroundColor"));
            // the attribute flip cannot move the reader — same page
            Assert.Equal(1, await page.EvaluateAsync<int>("chordDeskState.layout[0]"));

            await page.EvaluateAsync(ReaderEngine.ThemeScript(false));

            Assert.Equal(lightPaper, await page.EvaluateAsync<string>(
                "getComputedStyle(document.querySelector('.sheet-page')).backgroundColor"));
            Assert.Equal(1, await page.EvaluateAsync<int>("chordDeskState.layout[0]"));
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    [Fact]
    public async Task Print_dark_preview_is_dark_on_screen_and_light_on_print()
    {
        var doc = Doc("Song", "Artist", "[C]lyric");
        var snapshot = new SongSnapshot(doc, "song.cho", "rev1");
        var request = new PrintRequest(snapshot, Transpose: 0, CapoOverride: null, PreferFlats: false, ReturnPath: null);

        // the screen-only dark block never leaks into a normal print document
        Assert.DoesNotContain("@media screen", PrintHtmlBuilder.Build(request, useReaderSettings: false));

        var html = PrintHtmlBuilder.Build(request, useReaderSettings: false, darkPreview: true);
        var page = await _fx.Browser.NewPageAsync();
        try
        {
            await page.SetContentAsync(html);
            await page.EmulateMediaAsync(new PageEmulateMediaOptions { Media = Media.Screen });
            Assert.Equal("rgb(32, 42, 54)", await page.EvaluateAsync<string>(
                "getComputedStyle(document.body).backgroundColor"));
            await page.EmulateMediaAsync(new PageEmulateMediaOptions { Media = Media.Print });
            Assert.Equal("rgb(255, 255, 255)", await page.EvaluateAsync<string>(
                "getComputedStyle(document.body).backgroundColor"));
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    // ---- notation environments (TAB + chord grids) ----

    [Fact]
    public async Task Tab_renders_literal_and_scrolls_horizontally_in_a_narrow_viewport()
    {
        var tab = "e|" + new string('-', 120) + "0--2--|";
        var lines = string.Join('\n', Enumerable.Range(0, 50).Select(i => $"[C]line {i}"));
        var doc = Doc("Song", "Artist",
            "{start_of_tab: Riff}\n" + tab + "\nB|--1--3--| [C]kept literal\n{end_of_tab}\n" + lines);
        var page = await OpenReaderAsync(doc, preferredPages: 1, width: 420);
        try
        {
            Assert.Equal(2, await page.EvaluateAsync<int>( // one notation line per source row
                "document.querySelectorAll('.measure .sheet-tab.sheet-notation').length"));
            var text = await page.EvaluateAsync<string>(
                "Array.from(document.querySelectorAll('.measure .sheet-tab.sheet-notation'))"
                + ".map(n => n.textContent).join('\\n')");
            Assert.Contains("--0--2--", text);
            Assert.Contains("[C]kept literal", text); // chords inside tab never re-anchor
            Assert.True(await page.EvaluateAsync<bool>(
                "document.querySelector('.measure .sheet-tab.sheet-notation').hasAttribute('data-bid')"));

            // the notation line overflows its box at this width — per-line
            // horizontal scroll, never page bleed
            Assert.True(await page.EvaluateAsync<bool>(
                "document.querySelector('.sheet-page .sheet-notation').scrollWidth"
                + " > document.querySelector('.sheet-page .sheet-notation').clientWidth + 1"));
            Assert.Equal("pan-x pan-y", await page.EvaluateAsync<string>(
                "getComputedStyle(document.querySelector('.sheet-page .sheet-notation')).touchAction"));

            await page.WaitForFunctionAsync(
                "window.chordDeskState && chordDeskState.layout && chordDeskState.layout[2] >= 2");

            // a swipe that starts inside the scrollable notation is ignored
            await page.EvaluateAsync("""
                (function () {
                    const n = document.querySelector('.sheet-page .sheet-notation');
                    const vp = document.querySelector('.pages-viewport');
                    n.dispatchEvent(new PointerEvent('pointerdown', { clientX: 300, clientY: 300, bubbles: true }));
                    vp.dispatchEvent(new PointerEvent('pointerup', { clientX: 40, clientY: 300, bubbles: true }));
                })()
                """);
            Assert.Equal(0, await page.EvaluateAsync<int>("chordDeskState.layout[0]"));

            // the same swipe on a plain lyric line still turns the page
            await page.EvaluateAsync("""
                (function () {
                    const l = document.querySelector('.sheet-page .sheet-line:not(.sheet-notation)');
                    const vp = document.querySelector('.pages-viewport');
                    l.dispatchEvent(new PointerEvent('pointerdown', { clientX: 300, clientY: 300, bubbles: true }));
                    vp.dispatchEvent(new PointerEvent('pointerup', { clientX: 40, clientY: 300, bubbles: true }));
                })()
                """);
            await page.WaitForFunctionAsync("chordDeskState.layout[0] === 1");
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    [Fact]
    public async Task Chord_grid_transposes_and_marks_up_bars_and_fillers()
    {
        var doc = Doc("Song", "Artist",
            "{start_of_grid: 2x4 Intro}\nIntro | C . G . | x2\n{end_of_grid}\n[C]lyric");
        var page = await OpenReaderAsync(doc, preferredPages: 1, transpose: 2);
        try
        {
            // barred chords transpose and stay clickable chord triggers
            var tokens = await page.EvaluateAsync<string>(
                "JSON.stringify(Array.from(document.querySelectorAll("
                + "'.measure .sheet-grid .chord-trigger')).map(b => b.dataset.chordToken))");
            Assert.Equal("[\"D\",\"A\"]", tokens);
            // bar symbols and beat fillers keep their glyphs
            Assert.True(await page.EvaluateAsync<bool>(
                "Array.from(document.querySelectorAll('.measure .sheet-grid-bar'))"
                + ".some(b => b.textContent === '|')"));
            Assert.Equal(2, await page.EvaluateAsync<int>(
                "document.querySelectorAll('.measure .sheet-grid-fill').length"));
            // lead-in and trailing text stay literal — never transposed
            var literals = await page.EvaluateAsync<string>(
                "JSON.stringify(Array.from(document.querySelectorAll("
                + "'.measure .sheet-grid-token')).map(s => s.textContent))");
            Assert.Equal("[\"Intro\",\"x2\"]", literals);
            Assert.True(await page.EvaluateAsync<int>(
                "document.querySelectorAll('.measure .sheet-grid-measure').length") >= 1);
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    [Fact]
    public async Task Grid_margins_bars_and_repeats_stay_literal_or_transposed_correctly()
    {
        // margin words containing colons and chord-looking text outside the
        // bars stay literal; repeat/volta delimiters keep their glyphs;
        // the closing bar opens no empty trailing measure
        var doc = Doc("Song", "Artist",
            "{start_of_grid}\nCue: A B | C :|: G || D |1 . :|2> . |. then: D~D |\n{end_of_grid}\n[C]x");
        var page = await OpenReaderAsync(doc, preferredPages: 1, transpose: 2);
        try
        {
            var literals = await page.EvaluateAsync<string>(
                "JSON.stringify(Array.from(document.querySelectorAll("
                + "'.measure .sheet-grid-token')).map(s => s.textContent))");
            Assert.Equal("[\"Cue:\",\"A\",\"B\",\"then:\"]", literals);
            var triggers = await page.EvaluateAsync<string>(
                "JSON.stringify(Array.from(document.querySelectorAll("
                + "'.measure .sheet-grid .chord-trigger')).map(b => b.dataset.chordToken))");
            Assert.Equal("[\"D\",\"A\",\"E\",\"E\",\"E\"]", triggers); // C G D + D~D atoms
            var bars = await page.EvaluateAsync<string>(
                "JSON.stringify(Array.from(document.querySelectorAll("
                + "'.measure .sheet-grid-bar')).map(s => s.textContent))");
            Assert.Equal("[\"|\",\":|:\",\"||\",\"|1\",\":|2>\",\"|.\",\"|\"]", bars);
            Assert.Equal("sheet-grid-bar", await page.EvaluateAsync<string>(
                "document.querySelector('.measure .sheet-grid-line').lastElementChild.className"));
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    [Fact]
    public async Task Continuous_mode_renders_notation_lines()
    {
        var doc = Doc("Song", "Artist", "{sot}\ne|--0--|\n{eot}\n[C]lyric");
        var page = await OpenReaderAsync(doc, preferredPages: 1, continuous: true);
        try
        {
            Assert.Equal(1, await page.EvaluateAsync<int>(
                "document.querySelectorAll('.sheet-scroll .sheet-tab.sheet-notation').length"));
            Assert.Contains("--0--", await page.EvaluateAsync<string>(
                "document.querySelector('.sheet-scroll .sheet-tab').textContent"));
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    [Fact]
    public async Task Styled_comments_render_distinct_classes()
    {
        var doc = Doc("Song", "Artist",
            "{comment: plain}\n{comment_italic: ital}\n{comment_box: boxed}\n"
            + "{highlight: hl}\n{cb: stays plain}\n[C]x");
        var page = await OpenReaderAsync(doc, preferredPages: 1);
        try
        {
            Assert.Equal(1, await page.EvaluateAsync<int>(
                "document.querySelectorAll('.measure .sheet-line.comment.comment-italic').length"));
            Assert.Equal(1, await page.EvaluateAsync<int>(
                "document.querySelectorAll('.measure .sheet-line.comment.comment-box').length"));
            Assert.Equal(1, await page.EvaluateAsync<int>(
                "document.querySelectorAll('.measure .sheet-line.comment.comment-highlight').length"));
            // {comment:} and legacy {cb:} keep the plain mapping
            Assert.Equal(2, await page.EvaluateAsync<int>(
                "document.querySelectorAll('.measure .sheet-line.comment"
                + ":not(.comment-italic):not(.comment-box):not(.comment-highlight)').length"));
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    [Fact]
    public async Task Subtitle_renders_in_the_header()
    {
        var doc = new SongDocument(Guid.NewGuid(),
            new SongMetadata { Title = "Song", Artist = "Artist", Subtitle = "Second line" },
            "[C]lyric", Array.Empty<string>());
        var page = await OpenReaderAsync(doc, preferredPages: 1);
        try
        {
            Assert.Equal("Second line", await page.EvaluateAsync<string>(
                "document.querySelector('.measure .sheet-subtitle').textContent"));
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    [Fact]
    public void Print_html_renders_notation_and_stays_light()
    {
        var doc = Doc("Song", "Artist",
            "{start_of_tab}\ne|--0--|\n{end_of_tab}\n"
            + "{start_of_grid}\n| C . G . |\n{end_of_grid}\n"
            + "{comment_box: boxed}\n[C]lyric");
        var snapshot = new SongSnapshot(doc, "song.cho", "rev1");
        var request = new PrintRequest(snapshot, Transpose: 2, CapoOverride: null, PreferFlats: false, ReturnPath: null);

        var html = PrintHtmlBuilder.Build(request, useReaderSettings: true);

        Assert.Contains("sheet-tab sheet-notation", html);
        Assert.Contains("e|--0--|", html);        // literal, never re-anchored
        Assert.Contains("sheet-grid-measure", html);
        Assert.Contains("sheet-grid-bar", html);
        Assert.Contains("<span class=\"ch\">D</span>", html); // grid chord transposed
        Assert.Contains("comment-box", html);
        Assert.Contains("overflow-x: auto", html);            // notation CSS ships in print too
        Assert.Contains("color-scheme: only light", html);    // printed output stays light
    }

    [Fact]
    public async Task Simplify_collapses_inline_and_grid_chords_then_transposes_tab_untouched()
    {
        var doc = Doc("Song", "Artist",
            "{section: Verse}\n[Cmaj7]sing [Am7/G]along\n"
            + "{start_of_grid}\n| Cmaj7 . Am7/G . |\n{end_of_grid}\n"
            + "{start_of_tab}\nE|--0--3--|\n{end_of_tab}");
        var page = await OpenReaderAsync(doc, preferredPages: 1, transpose: 2, simplify: true);
        try
        {
            // inline + grid chords (document order) collapse to the bare
            // root first, then transpose +2 — Cmaj7→D, Am7/G→Bm
            var tokens = await page.EvaluateAsync<string>(
                "JSON.stringify(Array.from(document.querySelectorAll("
                + "'.measure .chord-trigger')).map(b => b.dataset.chordToken))");
            Assert.Equal("[\"D\",\"Bm\",\"D\",\"Bm\"]", tokens);
            // the displayed glyphs match the triggers
            var glyphs = await page.EvaluateAsync<string>(
                "JSON.stringify(Array.from(document.querySelectorAll('.measure .ch'))"
                + ".map(c => c.textContent))");
            Assert.Equal("[\"D\",\"Bm\",\"D\",\"Bm\"]", glyphs);
            // the TAB literal is never re-tokenized — bars and fret text
            // survive simplify AND transpose verbatim
            Assert.Equal("E|--0--3--|", await page.EvaluateAsync<string>(
                "document.querySelector('.measure .sheet-tab.sheet-notation span').textContent"));
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    [Fact]
    public async Task Lowercase_s_strum_row_hides_bars_and_renders_glyphs()
    {
        var doc = Doc("Song", "Artist",
            "{start_of_grid shape=\"1x4\" label=\"Strumming pattern\"}\n"
            + "|s dn . ~up dn~up |\n{end_of_grid}\n[C]la");
        var page = await OpenReaderAsync(doc, preferredPages: 1, continuous: true);
        try
        {
            var row = await page.EvaluateAsync<string>("document.querySelector('.sheet-strum')?.outerHTML ?? ''");
            Assert.Contains("sheet-strum", row);
            Assert.DoesNotContain("sheet-grid-bar", row);       // lowercase s: bars drawn as spacing only
            Assert.Contains("sheet-grid-measure", row);         // measure math survives
            Assert.Contains("sheet-strum-tie", row);            // ~ renders as a spacer, not a literal tilde
            Assert.DoesNotContain(">~<", row);
            var glyphs = await page.EvaluateAsync<string>(
                "JSON.stringify(Array.from(document.querySelectorAll('.sheet-strum .sheet-strum-mark'))"
                + ".map(m => m.textContent))");
            Assert.Equal("[\"↓\",\"↑\",\"↓\",\"↑\"]", glyphs);  // `.` stays a dim filler
            // the counted branch numbers every beat and brackets the pair
            var counts = await page.EvaluateAsync<string>(
                "JSON.stringify(Array.from(document.querySelectorAll('.sheet-strum .sheet-strum-count'))"
                + ".map(c => c.textContent))");
            Assert.Equal("[\"1\",\"&\",\"2\",\"&\",\"3\",\"&\",\"4\",\"&\"]", counts);
            // an offbeat-only stroke (~up) sits in the SECOND slot of its
            // beat — the silent downbeat keeps the alignment, no mark
            var upInOffbeatSlot = await page.EvaluateAsync<bool>(
                "(() => { const slots = document.querySelectorAll("
                + "'.sheet-strum .sheet-strum-beat')[2].querySelectorAll('.sheet-strum-slot');"
                + "return slots[0].querySelector('.sheet-strum-mark') === null"
                + " && slots[1].querySelector('.sheet-strum-mark')?.textContent === '↑'; })()");
            Assert.True(upInOffbeatSlot);
            Assert.Equal(1, await page.EvaluateAsync<int>(
                "document.querySelectorAll('.sheet-strum').length")); // one row, no page duplication
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    [Fact]
    public async Task Counted_strum_counts_restart_each_measure_and_print()
    {
        var doc = Doc("Song", "Artist",
            "{start_of_grid shape=\"2x2\" label=\"Strumming pattern\"}\n"
            + "|s dn up | ~up dn |\n{end_of_grid}");
        var page = await OpenReaderAsync(doc, preferredPages: 1, continuous: true);
        try
        {
            var counts = await page.EvaluateAsync<string>(
                "JSON.stringify(Array.from(document.querySelectorAll('.sheet-strum .sheet-strum-count'))"
                + ".map(c => c.textContent))");
            Assert.Equal("[\"1\",\"&\",\"2\",\"&\",\"1\",\"&\",\"2\",\"&\"]",
                counts); // the numbering restarts inside each measure
            Assert.Equal(2, await page.EvaluateAsync<int>(
                "document.querySelectorAll('.sheet-strum .sheet-strum-measure').length"));
        }
        finally
        {
            await page.CloseAsync();
        }
        // the print sheet reuses the same counted markup
        var snapshot = new SongSnapshot(doc, "song.cho", "rev1", new Dictionary<string, byte[]>());
        var request = new PrintRequest(snapshot, Transpose: 0, CapoOverride: null,
            PreferFlats: false, ReturnPath: null);
        var print = PrintHtmlBuilder.Build(request, useReaderSettings: false);
        Assert.Contains("sheet-strum-count", print);
        Assert.Contains("&amp;", print);
        Assert.Equal(2, print.Split("class=\"sheet-grid-measure sheet-strum-measure\"").Length - 1);
    }

    [Fact]
    public async Task Playing_details_badges_render_bold_in_reader_and_print()
    {
        var doc = new SongDocument(Guid.NewGuid(), new SongMetadata
        {
            Title = "Song", Artist = "Artist",
            Key = "<b>F#m</b>", Capo = 2, Tempo = "120",
        }, "{section: Verse}\n[C]la", Array.Empty<string>());
        var meta = PrintHtmlBuilder.MetaLine(doc.Metadata, 2, 0, includePlayingDetails: false);
        var page = await OpenReaderAsync(doc, preferredPages: 1, continuous: true,
            metaLine: meta, tone: doc.Metadata.Key, capo: 2);
        try
        {
            var details = await page.EvaluateAsync<string>(
                "JSON.stringify(Array.from(document.querySelectorAll('.sheet-playing-detail'))"
                + ".map(d => d.textContent))");
            Assert.Equal("[\"Tone <b>F#m</b>\",\"Capo 2\"]", details);
            // hostile text stays text — no markup is ever parsed back in
            Assert.Equal(0, await page.EvaluateAsync<int>(
                "document.querySelectorAll('.sheet-playing-details b, .sheet-playing-details script').length"));
            // key/capo moved into the badges — the meta line is not duplicated
            var metaText = await page.EvaluateAsync<string>(
                "document.querySelector('.sheet-meta')?.textContent ?? ''");
            Assert.Equal("tempo 120", metaText);
        }
        finally
        {
            await page.CloseAsync();
        }
        var snapshot = new SongSnapshot(doc, "song.cho", "rev1", new Dictionary<string, byte[]>());
        var request = new PrintRequest(snapshot, Transpose: 0, CapoOverride: null,
            PreferFlats: false, ReturnPath: null);
        var print = PrintHtmlBuilder.Build(request, useReaderSettings: false);
        Assert.Contains("<strong class=\"sheet-playing-detail\">Tone &lt;b&gt;F#m&lt;/b&gt;</strong>", print);
        Assert.Contains("<strong class=\"sheet-playing-detail\">Capo 2</strong>", print);
        Assert.Contains("<p class=\"sheet-meta\">tempo 120</p>", print); // key/capo are not duplicated
    }

    [Fact]
    public async Task Uppercase_S_strum_row_keeps_bars_in_reader_and_print()
    {
        var doc = Doc("Song", "Artist",
            "{start_of_grid shape=\"1x4\" label=\"Strumming pattern\"}\n"
            + "|S dn . ~up dn~up |\n{end_of_grid}");
        var page = await OpenReaderAsync(doc, preferredPages: 1, continuous: true);
        try
        {
            var row = await page.EvaluateAsync<string>("document.querySelector('.sheet-strum')?.outerHTML ?? ''");
            Assert.Contains("sheet-strum", row);
            Assert.Contains("sheet-grid-bar", row);   // uppercase S: bars visible
            Assert.DoesNotContain(">S<", row);        // marker itself omitted
        }
        finally
        {
            await page.CloseAsync();
        }
        var snapshot = new SongSnapshot(doc, "song.cho", "rev1", new Dictionary<string, byte[]>());
        var request = new PrintRequest(snapshot, Transpose: 0, CapoOverride: null,
            PreferFlats: false, ReturnPath: null);
        var print = PrintHtmlBuilder.Build(request, useReaderSettings: false);
        Assert.Contains("sheet-strum", print);
        Assert.Contains("sheet-strum-mark", print);
        Assert.Contains("sheet-grid-bar", print);
    }

    [Fact]
    public async Task Strum_marks_survive_transpose_and_simplify_but_chords_still_change()
    {
        var doc = Doc("Song", "Artist",
            "{start_of_grid shape=\"1x4\" label=\"Strumming pattern\"}\n"
            + "|s C dn ~up d+ ux ds x |\n{end_of_grid}");
        var page = await OpenReaderAsync(doc, preferredPages: 1, continuous: true,
            transpose: 2, simplify: true);
        try
        {
            // strum marks keep their direction glyphs at +2 + simplify
            var glyphs = await page.EvaluateAsync<string>(
                "JSON.stringify(Array.from(document.querySelectorAll('.sheet-strum .sheet-strum-mark'))"
                + ".map(m => m.textContent))");
            Assert.Equal("[\"↓\",\"↑\",\"↓+\",\"↑×\",\"↓•\",\"×\"]", glyphs);
            // none of them is a chord trigger — the only trigger is the real chord
            var triggers = await page.EvaluateAsync<int>(
                "document.querySelectorAll('.sheet-strum .chord-trigger').length");
            Assert.Equal(1, triggers);
            // the real chord transposed and carries the trigger token
            var chord = await page.EvaluateAsync<string>(
                "document.querySelector('.sheet-strum .chord-trigger')?.textContent ?? ''");
            Assert.Equal("D", chord); // C +2
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    [Fact]
    public async Task A_plain_d_outside_a_strum_row_stays_a_normal_chord()
    {
        var doc = Doc("Song", "Artist",
            "{start_of_grid shape=\"1x4\"}\n| d . u . |\n{end_of_grid}\n[d]la");
        var page = await OpenReaderAsync(doc, preferredPages: 1, continuous: true,
            transpose: 2);
        try
        {
            Assert.Equal(0, await page.EvaluateAsync<int>(
                "document.querySelectorAll('.sheet-strum, .sheet-strum-mark').length"));
            // without the marker nothing becomes a strum glyph: `d` goes
            // through the ordinary chord path and transposes, `u` is not a
            // chord and stays a literal token
            var tokens = await page.EvaluateAsync<string>(
                "JSON.stringify(Array.from(document.querySelectorAll('.chord-trigger'))"
                + ".map(b => b.dataset.chordToken))");
            Assert.Equal("[\"E\",\"E\"]", tokens); // grid d + inline [d], both +2
            var literals = await page.EvaluateAsync<string>(
                "JSON.stringify(Array.from(document.querySelectorAll('.sheet-grid .sheet-grid-token'))"
                + ".map(t => t.textContent))");
            Assert.Equal("[\"u\"]", literals);
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    /// <summary>
    /// Packing must charge the real inter-block margins (header/section
    /// gaps are layout, not part of any element box) and measure against
    /// the page clone's true content box — a packed page can never push a
    /// lyric's bottom past the clip edge.
    /// </summary>
    [Theory]
    [InlineData(1, 530, 505, 0.95)]
    [InlineData(2, 1030, 490, 1.05)]
    public async Task Packed_pages_never_clip_a_lyric_at_the_bottom(
        int preferred, int width, int height, double fontScale)
    {
        var sb = new StringBuilder();
        sb.Append("{start_of_grid shape=\"1x4\" label=\"Strumming pattern\"}\n")
          .Append("|s dn . ~up dn~up |\n{end_of_grid}\n\n");
        sb.Append("{section: Intro}\n");
        for (var i = 0; i < 10; i++)
            sb.Append("[MI]morning [SI]light on row ").Append(i).Append('\n');
        sb.Append('\n').Append("{section: Verse one}\n");
        for (var i = 0; i < 8; i++)
            sb.Append("[MI]a longer lyric line that wraps across the page ")
              .Append("with several words and a tail ").Append(i).Append('\n');
        sb.Append("{section: Chorus}\n");
        for (var i = 0; i < 9; i++)
            sb.Append("[MI]short ").Append(i).Append('\n');
        sb.Append("{section: Outro}\n");
        for (var i = 0; i < 6; i++)
            sb.Append("[MI]fade [SI]out ").Append(i).Append('\n');

        var doc = Doc("Margin Song", "Some Artist", sb.ToString());
        var page = await OpenReaderAsync(doc, preferredPages: preferred,
            width: width, height: height, fontScale: fontScale);
        try
        {
            await page.WaitForFunctionAsync(
                "window.chordDeskState && chordDeskState.layout");
            Assert.True(await page.EvaluateAsync<int>("chordDeskState.layout[2]") >= 2,
                "fixture should span multiple pages");

            // the page clones replay every source line exactly once, in
            // order (section wrappers may re-clone at a split — lines may
            // not; fixture lines all fit one page so no -pN fragments)
            var srcIds = await page.EvaluateAsync<string>(
                "JSON.stringify(Array.from(document.querySelectorAll('.measure .sheet-line[data-bid]'))"
                + ".map(e => e.getAttribute('data-bid')))");
            var cloneIds = await page.EvaluateAsync<string>(
                "JSON.stringify(Array.from(document.querySelectorAll('.sheet-page .sheet-line[data-bid]'))"
                + ".map(e => e.getAttribute('data-bid')))");
            Assert.Equal(srcIds, cloneIds);

            // every lyric on EVERY page sits fully inside its page's clip
            // edge (overflow is hidden at the padding box — inside the
            // border). Each page is shown alone — in its real slot — one
            // at a time, then the original display states are restored.
            var clipped = await page.EvaluateAsync<int>("""
                (function () {
                    const pages = Array.from(document.querySelectorAll('.sheet-page'));
                    const shown = pages.map(p => p.style.display);
                    let n = 0;
                    try {
                        for (const p of pages) {
                            pages.forEach(q => { q.style.display = q === p ? '' : 'none'; });
                            const edge = p.getBoundingClientRect().bottom
                                - parseFloat(getComputedStyle(p).borderBottomWidth);
                            p.querySelectorAll('.ly').forEach(ly => {
                                if (ly.getBoundingClientRect().bottom > edge + 0.5) n++;
                            });
                        }
                    } finally {
                        pages.forEach((q, i) => { q.style.display = shown[i]; });
                    }
                    return n;
                })()
                """);
            Assert.Equal(0, clipped);
        }
        finally
        {
            await page.CloseAsync();
        }
    }
}
