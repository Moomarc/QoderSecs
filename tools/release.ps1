#Requires -Version 5.1
<#
.SYNOPSIS
    Build, test and publish QoderSecs, then create a GitHub Release.

.DESCRIPTION
    Runs from the single QoderSecs repository on main. The script verifies the
    worktree and remote state, builds and tests the full solution, publishes the
    Chinese framework-dependent single-file exe, updates the local release
    folder, creates an annotated tag, pushes it, and uploads the exe with gh.

.PARAMETER Version
    Release tag, for example v2.3.0.

.PARAMETER Notes
    Release notes. Defaults to the runtime requirement. SHA256 and size are
    always appended after the notes.

.PARAMETER NotesFile
    UTF-8 file with release notes. Overrides -Notes.

.PARAMETER Title
    Release title. Defaults to <Version>-net8-win64.

.PARAMETER DryRun
    Build, test, publish and update the local release, but do not tag or upload.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\release.ps1 -Version v2.3.0 -DryRun
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^v\d+\.\d+\.\d+$')]
    [string]$Version,

    [string]$Notes,

    [string]$NotesFile,

    [string]$Title,

    [switch]$DryRun
)

# Native tools write progress to stderr. Keep that from becoming a terminating
# PowerShell error; every native call is checked through LASTEXITCODE instead.
$ErrorActionPreference = 'Continue'

function Fail([string]$Message) {
    Write-Host "ERROR: $Message" -ForegroundColor Red
    exit 1
}

# gh talks HTTPS and does not read the Windows proxy settings. If no proxy env
# is set, reuse the system proxy so login and release work on filtered networks.
if (-not $env:HTTPS_PROXY -and -not $env:https_proxy) {
    $inet = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -ErrorAction SilentlyContinue
    if ($inet.ProxyEnable -eq 1 -and $inet.ProxyServer) {
        $proxy = $inet.ProxyServer
        if ($proxy -like '*=*') {
            foreach ($entry in $proxy -split ';') {
                $pair = $entry -split '=', 2
                if ($pair.Count -eq 2 -and $pair[0] -eq 'https') {
                    $proxy = $pair[1]
                    break
                }
            }
        }
        if ($proxy -notmatch '^[a-zA-Z][a-zA-Z0-9+.-]*://') { $proxy = "http://$proxy" }
        $env:HTTPS_PROXY = $proxy
        $env:HTTP_PROXY = $proxy
        Write-Host "Using system proxy $proxy"
    }
}

# A shell opened before GitHub CLI was installed does not have it on PATH.
$gh = (Get-Command gh -ErrorAction SilentlyContinue).Source
if (-not $gh) {
    $candidate = Join-Path $env:ProgramFiles 'GitHub CLI\gh.exe'
    if (Test-Path $candidate) { $gh = $candidate }
}
if (-not $gh) { Fail 'gh not found. Install it with: winget install --id GitHub.cli -e' }

