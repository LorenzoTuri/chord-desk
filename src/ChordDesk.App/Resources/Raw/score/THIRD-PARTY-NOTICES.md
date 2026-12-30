# Third-party assets — offline score reader

These files are vendored so the Guitar Pro / MusicXML score reader works
fully offline. They are shipped as `MauiAsset`s and served only from the
app-owned synthetic origin `https://score.chorddesk.invalid/`; nothing is
fetched from a CDN or `node_modules` at runtime.

## alphaTab 1.10.0 (`alphaTab.min.js`)

- Source: `@coderline/alphatab@1.10.0` npm package
  `https://registry.npmjs.org/@coderline/alphatab/-/alphatab-1.10.0.tgz`
- License: Mozilla Public License 2.0 — `licenses/alphaTab-LICENSE.txt`
- The vendored file is `dist/alphaTab.min.js` (UMD bundle). It is the main
  script and also doubles as the web-worker and audio-worklet entry point
  when loaded from the same origin (`settings.core.scriptFile`), so no
  separate `.worker`/`.worklet` files are needed.
- Attribution requirement (see the header inside `alphaTab.min.js`): the
  alphaTab logo rendered into the score must stay visible — do not hide,
  cover or crop it in `score.css`/`score.js`.

### Re-vendoring instructions

```sh
npm pack @coderline/alphatab@1.10.0     # pinned exact version
tar -xzf coderline-alphatab-1.10.0.tgz
cp package/dist/alphaTab.min.js                    src/ChordDesk.App/Resources/Raw/score/
cp package/dist/font/Bravura.{woff2,woff,otf}      src/ChordDesk.App/Resources/Raw/score/font/
cp package/dist/font/Bravura-OFL.txt               src/ChordDesk.App/Resources/Raw/score/font/
cp package/dist/soundfont/default.sf3              src/ChordDesk.App/Resources/Raw/score/soundfont/
cp package/dist/soundfont/default-LICENSE.txt      src/ChordDesk.App/Resources/Raw/score/soundfont/
cp package/LICENSE                                 src/ChordDesk.App/Resources/Raw/score/licenses/alphaTab-LICENSE.txt
```

## Bravura music font (`font/Bravura.*`)

- Source: Steinberg Media Technologies GmbH, bundled inside the alphaTab
  npm package (`dist/font/`); upstream https://github.com/steinbergmedia/bravura
- License: SIL Open Font License 1.1 — `font/Bravura-OFL.txt`
- alphaTab probes `Bravura.woff2`, `Bravura.woff`, `Bravura.otf` in order
  (`buildDefaultSmuflFontSources`); all three are vendored.

## GeneralUser GS SoundFont (`soundfont/default.sf3`)

- Source: S. Christian Collins, bundled inside the alphaTab npm package
  (`dist/soundfont/default.sf3`); upstream
  https://www.schristiancollins.com/generaluser.php
- License: GeneralUser GS License v2.0 — `soundfont/default-LICENSE.txt`
- The deprecated `sonivox.sf2/sf3` files are intentionally not vendored.
