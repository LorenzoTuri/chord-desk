using Microsoft.Playwright;

namespace ChordDesk.BrowserTests;

/// <summary>
/// Test-only host for the offline score reader: Playwright route interception
/// answers the synthetic origin <c>https://score.chorddesk.invalid/</c> from
/// the real vendored assets under <c>src/ChordDesk.App/Resources/Raw/score</c>,
/// mirroring the allow-list in <c>NativeScoreView</c>. <c>/score.bin</c> is
/// served from a byte array and <c>/__event/*</c> sentinel navigations are
/// recorded then fulfilled with 204 (the host cancels them in the real app).
/// No server is started.
/// </summary>
internal static class ScoreHost
{
    public const string Origin = "https://score.chorddesk.invalid";
    public const string Home = Origin + "/score.html";
    public const string EventPrefix = Origin + "/__event/";

    /// <summary>Route path → vendored file + MIME (mirror of NativeScoreView.s_routes).</summary>
    private static readonly Dictionary<string, (string File, string Mime)> s_assets = new(StringComparer.Ordinal)
    {
        ["/score.html"] = ("score.html", "text/html; charset=utf-8"),
        ["/score.css"] = ("score.css", "text/css; charset=utf-8"),
        ["/score.js"] = ("score.js", "text/javascript; charset=utf-8"),
        ["/alphaTab.min.js"] = ("alphaTab.min.js", "text/javascript; charset=utf-8"),
        ["/font/Bravura.woff2"] = ("font/Bravura.woff2", "font/woff2"),
        ["/font/Bravura.woff"] = ("font/Bravura.woff", "font/woff"),
        ["/font/Bravura.otf"] = ("font/Bravura.otf", "font/otf"),
        ["/soundfont/default.sf3"] = ("soundfont/default.sf3", "application/octet-stream"),
    };

    public static string AssetRoot =>
        Path.Combine(ReaderHost.RepoRoot(), "src", "ChordDesk.App", "Resources", "Raw", "score");

    public static string FixtureDir =>
        Path.Combine(ReaderHost.RepoRoot(), "tests", "ChordDesk.BrowserTests", "Fixtures", "Score");

    /// <summary>Records every request and every /__event/ sentinel while serving the allow-list.</summary>
    public static async Task InstallAsync(IPage page, byte[] scoreBytes, List<string> requests, List<string> events)
    {
        var root = AssetRoot;
        await page.RouteAsync(Origin + "/**", async route =>
        {
            var url = route.Request.Url;
            requests.Add(url);
            var uri = new Uri(url);
            var path = uri.AbsolutePath;

            if (path.StartsWith("/__event/", StringComparison.Ordinal))
            {
                events.Add(path);
                await route.FulfillAsync(new RouteFulfillOptions { Status = 204 });
                return;
            }
            if (path == "/score.bin")
            {
                await route.FulfillAsync(new RouteFulfillOptions
                {
                    Status = 200,
                    ContentType = "application/octet-stream",
                    BodyBytes = scoreBytes,
                });
                return;
            }
            if (s_assets.TryGetValue(path, out var asset))
            {
                var file = Path.Combine(root, asset.File);
                if (!File.Exists(file))
                {
                    await route.FulfillAsync(new RouteFulfillOptions { Status = 404 });
                    return;
                }
                await route.FulfillAsync(new RouteFulfillOptions
                {
                    Status = 200,
                    ContentType = asset.Mime,
                    BodyBytes = await File.ReadAllBytesAsync(file),
                });
                return;
            }
            await route.FulfillAsync(new RouteFulfillOptions { Status = 404 });
        });
    }
}