& $gh auth status *> $null
if ($LASTEXITCODE -ne 0) {
    Fail 'gh is not logged in. Run: gh auth login --hostname github.com --git-protocol ssh --web'
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$releaseRoot = Join-Path $repoRoot 'release'
Set-Location $repoRoot

if ($NotesFile) {
    $NotesFile = (Resolve-Path $NotesFile).Path
    $Notes = Get-Content -Raw -Encoding UTF8 $NotesFile
}
if (-not $Title) { $Title = "$Version-net8-win64" }

if (git status --porcelain) { Fail 'Worktree is not clean. Commit or discard changes first.' }

$branch = git rev-parse --abbrev-ref HEAD
if ($branch -ne 'main') { Fail "Current branch is $branch; release from main." }

git fetch origin --quiet
if ($LASTEXITCODE -ne 0) { Fail 'git fetch failed.' }

$behind = [int](git rev-list --count 'HEAD..@{u}')
$ahead = [int](git rev-list --count '@{u}..HEAD')
if ($behind -ne 0) { Fail "main is $behind commits behind origin. Pull first." }
if ($ahead -ne 0) { Fail "main has $ahead unpushed commits. Push first." }

if (git tag --list $Version) { Fail "Tag $Version already exists locally." }
$remoteTag = git ls-remote --tags origin "refs/tags/$Version"
if ($LASTEXITCODE -ne 0) { Fail 'git ls-remote failed.' }
if ($remoteTag) { Fail "Tag $Version already exists on origin." }

dotnet build QoderSecs.sln -c Release
if ($LASTEXITCODE -ne 0) { Fail 'Build failed.' }

dotnet test QoderSecs.sln -c Release --no-build
if ($LASTEXITCODE -ne 0) { Fail 'Tests failed.' }

$stageRoot = Join-Path $releaseRoot ".publish-$Version"
if (Test-Path $stageRoot) { Remove-Item -Path $stageRoot -Recurse -Force -ErrorAction Stop }
New-Item -ItemType Directory -Force -Path $stageRoot | Out-Null
dotnet publish src/QoderSecs.App/QoderSecs.App.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:UiLanguage=zh -o $stageRoot
if ($LASTEXITCODE -ne 0) { Fail 'Publish failed.' }
$built = Join-Path $stageRoot 'QoderSecs.App.exe'
if (-not (Test-Path $built)) { Fail "Publish output missing: $built" }

# Update only known build artifacts. QoderSecsData and other runtime files stay
# untouched. The staging directory is removed before any tag is created.
try {
    New-Item -ItemType Directory -Force -Path $releaseRoot | Out-Null
    foreach ($legacy in @(
        'QoderSecs-zh.exe', 'QoderSecs-en.exe', 'QoderSecs-ko.exe',
        'QoderSecs-zh.pdb', 'QoderSecs-en.pdb', 'QoderSecs-ko.pdb',
        'QoderSecs-zh.Core.pdb', 'QoderSecs-en.Core.pdb', 'QoderSecs-ko.Core.pdb',
        'QoderSecs-ko-selfcontained.exe', 'QoderSecs.App.pdb'
    )) {
        $legacyPath = Join-Path $releaseRoot $legacy
        if (Test-Path $legacyPath) { Remove-Item -Path $legacyPath -Force -ErrorAction Stop }
    }
    $releaseExe = Join-Path $releaseRoot 'QoderSecs.exe'
    Copy-Item -Path $built -Destination $releaseExe -Force -ErrorAction Stop
    foreach ($pdbName in @('QoderSecs.App.pdb', 'QoderSecs.Core.pdb')) {
        $pdb = Join-Path $stageRoot $pdbName
        if (Test-Path $pdb) {
            $targetPdb = if ($pdbName -eq 'QoderSecs.App.pdb') { 'QoderSecs.pdb' } else { 'QoderSecs.Core.pdb' }
            Copy-Item -Path $pdb -Destination (Join-Path $releaseRoot $targetPdb) -Force -ErrorAction Stop
        }
    }
} catch {
    Remove-Item -Path $stageRoot -Recurse -Force -ErrorAction SilentlyContinue
    Fail "Local release update failed (close the running QoderSecs exe and retry): $($_.Exception.Message)"
}

$releaseExe = Join-Path $releaseRoot 'QoderSecs.exe'
$hash = (Get-FileHash $releaseExe -Algorithm SHA256).Hash.ToLowerInvariant()
$builtHash = (Get-FileHash $built -Algorithm SHA256).Hash.ToLowerInvariant()
if ($builtHash -ne $hash) { Fail 'Local release copy does not match the publish output.' }
$size = (Get-Item $releaseExe).Length
Remove-Item -Path $stageRoot -Recurse -Force -ErrorAction SilentlyContinue
Write-Host "Published Chinese exe: $releaseExe ($size bytes, SHA256 $hash)"

if (-not $Notes) {
    $Notes = "QoderSecs $Version - Chinese build. Requires .NET 8 Windows Desktop Runtime (or a newer major runtime when 8 is absent). Framework-dependent single-file exe for win-x64."
}
$Notes = "$Notes`n`n**SHA256 / Size**`n- QoderSecs.exe  SHA256: $hash  Size: $size bytes"

if ($DryRun) {
    Write-Host 'Dry run OK.'
    Write-Host "  tag:     $Version"
    Write-Host "  exe:     $releaseExe"
    Write-Host "  sha256:  $hash"
    Write-Host "  size:    $size bytes"
    Write-Host "  release: gh release create $Version QoderSecs.exe --repo Moomarc/QoderSecs --title $Title"
    return
}

git tag -a $Version -m $Version
if ($LASTEXITCODE -ne 0) { Fail 'Tag creation failed.' }

git push origin $Version
if ($LASTEXITCODE -ne 0) { Fail 'Tag push failed.' }

& $gh release create $Version $releaseExe --repo Moomarc/QoderSecs --title $Title --notes $Notes
if ($LASTEXITCODE -ne 0) { Fail 'Release creation failed; the tag is already pushed.' }

Write-Host "Released $Version"
Write-Host "SHA256 $hash"
