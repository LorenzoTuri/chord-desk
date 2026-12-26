# ChordDesk developer style guide

For developers and coding agents. Use [`.editorconfig`](../.editorconfig)
for formatting and the [technical guide](technical-guide.md) for
architecture and build commands.

## Put code where it belongs

- Keep domain models, ChordPro rules, and provider-neutral contracts in
  `ChordDesk.Core`. Core must not depend on MAUI, filesystem storage, or a
  network provider.
- Keep storage, import, and metadata implementations in their owning projects.
  Each module owns its DI registration; the app composes modules and consumes
  their interfaces. A library root is selected at runtime, so do not cache a
  root-bound repository as an app-wide singleton.
- Organize app code by feature. Keep nonvisual feature logic in `Features/`,
  shared native views in `Native/`, and host-specific plumbing in the existing
  Windows or Android folders. Use a new project when it creates a real,
  independently usable dependency boundary, not just to hold a helper.
- Use native controls for navigation, commands, and editing. Keep WebViews
  for chart rendering and print previews. Reader engine changes belong in the
  production asset; test fixtures must not become app dependencies.

## Write and share code deliberately

- Follow the surrounding C# style: file-scoped namespaces, imports at the top
  with `System` first, nullable annotations, and names that explain intent.
  Prefer small methods, guard clauses, and comments that explain why a rule
  exists. Keep indentation and whitespace consistent with `.editorconfig`.
- Share a value when its consumers must change together. Put persisted
  preference keys in the preference class, reader defaults and bounds in
  `ReaderSettings`, and on-disk names in `LibraryFileLayout`. Keep unrelated
  values separate even if they happen to be equal. Avoid a global `Constants`
  class and keep private values private.
- Prefer one shared implementation for a rule that must behave identically
  across callers. Do not abstract a short block just because the syntax
  repeats. Name units at boundaries (`PagedIntervalMs`, seconds in the UI)
  and round-trip values in the user's locale; use invariant formats for file
  and protocol data where the format requires it.
- Treat persisted keys, file names, formats, and message names as compatibility
  contracts. Keep their literal values when refactoring. Describe any
  intentional behavior change and how existing data will be handled. For
  versioned file formats the contract is explicit — see "Sidecar format 1.0"
  in the [technical guide](technical-guide.md): keep older supported versions
  readable through the codec's single normalization seam, hold a fixture per
  supported version, and reject unknown or newer formats rather than guessing.

## Protect the library and the workspace

- Offline is the default. Imports and lookups are optional, and imports produce
  an editable draft rather than silently saving over a chart. Keep fixtures
  synthetic; never add user charts, library backups, or signing material to Git.
- Preserve ChordPro spacing, unknown metadata, and supported line endings.
  Keep new image references relative, with their files beside the chart.
  Encode chart text in generated HTML; do not make chart content executable
  or use it to construct arbitrary WebView navigations.
- A bad file should become an issue on that file, not prevent healthy files from
  loading. Use the storage boundary for file writes, keep create operations
  create-only, and check the revision before replacing or moving an existing
  file. On conflict, retain the user's draft and report the stale file clearly.
- Keep Windows tasks inside the tab workspace and Android tasks in native
  navigation. Consider enter, leave, and return paths for each view. Release
  reader timers and keep-awake when the reader is covered or left. Use existing
  actions, colors, and selected states; don't rely on color alone to communicate
  a destructive action or current state.

## Review and verify

- Before editing, read the nearest `AGENTS.md`, inspect the worktree, and trace
  the failing path. Preserve changes you did not make. Ask when requirements
  genuinely conflict or a choice would affect existing user data; otherwise
  state your assumption and keep the change focused.
- For a bug, test the observable failure: for example, scan a malformed chart
  alongside a good one, check that stale edits cannot overwrite newer bytes,
  or test the real reader HTML rather than reimplementing the engine in a test.
  Avoid tests that merely assert that two constants share the same value.
- Run targeted tests first. Changes to shared MAUI code should compile on both
  Windows and Android; changes to generated reader or print HTML should run the
  browser tests. Follow the technical guide for publish commands and use a
  disposable library for manual checks.
- In reviews, lead with findings in severity order. Include file and line
  references, the user-visible failure, and any verification gap. Distinguish
  a confirmed bug from a suspicion, a build from a device check, and a built
  artifact from a published release.
