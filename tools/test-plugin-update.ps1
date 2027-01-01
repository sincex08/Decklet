# Local end-to-end test of the plugin update UI without publishing anything.
#
#   .\tools\test-plugin-update.ps1            # build, serve the feed locally, launch an isolated Decklet
#   .\tools\test-plugin-update.ps1 -Stop      # stop the test instance and the local feed server
#
# What it sets up:
#   * plugins-dist\index.json whose zip URLs point at http://127.0.0.1:<Port> (served by
#     tools\serve-dir.mjs), instead of the GitHub "plugins" release.
#   * A throw-away data dir (DECKLET_DATA) containing ONE plugin at a lowered version
#     (-Downgrade / -DowngradeVersion), so the settings page shows an "更新" button for it
#     and an "安装" button for every other plugin in the feed.
#   * A separate single-instance mutex (DECKLET_INSTANCE), so it runs next to an installed
#     Decklet without touching that instance or its settings. The window opens via --settings.
param(
    [int]$Port = 8765,
    [string]$Downgrade = 'decklet.runcmd',
    [string]$DowngradeVersion = '0.9.0',
    # Any extra plugin ids to copy into the data dir at their published version.
    [string[]]$AlsoInstall = @(),
    [switch]$SkipBuild,
    [switch]$Stop
)
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path $PSScriptRoot -Parent
$workDir = Join-Path $env:TEMP 'decklet-updtest'
$dataDir = Join-Path $workDir 'data'
$publishDir = Join-Path $workDir 'publish'
$pidFile = Join-Path $workDir 'pids.json'
$distDir = Join-Path $repoRoot 'plugins-dist'
$exe = Get-ChildItem (Join-Path $repoRoot 'src\Decklet.App\bin\Release') -Recurse -Filter Decklet.exe -ErrorAction SilentlyContinue |
    Select-Object -First 1 -ExpandProperty FullName

function Stop-TestInstance {
    if (-not (Test-Path $pidFile)) { Write-Host 'Nothing recorded to stop.'; return }
    $pids = Get-Content $pidFile -Raw | ConvertFrom-Json
    foreach ($entry in $pids.PSObject.Properties) {
        $proc = Get-Process -Id $entry.Value -ErrorAction SilentlyContinue
        if ($proc) {
            Stop-Process -Id $proc.Id -Force
            Write-Host "Stopped $($entry.Name) (pid $($proc.Id), $($proc.Path))"
        }
    }
    Remove-Item $pidFile -Force
}

if ($Stop) { Stop-TestInstance; return }

if (-not $exe) { throw 'Decklet.exe not found under src\Decklet.App\bin\Release; run without -SkipBuild first.' }
if (-not $SkipBuild) {
    dotnet build (Join-Path $repoRoot 'src\Decklet.App\Decklet.App.csproj') -c Release --nologo -v q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'App build failed.' }
    $exe = Get-ChildItem (Join-Path $repoRoot 'src\Decklet.App\bin\Release') -Recurse -Filter Decklet.exe |
        Select-Object -First 1 -ExpandProperty FullName
}

# 1. Build the feed with local URLs.
& (Join-Path $repoRoot 'build-plugins.ps1') -PublishDir $publishDir -ReleaseBaseUrl "http://127.0.0.1:$Port" | Out-Null
$index = Get-Content (Join-Path $distDir 'index.json') -Raw -Encoding UTF8 | ConvertFrom-Json
Write-Host "Feed: $((($index.plugins) | ForEach-Object { "$($_.id) v$($_.version)" }) -join ', ')"

# 2. Throw-away data dir: the downgraded plugin (+ any -AlsoInstall) only.
Stop-TestInstance
if (Test-Path $dataDir) { Remove-Item $dataDir -Recurse -Force }
$pluginsDir = Join-Path $dataDir 'plugins'
New-Item -ItemType Directory -Force -Path $pluginsDir | Out-Null
$seedRoot = Join-Path $publishDir 'plugins\seed'
foreach ($id in @($Downgrade) + $AlsoInstall) {
    if (-not (Test-Path (Join-Path $seedRoot $id))) { throw "Plugin '$id' is not in the feed." }
    Copy-Item (Join-Path $seedRoot $id) $pluginsDir -Recurse
}
if ($Downgrade) {
    $manifest = Join-Path $pluginsDir "$Downgrade\plugin.json"
    $json = [System.IO.File]::ReadAllText($manifest, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
    $json.version = $DowngradeVersion
    [System.IO.File]::WriteAllText($manifest, ($json | ConvertTo-Json -Depth 10), (New-Object System.Text.UTF8Encoding $false))
}

# 3. Local feed server (no caching, so rebuilt zips/index are served immediately).
$server = Start-Process -FilePath 'node' -ArgumentList @((Join-Path $PSScriptRoot 'serve-dir.mjs'), $distDir, "$Port", '127.0.0.1') `
    -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $workDir 'server.log')
Start-Sleep -Seconds 1
$probe = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/index.json" -UseBasicParsing -TimeoutSec 5
if ($probe.StatusCode -ne 200) { Stop-Process -Id $server.Id -Force; throw 'Local feed server did not start.' }

# 4. Isolated Decklet instance with the settings window open.
$env:DECKLET_DATA = $dataDir
$env:DECKLET_PLUGIN_INDEX_URL = "http://127.0.0.1:$Port/index.json"
$env:DECKLET_INSTANCE = 'updtest'
$app = Start-Process -FilePath $exe -ArgumentList '--settings' -PassThru
New-Item -ItemType Directory -Force -Path $workDir | Out-Null
@{ decklet = $app.Id; server = $server.Id } | ConvertTo-Json | Set-Content $pidFile

Write-Host ''
Write-Host "Decklet pid $($app.Id)  (data: $dataDir)"
Write-Host "Feed     http://127.0.0.1:$Port/index.json  (log: $(Join-Path $workDir 'server.log'))"
Write-Host ''
Write-Host "In the settings window open the 插件 page: expect"
Write-Host "  * a '新版本' badge + '更新' button on $Downgrade ($DowngradeVersion -> published version),"
Write-Host "  * an '安装' button for every other plugin in the feed,"
Write-Host "  * '检查更新' to re-fetch; the background check ran ~5 s after launch."
Write-Host "App log:  $dataDir\logs\decklet-<yyyyMMdd>.log"
Write-Host "Stop with:          .\tools\test-plugin-update.ps1 -Stop"
