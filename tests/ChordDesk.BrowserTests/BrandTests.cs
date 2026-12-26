using Microsoft.Playwright;

namespace ChordDesk.BrowserTests;

/// <summary>
/// Brand + Fluent shell contract: the local mark and icon sprite load and
/// paint, the navigation pane behaves at desktop and phone widths, reader
/// focus removes it without losing the exit control, and the onboarding
/// markup stays within narrow viewports. Fixtures mirror the real
/// MainLayout/Library markup — not live Razor — using only local files.
/// </summary>
public class BrandTests : IClassFixture<BrowserFixture>
{
    private readonly BrowserFixture _fx;
    public BrandTests(BrowserFixture fx) => _fx = fx;

    [Fact]
    public async Task Brand_mark_and_icon_sprite_load_and_decode()
    {
        var dir = ReaderHost.WriteFixture(ReaderHost.ShellPage(ReaderHost.SheetLines(3, 24)));
        var page = await _fx.Browser.NewPageAsync();
        await page.GotoAsync(ReaderHost.FileUri(dir));

        // the wordmark <img> fetched and decoded the SVG
        Assert.True(await page.EvaluateAsync<bool>(
            "document.querySelector('.wordmark img').complete && " +
            "document.querySelector('.wordmark img').naturalWidth > 0"),
            "chorddesk-mark.svg did not decode");

        // every nav icon is real inline geometry with a painted box —
        // painted bounds are the proof: external <use> fragments can fail
        // silently inside the Android WebView
        var boxes = await page.EvaluateAsync<double[][]>(
            """
            Array.from(document.querySelectorAll('.navigation-pane nav .ui-icon')).map(s => {
              const r = s.getBoundingClientRect();
              const g = s.firstElementChild;
              return [r.width, g ? g.getBBox().width : 0];
            })
            """);
        Assert.Equal(4, boxes.Length);
        Assert.All(boxes, b => Assert.True(b[0] > 0 && b[1] > 0, "inline nav icon failed to paint"));
    }

