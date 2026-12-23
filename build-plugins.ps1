# Builds the four Decklet v2 plugins, stages them as seed plugins under the
# framework-dependent publish folder, and packs one distributable zip per plugin.
# Safe to run before build-installer.ps1: missing publish dirs are created on demand.

param(
    # Publish folder whose plugins\seed directory the plugins are staged into.
    # build-portable.ps1 (if still used) passes its self-contained output folder here.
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

New-Item -ItemType Directory -Path $seedRoot -Force | Out-Null
New-Item -ItemType Directory -Path $distRoot -Force | Out-Null

foreach ($plugin in $plugins) {
    $id = $plugin.Id
    $projectName = $plugin.Project
    $csproj = Join-Path $pluginsRoot "$projectName\$projectName.csproj"

    Write-Host "=== Building $projectName ==="
    dotnet build $csproj -c Release
    if ($LASTEXITCODE -ne 0) { throw "Build failed for $projectName" }

    $outDir = Join-Path $pluginsRoot "$projectName\bin\Release\net10.0-windows"
    $pluginDll = Join-Path $outDir "$projectName.dll"
    $contractsDll = Join-Path $outDir 'Decklet.Contracts.dll'
    $contractsWpfDll = Join-Path $outDir 'Decklet.Contracts.Wpf.dll'
    $manifest = Join-Path $pluginsRoot "$projectName\plugin.json"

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

    Write-Host "  staged: $stageDir"
    Write-Host "  packed: $zip"
}

Write-Host ""
Write-Host "=== Plugins built, staged and packed ==="
Get-ChildItem $distRoot -Filter '*.zip' | ForEach-Object {
    Write-Host ("  {0}  ({1} KB)" -f $_.Name, [math]::Round($_.Length / 1KB, 1))
}
