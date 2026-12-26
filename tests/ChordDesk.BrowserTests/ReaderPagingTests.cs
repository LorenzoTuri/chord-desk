using Microsoft.Playwright;

namespace ChordDesk.BrowserTests;

/// <summary>Shared headless Chromium for the reader fixtures.</summary>
public sealed class BrowserFixture : IAsyncLifetime
{
    public IPlaywright Playwright { get; private set; } = null!;
    public IBrowser Browser { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Playwright = await Microsoft.Playwright.Playwright.CreateAsync();
        Browser = await Playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = true,
            // file:// pages get opaque origins, which blocks external <use>
            // loads — the app serves all assets from one origin, so mirror that.
            Args = new[] { "--allow-file-access-from-files" },
        });
    }

    public async Task DisposeAsync()
    {
        await Browser.DisposeAsync();
        Playwright.Dispose();
    }
}

/// <summary>
/// Measured-paging contract tests, driven through the real reader.js against
/// a static fixture page (see README/plan: "1+2 -> 2+3 -> 3+4", clamps,
/// slot fallback/restoration, anchors, timed advance stop conditions).
/// </summary>
public class ReaderPagingTests : IClassFixture<BrowserFixture>
{
    private readonly BrowserFixture _fx;
    public ReaderPagingTests(BrowserFixture fx) => _fx = fx;

    private async Task<IPage> OpenPagedAsync(string html)
    {
        var dir = ReaderHost.WriteFixture(html);
        var page = await _fx.Browser.NewPageAsync();
        await page.GotoAsync(ReaderHost.FileUri(dir));
        await page.WaitForFunctionAsync("window.__reports.length > 0");
        return page;
    }

    private static Task<string> LastReportAsync(IPage page) =>
        page.EvaluateAsync<string>("window.__reports[window.__reports.length - 1]");

    private static Task<string[]> CallsAsync(IPage page) =>
        page.EvaluateAsync<string[]>("window.__calls");

    // usable height = 172 - 24 (.pages padY) - 40 (.measure padY) - 8 = 100px;
    // 80px lines pack one per page → 4 lines = 4 pages.
    private static string FourPageFixture(int preferred = 2, int width = 1000, int height = 172) =>
        ReaderHost.PagedPage(preferred, width, height, ReaderHost.SheetLines(4, 80));

    [Fact]
    public async Task Four_pages_in_two_slots_advance_reverse_and_clamp()
    {
        var page = await OpenPagedAsync(FourPageFixture());
        Assert.Equal("0|2|4", await LastReportAsync(page));

        await page.EvaluateAsync("window.chordDesk.step(1)");
        Assert.Equal("1|2|4", await LastReportAsync(page)); // pages 2+3 shown

        await page.EvaluateAsync("window.chordDesk.step(1)");
        Assert.Equal("2|2|4", await LastReportAsync(page)); // pages 3+4 shown

        // clamp: start can't pass total - visible
        Assert.False(await page.EvaluateAsync<bool>("window.chordDesk.step(1)"));
        Assert.Equal("2|2|4", await LastReportAsync(page));

        await page.EvaluateAsync("window.chordDesk.step(-1)");
        Assert.Equal("1|2|4", await LastReportAsync(page));
        await page.EvaluateAsync("window.chordDesk.step(-1)");
        Assert.Equal("0|2|4", await LastReportAsync(page));
        Assert.False(await page.EvaluateAsync<bool>("window.chordDesk.step(-1)"));
    }

    [Fact]
    public async Task One_and_three_slots_by_preference()
    {
        var page = await OpenPagedAsync(FourPageFixture(preferred: 1));
        Assert.Equal("0|1|4", await LastReportAsync(page));

        var wide = await OpenPagedAsync(FourPageFixture(preferred: 3, width: 1500));
        Assert.Equal("0|3|4", await LastReportAsync(wide));
    }

    [Fact]
    public async Task Narrow_width_drops_a_slot_and_widening_restores_it()
    {
        var page = await OpenPagedAsync(FourPageFixture());
        Assert.Equal("0|2|4", await LastReportAsync(page));

        await page.EvaluateAsync("document.getElementById('vp').style.width = '500px'");
        await page.WaitForFunctionAsync("window.__reports[window.__reports.length - 1] === '0|1|4'");

        await page.EvaluateAsync("document.getElementById('vp').style.width = '1000px'");
        await page.WaitForFunctionAsync("window.__reports[window.__reports.length - 1] === '0|2|4'");
    }

    [Fact]
    public async Task Anchor_survives_repagination()
    {
        var page = await OpenPagedAsync(FourPageFixture());
        await page.EvaluateAsync("window.chordDesk.step(1)");
        await page.EvaluateAsync("window.chordDesk.step(1)");
        Assert.Equal("2|2|4", await LastReportAsync(page)); // anchored on page 3 (bid l2)

        // force a repagination (font-load class of recalc)
        await page.EvaluateAsync("window.chordDesk.repaginate()");
        var start = await LastReportAsync(page);
        Assert.Equal("2|2|4", start);

        // the visible page still leads with the same anchor block — the first
        // packed line, not the section wrapper clone that carries its own bid
        var firstVisibleBid = await page.EvaluateAsync<string>(
            "Array.from(document.querySelectorAll('.sheet-page')).find(p => p.style.display !== 'none').querySelector('.sheet-line').getAttribute('data-bid')");
        Assert.Equal("l2", firstVisibleBid);
    }

    [Fact]
    public async Task Swipe_left_advances_one_page()
    {
        var page = await OpenPagedAsync(FourPageFixture());
        await page.Mouse.MoveAsync(800, 80);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(700, 80);
        await page.Mouse.UpAsync();
        Assert.Equal("1|2|4", await LastReportAsync(page));
    }

    [Fact]
    public async Task Timed_advance_stops_at_end_and_on_manual_gesture()
    {
        var page = await OpenPagedAsync(FourPageFixture());

        // timed advance runs to the end then reports AutoScrollStopped
        await page.EvaluateAsync("window.chordDesk.startPagedAuto(30)");
        await page.WaitForFunctionAsync(
            "window.__calls.some(c => c === 'AutoScrollStopped:')",
            options: new PageWaitForFunctionOptions { Timeout = 5000 });
        Assert.Equal("2|2|4", await LastReportAsync(page));

        // Dispatch the gesture before yielding to the timer: at the last
        // page the very first tick would otherwise stop the second run.
        await page.EvaluateAsync("""
            () => {
                const viewport = document.querySelector('.pages-viewport');
                window.chordDesk.startPagedAuto(30);
                viewport.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true }));
            }
            """);
        await page.WaitForFunctionAsync(
            "window.__calls.filter(c => c === 'ManualGesture:').length > 0",
            options: new PageWaitForFunctionOptions { Timeout = 5000 });
        Assert.Equal("2|2|4", await LastReportAsync(page)); // no further advance
    }

    [Fact]
    public async Task Oversized_line_still_paginates()
    {
        var page = await OpenPagedAsync(ReaderHost.PagedPage(2, 1000, 172, ReaderHost.TallLine(30)));
        var report = await LastReportAsync(page);
        var parts = report.Split('|');
        Assert.True(int.Parse(parts[2]) > 1, $"expected multiple pages, got {report}");
        Assert.True(await page.EvaluateAsync<int>("document.querySelectorAll('.sheet-page').length") > 0);
    }
}
