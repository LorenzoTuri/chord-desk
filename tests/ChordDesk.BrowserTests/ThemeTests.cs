using Microsoft.Playwright;

namespace ChordDesk.BrowserTests;

/// <summary>
/// Theme contract through the real shared stylesheets on the static shell
/// fixture (mirrors MainLayout + the reader action row — not live Razor):
/// dark navy shell, light readable sheet, and no horizontal overflow at
/// phone width.
/// </summary>
public class ThemeTests : IClassFixture<BrowserFixture>
{
    private readonly BrowserFixture _fx;
    public ThemeTests(BrowserFixture fx) => _fx = fx;

    private static Task<string> Computed(IPage page, string selector, string prop) =>
        page.EvaluateAsync<string>(
            $"getComputedStyle(document.querySelector('{selector}')).{prop}");

    [Fact]
    public async Task Shell_is_dark_slate_while_the_sheet_stays_light()
    {
        var dir = ReaderHost.WriteFixture(ReaderHost.ShellPage(ReaderHost.SheetLines(3, 24)));
        var page = await _fx.Browser.NewPageAsync();
        await page.GotoAsync(ReaderHost.FileUri(dir));

        // theme tokens: --app-bg #202329, --sheet-bg #fcfdff,
        // --sheet-ink #142338, --sheet-chord #205a9a
        Assert.Equal("rgb(32, 35, 41)", await Computed(page, "body", "backgroundColor"));
        Assert.Equal("rgb(252, 253, 255)", await Computed(page, ".sheet-page", "backgroundColor"));
        Assert.Equal("rgb(20, 35, 56)", await Computed(page, ".sheet", "color"));
        Assert.Equal("rgb(32, 90, 154)", await Computed(page, ".cu .ch", "color"));

        // sheet text must stay high-contrast on its light surface (WCAG AAA)
        Assert.True(ContrastRatio(20, 35, 56, 252, 253, 255) >= 7.0,
            "sheet ink on the light sheet surface fails the AAA contrast floor");
    }

    [Fact]
    public async Task Phone_width_page_has_no_horizontal_overflow()
    {
        var dir = ReaderHost.WriteFixture(ReaderHost.ShellPage(ReaderHost.SheetLines(3, 24)));
        var page = await _fx.Browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 375, Height = 700 },
        });
        await page.GotoAsync(ReaderHost.FileUri(dir));

        var docWidth = await page.EvaluateAsync<int>("document.documentElement.scrollWidth");
        var viewWidth = await page.EvaluateAsync<int>("window.innerWidth");
        Assert.True(docWidth <= viewWidth,
            $"document is {docWidth}px wide in a {viewWidth}px viewport");
    }

    private static double ContrastRatio(int r1, int g1, int b1, int r2, int g2, int b2)
    {
        var (hi, lo) = (RelLuminance(r1, g1, b1), RelLuminance(r2, g2, b2));
        if (lo > hi)
            (hi, lo) = (lo, hi);
        return (hi + 0.05) / (lo + 0.05);
    }

    private static double RelLuminance(int r, int g, int b)
    {
        static double F(int c)
        {
            var s = c / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * F(r) + 0.7152 * F(g) + 0.0722 * F(b);
    }
}
