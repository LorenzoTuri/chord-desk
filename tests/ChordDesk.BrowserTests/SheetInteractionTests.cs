using Microsoft.Playwright;

namespace ChordDesk.BrowserTests;

/// <summary>
/// Sheet-interaction contract: chord-only chip separation on screen and in
/// print, and the section-ribbon jump API (paged page move + continuous
/// scroll) through the real reader.js against static fixtures.
/// </summary>
public class SheetInteractionTests : IClassFixture<BrowserFixture>
{
    private readonly BrowserFixture _fx;
    public SheetInteractionTests(BrowserFixture fx) => _fx = fx;

    [Fact]
    public async Task Chord_only_chips_have_computed_positive_separation()
    {
        // mirrors SheetView chord-only output: discrete .cu chips, no .ly
        var dir = ReaderHost.WriteFixture(
            ReaderHost.ShellPage(ReaderHost.ChordOnlyLine("DO", "SOL", "MIm", "FA")));
        var page = await _fx.Browser.NewPageAsync();
        await page.GotoAsync(ReaderHost.FileUri(dir));

        var rects = await page.EvaluateAsync<double[]>(
            """
            Array.from(document.querySelectorAll('.sheet-line.chord-only .cu'))
              .flatMap(c => [c.getBoundingClientRect().left, c.getBoundingClientRect().right])
            """);
        Assert.Equal(8, rects.Length); // 4 chips × left/right
        for (var i = 1; i < 4; i++)
        {
            var gap = rects[i * 2] - rects[i * 2 - 1];
            Assert.True(gap > 0, $"chips {i - 1}..{i} touch or overlap (gap {gap}px)");
        }

        // chord chips carry no lyric placeholder
        Assert.Equal(0, await page.EvaluateAsync<int>(
            "document.querySelectorAll('.sheet-line.chord-only .ly').length"));

        // print keeps the gap but drops the decorative leading edge
        await page.EmulateMediaAsync(new PageEmulateMediaOptions { Media = Media.Print });
        Assert.Equal("0px", await page.EvaluateAsync<string>(
            "getComputedStyle(document.querySelector('.sheet-line.chord-only .cu')).borderLeftWidth"));
    }

    [Fact]
    public async Task Jump_to_late_section_moves_the_paged_start()
    {
        var dir = ReaderHost.WriteFixture(
            ReaderHost.PagedPage(1, 700, 200, ReaderHost.SheetSections(4, 3, 60)));
        var page = await _fx.Browser.NewPageAsync();
        await page.GotoAsync(ReaderHost.FileUri(dir));
        await page.WaitForFunctionAsync("window.__reports.length > 0");

        Assert.Equal("0|1|", (await page.EvaluateAsync<string>(
            "window.__reports[window.__reports.length - 1]"))[..4]);

        await page.EvaluateAsync("window.chordDesk.jumpToBlock('s2-h')");

        // a visible page now contains the section 3 heading anchor
        Assert.True(await page.EvaluateAsync<bool>(
            """
            Array.from(document.querySelectorAll('.sheet-page'))
              .some(p => p.style.display !== 'none' && p.querySelector('[data-bid="s2-h"]'))
            """));

        // reset returns to the first page
        await page.EvaluateAsync("window.chordDesk.resetPosition()");
        Assert.Equal("0|1|", (await page.EvaluateAsync<string>(
            "window.__reports[window.__reports.length - 1]"))[..4]);
    }

    [Fact]
    public async Task Jump_to_late_section_scrolls_the_continuous_sheet()
    {
        var dir = ReaderHost.WriteFixture(
            ReaderHost.ContinuousPage(ReaderHost.SheetSections(4, 8, 40), height: 220));
        var page = await _fx.Browser.NewPageAsync();
        await page.GotoAsync(ReaderHost.FileUri(dir));

        Assert.Equal(0, await page.EvaluateAsync<double>("document.getElementById('sc').scrollTop"));

        await page.EvaluateAsync("window.chordDesk.jumpToBlock('s3-h')");
        var top = await page.EvaluateAsync<double>("document.getElementById('sc').scrollTop");
        Assert.True(top > 0, "continuous jump did not scroll");

        await page.EvaluateAsync("window.chordDesk.resetPosition()");
        Assert.Equal(0, await page.EvaluateAsync<double>("document.getElementById('sc').scrollTop"));
    }

    // ---- interactive chords (delegated click) ----

    [Fact]
    public async Task Cloned_chord_button_delivers_displayed_token()
    {
        var dir = ReaderHost.WriteFixture(
            ReaderHost.PagedPage(1, 700, 200, ReaderHost.InteractiveSheet(4, 60, "D", "Am7")));
        var page = await _fx.Browser.NewPageAsync();
        await page.GotoAsync(ReaderHost.FileUri(dir));
        await page.WaitForFunctionAsync("window.__reports.length > 0");

        // click inside a *clone* (the .pages region), not the hidden measure
        var clone = await page.EvaluateAsync<bool>(
            "document.querySelector('.sheet-page [data-chord-token=\"D\"]') !== null");
        Assert.True(clone, "no cloned chord trigger in the visible page");
        await page.ClickAsync(".sheet-page [data-chord-token='D']");

        Assert.Contains(await page.EvaluateAsync<string[]>("window.__calls"),
            c => c == "OpenChordDiagram:D");
    }

