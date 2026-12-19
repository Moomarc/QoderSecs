#Requires -Version 5.1
<#
.SYNOPSIS
    Build, test and publish QoderSecs, then create a GitHub Release.

.DESCRIPTION
    Runs from the private workspace; operates on the sibling QoderSecs-Public
    repository, which is the only source that has a GitHub remote.

    The public worktree must be clean and identical to origin/main. The script
    builds, runs all tests, publishes the framework-dependent single-file exe,
    mirrors the exe and symbols into the private workspace's release folder for
    local testing, creates an annotated tag, pushes the tag, and uploads the
    exe with gh.

.PARAMETER Version
    Release tag, for example v1.4.0.

.PARAMETER Notes
    Release notes. Defaults to runtime requirement, SHA256 and size.

.PARAMETER NotesFile
    UTF-8 file with release notes. Overrides -Notes.

.PARAMETER Title
    Release title. Defaults to <Version>-net8-win64.

.PARAMETER DryRun
    Build, test and publish, mirror the local release, print the release details,
    do not tag or upload.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\release.ps1 -Version v1.4.0 -DryRun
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

$privateRoot = Split-Path -Parent $PSScriptRoot
$publicRoot = Join-Path (Split-Path -Parent $privateRoot) 'QoderSecs-Public'
if (-not (Test-Path $publicRoot)) { Fail "Public repository not found: $publicRoot" }
$localRelease = Join-Path $privateRoot 'release'

if ($NotesFile) {
    $NotesFile = (Resolve-Path $NotesFile).Path
    $Notes = Get-Content -Raw -Encoding UTF8 $NotesFile
}
if (-not $Title) { $Title = "$Version-net8-win64" }

Set-Location $publicRoot

if (git status --porcelain) { Fail 'Public worktree is not clean. Commit or discard changes first.' }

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

dotnet test tests/QoderSecs.Tests/QoderSecs.Tests.csproj -c Release --no-build
if ($LASTEXITCODE -ne 0) { Fail 'Tests failed.' }

$languages = @('zh', 'en', 'ko')
$publicRelease = Join-Path $publicRoot 'release'
$stageRoot = Join-Path $localRelease ".publish-$Version"
if (Test-Path $stageRoot) { Remove-Item -Path $stageRoot -Recurse -Force -ErrorAction Stop }

$stages = @{}
foreach ($lang in $languages) {
    $stage = Join-Path $stageRoot $lang
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    dotnet publish src/QoderSecs.App/QoderSecs.App.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:UiLanguage=$lang -o $stage
    if ($LASTEXITCODE -ne 0) { Fail "Publish ($lang) failed." }
    $built = Join-Path $stage 'QoderSecs.App.exe'
    if (-not (Test-Path $built)) { Fail "Publish output missing: $built" }
    $stages[$lang] = $stage
}

# Rebuild the public release folder from scratch so old exe names and staging
# directories cannot pile up next to the three current artifacts.
if (Test-Path $publicRelease) { Remove-Item -Path $publicRelease -Recurse -Force -ErrorAction Stop }
New-Item -ItemType Directory -Force -Path $publicRelease | Out-Null
$artifacts = @()
$hashes = [ordered]@{}
foreach ($lang in $languages) {
    $stage = $stages[$lang]
    $built = Join-Path $stage 'QoderSecs.App.exe'
    $exe = Join-Path $publicRelease "QoderSecs-$lang.exe"
    Copy-Item -Path $built -Destination $exe -Force -ErrorAction Stop
    $hash = (Get-FileHash $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    $size = (Get-Item $exe).Length
    $hashes[$lang] = @{ Hash = $hash; Size = $size; Path = $exe; Stage = $stage }
    $artifacts += $exe
    Write-Host "Published $lang exe: $exe ($size bytes, SHA256 $hash)"
}

# The public build is the one we upload; mirror the same bytes into the private
# workspace so the exe the user double-clicks for local testing is never stale.
try {
    New-Item -ItemType Directory -Force -Path $localRelease | Out-Null
    foreach ($lang in $languages) {
        $exe = $hashes[$lang].Path
        $stage = $hashes[$lang].Stage
        $localExe = Join-Path $localRelease "QoderSecs-$lang.exe"
        Copy-Item -Path $exe -Destination $localExe -Force -ErrorAction Stop
        foreach ($pdbName in @('QoderSecs.App.pdb', 'QoderSecs.Core.pdb')) {
            $pdb = Join-Path $stage $pdbName
            if (Test-Path $pdb) {
                $targetPdb = if ($pdbName -eq 'QoderSecs.App.pdb') { "QoderSecs-$lang.pdb" } else { "QoderSecs-$lang.Core.pdb" }
                Copy-Item -Path $pdb -Destination (Join-Path $localRelease $targetPdb) -Force -ErrorAction Stop
            }
        }
    }
} catch {
    Remove-Item -Path $stageRoot -Recurse -Force -ErrorAction SilentlyContinue
    Fail "Local release copy failed (close the running QoderSecs exe and retry): $($_.Exception.Message)"
}
foreach ($lang in $languages) {
    $localExe = Join-Path $localRelease "QoderSecs-$lang.exe"
    $localHash = (Get-FileHash $localExe -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($localHash -ne $hashes[$lang].Hash) { Fail "Local release copy ($lang) does not match the published artifact." }
}
Remove-Item -Path $stageRoot -Recurse -Force -ErrorAction SilentlyContinue
Write-Host "Local release updated: $localRelease (zh, en, ko)"

if (-not $Notes) {
    $noteLines = foreach ($lang in $languages) {
        "QoderSecs-$lang.exe  SHA256: $($hashes[$lang].Hash)  Size: $($hashes[$lang].Size) bytes"
    }
    $Notes = "Framework-dependent single-file exe (win-x64), three separate builds: Chinese (zh), English (en), Korean (ko). Requires .NET 8 Windows Desktop Runtime (or a newer major runtime when 8 is absent).`n`n" + ($noteLines -join "`n")
}

if ($DryRun) {
    Write-Host 'Dry run OK.'
    Write-Host "  tag:     $Version"
    foreach ($lang in $languages) {
        Write-Host "  $lang exe: $($hashes[$lang].Path)"
        Write-Host "  $lang local: $(Join-Path $localRelease "QoderSecs-$lang.exe")"
        Write-Host "  $lang sha256: $($hashes[$lang].Hash)"
        Write-Host "  $lang size: $($hashes[$lang].Size) bytes"
    }
    Write-Host "  release: gh release create $Version <zh/en/ko exe> --repo Moomarc/QoderSecs --title $Title"
    return
}

git tag -a $Version -m $Version
if ($LASTEXITCODE -ne 0) { Fail 'Tag creation failed.' }

git push origin $Version
if ($LASTEXITCODE -ne 0) { Fail 'Tag push failed.' }

& $gh release create $Version @artifacts --repo Moomarc/QoderSecs --title $Title --notes $Notes
if ($LASTEXITCODE -ne 0) { Fail 'Release creation failed; the tag is already pushed.' }

Write-Host "Released $Version"
foreach ($lang in $languages) {
    Write-Host "SHA256 $lang $($hashes[$lang].Hash)"
}
