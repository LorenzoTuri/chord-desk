---
name: verify-release
description: Build and verify a ChordDesk release (tests, Windows publish, Android build, offline/device gates, evidence) before handing it out.
---

# Verify a ChordDesk release

Run before treating any build as shippable. Hardware items that can't run
become documented release gates — never simulate a pass.

## Automated gates

```powershell
# 1. unit + integration tests
dotnet test tests/ChordDesk.Tests/ChordDesk.Tests.csproj

# 2. Windows debug build
dotnet build src/ChordDesk.App/ChordDesk.App.csproj -f net11.0-windows10.0.19041.0

# 3. shipping artifact — canonical WindowsFolder profile (artifacts/visual-studio/windows-folder/)
dotnet publish src/ChordDesk.App/ChordDesk.App.csproj -c Release -f net11.0-windows10.0.19041.0 -r win-x64 -p:PublishProfile=WindowsFolder

# 4. Android signed APK — canonical AndroidApk profile (artifacts/visual-studio/android-apk/)
dotnet publish src/ChordDesk.App/ChordDesk.App.csproj -c Release -f net11.0-android -p:PublishProfile=AndroidApk

# 5. optional installer — canonical WindowsSetup profile (artifacts/visual-studio/windows-setup/)
dotnet publish src/ChordDesk.App/ChordDesk.App.csproj -c Release -f net11.0-windows10.0.19041.0 -r win-x64 -p:PublishProfile=WindowsSetup

# 6. optional browser tests — reader paging/print headlessly (needs a one-time browser install)
pwsh tests/ChordDesk.BrowserTests/bin/Debug/net11.0/playwright.ps1 install chromium
dotnet test tests/ChordDesk.BrowserTests/ChordDesk.BrowserTests.csproj
```

Expected: 168+ unit tests and 17+ browser tests pass; builds succeed with
**zero warnings** (BL0016/CS0649/BL0012 were fixed — JS interop goes through a
guarded helper, `status` is used for actionable warnings). NU1902 must NOT
reappear — AngleSharp is pinned ≥ 1.5.0.

## Evidence to collect

- `dotnet test` summary line (counts).
- Publish folder path + size (`artifacts/visual-studio/windows-folder/`,
  ~300 MB is normal for self-contained).
- `git status --short` — artifacts must be ignored; no secrets in the tree.
- Report only checks that actually ran — never mark a device item passed
  without running it on real hardware, and never copy a `Data` folder into
  publish output.