    [Fact]
    public async Task Continuous_chord_button_delivers_displayed_token()
    {
        var dir = ReaderHost.WriteFixture(
            ReaderHost.ContinuousPage(ReaderHost.InteractiveSheet(6, 40, "Gsus4"), height: 220));
        var page = await _fx.Browser.NewPageAsync();
        await page.GotoAsync(ReaderHost.FileUri(dir));

        await page.ClickAsync("#sc [data-chord-token='Gsus4']");
        Assert.Contains(await page.EvaluateAsync<string[]>("window.__calls"),
            c => c == "OpenChordDiagram:Gsus4");
    }

    // The merged line the Accordi import produces for a lyric that starts
    // past every chord anchor: whitespace-only .ly spans carry the gaps and
    // the last unit's lyric is wide ("          Two words"). Mirrors
    // SheetView output exactly — interactive (.chord-trigger) + plain (span).
    private const string AnchoredRowInteractive = """
        <div class="sheet-line" data-bid="l0">
        <span class="cu"><button type="button" class="ch chord-trigger" data-chord-token="MIm" aria-label="Chord diagram for MIm">MIm</button><span class="ly">    </span></span>
        <span class="cu"><button type="button" class="ch chord-trigger" data-chord-token="LAm" aria-label="Chord diagram for LAm">LAm</button><span class="ly">    </span></span>
        <span class="cu"><button type="button" class="ch chord-trigger" data-chord-token="RE" aria-label="Chord diagram for RE">RE</button><span class="ly">   </span></span>
        <span class="cu"><button type="button" class="ch chord-trigger" data-chord-token="SOL" aria-label="Chord diagram for SOL">SOL</button><span class="ly">          Two words</span></span>
        </div>
        """;

    private const string AnchoredRowPlain = """
        <div class="sheet-line" data-bid="l1">
        <span class="cu"><span class="ch">MIm</span><span class="ly">    </span></span>
        <span class="cu"><span class="ch">LAm</span><span class="ly">    </span></span>
        <span class="cu"><span class="ch">RE</span><span class="ly">   </span></span>
        <span class="cu"><span class="ch">SOL</span><span class="ly">          Two words</span></span>
        </div>
        """;

    [Fact]
    public async Task Anchored_row_chords_start_at_their_column()
    {
        var dir = ReaderHost.WriteFixture(
            ReaderHost.ShellPage(AnchoredRowInteractive + AnchoredRowPlain));
        var page = await _fx.Browser.NewPageAsync();
        await page.SetViewportSizeAsync(720, 400);
        await page.GotoAsync(ReaderHost.FileUri(dir));

        foreach (var bid in new[] { "l0", "l1" })
        {
            var units = await page.EvaluateAsync<double[][]>(
                $$"""
                Array.from(document.querySelectorAll('[data-bid="{{bid}}"] .cu')).map(cu => {
                  const ch = cu.querySelector('.ch');
                  const ly = cu.querySelector('.ly');
                  const cr = document.createRange(); cr.selectNodeContents(ch);
                  const lr = document.createRange(); lr.selectNodeContents(ly);
                  const cb = cr.getBoundingClientRect();
                  const ub = cu.getBoundingClientRect();
                  // .ly *text* width — the element box stretches, whitespace
                  // that hangs away collapses to ~0 and the gap is lost
                  return [cb.left, ub.left, lr.getBoundingClientRect().width];
                })
                """);
            Assert.Equal(4, units.Length);
            for (var i = 0; i < 4; i++)
            {
                // chord text must sit at the unit's left edge — not centered
                // inside a button box stretched over a wide lyric
                Assert.True(units[i][0] - units[i][1] < 1,
                    $"[{bid}] unit {i}: chord text starts {units[i][0] - units[i][1]}px inside the unit (expected ~0)");
                // whitespace-only lyrics are layout: the gap must not hang away
                if (i < 3)
                    Assert.True(units[i][2] > 0,
                        $"[{bid}] unit {i}: whitespace .ly text collapsed to 0 width — the anchor gap is lost");
            }
        }
    }

