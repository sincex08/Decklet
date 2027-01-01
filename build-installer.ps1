# Builds the Decklet setup program (Decklet-Setup-<version>.exe):
#   1. framework-dependent publish of Decklet.App (no runtime bundled -> small package)
#   2. stage the seed plugins next to the exe
#   3. compile installer\Decklet.iss with Inno Setup
#
# The setup program detects the .NET 10 Desktop Runtime on the target machine and downloads
# and installs it only when missing (see installer\Decklet.iss [Code]).
#
# Requires Inno Setup 6.5+ (winget install JRSoftware.InnoSetup) with the unofficial
# Languages\ChineseSimplified.isl in the Inno Setup folder (see installer\README.md).
param(
    # Inno Setup compiler; auto-detected from the default per-user / per-machine locations.
    [string]$IsccPath = '',
    [switch]$SkipPublish
)
$ErrorActionPreference = 'Stop'
$repoRoot = $PSScriptRoot
$publishDir = Join-Path $repoRoot 'publish-framework-dependent'
$installerDir = Join-Path $repoRoot 'installer'
$issFile = Join-Path $installerDir 'Decklet.iss'
$appCsproj = Join-Path $repoRoot 'src\Decklet.App\Decklet.App.csproj'

# -- Version: single source of truth is <Version> in Decklet.App.csproj -----------
$propsJson = dotnet msbuild $appCsproj -getProperty:Version -getProperty:TargetFramework -getProperty:RollForward
if ($LASTEXITCODE -ne 0) { throw "Could not read <Version> from $appCsproj" }
$props = ($propsJson -join "`n") | ConvertFrom-Json
$version = $props.Properties.Version
$tfm = $props.Properties.TargetFramework
$runtimeMajor = [regex]::Match($tfm, 'net(\d+)').Groups[1].Value
$rollForward = $props.Properties.RollForward
if ($version.Split('.').Count -lt 3) { throw "<Version> in Decklet.App.csproj must be a.b.c (got '$version'): Inno Setup requires three parts." }
if ($rollForward -notin @('Major', 'LatestMajor')) {
    throw "Decklet.App.csproj must set <RollForward>Major</RollForward> (got '$rollForward'): setup accepts newer major runtimes, so the apphost must too."
}
Write-Host "App version: $version   (runtime: Microsoft.WindowsDesktop.App $runtimeMajor.x+, rollForward: $rollForward)"

# -- Inno Setup compiler ----------------------------------------------------------
if (-not $IsccPath) {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
    )
    $IsccPath = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $IsccPath -or -not (Test-Path $IsccPath)) {
    throw "ISCC.exe not found. Install Inno Setup 6 (winget install JRSoftware.InnoSetup) or pass -IsccPath."
}
$isl = Join-Path (Split-Path $IsccPath) 'Languages\ChineseSimplified.isl'
if (-not (Test-Path $isl)) {
    throw "Missing $isl. Download https://raw.githubusercontent.com/jrsoftware/issrc/is-6_7_3/Files/Languages/Unofficial/ChineseSimplified.isl and save it as UTF-8 with BOM."
}
Write-Host "Inno Setup: $IsccPath"

# -- Step 1: framework-dependent publish ------------------------------------------
if (-not $SkipPublish) {
    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }

    Write-Host ""
    Write-Host "=== Publishing framework-dependent (win-x64) ==="
    dotnet publish $appCsproj `
        -c Release -r win-x64 `
        --self-contained false `
        /p:PublishSingleFile=true `
        /p:DebugType=none /p:DebugSymbols=false `
        -o $publishDir
    if ($LASTEXITCODE -ne 0) { throw "Publish failed" }

    # Single-file publish: the app itself is all inside Decklet.exe. Drop dev-only
    # payloads; keep the .deps.json/.runtimeconfig.json (the apphost needs them to
    # locate the shared runtime).
    Get-ChildItem $publishDir -File |
        Where-Object { $_.Extension -in '.pdb', '.xml' } |
        Remove-Item -Force

    # -- Step 2: build & stage seed plugins ---------------------------------------
    Write-Host ""
    Write-Host "=== Staging preinstalled plugins ==="
    & (Join-Path $repoRoot 'build-plugins.ps1') -PublishDir $publishDir
    if ($LASTEXITCODE -ne 0) { throw "build-plugins.ps1 failed" }
}

# -- Step 3: compile the installer ------------------------------------------------
Write-Host ""
Write-Host "=== Compiling installer ==="
& $IsccPath "/DAppVersion=$version" "/DSourceDir=$publishDir" $issFile
if ($LASTEXITCODE -ne 0) { throw "ISCC failed" }

$setup = Join-Path $installerDir "out\Decklet-Setup-$version.exe"
if (-not (Test-Path $setup)) { throw "Expected setup not produced: $setup" }

# ISCC 先写出带 Inno 默认图标的 loader stub，最后才把 SetupIconFile 替换进去。若资源管理器
# 恰好在编译期间扫描了 out 目录，会把这个中间态的图标缓存下来（F5 不会刷新）。改一次
# LastWriteTime 可让图标缓存按新时间戳重新提取。
(Get-Item $setup).LastWriteTime = Get-Date

Write-Host ""
Write-Host "=== Installer complete ==="
$folderSize = [math]::Round((Get-ChildItem $publishDir -Recurse -File | Measure-Object Length -Sum).Sum / 1MB, 1)
Write-Host ("  publish: {0}  ({1} MB)" -f $publishDir, $folderSize)
Write-Host ("  setup:   {0}  ({1} MB)" -f $setup, [math]::Round((Get-Item $setup).Length / 1MB, 1))
