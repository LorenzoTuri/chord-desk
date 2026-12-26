<#
.SYNOPSIS
  Builds the ChordDesk per-user x64 Inno Setup installer.

.DESCRIPTION
  Publishes a fresh self-contained win-x64 build into a reusable ignored
  work folder (artifacts\visual-studio\windows-setup\payload — close any
  running build from that folder first), then compiles
  packaging/windows/ChordDesk.iss with ISCC.exe.
  No user data or preferences are touched; an existing
  installer of the same version is never overwritten unless -Force is given.

.EXAMPLE
  pwsh packaging/windows/Build-Installer.ps1
  pwsh packaging/windows/Build-Installer.ps1 -CompilerPath 'C:\Tools\Inno Setup 7\ISCC.exe'
  pwsh packaging/windows/Build-Installer.ps1 -PublishedAppDirectory .\publish -OutputDirectory .\out -Force
#>
[CmdletBinding()]
param(
    [string]$CompilerPath,
    # Skip the built-in publish and compile an existing payload folder instead
    # (used by the WindowsSetup MSBuild publish profile).
    [string]$PublishedAppDirectory,
    # Where the generated setup exe lands (default artifacts\visual-studio\windows-setup).
    [string]$OutputDirectory,
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$project  = Join-Path $repoRoot 'src\ChordDesk.App\ChordDesk.App.csproj'
$iss      = Join-Path $PSScriptRoot 'ChordDesk.iss'
$output   = if ($OutputDirectory) { $OutputDirectory } else { Join-Path $repoRoot 'artifacts\visual-studio\windows-setup' }
# ISCC resolves a relative -OutputDirectory against the .iss location —
# anchor it so repo-relative invocation is deterministic.
$output   = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($output)

# --- version from the project ---
[xml]$csproj = Get-Content $project
$version = [string](($csproj.Project.PropertyGroup |
    Where-Object { $_.ApplicationDisplayVersion } |
    Select-Object -First 1).ApplicationDisplayVersion)
if ($version -notmatch '^\d+(\.\d+)*$') {
    throw "Unexpected ApplicationDisplayVersion '$version' in $project"
}

# --- locate ISCC.exe ---
$candidates = @()
if ($CompilerPath) { $candidates += $CompilerPath }
if ($env:CHORDDESK_ISCC) { $candidates += $env:CHORDDESK_ISCC }
$onPath = Get-Command ISCC.exe -ErrorAction SilentlyContinue
if ($onPath) { $candidates += $onPath.Source }
$candidates += (Join-Path $repoRoot 'artifacts\tooling\InnoSetup\ISCC.exe')
foreach ($root in @(${env:ProgramFiles(x86)}, $env:ProgramFiles, "$env:LOCALAPPDATA\Programs")) {
    if ($root) {
        $candidates += (Join-Path $root 'Inno Setup 7\ISCC.exe')
        $candidates += (Join-Path $root 'Inno Setup 6\ISCC.exe')
    }
}
$compiler = $candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $compiler) {
    throw "Inno Setup compiler (ISCC.exe) not found. Install Inno Setup 6/7 or pass -CompilerPath."
}
Write-Host "ISCC: $compiler"

# --- refuse to clobber a shipped artifact ---
$resultExe = Join-Path $output "ChordDesk-Setup-$version-win-x64.exe"
if ((Test-Path $resultExe) -and -not $Force) {
    throw "$resultExe already exists — pass -Force to rebuild over it."
}
New-Item -ItemType Directory -Force $output | Out-Null

if ($PublishedAppDirectory) {
    # package a caller-provided payload (MSBuild WindowsSetup profile)
    $publish = (Resolve-Path -LiteralPath $PublishedAppDirectory).Path
    Write-Host "Using existing publish at $publish"
}
else {
    # fresh publish into the reusable ignored work folder — the payload
    # guard below also runs here so a stray Data* from a prior experiment
    # can never be republished into the installer
    $publish = Join-Path $repoRoot 'artifacts\visual-studio\windows-setup\payload'
    $leaked = Get-ChildItem $publish -Force -ErrorAction SilentlyContinue | Where-Object { $_.Name -like 'Data*' }
    if ($leaked) {
        throw "Publish stage $publish contains $($leaked.Name) — refusing to package user data."
    }
    New-Item -ItemType Directory -Force $publish | Out-Null

    $publishArgs = @(
        'publish', $project,
        '-c', 'Release',
        '-f', 'net11.0-windows10.0.19041.0',
        '-r', 'win-x64',
        '-p:ChordDeskIncludeAndroid=false',
        '-p:WindowsPackageType=None',
        '-p:WindowsAppSDKSelfContained=true',
        '-p:SelfContained=true',
        '-o', $publish
    )
    Write-Host "dotnet $($publishArgs -join ' ')"
    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
}

$appExe = Join-Path $publish 'ChordDesk.App.exe'
if (-not (Test-Path $appExe)) { throw "Publish did not produce $appExe" }

# the payload must never carry a prior portable library or lock file
$leaked = Get-ChildItem $publish -Force | Where-Object { $_.Name -like 'Data*' }
if ($leaked) {
    throw "Publish output contains $($leaked.Name) — refusing to package user data."
}

# a marker inside the payload means someone pointed at an installed folder,
# not a publish — warn loudly (the .iss glob excludes it either way)
if (Test-Path (Join-Path $publish 'chorddesk.installed')) {
    Write-Warning "Payload already contains chorddesk.installed — this looks like an installed folder, not a publish output."
}

# --- compile ---
# Defender/indexers can hold a just-created setup exe for a moment — Inno's
# internal retry can exhaust, so allow a couple of clean compile attempts.
$compiled = $false
for ($attempt = 1; $attempt -le 3 -and -not $compiled; $attempt++) {
    & $compiler "/DPublishDir=$publish" "/DAppVersion=$version" "/DOutputDir=$output" $iss
    $compiled = ($LASTEXITCODE -eq 0)
    if (-not $compiled -and $attempt -lt 3) {
        Write-Host "ISCC exited $LASTEXITCODE — retrying (attempt $($attempt + 1)/3)"
        Start-Sleep -Seconds 2
    }
}
if (-not $compiled) { throw "ISCC failed with exit code $LASTEXITCODE" }
if (-not (Test-Path $resultExe)) { throw "Expected installer $resultExe was not produced." }

Write-Host ""
Write-Host "Installer: $resultExe ($([math]::Round((Get-Item $resultExe).Length / 1MB, 1)) MB)"
Write-Host "Publish stage retained at $publish"