    [Fact]
    public async Task Anchored_row_keeps_the_gap_before_the_lyric_word()
    {
        var dir = ReaderHost.WriteFixture(
            ReaderHost.ShellPage(AnchoredRowInteractive + AnchoredRowPlain));
        var page = await _fx.Browser.NewPageAsync();
        await page.SetViewportSizeAsync(720, 400);
        await page.GotoAsync(ReaderHost.FileUri(dir));

        // "Two" must start inside the last unit (leading spaces preserved),
        // past the chord anchor column — and the trigger line must match the
        // plain-span line that editor/print render.
        foreach (var bid in new[] { "l0", "l1" })
        {
            var gap = await page.EvaluateAsync<double>(
                $$"""
                (() => {
                  const cu = document.querySelector('[data-bid="{{bid}}"] .cu:last-child');
                  const ly = cu.querySelector('.ly');
                  const word = document.createRange();
                  word.setStart(ly.firstChild, 10);
                  word.setEnd(ly.firstChild, 13); // "Two"
                  return word.getBoundingClientRect().left - cu.getBoundingClientRect().left;
                })()
                """);
            Assert.True(gap > 1, $"[{bid}] lyric word starts {gap}px into the unit — leading anchor gap lost");
        }
    }

    [Fact]
    public async Task Anchored_row_does_not_overlap_on_a_narrow_viewport()
    {
        var dir = ReaderHost.WriteFixture(
            ReaderHost.ShellPage(AnchoredRowInteractive + AnchoredRowPlain));
        var page = await _fx.Browser.NewPageAsync();
        await page.SetViewportSizeAsync(340, 400);
        await page.GotoAsync(ReaderHost.FileUri(dir));

        // wrap or not, sibling units must never paint over each other
        var overlap = await page.EvaluateAsync<bool>(
            """
            Array.from(document.querySelectorAll('.sheet-line')).some(line => {
              const cus = Array.from(line.querySelectorAll('.cu'));
              const rows = cus.map(c => c.getBoundingClientRect().top);
              for (let i = 1; i < cus.length; i++) {
                if (rows[i] === rows[i - 1]
                    && cus[i].getBoundingClientRect().left < cus[i - 1].getBoundingClientRect().right - 0.5)
                  return true;
              }
              return false;
            })
            """);
        Assert.False(overlap, "sibling .cu units overlap on the narrow viewport");
    }

    [Fact]
    public async Task Chord_trigger_keeps_chord_typography()
    {
        // a plain .ch span beside a trigger: the button must render with the
        // same font/color metrics so measure and clones stay identical
        var sheet = """
            <div class="sheet-line" data-bid="l0">
            <span class="cu"><span class="ch" id="plain-ch">C</span><span class="ly">word </span></span>
            <span class="cu"><button type="button" class="ch chord-trigger" data-chord-token="D">D</button><span class="ly">word</span></span>
            </div>
            """;
        var dir = ReaderHost.WriteFixture(ReaderHost.ShellPage(sheet));
        var page = await _fx.Browser.NewPageAsync();
        await page.GotoAsync(ReaderHost.FileUri(dir));

        foreach (var prop in new[] { "fontSize", "fontWeight", "color", "lineHeight" })
        {
            var plain = await page.EvaluateAsync<string>(
                $"getComputedStyle(document.getElementById('plain-ch')).{prop}");
            var trig = await page.EvaluateAsync<string>(
                $"getComputedStyle(document.querySelector('.chord-trigger')).{prop}");
            Assert.Equal(plain, trig);
        }
        Assert.Equal("0px", await page.EvaluateAsync<string>(
            "getComputedStyle(document.querySelector('.chord-trigger')).paddingTop"));
    }

    // ---- chord dialog dismissal ----

    [Fact]
    public async Task Dialog_ignores_inside_click_and_dismisses_once_on_backdrop()
    {
        var dir = ReaderHost.WriteFixture(ReaderHost.DialogPage());
        var page = await _fx.Browser.NewPageAsync();
        await page.GotoAsync(ReaderHost.FileUri(dir));
        Assert.True(await page.EvaluateAsync<bool>("document.getElementById('dlg').open"));

        // content clicks stay put — no close, no callback
        await page.ClickAsync("#inside");
        Assert.True(await page.EvaluateAsync<bool>("document.getElementById('dlg').open"));
        Assert.Empty(await page.EvaluateAsync<string[]>("window.__calls"));

        // re-entrant openDialog (a Blazor re-render) must not double-wire
        await page.EvaluateAsync("window.chordDesk.openDialog(document.getElementById('dlg'))");

        // a point outside the dialog's box = the backdrop → closes once
        await page.Mouse.ClickAsync(8, 8);
        Assert.False(await page.EvaluateAsync<bool>("document.getElementById('dlg').open"));
        Assert.Equal(new[] { "CloseChordDiagram:" },
            await page.EvaluateAsync<string[]>("window.__calls"));
    }

    [Fact]
    public async Task Dialog_escape_reports_one_close()
    {
        var dir = ReaderHost.WriteFixture(ReaderHost.DialogPage());
        var page = await _fx.Browser.NewPageAsync();
        await page.GotoAsync(ReaderHost.FileUri(dir));

        await page.Keyboard.PressAsync("Escape");
        Assert.False(await page.EvaluateAsync<bool>("document.getElementById('dlg').open"));
        Assert.Equal(new[] { "CloseChordDiagram:" },
            await page.EvaluateAsync<string[]>("window.__calls"));
    }
}
