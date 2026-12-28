// Stage 2 reader engine.
//
// Paged mode: Blazor renders one hidden measurement copy (.measure) of the
// app-rendered chart at the real slot width. The engine measures each flow
// block (data-bid anchors), packs them into cloned .sheet-page regions —
// keeping section headings with their next line and splitting only over-tall
// wrapped lines into unit row chunks — then shows pages[start..start+visible).
// One logical start index is shared by buttons, swipe, keys and auto-scroll:
//   start = clamp(start + delta, 0, max(0, pageCount - visible))
// A stable block id anchors re-pagination across resize/font changes.
//
// Continuous mode is native vertical scrolling with a fractional RAF
// accumulator for auto-scroll. Any manual gesture, focus/visibility loss,
// resize, mode switch or disposal pauses auto-scroll for good (until the
// user explicitly restarts it).
window.chordDesk = (function () {
    const MIN_PAGE_WIDTH = 460;
    const GAP = 16;
    const SWIPE_MIN_PX = 60;
    const RESIZE_DEBOUNCE_MS = 120;

    let dotNet = null;
    let viewport = null;      // paged container (owns .measure + page clones)
    let scroller = null;      // continuous scroll container
    let abort = null;         // AbortController for all listeners
    let resizeObserver = null;
    let resizeTimer = null;
    let preferred = 2;
    let visible = 1;
    let pages = [];           // { el, bid, bids[] }
    let start = 0;
    let anchorBid = null;

    let pagedTimer = null;
    let rafId = null;
    let autoActive = false;
    let scrollerBound = null;
    let lastReport = '';

    // ---------- lifecycle ----------

    // Once per reader instance: .NET ref + page-level listeners that survive
    // the paged/continuous element swap.
    function init(ref, preferredPages) {
        dotNet = ref;
        preferred = preferredPages || 2;
        abort = new AbortController();

        document.addEventListener('visibilitychange', () => {
            if (document.hidden) userGesture();
        }, { signal: abort.signal });
        window.addEventListener('blur', userGesture, { signal: abort.signal });

        if (document.fonts && document.fonts.ready) {
            document.fonts.ready.then(() => repaginate());
        }
    }

    // Called by .NET whenever the paged viewport element (re)appears.
    function attach(vp) {
        if (viewport === vp) return;
        if (resizeObserver) resizeObserver.disconnect();
        viewport = vp;
        if (!viewport) return;

        const opts = { signal: abort.signal, passive: true };
        let tracking = false, x0 = 0, y0 = 0;
        viewport.addEventListener('pointerdown', (e) => {
            // a drag inside a horizontally scrollable notation block is tab/grid
            // scrolling, not a page swipe — page turn still works elsewhere
            const notation = e.target && e.target.closest ? e.target.closest('.sheet-notation') : null;
            tracking = !(notation && notation.scrollWidth > notation.clientWidth);
            x0 = e.clientX; y0 = e.clientY;
            userGesture();
        }, opts);
        viewport.addEventListener('pointerup', (e) => {
            if (!tracking) return;
            tracking = false;
            const dx = e.clientX - x0, dy = e.clientY - y0;
            if (Math.abs(dx) >= SWIPE_MIN_PX && Math.abs(dx) > Math.abs(dy) * 1.5) {
                step(dx < 0 ? 1 : -1); // swipe left advances one page
            }
        }, opts);
        viewport.addEventListener('pointercancel', () => { tracking = false; }, opts);
        viewport.addEventListener('wheel', userGesture, opts);
        // delegated: chord triggers survive page-clone rebuilds
        viewport.addEventListener('click', chordClick, opts);

        if (!resizeObserver) {
            resizeObserver = new ResizeObserver(() => {
                userGesture();
                if (resizeTimer) clearTimeout(resizeTimer);
                resizeTimer = setTimeout(repaginate, RESIZE_DEBOUNCE_MS);
            });
        }
        resizeObserver.observe(viewport);
        watchImages();
        repaginate();
    }

    // Embedded images arrive as data URIs; decode is async, so the first
    // measurement can see an unconstrained height. Repaginate once per image
    // load — listeners live on the hidden measure copy only, so rebuilt page
    // clones never retrigger.
    function watchImages() {
        const measure = measureEl();
        if (!measure) return;
        measure.querySelectorAll('.sheet-image img').forEach((img) => {
            if (img.complete) return;
            img.addEventListener('load', () => repaginate(), { signal: abort.signal, once: true });
        });
    }

    function detach() {
        if (resizeObserver) resizeObserver.disconnect();
        viewport = null;
        pages = [];
    }

    function attachScroller(el) {
        scroller = el;
        if (!scroller || scroller === scrollerBound) return;
        scrollerBound = el;
        const opts = { signal: abort.signal, passive: true };
        ['wheel', 'touchstart', 'pointerdown'].forEach((ev) =>
            scroller.addEventListener(ev, userGesture, opts));
        scroller.addEventListener('click', chordClick, opts);
    }

    function dispose() {
        stopAuto();
        if (abort) abort.abort();
        if (resizeObserver) resizeObserver.disconnect();
        if (resizeTimer) clearTimeout(resizeTimer);
        dotNet = null; viewport = null; scroller = null; scrollerBound = null;
        pages = []; start = 0; anchorBid = null; lastReport = '';
    }

    // ---------- measurement & packing ----------

    function measureEl() {
        return viewport ? viewport.querySelector('.measure') : null;
    }

    function repaginate() {
        const measure = measureEl();
        if (!viewport || !measure) return;
        const vw = viewport.clientWidth;
        const vh = viewport.clientHeight;
        if (vw < 40 || vh < 40) return;

        const host = viewport.querySelector('.pages');
        if (!host) return;
        const hostStyle = getComputedStyle(host);
        const hostPadX = parseFloat(hostStyle.paddingLeft) + parseFloat(hostStyle.paddingRight);
        const hostPadY = parseFloat(hostStyle.paddingTop) + parseFloat(hostStyle.paddingBottom);

        const fit = Math.max(1, Math.floor((vw - hostPadX + GAP) / (MIN_PAGE_WIDTH + GAP)));
        visible = Math.min(preferred, fit);
        const slot = Math.floor((vw - hostPadX - GAP * (visible - 1)) / visible);
        measure.style.width = slot + 'px';

        const sheet = measure.querySelector('.sheet');
        if (!sheet) return;

        // flatten to leaf flow blocks in reading order
        const blocks = [];
        for (const child of sheet.children) {
            if (child.classList.contains('sheet-header')) {
                blocks.push({ el: child, keepNext: true, section: null });
            } else if (child.classList.contains('sheet-section')) {
                const title = child.querySelector(':scope > .section-title');
                if (title) blocks.push({ el: title, keepNext: true, section: child });
                for (const line of child.querySelectorAll(':scope > .sheet-line')) {
                    blocks.push({ el: line, keepNext: false, section: child });
                }
            }
        }

        // measure each block once: its real box height AND the visual gap
        // to its predecessor — the margins between header, section title
        // and lines are layout, not part of any element's box
        let prevRect = null;
        for (const b of blocks) {
            const rect = b.el.getBoundingClientRect();
            b.height = rect.height;
            b.gap = prevRect ? Math.max(0, rect.top - prevRect.bottom) : 0;
            prevRect = rect;
        }

        const style = getComputedStyle(measure);
        const padY = parseFloat(style.paddingTop) + parseFloat(style.paddingBottom);
        const borderY = parseFloat(style.borderTopWidth) + parseFloat(style.borderBottomWidth);
        // a page clone fills the host's content box; a block fits when its
        // box plus the margin gap above it fit inside the clone's own
        // content box (padding + border + a pixel of float safety)
        const usable = Math.max(1,
            host.getBoundingClientRect().height - hostPadY - padY - borderY - 1);

        // greedy pack with keep-with-next; over-tall lines split by unit
        // rows. A block landing on a fresh page drops the gap that
        // belonged to the page before it.
        const packed = [];
        let cur = [];
        let curHeight = 0;
        const flush = () => { if (cur.length) { packed.push(cur); cur = []; curHeight = 0; } };

        for (let i = 0; i < blocks.length; i++) {
            const b = blocks[i];
            const gap = cur.length ? b.gap : 0;
            const keepExtra = b.keepNext && i + 1 < blocks.length
                ? blocks[i + 1].gap + blocks[i + 1].height : 0;

            if (curHeight + gap + b.height + keepExtra > usable && cur.length) flush();

            if (b.height > usable && b.el.classList.contains('sheet-line')) {
                // split a line taller than a page into unit-row fragments;
                // the source margin only rides the fragment that shares a
                // page with earlier blocks — never across the break
                let fragGap = b.gap;
                for (const frag of splitLine(b.el, usable)) {
                    const g = cur.length ? fragGap : 0;
                    if (curHeight + g + frag.height > usable && cur.length) flush();
                    const g2 = cur.length ? fragGap : 0;
                    cur.push({ el: frag.el, section: b.section });
                    curHeight += g2 + frag.height;
                    fragGap = 0;
                }
                continue;
            }

            const g = cur.length ? b.gap : 0;
            cur.push(b);
            curHeight += g + b.height;
        }
        flush();

        rebuildPages(packed, slot);

        // restore the anchor: land on the page holding the anchored block
        let anchorPage = 0;
        if (anchorBid) {
            const found = pages.findIndex(p => p.bids.indexOf(anchorBid) >= 0);
            anchorPage = found >= 0 ? found : Math.max(0, pages.length - 1);
        }
        start = Math.min(Math.max(0, anchorPage), Math.max(0, pages.length - visible));
        showRange();
        report();
    }

    // Returns [{el, height}]: detached line fragments, each ≤ capacity where
    // possible, measured inside the hidden measure sheet.
    function splitLine(lineEl, capacity) {
        const measure = measureEl();
        const sheet = measure.querySelector('.sheet');
        const probe = lineEl.cloneNode(false); // live mirror of the current part
        sheet.appendChild(probe);

        const fragments = [];
        const bid = lineEl.getAttribute('data-bid');
        let part = newPart();
        function newPart() {
            const p = lineEl.cloneNode(false);
            p.setAttribute('data-bid', bid + '-p' + fragments.length);
            return p;
        }

        for (const unit of Array.from(lineEl.children)) {
            probe.appendChild(unit.cloneNode(true));
            if (probe.getBoundingClientRect().height > capacity && part.childElementCount > 0) {
                // the part without this unit is full — close it and restart
                // the probe with only the overflowing unit
                fragments.push({ el: part, height: measurePart(part, sheet) });
                part = newPart();
                probe.textContent = '';
                probe.appendChild(unit.cloneNode(true));
            }
            part.appendChild(unit.cloneNode(true));
        }
        if (part.childElementCount > 0)
            fragments.push({ el: part, height: measurePart(part, sheet) });

        probe.remove();
        return fragments.length
            ? fragments
            : [{ el: lineEl.cloneNode(true), height: lineEl.getBoundingClientRect().height }];
    }

    function measurePart(el, sheet) {
        sheet.appendChild(el);
        const h = el.getBoundingClientRect().height;
        el.remove();
        return h;
    }

    function rebuildPages(packed, slot) {
        // page clones live in .pages — a host the app renders empty so the
        // JS-built DOM is never touched by the renderer. Every page gets
        // its own bare .sheet ancestor: descendant rules (line-height,
        // serif headings) must measure identically to the hidden source.
        const host = viewport.querySelector('.pages');
        const sheetProto = measureEl().querySelector('.sheet');
        host.textContent = '';
        pages = packed.map((blocks) => {
            const page = document.createElement('div');
            page.className = 'sheet-page';
            page.style.width = slot + 'px';
            const content = sheetProto.cloneNode(false);
            page.appendChild(content);
            const bids = [];
            let sectionWrap = null, sectionId = '';
            for (const b of blocks) {
                const srcSection = b.section;
                const bid = b.el.getAttribute('data-bid');
                if (srcSection) {
                    const sid = srcSection.getAttribute('data-bid') || 's';
                    if (!sectionWrap || sectionId !== sid) {
                        sectionWrap = srcSection.cloneNode(false);
                        content.appendChild(sectionWrap);
                        sectionId = sid;
                    }
                    sectionWrap.appendChild(b.el.cloneNode(true));
                } else {
                    sectionWrap = null;
                    content.appendChild(b.el.cloneNode(true));
                }
                bids.push(bid);
            }
            host.appendChild(page);
            return { el: page, bid: bids[0] || '', bids };
        });
    }

    function showRange() {
        pages.forEach((p, i) => {
            p.el.style.display = (i >= start && i < start + visible) ? '' : 'none';
        });
        anchorBid = pages[start] ? pages[start].bid : null;
    }

    function report() {
        // Dedup: repagination triggered by a render that changed nothing must
        // not invoke back (that would be an infinite render loop).
        const key = start + '|' + visible + '|' + pages.length;
        if (key === lastReport) return;
        lastReport = key;
        if (dotNet) {
            dotNet.invokeMethodAsync('OnLayout', start, visible, pages.length);
        }
    }

    // ---------- navigation (shared logical start) ----------

    function step(delta) {
        const max = Math.max(0, pages.length - visible);
        const next = Math.min(Math.max(0, start + delta), max);
        if (next === start) return false;
        start = next;
        showRange();
        report();
        return true;
    }

    // Host-driven navigation (toolbar, keyboard) is a manual gesture: it
    // stops an in-flight auto-scroll. The paged timer still calls step().
    function manualStep(delta) {
        userGesture();
        return step(delta);
    }

    function setPreferred(n) {
        preferred = n;
        repaginate();
    }

    // Section ribbon + repeat navigation: land on the page holding the block
    // (paged) or scroll the continuous sheet to it. The block id is compared
    // as a data key, never interpolated into a selector.
    function jumpToBlock(bid) {
        userGesture();
        const idx = pages.findIndex(p => p.bids.indexOf(bid) >= 0);
        if (idx >= 0) {
            start = Math.min(idx, Math.max(0, pages.length - visible));
            showRange();
            report();
            return;
        }
        if (scroller) {
            const target = Array.from(scroller.querySelectorAll('[data-bid]'))
                .find(e => e.getAttribute('data-bid') === bid);
            if (target) {
                scroller.scrollTop = target.getBoundingClientRect().top
                    - scroller.getBoundingClientRect().top + scroller.scrollTop - 8;
            }
        }
    }

    // Fresh chart or repeat entry: top of the page range and of the scroller,
    // and the anchor restarts at the first page's block.
    function resetPosition() {
        anchorBid = null;
        start = 0;
        if (scroller) scroller.scrollTop = 0;
        if (pages.length) {
            showRange();
            report();
        }
    }

    // ---------- auto-scroll ----------

    function stopAuto() {
        if (pagedTimer !== null) { clearInterval(pagedTimer); pagedTimer = null; }
        if (rafId !== null) { cancelAnimationFrame(rafId); rafId = null; }
        autoActive = false;
    }

    function userGesture() {
        if (autoActive) {
            stopAuto();
            if (dotNet) dotNet.invokeMethodAsync('ManualGesture');
        }
    }

    // ---------- chord inspection ----------

    // Delegated so cloned page blocks (no Blazor handlers) still deliver the
    // displayed chord token.
    function chordClick(e) {
        const t = e.target && e.target.closest
            ? e.target.closest('[data-chord-token]') : null;
        if (t && dotNet)
            dotNet.invokeMethodAsync('OpenChordDiagram', t.getAttribute('data-chord-token'));
    }

    // Elements already carrying close handlers — Blazor re-renders must not
    // stack a second 'cancel'/'click' pair on the same dialog node.
    const dialogWired = new WeakSet();

    // Native <dialog>: showModal gives focus trap + Escape (cancel event) for
    // free; both Escape and a genuine backdrop click funnel into one close
    // notification so Blazor can drop its state exactly once per dismissal.
    function openDialog(el) {
        if (!el) return;
        if (typeof el.showModal === 'function' && !el.open) {
            try { el.showModal(); } catch { el.setAttribute('open', ''); }
        } else {
            el.setAttribute('open', '');
        }
        if (dialogWired.has(el)) return;
        dialogWired.add(el);

        const notifyClose = () => {
            if (dotNet) dotNet.invokeMethodAsync('CloseChordDiagram');
        };
        // Escape → 'cancel' (the UA closes the dialog for us).
        el.addEventListener('cancel', notifyClose, { signal: abort.signal });
        // Backdrop click: the click target is the dialog itself and the point
        // is outside its border box (clicks on padding/content stay put).
        el.addEventListener('click', (e) => {
            if (e.target !== el) return;
            const r = el.getBoundingClientRect();
            if (e.clientX < r.left || e.clientX > r.right ||
                e.clientY < r.top || e.clientY > r.bottom) {
                el.close();
                notifyClose();
            }
        }, { signal: abort.signal });
    }

    function closeDialog(el) {
        if (el && typeof el.close === 'function' && el.open) el.close();
    }

    function startPagedAuto(ms) {
        stopAuto();
        autoActive = true;
        pagedTimer = setInterval(() => {
            if (!step(1)) {
                stopAuto();
                if (dotNet) dotNet.invokeMethodAsync('AutoScrollStopped');
            }
        }, ms);
    }

    function startContinuousAuto(el, pxPerSec) {
        stopAuto();
        if (!el) return;
        scroller = el;
        autoActive = true;
        let last = performance.now();
        let acc = 0;
        const tick = (ts) => {
            const dt = Math.min(100, ts - last);
            last = ts;
            acc += (pxPerSec * dt) / 1000;
            const px = Math.floor(acc);
            if (px > 0) {
                el.scrollTop += px;
                acc -= px;
            }
            if (el.scrollTop + el.clientHeight >= el.scrollHeight - 1) {
                stopAuto();
                if (dotNet) dotNet.invokeMethodAsync('AutoScrollStopped');
                return;
            }
            rafId = requestAnimationFrame(tick);
        };
        rafId = requestAnimationFrame(tick);
    }

    return {
        init,
        attach,
        detach,
        attachScroller,
        step: manualStep,
        setPreferred,
        repaginate,
        jumpToBlock,
        resetPosition,
        openDialog,
        closeDialog,
        startPagedAuto,
        startContinuousAuto,
        stopAuto,
        dispose
    };
})();
