using System.Globalization;
using System.Text;
using ChordDesk.App.Features.Printing;
using ChordDesk.App.Features.Settings;
using ChordDesk.App.Features.Sheets;
using ChordDesk.Core.Songs;

namespace ChordDesk.App.Native.Sheets;

/// <summary>
/// Document builder for the native chart WebView: the production reader.js
/// engine (embedded as <c>ChordDesk.Reader.js</c>), the same sheet markup
/// <see cref="PrintHtmlBuilder.RenderSheet"/> emits, a locked-down CSP and a
/// small adapter that maps the engine's DotNet callbacks onto window state
/// and HTTPS sentinel navigations the host intercepts. No external
/// resources, no eval of supplied markup — the only script is reader.js plus
/// this literal adapter.
/// </summary>
internal static class ReaderEngine
{
    /// <summary>Inter-process-free callback channel: navigation attempts the
    /// host cancels and translates into native actions.</summary>
    public const string ChordSentinel = "https://chorddesk.invalid/chord/";
    public const string EventSentinel = "https://chorddesk.invalid/event/";
    /// <summary>Engine→host event paths that follow <see cref="EventSentinel"/>.</summary>
    public const string LayoutEvent = "layout/";
    public const string AutoStoppedEvent = "auto-stopped";

    private static string? s_script;

    public static string Script => s_script ??= LoadScript();

