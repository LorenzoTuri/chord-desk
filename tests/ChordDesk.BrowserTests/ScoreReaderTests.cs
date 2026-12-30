using Microsoft.Playwright;

namespace ChordDesk.BrowserTests;

/// <summary>
/// Offline score reader contract tests: the real vendored score.html/css/js +
/// alphaTab bundle served over the synthetic origin via route interception
/// (mirrors the NativeScoreView allow-list — no server, no network).
/// Probing is selector/event based only: the strict CSP deliberately blocks
/// Playwright's eval string path, the same way it blocks injected page code.
/// </summary>
public class ScoreReaderTests : IClassFixture<BrowserFixture>
{
    private readonly BrowserFixture _fx;
    public ScoreReaderTests(BrowserFixture fx) => _fx = fx;

    private async Task<(IPage Page, List<string> Requests, List<string> Events, List<string> ConsoleErrors)>
        OpenAsync(string fixtureName)
    {
        var bytes = await File.ReadAllBytesAsync(Path.Combine(ScoreHost.FixtureDir, fixtureName));
        var page = await _fx.Browser.NewPageAsync();
        var requests = new List<string>();
        var events = new List<string>();
        var consoleErrors = new List<string>();
        page.Console += (_, m) => consoleErrors.Add($"{m.Type}: {m.Text}");
        page.PageError += (_, e) => consoleErrors.Add("pageerror: " + e);
        await ScoreHost.InstallAsync(page, bytes, requests, events);
        // DOMContentLoaded only: the page's 'load' handler fires sentinel
        // navigations that cancel themselves, which confuses 'load' tracking.
        await page.GotoAsync(ScoreHost.Home, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        return (page, requests, events, consoleErrors);
    }

    private static async Task WaitForEventsAsync(IPage page, List<string> events, string name, int count = 1, int seconds = 30, List<string>? requests = null, List<string>? errors = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (events.Count(e => e == name) >= count) return;
            await page.WaitForTimeoutAsync(100);
        }
        Assert.Fail($"Timed out waiting for event '{name}' x{count}; got: {string.Join(", ", events)}\n" +
                    $"requests: {string.Join(", ", requests ?? new List<string>())}\n" +
                    $"console: {string.Join(" | ", errors ?? new List<string>())}");
    }

    [Theory]
    [InlineData("fixture.gp")]
    [InlineData("fixture.musicxml")]
    public async Task Score_renders_offline_and_toolbar_controls_work(string fixture)
    {
        var (page, requests, events, consoleErrors) = await OpenAsync(fixture);
        await WaitForEventsAsync(page, events, "/__event/score-loaded", requests: requests, errors: consoleErrors);

        // Rendered surface exists (alphaTab draws an .at-surface SVG/canvas under #at).
        Assert.True(await page.Locator("#at .at-surface").CountAsync() > 0, "alphaTab rendered no score surface");

        // Track selector populated from the loaded score.
        Assert.True(await page.Locator("#track option").CountAsync() >= 1);
        Assert.True(await page.Locator("#track").IsEnabledAsync());

        // Notation switch re-renders (another 'rendered' event after the initial ones).
        var renderedBefore = events.Count(e => e == "/__event/rendered");
        await page.SelectOptionAsync("#notation", "Score");
        await WaitForEventsAsync(page, events, "/__event/rendered", renderedBefore + 1);

        // Horizontal layout switch re-renders too.
        renderedBefore = events.Count(e => e == "/__event/rendered");
        await page.SelectOptionAsync("#layout", "Horizontal");
        await WaitForEventsAsync(page, events, "/__event/rendered", renderedBefore + 1);
        await page.SelectOptionAsync("#layout", "Page");

        // Zoom and speed controls update.
        await page.ClickAsync("#zoom-in");
        Assert.Equal("125%", await page.Locator("#zoom-label").TextContentAsync());
        await page.SelectOptionAsync("#speed", "0.5");

        // No errors surfaced, no CSP violations, every request same-origin.
        Assert.Equal(0, await page.Locator("#status.error").CountAsync());
        Assert.DoesNotContain(consoleErrors, m => m.Contains("Content Security Policy"));
        Assert.All(requests, u => Assert.StartsWith(ScoreHost.Origin + "/", u));
        Assert.Contains(requests, u => u.EndsWith("/score.bin", StringComparison.Ordinal));
        Assert.DoesNotContain(events, e => e.StartsWith("/__event/error/", StringComparison.Ordinal));

        await page.CloseAsync();
    }

    [Fact]
    public async Task Play_pause_reports_state_and_shows_cursor()
    {
        var (page, _, events, _) = await OpenAsync("fixture.gp");
        await WaitForEventsAsync(page, events, "/__event/score-loaded");

        // Wait until playback is possible (player + soundfont + midi ready).
        await page.Locator("#play:not([disabled])").WaitForAsync(
            new LocatorWaitForOptions { Timeout = 60000 });

        await page.ClickAsync("#play");
        await page.Locator("#play", new PageLocatorOptions { HasTextString = "Pause" }).WaitForAsync(
            new LocatorWaitForOptions { Timeout = 30000 });
        await WaitForEventsAsync(page, events, "/__event/player-state/1");

        // The animated beat cursor element appears while playing.
        await page.WaitForSelectorAsync(".at-cursor-beat", new PageWaitForSelectorOptions { Timeout = 15000 });

        // Click again to pause (same api.pause() path the native bridge calls).
        await page.ClickAsync("#play");
        await page.Locator("#play", new PageLocatorOptions { HasTextString = "Play" }).WaitForAsync(
            new LocatorWaitForOptions { Timeout = 15000 });
        await WaitForEventsAsync(page, events, "/__event/player-state/0", 1);

        await page.CloseAsync();
    }
}