    [Fact]
    public async Task Reader_collapses_the_pane_to_an_icon_rail()
    {
        var dir = ReaderHost.WriteFixture(ReaderHost.ShellPage(ReaderHost.SheetLines(3, 24)));
        var page = await _fx.Browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 900, Height = 700 },
        });
        await page.GotoAsync(ReaderHost.FileUri(dir));

        // :has(.reader-root) compacts the pane to the 56px rail
        var paneWidth = await page.EvaluateAsync<double>(
            "document.querySelector('.navigation-pane').getBoundingClientRect().width");
        Assert.True(paneWidth <= 60, $"reader navigation pane is {paneWidth}px wide, expected the ~56px rail");

        // labels are clipped, not removed — accessible names still resolve
        var names = await page.EvaluateAsync<string[]>(
            "Array.from(document.querySelectorAll('.navigation-pane nav a')).map(a => a.textContent.trim())");
        Assert.Equal(new[] { "Library", "Setlists", "Tools", "Settings" }, names);
    }

    [Fact]
    public async Task Live_mode_removes_the_pane_but_keeps_the_exit()
    {
        var dir = ReaderHost.WriteFixture(ReaderHost.ShellPage(ReaderHost.SheetLines(3, 24), focus: true));
        var page = await _fx.Browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 900, Height = 700 },
        });
        await page.GotoAsync(ReaderHost.FileUri(dir));

        Assert.Equal("none", await page.EvaluateAsync<string>(
            "getComputedStyle(document.querySelector('.navigation-pane')).display"));

        // the live overlay floats at the top-right with the exit + page arrows
        var overlay = await page.EvaluateAsync<double>(
            "document.querySelector('.live-overlay').getBoundingClientRect().width");
        Assert.True(overlay > 0, "live overlay is not visible");
        var exit = await page.EvaluateAsync<double>(
            "document.querySelector('.live-overlay a[aria-label]').getBoundingClientRect().width");
        Assert.True(exit > 0, "Back-to-library control is not visible in live mode");
        var readerLeft = await page.EvaluateAsync<double>(
            "document.querySelector('.reader-root').getBoundingClientRect().left");
        Assert.True(readerLeft < 10, $"reader does not occupy the freed pane space (left edge {readerLeft}px)");
    }

    [Theory]
    [InlineData(320)]
    [InlineData(375)]
    public async Task Onboarding_stays_in_viewport_with_reachable_actions(int width)
    {
        var dir = ReaderHost.WriteFixture(ReaderHost.OnboardingPage());
        var page = await _fx.Browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = width, Height = 700 },
        });
        await page.GotoAsync(ReaderHost.FileUri(dir));

        var docWidth = await page.EvaluateAsync<int>("document.documentElement.scrollWidth");
        Assert.True(docWidth <= width, $"document is {docWidth}px wide in a {width}px viewport");

        // the bottom nav splits into four equal entries — every label's
        // right edge fits, not merely the DOM existing
        var nav = await page.EvaluateAsync<double[]>(
            "Array.from(document.querySelectorAll('.navigation-pane nav a')).map(a => a.getBoundingClientRect().right)");
        Assert.Equal(4, nav.Length);
        Assert.All(nav, right => Assert.True(right <= width + 0.5,
            $"nav item's right edge {right}px exceeds the {width}px viewport"));

        // the nav bar anchors to the bottom edge, below the workspace
        var navTop = await page.EvaluateAsync<double>(
            "document.querySelector('.navigation-pane nav').getBoundingClientRect().top");
        Assert.True(navTop > 700 * 0.7,
            $"bottom nav sits at {navTop}px — expected it pinned near the bottom");

        // all primary actions exist, are visible and are real links
        var actions = await page.EvaluateAsync<double[]>(
            "Array.from(document.querySelectorAll('.hero-actions a')).map(a => a.getBoundingClientRect().width)");
        Assert.Equal(3, actions.Length);
        Assert.All(actions, w => Assert.True(w > 0));
    }

    /// <summary>
    /// Android layout contract: the system status bar takes real space at the
    /// top (simulated 32px inset on the spacer), and the bottom navigation
    /// must still land fully inside the viewport — not pushed down by it.
    /// </summary>
    [Theory]
    [InlineData(320)]
    [InlineData(375)]
    public async Task Bottom_nav_stays_visible_with_a_simulated_top_inset(int width)
    {
        const int height = 700;
        var dir = ReaderHost.WriteFixture(ReaderHost.OnboardingPage());
        var page = await _fx.Browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = width, Height = height },
        });
        await page.GotoAsync(ReaderHost.FileUri(dir));

        // env(safe-area-inset-top) is 0 under Playwright — simulate the
        // Android status bar by forcing the spacer to a real height.
        await page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = ".status-bar-safe-area { height: 32px !important; }",
        });

        var spacer = await page.EvaluateAsync<double>(
            "document.querySelector('.status-bar-safe-area').getBoundingClientRect().height");
        Assert.Equal(32, spacer);

        // the nav bar is pushed down by the inset only as far as the
        // viewport bottom — never past it
        var navBottom = await page.EvaluateAsync<double>(
            "document.querySelector('.navigation-pane nav').getBoundingClientRect().bottom");
        Assert.True(navBottom <= height + 0.5,
            $"nav bottom {navBottom}px is clipped below the {height}px viewport");
        Assert.True(navBottom >= height - 1,
            $"nav bottom {navBottom}px does not reach the viewport bottom — the bar detached");

        // every tab is tappable: full size, on screen, and hit-testable
        var links = await page.EvaluateAsync<double[][]>(
            """
            Array.from(document.querySelectorAll('.navigation-pane nav a')).map(a => {
              const r = a.getBoundingClientRect();
              const hit = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
              return [r.height, r.bottom, hit !== null && a.contains(hit) ? 1 : 0];
            })
            """);
        Assert.Equal(4, links.Length);
        for (var i = 0; i < 4; i++)
        {
            Assert.True(links[i][0] >= 60, $"nav link {i} is {links[i][0]}px tall, expected >= 60");
            Assert.True(links[i][1] <= height + 0.5, $"nav link {i} bottom {links[i][1]}px clipped");
            Assert.True(links[i][2] == 1, $"nav link {i} is not the element hit at its center");
        }

        // no vertical overflow crept in at the root
        var scrollHeight = await page.EvaluateAsync<double>("document.documentElement.scrollHeight");
        Assert.True(scrollHeight <= height + 0.5,
            $"document scrollHeight {scrollHeight}px overflows the {height}px viewport");

        // the inline icons paint at phone width (WebView-safe, no sprite fetch)
        var icons = await page.EvaluateAsync<double[]>(
            "Array.from(document.querySelectorAll('.navigation-pane nav .ui-icon')).map(s => s.getBoundingClientRect().width)");
        Assert.Equal(4, icons.Length);
        Assert.All(icons, w => Assert.True(w >= 18, $"nav icon painted {w}px wide at {width}px"));
    }

    // ---- navigation drawer (logo button → native dialog) ----

    [Fact]
    public async Task Logo_button_opens_drawer_and_close_dismisses_it()
    {
        var dir = ReaderHost.WriteFixture(ReaderHost.DrawerPage());
        var page = await _fx.Browser.NewPageAsync();
        await page.GotoAsync(ReaderHost.FileUri(dir));

        Assert.False(await page.EvaluateAsync<bool>(
            "document.getElementById('app-navigation-drawer').open"));

        await page.ClickAsync(".wordmark");
        Assert.True(await page.EvaluateAsync<bool>(
            "document.getElementById('app-navigation-drawer').open"));

        // drawer icons paint too — same inline geometry as the pane
        var icons = await page.EvaluateAsync<double[]>(
            "Array.from(document.querySelectorAll('#app-navigation-drawer nav .ui-icon')).map(s => s.getBoundingClientRect().width)");
        Assert.Equal(4, icons.Length);
        Assert.All(icons, w => Assert.True(w > 0, "drawer nav icon did not paint"));

        await page.ClickAsync("[data-close-navigation]");
        Assert.False(await page.EvaluateAsync<bool>(
            "document.getElementById('app-navigation-drawer').open"));
    }

    [Fact]
    public async Task Drawer_dismisses_on_escape_and_backdrop()
    {
        var dir = ReaderHost.WriteFixture(ReaderHost.DrawerPage());
        var page = await _fx.Browser.NewPageAsync();
        await page.GotoAsync(ReaderHost.FileUri(dir));

        await page.ClickAsync(".wordmark");
        await page.Keyboard.PressAsync("Escape");
        Assert.False(await page.EvaluateAsync<bool>(
            "document.getElementById('app-navigation-drawer').open"));

        // backdrop: the drawer is left-docked — a point well right of its box
        await page.ClickAsync(".wordmark");
        var width = await page.EvaluateAsync<double>(
            "document.getElementById('app-navigation-drawer').getBoundingClientRect().right");
        await page.Mouse.ClickAsync((float)width + 40, 40);
        Assert.False(await page.EvaluateAsync<bool>(
            "document.getElementById('app-navigation-drawer').open"));

        // a click inside the drawer surface must NOT dismiss it
        await page.ClickAsync(".wordmark");
        var headLeft = await page.EvaluateAsync<double>(
            "document.getElementById('app-navigation-drawer').getBoundingClientRect().left + 8");
        await page.Mouse.ClickAsync((float)headLeft, 40);
        Assert.True(await page.EvaluateAsync<bool>(
            "document.getElementById('app-navigation-drawer').open"),
            "inside click closed the drawer");
    }

    [Fact]
    public async Task Drawer_link_click_closes_and_keeps_default_navigation()
    {
        var dir = ReaderHost.WriteFixture(ReaderHost.DrawerPage());
        var page = await _fx.Browser.NewPageAsync();
        await page.GotoAsync(ReaderHost.FileUri(dir));

        await page.ClickAsync(".wordmark");
        Assert.True(await page.EvaluateAsync<bool>(
            "document.getElementById('app-navigation-drawer').open"));

        // stop this link's navigation at the target (runs before the document
        // delegation) — the delegated handler must still close the dialog
        await page.EvaluateAsync(
            "document.querySelector('#app-navigation-drawer a[href=\"/tools\"]')" +
            ".addEventListener('click', e => e.preventDefault())");
        await page.ClickAsync("#app-navigation-drawer a[href='/tools']");
        Assert.False(await page.EvaluateAsync<bool>(
            "document.getElementById('app-navigation-drawer').open"),
            "delegated handler did not close the drawer on a link click");

        // reopen, then a dispatched click lands on the /setlists link: the
        // delegated handler must close the dialog WITHOUT preventDefault —
        // Blazor's own nav interception (and the editor's nav lock) stays intact
        await page.ClickAsync(".wordmark");
        var result = await page.EvaluateAsync<bool[]>(
            """
            (() => {
              const dlg = document.getElementById('app-navigation-drawer');
              const a = dlg.querySelector('a[href="/setlists"]');
              const ev = new MouseEvent('click', { bubbles: true, cancelable: true });
              a.dispatchEvent(ev);
              return [ev.defaultPrevented, dlg.open];
            })()
            """);
        Assert.False(result[0], "navigation.js prevented the link's default navigation");
        Assert.False(result[1], "drawer stayed open after a link click");
    }

    [Fact]
    public async Task Fluent_preview_screenshots()
    {
        var outDir = Path.Combine(ReaderHost.RepoRoot(), "artifacts", "fluent-preview");
        Directory.CreateDirectory(outDir);

        var heroDir = ReaderHost.WriteFixture(ReaderHost.OnboardingPage());
        var hero = await _fx.Browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 900, Height = 640 },
        });
        await hero.GotoAsync(ReaderHost.FileUri(heroDir));
        await hero.ScreenshotAsync(new PageScreenshotOptions
        {
            Path = Path.Combine(outDir, "library-empty-900.png"),
            FullPage = true,
            Animations = ScreenshotAnimations.Disabled,
        });
        await hero.CloseAsync();

        var listDir = ReaderHost.WriteFixture(ReaderHost.LibraryListPage());
        var list = await _fx.Browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 1280, Height = 800 },
        });
        await list.GotoAsync(ReaderHost.FileUri(listDir));
        await list.ScreenshotAsync(new PageScreenshotOptions
        {
            Path = Path.Combine(outDir, "library-populated-1280.png"),
            FullPage = true,
            Animations = ScreenshotAnimations.Disabled,
        });
        await list.CloseAsync();

        var shellDir = ReaderHost.WriteFixture(ReaderHost.ShellPage(ReaderHost.SheetLines(6, 54)));
        var shell = await _fx.Browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 375, Height = 700 },
        });
        await shell.GotoAsync(ReaderHost.FileUri(shellDir));
        await shell.ScreenshotAsync(new PageScreenshotOptions
        {
            Path = Path.Combine(outDir, "reader-shell-375.png"),
            FullPage = true,
            Animations = ScreenshotAnimations.Disabled,
        });
        await shell.CloseAsync();

        Assert.True(File.Exists(Path.Combine(outDir, "library-empty-900.png")));
        Assert.True(File.Exists(Path.Combine(outDir, "library-populated-1280.png")));
        Assert.True(File.Exists(Path.Combine(outDir, "reader-shell-375.png")));
    }
}
