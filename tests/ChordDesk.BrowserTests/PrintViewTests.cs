using Microsoft.Playwright;

namespace ChordDesk.BrowserTests;

/// <summary>
/// Print-layout check: the shared print stylesheet must hide every
/// toolbar/control — including the Fluent navigation pane — and each lyric
/// renders exactly once. The fixture DOM mirrors what MainLayout +
/// PrintSheet.razor emit: navigation-pane aside plus app-body content.
/// </summary>
public class PrintViewTests : IClassFixture<BrowserFixture>
{
    private readonly BrowserFixture _fx;
    public PrintViewTests(BrowserFixture fx) => _fx = fx;

    private static readonly string PrintFixture = """
        <!DOCTYPE html><html><head><meta charset="utf-8">__HEAD__</head><body>
        <div id="app"><div class="app-shell">
        <aside class="navigation-pane">
            <a class="wordmark" href="/"><img alt="" width="30" height="30" src="brand/chorddesk-mark.svg" /><span class="app-name">ChordDesk</span></a>
            <nav aria-label="Main">
                <a href="/" class="active"><svg class="ui-icon" aria-hidden="true"><use href="brand/ui-icons.svg#library" /></svg><span>Library</span></a>
                <a href="/settings" class="nav-end"><svg class="ui-icon" aria-hidden="true"><use href="brand/ui-icons.svg#settings" /></svg><span>Settings</span></a>
            </nav>
        </aside>
        <div class="app-body">
        <div class="print-toolbar">
            <button class="action-button">Print…</button>
            <label class="toggle-field"><input type="checkbox"> Include current transpose/capo</label>
        </div>
        <div class="print-wrap"><div class="sheet print">
            <header class="sheet-header"><h1 class="sheet-title">Fixture Song</h1><p class="sheet-artist">Fixture Artist</p></header>
            <section class="sheet-section" data-bid="s0">
                <h3 class="section-title" data-bid="s0-h">Verse</h3>
                <div class="sheet-line" data-bid="l0"><span class="cu"><span class="ch">C</span><span class="ly">first lyric</span></span><span class="cu"><span class="ch">G</span><span class="ly"> second</span></span></div>
                <div class="sheet-line" data-bid="l1"><span class="cu"><span class="ch">Am</span><span class="ly">third lyric</span></span></div>
                <div class="sheet-line" data-bid="l2"><span class="cu"><span class="ch">F</span><span class="ly">last lyric</span></span></div>
            </section>
        </div></div>
        </div></div></div>
        </body></html>
        """.Replace("__HEAD__", ReaderHost.HeadLinks);

    [Fact]
    public async Task Print_media_hides_controls_and_renders_every_lyric_once()
    {
        var dir = ReaderHost.WriteFixture(PrintFixture);
        var page = await _fx.Browser.NewPageAsync();
        await page.GotoAsync(ReaderHost.FileUri(dir));

        // on screen the navigation pane is visible
        Assert.NotEqual("none", await page.EvaluateAsync<string>(
            "getComputedStyle(document.querySelector('.navigation-pane')).display"));

        await page.EmulateMediaAsync(new PageEmulateMediaOptions { Media = Media.Print });

        // navigation + controls are excluded from print output, even though
        // the pane is a grid item inside the app shell
        foreach (var sel in new[] { ".navigation-pane", ".print-toolbar" })
        {
            Assert.Equal("none", await page.EvaluateAsync<string>(
                $"getComputedStyle(document.querySelector('{sel}')).display"));
        }

        // display isn't inherited — confirm the links are actually invisible
        // (their ancestor was removed from the box tree)
        Assert.False(await page.IsVisibleAsync(".navigation-pane nav a"),
            "nav links are still visible in print media");

        // the released shell no longer forces a two-column grid on the page
        Assert.Equal("block", await page.EvaluateAsync<string>(
            "getComputedStyle(document.querySelector('.app-shell')).display"));

        // no interactive chord controls ever reach print output
        Assert.Equal(0, await page.EvaluateAsync<int>(
            "document.querySelectorAll('.chord-trigger, [data-chord-token]').length"));

        // every lyric unit still renders, exactly once
        Assert.Equal(4, await page.EvaluateAsync<int>("document.querySelectorAll('.sheet .ly').length"));
        var texts = await page.EvaluateAsync<string[]>(
            "Array.from(document.querySelectorAll('.sheet .ly')).map(e => e.textContent)");
        Assert.Equal(new[] { "first lyric", " second", "third lyric", "last lyric" }, texts);

        // the selected chord spelling is the rendered .ch text
        var chords = await page.EvaluateAsync<string[]>(
            "Array.from(document.querySelectorAll('.sheet .ch')).map(e => e.textContent)");
        Assert.Equal(new[] { "C", "G", "Am", "F" }, chords);
    }
}