    private static string LoadScript()
    {
        var assembly = typeof(ReaderEngine).Assembly;
        using var stream = assembly.GetManifestResourceStream("ChordDesk.Reader.js")
            ?? throw new InvalidOperationException("Embedded reader engine ChordDesk.Reader.js is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// One self-contained reader document. <paramref name="continuous"/> picks
    /// the DOM shape: <c>.pages-viewport &gt; .pages + .measure</c> for paged
    /// mode, or <c>.sheet-scroll</c> for continuous mode — the engine attaches
    /// to whichever exists. Position/state changes go through the exported
    /// chordDesk API (step / setPreferred / jumpToBlock / auto controls).
    /// </summary>
    public static string BuildHtml(
        SheetChart chart,
        string? title,
        string? artist,
        string? metaLine,
        int transpose,
        bool preferFlats,
        ChordNaming naming,
        double fontScale,
        int preferredPages,
        bool continuous,
        bool dark = false,
        string? subtitle = null,
        bool simplify = false,
        string? tone = null,
        int? capo = null)
    {
        var sb = new StringBuilder(Script.Length + 8192);
        sb.Append(dark
            ? "<!DOCTYPE html><html data-theme=\"dark\"><head><meta charset=\"utf-8\">"
            : "<!DOCTYPE html><html data-theme=\"light\"><head><meta charset=\"utf-8\">");
        sb.Append("""
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; font-src 'none'; connect-src 'none'; media-src 'none'; object-src 'none'">
            <style>
            """)
          .Append(ReaderCss)
          .Append(PrintHtmlBuilder.NotationCss)
          .Append("</style></head><body>");

        var fsize = fontScale.ToString("0.00", CultureInfo.InvariantCulture);
        if (continuous)
        {
            // scroll container doubles as the .measure-free flow copy
            sb.Append("<div class=\"sheet-scroll\" style=\"--fsize:").Append(fsize).Append("\">");
            PrintHtmlBuilder.RenderSheet(sb, chart, title, artist, metaLine,
                transpose, preferFlats, naming, interactive: true, subtitle: subtitle, simplify: simplify,
                tone: tone, capo: capo);
            sb.Append("</div>");
        }
        else
        {
            // .pages is the engine-owned clone host; .measure is the real
            // sheet rendered once offscreen at the same padding/font-size.
            sb.Append("<div class=\"pages-viewport\" style=\"--fsize:").Append(fsize).Append("\">")
              .Append("<div class=\"pages\"></div>")
              .Append("<div class=\"measure\">");
            PrintHtmlBuilder.RenderSheet(sb, chart, title, artist, metaLine,
                transpose, preferFlats, naming, interactive: true, subtitle: subtitle, simplify: simplify,
                tone: tone, capo: capo);
            sb.Append("</div></div>");
        }

        sb.Append("<script>").Append(Script).Append("</script><script>")
          .Append(BuildAdapter(preferredPages))
          .Append("</script></body></html>");
        return sb.ToString();
    }

    /// <summary>Live theme switch for an already-loaded reader document —
    /// flips <c>data-theme</c> so the custom properties re-resolve without
    /// touching layout or position.</summary>
    internal static string ThemeScript(bool dark) => dark
        ? "document.documentElement.dataset.theme = 'dark'"
        : "document.documentElement.dataset.theme = 'light'";

    // DotNet callbacks → window state + sentinel navigation (cancelled and
    // handled natively). Only fixed protocol constants and the numeric
    // preferred page count are interpolated — never user or file text.
    private static string BuildAdapter(int preferredPages) => $$"""
        window.chordDeskState = { layout: [0, 0, 0], autoStopped: false };
        window.chordDesk.init({ invokeMethodAsync: function (name) {
            var args = Array.prototype.slice.call(arguments, 1);
            var nav = !window.chordDeskNoNav; // test seam: fixtures read state without navigations
            if (name === 'OpenChordDiagram') {
                if (nav) location.href = '{{ChordSentinel}}' + encodeURIComponent(args[0]);
            } else if (name === 'OnLayout') {
                window.chordDeskState.layout = [args[0], args[1], args[2]];
                if (nav) location.href = '{{EventSentinel + LayoutEvent}}' + args[0] + '/' + args[1] + '/' + args[2];
            } else if (name === 'ManualGesture' || name === 'AutoScrollStopped') {
                window.chordDeskState.autoStopped = true;
                if (nav) location.href = '{{EventSentinel + AutoStoppedEvent}}';
            } else if (name === 'CloseChordDiagram') {
                /* the chord popup is native — nothing to drive in the DOM */
            }
        } }, {{preferredPages}});

        (function () {
            var vp = document.querySelector('.pages-viewport');
            var sc = document.querySelector('.sheet-scroll');
            if (vp) window.chordDesk.attach(vp);
            if (sc) window.chordDesk.attachScroller(sc);
            document.addEventListener('keydown', function (e) {
                var t = e.target;
                if (t && (t.tagName === 'INPUT' || t.tagName === 'TEXTAREA' || t.isContentEditable)) return;
                if (e.key === 'ArrowRight' || e.key === 'PageDown') { window.chordDesk.step(1); e.preventDefault(); }
                else if (e.key === 'ArrowLeft' || e.key === 'PageUp') { window.chordDesk.step(-1); e.preventDefault(); }
            });
        })();
        """;

    // The reader's palette lives in custom properties so a theme switch is
    // one attribute flip (data-theme) — the standalone fixture
    // tests/ChordDesk.BrowserTests/Fixtures/Web/reader.css intentionally
    // keeps its own literal light values for the static-fixture tests.
    private static readonly string ReaderCss = $$"""
        :root { color-scheme: light;
            --reader-backdrop:{{AppPalette.ReaderBackdropLight}}; --reader-paper:{{AppPalette.PaperLight}}; --reader-ink:{{AppPalette.InkLight}};
            --reader-muted:{{AppPalette.MutedLight}}; --reader-accent:{{AppPalette.AccentLight}}; --reader-border:{{AppPalette.ReaderBorderLight}};
            --reader-focus:{{AppPalette.ReaderFocusLight}}; }
        :root[data-theme="dark"] { color-scheme: dark;
            --reader-backdrop:{{AppPalette.ReaderBackdropDark}}; --reader-paper:{{AppPalette.PaperDark}}; --reader-ink:{{AppPalette.InkDark}};
            --reader-muted:{{AppPalette.MutedDark}}; --reader-accent:{{AppPalette.AccentDark}}; --reader-border:{{AppPalette.ReaderBorderDark}};
            --reader-focus:{{AppPalette.ReaderFocusDark}}; }
        *, *::before, *::after { box-sizing: border-box; }
        html, body { margin: 0; padding: 0; width: 100%; height: 100%; background: var(--reader-backdrop);
                     font-family: 'Segoe UI', 'Open Sans', sans-serif; }
        .pages-viewport {
            position: absolute; inset: 0; overflow: hidden;
            touch-action: pan-y; background: var(--reader-backdrop);
        }
        .pages { display: flex; gap: 16px; height: 100%; padding: 0.75rem; justify-content: center; }
        .sheet-page {
            overflow: hidden; background: var(--reader-paper); color: var(--reader-ink);
            border: 1px solid var(--reader-border); border-radius: 6px;
            padding: 1.25rem 1.5rem; box-shadow: 0 1px 6px {{AppPalette.ReaderShadow}};
            font-size: calc(1rem * var(--fsize, 1));
        }
        .measure {
            position: absolute; left: -10000px; top: 0; visibility: hidden;
            padding: 1.25rem 1.5rem; font-size: calc(1rem * var(--fsize, 1));
            border: 1px solid transparent; /* same geometry as .sheet-page */
        }
        .sheet-scroll {
            position: absolute; inset: 0; overflow-y: auto;
            background: var(--reader-paper); color: var(--reader-ink);
            padding: 1.25rem 1.5rem; font-size: calc(1rem * var(--fsize, 1));
        }
        .sheet { line-height: 1.5; color: var(--reader-ink); }
        .sheet h1, .sheet h2, .sheet h3 { font-family: Georgia, 'Times New Roman', serif; }
        .sheet-header { margin-bottom: 1rem; }
        .sheet-title { font-size: 1.6em; margin: 0; color: var(--reader-ink); }
        .sheet-artist { margin: 0.2rem 0 0; color: var(--reader-muted); }
        .sheet-meta { margin: 0.2rem 0 0; font-size: 0.85em; color: var(--reader-muted); }
        .sheet-section { margin-bottom: 1.1em; }
        .section-title {
            margin: 0 0 0.4em; font-size: 0.95em; text-transform: uppercase;
            letter-spacing: 0.04em; color: var(--reader-muted); break-after: avoid;
            border-bottom: 1px solid var(--reader-border); padding-bottom: 0.15em;
        }
        .sheet-line { min-height: 1em; white-space: pre-wrap; }
        .sheet-line.spacer { min-height: 0.9em; }
        .sheet-line.comment { font-style: italic; color: var(--reader-muted); }
        .sheet-line.sheet-image { white-space: normal; break-inside: avoid; }
        .sheet-line.sheet-image img {
            display: block; height: auto; max-width: 100%;
            max-height: min(40vh, 360px); object-fit: contain;
        }
        .cu {
            display: inline-flex; flex-direction: column; justify-content: flex-end;
            vertical-align: bottom; white-space: pre-wrap;
        }
        .cu .ch { font-weight: 700; color: var(--reader-accent); line-height: 1.15; min-height: 1.15em; white-space: pre; }
        .cu .ly { line-height: 1.5; }
        .sheet-line.chord-only .cu + .cu { margin-inline-start: 0.4em; }
        .chord-trigger {
            appearance: none; -webkit-appearance: none; background: none; border: 0;
            padding: 0; margin: 0; font: inherit; line-height: inherit; color: inherit;
            white-space: pre; text-align: start; cursor: pointer; border-radius: 3px;
        }
        .chord-trigger:hover { text-decoration: underline; text-underline-offset: 2px; }
        .chord-trigger:focus-visible { outline: 2px solid var(--reader-focus); outline-offset: 1px; }
        """;
}
