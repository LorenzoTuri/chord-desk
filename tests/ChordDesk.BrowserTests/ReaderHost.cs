using System.Text;
using ChordDesk.App.Native.Sheets;

namespace ChordDesk.BrowserTests;

/// <summary>
/// Test-only host: a static HTML page built from the app's embedded
/// pagination script (<see cref="ReaderEngine.Script"/>) plus the test-only
/// HTML + CSS/JS fixtures under <c>Fixtures/Web</c>, driven with a fake
/// DotNet ref. No server, no Blazor.
/// </summary>
internal static class ReaderHost
{
    /// <summary>Directory must outlive the page; dispose via Directory.Delete in test teardown.</summary>
    public static string WriteFixture(string html)
    {
        var dir = Path.Combine(Path.GetTempPath(), "chorddesk-browsertest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var assets = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Web");
        foreach (var asset in Directory.EnumerateFiles(assets, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(dir, Path.GetRelativePath(assets, asset));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(asset, target);
        }
        File.WriteAllText(Path.Combine(dir, "reader.js"), ReaderEngine.Script);
        File.WriteAllText(Path.Combine(dir, "index.html"), html);
        return dir;
    }

    public static string FileUri(string dir) => new Uri(Path.Combine(dir, "index.html")).AbsoluteUri;

    /// <summary>Repo root — lets tests drop evidence (screenshots) under artifacts/.</summary>
    public static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "ChordDesk.slnx")))
            d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("Repo root (ChordDesk.slnx) not found.");
    }

    public const string HeadLinks =
        """<link rel="stylesheet" href="theme.css"><link rel="stylesheet" href="app.css"><link rel="stylesheet" href="studio.css"><link rel="stylesheet" href="reader.css">""";

    /// <summary>Reader DOM contract: viewport owns .pages (JS fills it) + hidden .measure source sheet.</summary>
    public static string PagedPage(int preferred, int viewportWidth, int viewportHeight, string sheetHtml)
    {
        var sb = new StringBuilder();
        sb.Append($"<!DOCTYPE html><html><head><meta charset=\"utf-8\">{HeadLinks}</head><body>");
        // body is a flex column now — keep .pages-viewport's flex:1 inert
        // inside a plain block so the inline height still sizes the viewport
        sb.Append("<div>");
        sb.Append($"""<div class="pages-viewport" id="vp" tabindex="0" style="width:{viewportWidth}px;height:{viewportHeight}px">""");
        sb.Append("""<div class="pages"></div>""");
        sb.Append($"""<div class="measure"><div class="sheet">{sheetHtml}</div></div>""");
        sb.Append("</div></div>");
        sb.Append($$"""
            <script src="reader.js"></script>
            <script>
              window.__reports = [];
              window.__calls = [];
              const fakeDotNet = {
                invokeMethodAsync: (name, ...args) => {
                  window.__calls.push(name + ':' + args.join(','));
                  if (name === 'OnLayout') window.__reports.push(args.join('|'));
                  return Promise.resolve();
                }
              };
              window.chordDesk.init(fakeDotNet, {{preferred}});
              window.chordDesk.attach(document.getElementById('vp'));
            </script></body></html>
            """);
        return sb.ToString();
    }

    /// <summary>n lines, each lineHeight px tall, inside one section — deterministic page packing.</summary>
    public static string SheetLines(int count, int lineHeight)
    {
        var sb = new StringBuilder();
        sb.Append("""<section class="sheet-section" data-bid="s0">""");
        for (var i = 0; i < count; i++)
        {
            sb.Append($"""
                <div class="sheet-line" data-bid="l{i}" style="height:{lineHeight}px"><span class="cu"><span class="ch">C</span><span class="ly">line {i}</span></span></div>
                """);
        }
        sb.Append("</section>");
        return sb.ToString();
    }

    /// <summary>Sections with headings: s{id} + {id}-h anchors like SheetView emits.</summary>
    public static string SheetSections(int sections, int linesEach, int lineHeight)
    {
        var sb = new StringBuilder();
        for (var s = 0; s < sections; s++)
        {
            sb.Append($"""<section class="sheet-section" data-bid="s{s}"><h3 class="section-title" data-bid="s{s}-h">Section {s + 1}</h3>""");
            for (var i = 0; i < linesEach; i++)
            {
                sb.Append($"""
                    <div class="sheet-line" data-bid="s{s}l{i}" style="height:{lineHeight}px"><span class="cu"><span class="ch">C</span><span class="ly">s{s} line {i}</span></span></div>
                    """);
            }
            sb.Append("</section>");
        }
        return sb.ToString();
    }

    /// <summary>Continuous-mode fixture: scrollable sheet + attachScroller.</summary>
    public static string ContinuousPage(string sheetHtml, int height = 300)
    {
        var sb = new StringBuilder();
        sb.Append($"<!DOCTYPE html><html><head><meta charset=\"utf-8\">{HeadLinks}</head><body>");
        // same reason as PagedPage: keep .sheet-scroll's flex:1 inert in a block
        sb.Append("<div>");
        sb.Append($"""<div class="sheet-scroll" id="sc" style="height:{height}px;overflow-y:auto"><div class="sheet">{sheetHtml}</div></div>""");
        sb.Append("</div>");
        sb.Append("""
            <script src="reader.js"></script>
            <script>
              window.__reports = [];
              window.__calls = [];
              const fakeDotNet = {
                invokeMethodAsync: (name, ...args) => {
                  window.__calls.push(name + ':' + args.join(','));
                  if (name === 'OnLayout') window.__reports.push(args.join('|'));
                  return Promise.resolve();
                }
              };
              window.chordDesk.init(fakeDotNet, 2);
              window.chordDesk.attachScroller(document.getElementById('sc'));
            </script></body></html>
            """);
        return sb.ToString();
    }

    /// <summary>Chord+lyric lines where chords carry SheetView's interactive
    /// chord-trigger button markup (displayed token on data-chord-token).</summary>
    public static string InteractiveSheet(int lines, int lineHeight, params string[] chords)
    {
        var sb = new StringBuilder();
        sb.Append("""<section class="sheet-section" data-bid="s0">""");
        for (var i = 0; i < lines; i++)
        {
            sb.Append($"""<div class="sheet-line" data-bid="l{i}" style="height:{lineHeight}px">""");
            foreach (var chord in chords)
                sb.Append($"""<span class="cu"><button type="button" class="ch chord-trigger" data-chord-token="{chord}" aria-label="Chord diagram for {chord}">{chord}</button><span class="ly">line {i} </span></span>""");
            sb.Append("</div>");
        }
        sb.Append("</section>");
        return sb.ToString();
    }

    /// <summary>Chord-only line mirroring SheetView's chip output (no .ly).</summary>
    public static string ChordOnlyLine(params string[] chords)
    {
        var sb = new StringBuilder("""<div class="sheet-line chord-only" data-bid="co">""");
        foreach (var chord in chords)
            sb.Append($"""<span class="cu"><span class="ch">{chord}</span></span>""");
        sb.Append("</div>");
        return sb.ToString();
    }

    /// <summary>One over-tall line that must be split by unit rows (many wrapped .cu units).</summary>
    public static string TallLine(int units)
    {
        var sb = new StringBuilder();
        sb.Append("""<section class="sheet-section" data-bid="s0">""");
        sb.Append("""<div class="sheet-line" data-bid="big">""");
        for (var i = 0; i < units; i++)
        {
            sb.Append($"""
                <span class="cu" style="width:120px;height:80px"><span class="ch">C{i}</span><span class="ly">word{i}</span></span>
                """);
        }
        sb.Append("</div></section>");
        return sb.ToString();
    }

    /// <summary>Bare chord-dialog fixture: the real openDialog helper wires
    /// Escape + backdrop dismissal against a fake DotNet ref.</summary>
    public static string DialogPage()
    {
        var sb = new StringBuilder();
        sb.Append($$"""
            <!DOCTYPE html><html><head><meta charset="utf-8">{{HeadLinks}}</head><body>
            <dialog class="chord-dialog" id="dlg"><div class="chord-dialog-head"><strong>Am</strong></div><p id="inside">diagram body</p></dialog>
            <script src="reader.js"></script>
            <script>
              window.__calls = [];
              const fakeDotNet = {
                invokeMethodAsync: (name, ...args) => {
                  window.__calls.push(name + ':' + args.join(','));
                  return Promise.resolve();
                }
              };
              window.chordDesk.init(fakeDotNet, 2);
              window.chordDesk.openDialog(document.getElementById('dlg'));
            </script></body></html>
            """);
        return sb.ToString();
    }

    /// <summary>
    /// The Fluent navigation pane shared by the shell fixtures — the same
    /// markup MainLayout emits: linked wordmark plus nav, Settings pinned to
    /// the bottom via nav-end.
    /// </summary>
    // Navigation icons are inlined by UiIcon (external sprite fragments can
    // fail inside the Android WebView) — mirrors the emitted geometry.
    private const string IconLibrary = """<svg class="ui-icon" aria-hidden="true" focusable="false" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M4 5.5c2.7-1.4 5.3-1.4 8 .3v12.6c-2.7-1.7-5.3-1.7-8-.3z" /><path d="M20 5.5c-2.7-1.4-5.3-1.4-8 .3v12.6c2.7-1.7 5.3-1.7 8-.3z" /></svg>""";
    private const string IconSetlists = """<svg class="ui-icon" aria-hidden="true" focusable="false" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M9 6h11 M9 12h11 M9 18h11" /><circle cx="4.5" cy="6" r="1" /><circle cx="4.5" cy="12" r="1" /><circle cx="4.5" cy="18" r="1" /></svg>""";
    private const string IconDiagram = """<svg class="ui-icon" aria-hidden="true" focusable="false" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M6.5 3.5v17 M11 3.5v17 M15.5 3.5v17 M20 3.5v17" /><path d="M4.5 6.5h17 M4.5 11h17 M4.5 15.5h17" /><circle cx="11" cy="8.75" r="1.6" fill="currentColor" stroke="none" /><circle cx="15.5" cy="13.25" r="1.6" fill="currentColor" stroke="none" /></svg>""";
    private const string IconSettings = """<svg class="ui-icon" aria-hidden="true" focusable="false" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="3" /><path d="M12 2.8v2.6 M12 18.6v2.6 M2.8 12h2.6 M18.6 12h2.6 M5.5 5.5l1.8 1.8 M16.7 16.7l1.8 1.8 M18.5 5.5l-1.8 1.8 M7.3 16.7l-1.8 1.8" /></svg>""";

    private const string NavigationPane = $"""
        <aside class="navigation-pane">
            <button type="button" class="wordmark" aria-label="Open navigation menu" aria-haspopup="dialog" aria-controls="app-navigation-drawer" data-open-navigation><img alt="" width="30" height="30" src="brand/chorddesk-mark.svg" /><span class="app-name">ChordDesk</span></button>
            <nav aria-label="Main">
                <a href="/" class="active">{IconLibrary}<span>Library</span></a>
                <a href="/setlists">{IconSetlists}<span>Setlists</span></a>
                <a href="/tools">{IconDiagram}<span>Tools</span></a>
                <a href="/settings" class="nav-end">{IconSettings}<span>Settings</span></a>
            </nav>
        </aside>
        """;

    /// <summary>The drawer dialog MainLayout emits beside .app-shell —
    /// closed (display:none) so it never affects fixture layout.</summary>
    private const string DrawerDialog = $"""
        <dialog class="navigation-drawer" id="app-navigation-drawer" aria-labelledby="app-navigation-heading">
            <div class="drawer-head"><strong id="app-navigation-heading">Menu</strong><button type="button" class="action-button ghost" data-close-navigation autofocus>Close</button></div>
            <nav aria-label="Drawer">
                <a href="/" class="active">{IconLibrary}<span>Library</span></a>
                <a href="/setlists">{IconSetlists}<span>Setlists</span></a>
                <a href="/tools">{IconDiagram}<span>Tools</span></a>
                <a href="/settings" class="nav-end">{IconSettings}<span>Settings</span></a>
            </nav>
        </dialog>
        """;

    /// <summary>
    /// App-shell fixture mirroring MainLayout + the reader action row, so the
    /// real theme/app/reader stylesheets can be checked for shell contrast,
    /// small-viewport overflow, the compact reader rail and focus mode.
    /// Not JS-driven — the sheet-page is static.
    /// </summary>
    public static string ShellPage(string sheetHtml, bool focus = false)
    {
        var controls = focus
            ? """
            <div class="live-overlay">
                <a class="action-button ghost" href="/" aria-label="Back to library">&#9664;</a>
                <button class="action-button" aria-label="Previous page">&#9664;</button>
                <button class="action-button" aria-label="Next page">&#9654;</button>
                <button class="action-button">Exit</button>
            </div>
            """
            : """
            <div class="reader-actions">
                <a class="action-button ghost" href="/" aria-label="Back to library">&#9664;</a>
                <span class="button-group" role="group" aria-label="Pages">
                    <button class="action-button nav-arrow" aria-label="Previous page">&#9664;</button>
                    <button class="action-button nav-arrow" aria-label="Next page">&#9654;</button>
                </span>
                <button class="action-button">Auto</button>
                <button class="action-button">Tools</button>
                <button class="action-button">Live</button>
            </div>
            """;
        var sb = new StringBuilder();
        sb.Append($"""
            <!DOCTYPE html><html><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1.0, viewport-fit=cover">{HeadLinks}</head><body>
            <div id="app"><div class="app-shell">
            {NavigationPane}
            <div class="app-body"><div class="reader-root" data-focus="{(focus ? "true" : "false")}">
            {controls}
            <div class="pages-viewport"><div class="pages"><div class="sheet-page" style="width:340px;height:100%">
            <div class="sheet">{sheetHtml}</div>
            </div></div></div>
            </div></div></div>{DrawerDialog}</div></body></html>
            """);
        return sb.ToString();
    }

    /// <summary>
    /// Navigation-drawer fixture: the real MainLayout structure (pane with the
    /// wordmark button + the dialog) wired by the real navigation.js.
    /// </summary>
    public static string DrawerPage()
    {
        var sb = new StringBuilder();
        sb.Append($"""
            <!DOCTYPE html><html><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1.0, viewport-fit=cover">{HeadLinks}</head><body>
            <div class="status-bar-safe-area"></div>
            <div id="app"><div class="app-shell">
            {NavigationPane}
            <div class="app-body"><div class="page-pad"><div class="workspace"><p>body</p></div></div></div>
            </div>{DrawerDialog}</div>
            <script src="navigation.js"></script></body></html>
            """);
        return sb.ToString();
    }

    /// <summary>
    /// Library empty-state fixture mirroring Library.razor's onboarding panel:
    /// page heading, hero tile (chord-diagram mark on slate) and the three
    /// primary actions — no toolbar/search while the library is empty.
    /// </summary>
    public static string OnboardingPage()
    {
        var sb = new StringBuilder();
        sb.Append($"""
            <!DOCTYPE html><html><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1.0, viewport-fit=cover">{HeadLinks}</head><body>
            <div class="status-bar-safe-area"></div>
            <div id="app"><div class="app-shell">
            {NavigationPane}
            <div class="app-body"><div class="page-pad"><div class="workspace">
            <header class="page-heading"><h1>Library</h1>
            <p class="page-sub">Find a chart, make it yours, or get ready to play.</p></header>
            <section class="library-hero">
                <div class="hero-art" aria-hidden="true"><img src="brand/chorddesk-mark.svg" width="64" height="64" alt="" /></div>
                <div class="hero-copy">
                    <h2>Start your songbook</h2>
                    <p>Charts are plain <code>.cho</code> files in <code>C:/Data/Songs</code> — write one, bring one in, or open the sample to see the format.</p>
                    <div class="hero-actions">
                        <a class="action-button primary" href="/new"><svg class="ui-icon" aria-hidden="true"><use href="brand/ui-icons.svg#plus" /></svg>New chart</a>
                        <a class="action-button" href="/import"><svg class="ui-icon" aria-hidden="true"><use href="brand/ui-icons.svg#import" /></svg>Import a sheet</a>
                        <a class="row-link" href="/new?sample=1">Try a sample chart</a>
                    </div>
                </div>
            </section>
            </div></div></div></div>{DrawerDialog}</div></body></html>
            """);
        return sb.ToString();
    }

    /// <summary>
    /// Populated-library fixture: heading with live count, toolbar and a few
    /// chart rows — used for the desktop Fluent screenshot.
    /// </summary>
    public static string LibraryListPage()
    {
        var sb = new StringBuilder();
        sb.Append($"""
            <!DOCTYPE html><html><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1.0, viewport-fit=cover">{HeadLinks}</head><body>
            <div id="app"><div class="app-shell">
            {NavigationPane}
            <div class="app-body"><div class="page-pad"><div class="workspace library-workspace">
            <header class="page-heading"><h1>Library</h1>
            <p class="page-sub">3 charts — find one, make it yours, or get ready to play.</p></header>
            <div class="library-toolbar">
                <label class="tool-label" for="lib-search">Search</label>
                <input id="lib-search" class="search" placeholder="Title, artist or tag…" />
                <a class="action-button primary" href="/new"><svg class="ui-icon" aria-hidden="true"><use href="brand/ui-icons.svg#plus" /></svg>New chart</a>
                <a class="action-button ghost" href="/import"><svg class="ui-icon" aria-hidden="true"><use href="brand/ui-icons.svg#import" /></svg>Import</a>
                <button class="action-button ghost"><svg class="ui-icon" aria-hidden="true"><use href="brand/ui-icons.svg#refresh" /></svg>Refresh</button>
            </div>
            <ul class="song-list">
                <li class="song-row song-head" aria-hidden="true"><span class="song-open"><span class="song-col-title">Title</span></span><span class="song-cell">Album · Year</span><span class="song-cell">Key · Capo</span><span class="song-cell">Length</span><span class="song-cell">Tags</span><span class="song-cell-end"></span></li>
                <li class="song-row"><a class="song-open" href="/reader/a" aria-label="Open Harvest Moon"><span class="song-title">Harvest Moon</span><span class="song-artist">Neil Young</span></a><span class="song-cell">Harvest Moon · 1992</span><span class="song-cell">D · capo 2</span><span class="song-cell">3:04</span><span class="song-cell song-tags">ballad</span><a class="row-link" href="/edit/a" aria-label="Edit Harvest Moon">Edit</a></li>
                <li class="song-row"><a class="song-open" href="/reader/b" aria-label="Open The Weight"><span class="song-title">The Weight</span><span class="song-artist">The Band</span></a><span class="song-cell">Music from Big Pink · 1968</span><span class="song-cell">A</span><span class="song-cell">4:34</span><span class="song-cell song-tags">americana</span><a class="row-link" href="/edit/b" aria-label="Edit The Weight">Edit</a></li>
                <li class="song-row"><a class="song-open" href="/reader/c" aria-label="Open Ripple"><span class="song-title">Ripple</span><span class="song-artist">Grateful Dead</span></a><span class="song-cell">American Beauty · 1970</span><span class="song-cell">G</span><span class="song-cell">—</span><span class="song-cell song-tags">acoustic, folk</span><a class="row-link" href="/edit/c" aria-label="Edit Ripple">Edit</a></li>
            </ul>
            </div></div></div></div>{DrawerDialog}</div></body></html>
            """);
        return sb.ToString();
    }
}
