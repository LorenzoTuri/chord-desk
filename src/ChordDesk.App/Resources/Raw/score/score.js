/* ChordDesk offline score reader — app-owned script driving alphaTab 1.10.
   Everything is served from the synthetic origin https://score.chorddesk.invalid/;
   the score bytes arrive through the same-origin route /score.bin, answered by
   the native host from memory (never from a user-controlled path).
   Host <-> page contract: window.chordDeskScore.{pause,reload} are the only
   entry points; page -> host events are sentinel navigations under
   https://score.chorddesk.invalid/__event/ which the host cancels. */
(function () {
  'use strict';

  var EVENT_PREFIX = 'https://score.chorddesk.invalid/__event/';
  var $ = function (id) { return document.getElementById(id); };

  var ui = {
    notation: $('notation'), layout: $('layout'), track: $('track'),
    play: $('play'), stop: $('stop'), cursor: $('cursor'), speed: $('speed'),
    loop: $('loop'), clearRange: $('clear-range'), rangeInfo: $('range-info'),
    mute: $('mute'), solo: $('solo'), volume: $('volume'),
    metronome: $('metronome'), countin: $('countin'),
    zoomOut: $('zoom-out'), zoomIn: $('zoom-in'), zoomLabel: $('zoom-label'),
    position: $('position'), status: $('status'), viewport: $('viewport')
  };

  var ready = false;
  function send(name, payload) {
    // Sentinel navigation — cancelled by the host before any request is made.
    // Suppressed until the document 'load' event: alphaTab replays events on
    // subscription, and a mid-load location.href would abort the navigation.
    if (!ready) return;
    location.href = EVENT_PREFIX + name + (payload ? '/' + payload : '');
  }

  function fail(message) {
    ui.status.textContent = message;
    ui.status.classList.add('error');
    send('error', encodeURIComponent(String(message).slice(0, 180)));
  }

  function setStatus(message) {
    ui.status.textContent = message || '';
    ui.status.classList.remove('error');
  }

  if (typeof alphaTab === 'undefined') {
    fail('Score engine failed to load (alphaTab.min.js missing).');
    return;
  }

  var api;
  try {
    api = new alphaTab.AlphaTabApi($('at'), {
      core: {
        scriptFile: 'alphaTab.min.js',
        fontDirectory: 'font/'
      },
      player: {
        enablePlayer: true,
        playerMode: alphaTab.PlayerMode.EnabledAutomatic,
        soundFont: 'soundfont/default.sf3',
        scrollElement: '#viewport',
        scrollOffsetY: -24,
        scrollMode: alphaTab.ScrollMode.OffScreen,
        enableCursor: true,
        enableAnimatedBeatCursor: true,
        enableElementHighlighting: true,
        enableUserInteraction: true,
        enableSeekToClick: true,
        enablePlaybackRangeSelection: true
      },
      display: {
        layoutMode: alphaTab.LayoutMode.Page,
        staveProfile: alphaTab.StaveProfile.Tab,
        scale: 1
      }
    });
  } catch (e) {
    fail('Score engine failed to start: ' + (e && e.message ? e.message : e));
    return;
  }

  var selectedTrack = null;
  var scale = 1;

  // Per-song practice state: the ?id=<32 lowercase hex> key the host puts
  // on the document URL binds localStorage to that song id on this
  // app-owned origin only. Restored values are validated/clamped before
  // being applied; a stateless load (no key) neither reads nor writes.
  var storeKey = null;
  var idMatch = /[?&]id=([0-9a-f]{32})/.exec(location.search);
  if (idMatch) storeKey = 'chorddesk.score.' + idMatch[1];
  var pendingSave = 0;
  var pendingRestore = null;
  if (storeKey) {
    try { pendingRestore = JSON.parse(localStorage.getItem(storeKey) || 'null'); } catch (e) { }
  }

  function saveState() {
    if (!storeKey) return;
    clearTimeout(pendingSave);
    pendingSave = setTimeout(function () {
      try {
        localStorage.setItem(storeKey, JSON.stringify({
          v: 1,
          notation: ui.notation.value,
          layout: ui.layout.value,
          track: ui.track.value,
          zoom: scale,
          speed: ui.speed.value,
          cursor: !!ui.cursor.checked,
          loop: !!ui.loop.checked,
          metronome: !!ui.metronome.checked,
          countin: !!ui.countin.checked,
          volume: ui.volume.value,
          tick: Math.max(0, Math.round(api.tickPosition || 0))
        }));
      } catch (e) { }
    }, 400);
  }

  function applyState(score) {
    var s = pendingRestore;
    pendingRestore = null;
    if (!s || typeof s !== 'object') return;
    if (typeof s.notation === 'string' && alphaTab.StaveProfile[s.notation] !== undefined) {
      ui.notation.value = s.notation;
      update(function (st) { st.display.staveProfile = alphaTab.StaveProfile[s.notation]; });
    }
    if (typeof s.layout === 'string' && alphaTab.LayoutMode[s.layout] !== undefined) {
      ui.layout.value = s.layout;
      update(function (st) { st.display.layoutMode = alphaTab.LayoutMode[s.layout]; });
    }
    var trackIndex = parseInt(s.track, 10);
    if (isFinite(trackIndex) && trackIndex >= 0 && trackIndex < score.tracks.length && trackIndex !== 0) {
      ui.track.value = String(trackIndex);
      selectedTrack = score.tracks[trackIndex];
      api.renderScore(score, [trackIndex]);
      ui.mute.disabled = ui.solo.disabled = !selectedTrack;
    }
    if (isFinite(Number(s.zoom))) setScale(Number(s.zoom));
    if (['0.5', '0.75', '1', '1.25', '1.5', '2'].indexOf(String(s.speed)) >= 0) {
      ui.speed.value = String(s.speed);
      api.playbackSpeed = Number(s.speed);
    }
    if (typeof s.cursor === 'boolean') {
      ui.cursor.checked = s.cursor;
      update(function (st) {
        st.player.enableCursor = s.cursor;
        st.player.enableAnimatedBeatCursor = s.cursor;
      });
    }
    if (typeof s.loop === 'boolean') { ui.loop.checked = s.loop; api.isLooping = s.loop; }
    if (typeof s.metronome === 'boolean') { ui.metronome.checked = s.metronome; api.metronomeVolume = s.metronome ? 1 : 0; }
    if (typeof s.countin === 'boolean') { ui.countin.checked = s.countin; api.countInVolume = s.countin ? 1 : 0; }
    var vol = Number(s.volume);
    if (isFinite(vol) && vol >= 0 && vol <= 100) ui.volume.value = String(vol);
    var tick = Number(s.tick);
    if (isFinite(tick) && tick >= 0) api.tickPosition = tick;
  }

  function fmt(ms) {
    var s = Math.floor(ms / 1000);
    return Math.floor(s / 60) + ':' + ('0' + (s % 60)).slice(-2);
  }

  function loadBytes() {
    setStatus('Loading score…');
    fetch('score.bin')
      .then(function (r) {
        if (!r.ok) throw new Error('score route returned ' + r.status);
        return r.arrayBuffer();
      })
      .then(function (buf) {
        if (!buf.byteLength) throw new Error('score is empty');
        if (!api.load(new Uint8Array(buf))) throw new Error('the file format is not supported');
      })
      .catch(function (e) {
        fail('Could not load the score: ' + (e && e.message ? e.message : e));
      });
  }

  function fillTracks(score) {
    ui.track.innerHTML = '';
    score.tracks.forEach(function (t, i) {
      var o = document.createElement('option');
      o.value = String(i);
      o.textContent = (t.shortName || t.name || ('Track ' + (i + 1)));
      ui.track.appendChild(o);
    });
    ui.track.disabled = score.tracks.length === 0;
    ui.track.value = '0';
    selectedTrack = score.tracks.length ? score.tracks[0] : null;
    ui.mute.disabled = ui.solo.disabled = !selectedTrack;
    ui.mute.classList.remove('active');
    ui.solo.classList.remove('active');
  }

  function refreshPlayable() {
    ui.play.disabled = ui.stop.disabled = !api.isReadyForPlayback;
  }

  api.scoreLoaded.on(function (score) {
    fillTracks(score);
    applyState(score);
    // bounded self-report for the host's editor prefill — never trusted
    send('info', encodeURIComponent(JSON.stringify({
      t: String(score.title || '').slice(0, 160),
      a: String(score.artist || '').slice(0, 160)
    })));
    send('score-loaded');
  });

  api.midiLoaded.on(refreshPlayable);
  api.soundFontLoaded.on(refreshPlayable);
  api.soundFontLoadFailed.on(refreshPlayable);

  api.playerReady.on(function () {
    refreshPlayable();
    send('player-ready');
  });

  api.playerStateChanged.on(function (args) {
    // PlayerState lives under alphaTab.synth (Playing = 1).
    ui.play.textContent = args.state === alphaTab.synth.PlayerState.Playing ? 'Pause' : 'Play';
    send('player-state', String(args.state));
  });

  api.playerPositionChanged.on(function (args) {
    ui.position.textContent = fmt(args.currentTime) + ' / ' + fmt(args.endTime);
  });

  api.playbackRangeChanged.on(function (args) {
    var r = args.playbackRange;
    ui.rangeInfo.textContent = r ? ('Range ' + r.startTick + '–' + r.endTick) : '';
    ui.clearRange.disabled = !r;
  });

  api.renderFinished.on(function () {
    setStatus(api.score ? (api.score.title || '') : '');
    send('rendered');
  });

  api.error.on(function (e) {
    fail('Score error: ' + (e && e.message ? e.message : e));
  });

  // ---- toolbar ----

  function update(fn) { api.updateSettings(fn); api.render(); }

  ui.notation.addEventListener('change', function () {
    var profile = alphaTab.StaveProfile[ui.notation.value];
    update(function (s) { s.display.staveProfile = profile; });
    saveState();
  });

  ui.layout.addEventListener('change', function () {
    var mode = alphaTab.LayoutMode[ui.layout.value];
    update(function (s) { s.display.layoutMode = mode; });
    saveState();
  });

  ui.track.addEventListener('change', function () {
    var i = Number(ui.track.value);
    if (api.score && i >= 0 && i < api.score.tracks.length) {
      selectedTrack = api.score.tracks[i];
      api.renderScore(api.score, [i]);
      ui.mute.classList.remove('active');
      ui.solo.classList.remove('active');
    }
    saveState();
  });

  ui.play.addEventListener('click', function () { api.playPause(); });
  ui.stop.addEventListener('click', function () { api.stop(); });

  ui.cursor.addEventListener('change', function () {
    update(function (s) {
      s.player.enableCursor = ui.cursor.checked;
      s.player.enableAnimatedBeatCursor = ui.cursor.checked;
    });
    saveState();
  });

  ui.speed.addEventListener('change', function () {
    api.playbackSpeed = Number(ui.speed.value);
    saveState();
  });

  ui.loop.addEventListener('change', function () { api.isLooping = ui.loop.checked; saveState(); });

  ui.clearRange.addEventListener('click', function () {
    api.playbackRange = null;
    ui.rangeInfo.textContent = '';
  });

  ui.mute.addEventListener('click', function () {
    if (!selectedTrack) return;
    var on = !ui.mute.classList.contains('active');
    api.changeTrackMute([selectedTrack], on);
    ui.mute.classList.toggle('active', on);
  });

  ui.solo.addEventListener('click', function () {
    if (!selectedTrack) return;
    var on = !ui.solo.classList.contains('active');
    api.changeTrackSolo([selectedTrack], on);
    ui.solo.classList.toggle('active', on);
  });

  ui.volume.addEventListener('input', function () {
    if (selectedTrack) api.changeTrackVolume([selectedTrack], Number(ui.volume.value) / 100);
    saveState();
  });

  ui.metronome.addEventListener('change', function () {
    api.metronomeVolume = ui.metronome.checked ? 1 : 0;
    saveState();
  });

  ui.countin.addEventListener('change', function () {
    api.countInVolume = ui.countin.checked ? 1 : 0;
    saveState();
  });

  api.playerPositionChanged.on(function () { saveState(); });

  function setScale(v) {
    scale = Math.min(3, Math.max(0.25, Math.round(v * 4) / 4));
    ui.zoomLabel.textContent = Math.round(scale * 100) + '%';
    update(function (s) { s.display.scale = scale; });
    saveState();
  }

  ui.zoomOut.addEventListener('click', function () { setScale(scale - 0.25); });
  ui.zoomIn.addEventListener('click', function () { setScale(scale + 0.25); });

  // ---- native host bridge (the only entry points into this page) ----

  window.chordDeskScore = {
    pause: function () { try { api.pause(); } catch (e) { /* engine gone */ } },
    reload: function () { loadBytes(); },
    isReady: function () { return !!api.score; }
  };

  window.addEventListener('pagehide', function () {
    try { api.destroy(); } catch (e) { /* shutting down anyway */ }
  });

  // Sentinel navigations must not race the initial document load — the host
  // cancels them, which can abort the page's own navigation lifecycle.
  function start() {
    ready = true;
    if (ui.status.classList.contains('error')) {
      send('error', encodeURIComponent(ui.status.textContent.slice(0, 180)));
    } else {
      send('ready');
      loadBytes();
    }
  }
  if (document.readyState === 'complete') start();
  else window.addEventListener('load', start);
})();
