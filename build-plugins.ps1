# Builds the four Decklet v2 plugins, stages them as seed plugins under the
# framework-dependent publish folder, and packs one distributable zip per plugin.
# Safe to run before build-installer.ps1: missing publish dirs are created on demand.

param(
    # Publish folder whose plugins\seed directory the plugins are staged into.
    # build-installer.ps1 passes its framework-dependent output folder here.
    [string]$PublishDir = (Join-Path $PSScriptRoot 'publish-framework-dependent')
)
$ErrorActionPreference = 'Stop'
$repoRoot = $PSScriptRoot
$pluginsRoot = Join-Path $repoRoot 'src\Plugins'
$publishRoot = $PublishDir
$seedRoot = Join-Path $publishRoot 'plugins\seed'
$distRoot = Join-Path $repoRoot 'plugins-dist'

$plugins = @(
    @{ Id = 'decklet.viewip';    Project = 'Decklet.Plugins.ViewIp' },
    @{ Id = 'decklet.clock';     Project = 'Decklet.Plugins.Clock' },
    @{ Id = 'decklet.clipboard'; Project = 'Decklet.Plugins.Clipboard' },
    @{ Id = 'decklet.runcmd';    Project = 'Decklet.Plugins.RunCmd' }
)

function Read-PluginManifest([string]$path) {
    # UTF-8 regardless of BOM: PS 5.1's Get-Content would guess the ANSI code page.
    [System.IO.File]::ReadAllText($path, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
}

New-Item -ItemType Directory -Path $seedRoot -Force | Out-Null
New-Item -ItemType Directory -Path $distRoot -Force | Out-Null

$built = @()
foreach ($plugin in $plugins) {
    $id = $plugin.Id
    $projectName = $plugin.Project
    $csproj = Join-Path $pluginsRoot "$projectName\$projectName.csproj"
    $manifest = Join-Path $pluginsRoot "$projectName\plugin.json"

    # The host refreshes an installed plugin by comparing plugin.json versions, so the
    # manifest must carry a real version and the id the folder is staged under.
    $manifestJson = Read-PluginManifest $manifest
    $version = [string]$manifestJson.version
    if ($manifestJson.id -ne $id) { throw "plugin.json id '$($manifestJson.id)' does not match '$id' ($manifest)" }
    if ($version -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') { throw "plugin.json version '$version' is not Major.Minor.Patch[.Build] ($manifest)" }

    Write-Host "=== Building $projectName ($id v$version) ==="
    dotnet build $csproj -c Release
    if ($LASTEXITCODE -ne 0) { throw "Build failed for $projectName" }

    $outDir = Join-Path $pluginsRoot "$projectName\bin\Release\net10.0-windows"
    $pluginDll = Join-Path $outDir "$projectName.dll"
    $contractsDll = Join-Path $outDir 'Decklet.Contracts.dll'
    $contractsWpfDll = Join-Path $outDir 'Decklet.Contracts.Wpf.dll'

    foreach ($file in @($pluginDll, $contractsDll, $contractsWpfDll, $manifest)) {
        if (-not (Test-Path $file)) { throw "Expected output not found: $file" }
    }

    # Stage into publish-framework-dependent/plugins/seed/<pluginId>/
    $stageDir = Join-Path $seedRoot $id
    if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
    New-Item -ItemType Directory -Path $stageDir -Force | Out-Null
    Copy-Item $pluginDll -Destination $stageDir
    Copy-Item $contractsDll -Destination $stageDir
    Copy-Item $contractsWpfDll -Destination $stageDir
    Copy-Item $manifest -Destination $stageDir

    # Pack plugins-dist/<pluginId>.zip with <pluginId>/ as the top-level folder.
    $zip = Join-Path $distRoot "$id.zip"
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Compress-Archive -Path $stageDir -DestinationPath $zip -CompressionLevel Optimal

    $built += [pscustomobject]@{ Id = $id; Version = $version; Zip = $zip }
    Write-Host "  staged: $stageDir"
    Write-Host "  packed: $zip"
}

Write-Host ""
Write-Host "=== Plugins built, staged and packed ==="
$built | ForEach-Object {
    $zip = Get-Item $_.Zip
    Write-Host ("  {0,-18} v{1,-8} {2}  ({3} KB)" -f $_.Id, $_.Version, $zip.Name, [math]::Round($zip.Length / 1KB, 1))
}
