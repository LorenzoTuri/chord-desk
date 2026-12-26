# ChordDesk — agent entry point

Start here before changing code.

- Coding, architecture boundaries, testing, and review conventions:
  [documentation/style-guide.md](documentation/style-guide.md)
- Approved plan and stage gates: [documentation/plans/offline-chord-sheet-app.md](documentation/plans/offline-chord-sheet-app.md)
  (index: [documentation/plans/README.md](documentation/plans/README.md))
- Architecture, SDK pins, and exact build/publish/test commands:
  [documentation/technical-guide.md](documentation/technical-guide.md)
- Durable verified notes: [.devin/knowledge/README.md](.devin/knowledge/README.md)
- Reusable workflows: [.devin/skills/add-sheet-importer/SKILL.md](.devin/skills/add-sheet-importer/SKILL.md),
  [.devin/skills/verify-release/SKILL.md](.devin/skills/verify-release/SKILL.md).

Ground rules: offline-first, no servers or CDNs for core workflows, encode
sheet text in generated HTML, keep the portable `Data` library out of version
control, and report only device checks that actually ran. Reuse the checked-in
publish profiles and their fixed artifact paths; do not create per-build
release directories.

Versioned wire formats are compatibility contracts: the `*.metadata.json`
sidecar format is versioned independently of the app release (currently
**sidecar format 1.0**, app **1.0**) — see "Sidecar format 1.0" in the
technical guide before touching `SyncItemMetadataCodec`. Preserve the
numeric-only schema-1 read path, keep a test fixture for every supported
version, reject unknown/future formats, and never invent a migration that
isn't an explicit, tested function.
