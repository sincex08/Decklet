# Builds the Decklet plugins, stages them as seed plugins under the framework-dependent
# publish folder, and packs plugins-dist\<id>-<version>.zip plus index.json — the update
# feed PluginUpdateService downloads from the "plugins" GitHub release.
# Safe to run before build-installer.ps1: missing publish dirs are created on demand.

param(
    # Publish folder whose plugins\seed directory the plugins are staged into.
    # build-installer.ps1 passes its framework-dependent output folder here.
    [string]$PublishDir = (Join-Path $PSScriptRoot 'publish-framework-dependent'),

    # Base URL the zips will be downloadable from once uploaded; written into index.json
    # as <base>/<id>-<version>.zip. Must match the tag the publish step uploads to.
    [string]$ReleaseBaseUrl = 'https://github.com/sincex08/Decklet/releases/download/plugins'
)
$ErrorActionPreference = 'Stop'
$repoRoot = $PSScriptRoot
$pluginsRoot = Join-Path $repoRoot 'src\Plugins'
$publishRoot = $PublishDir
$seedRoot = Join-Path $publishRoot 'plugins\seed'
$distRoot = Join-Path $repoRoot 'plugins-dist'

$plugins = @(
    @{ Id = 'decklet.viewip';    Project = 'Decklet.Plugins.ViewIp' },
    @{ Id = 'decklet.runcmd';    Project = 'Decklet.Plugins.RunCmd' },
    @{
        Id = 'decklet.cliphopper'; Project = 'Decklet.Plugins.Cliphopper'
        # WinRT Bluetooth needs a Windows-SDK-pinned TFM, and this plugin ships its
        # service and WinRT projections as private dependencies. deps.json must sit next
        # to the entry assembly for AssemblyDependencyResolver to locate them.
        TargetFramework = 'net10.0-windows10.0.19041.0'
        RuntimeFiles = @(
            'Decklet.Services.Cliphopper.dll',
            'Microsoft.Windows.SDK.NET.dll',
            'WinRT.Runtime.dll',
            'Decklet.Plugins.Cliphopper.deps.json'
        )
    }
)

function Read-PluginManifest([string]$path) {
    # UTF-8 regardless of BOM: PS 5.1's Get-Content would guess the ANSI code page.
    [System.IO.File]::ReadAllText($path, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
}

# [version] leaves missing parts as -1; normalise so '1.0.1' equals a DLL's '1.0.1.0'.
function Normalize-Version([version]$v) {
    New-Object version ($v.Major, $v.Minor, [Math]::Max(0, $v.Build), [Math]::Max(0, $v.Revision))
}

# The seed must mirror exactly what this build ships: a plugin dropped from $plugins
# would otherwise survive from an earlier run and still be bundled into the installer.
if (Test-Path $seedRoot) { Remove-Item $seedRoot -Recurse -Force }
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

    $tfm = if ($plugin.ContainsKey('TargetFramework')) { [string]$plugin['TargetFramework'] } else { 'net10.0-windows' }
    $outDir = Join-Path $pluginsRoot "$projectName\bin\Release\$tfm"
    $pluginDll = Join-Path $outDir "$projectName.dll"
    $contractsDll = Join-Path $outDir 'Decklet.Contracts.dll'
    $contractsWpfDll = Join-Path $outDir 'Decklet.Contracts.Wpf.dll'

    $runtimeFiles = if ($plugin.ContainsKey('RuntimeFiles')) { @($plugin.RuntimeFiles) } else { @() }
    $payloadFiles = @($pluginDll, $contractsDll, $contractsWpfDll)
    foreach ($name in $runtimeFiles) {
        $payloadFiles += (Join-Path $outDir $name)
    }
    foreach ($file in @($payloadFiles + @($manifest))) {
        if (-not (Test-Path $file)) { throw "Expected output not found: $file" }
    }

    # Stage into publish-framework-dependent/plugins/seed/<pluginId>/
    $stageDir = Join-Path $seedRoot $id
    if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
    New-Item -ItemType Directory -Path $stageDir -Force | Out-Null
    foreach ($file in $payloadFiles) { Copy-Item $file -Destination $stageDir }
    Copy-Item $manifest -Destination $stageDir

    # The DLL's file version must be the manifest version (csproj reads plugin.json), so a
    # plugin's version is the same number everywhere: plugin.json, DLL properties, index.json.
    $fileVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($pluginDll).FileVersion
    if (-not $fileVersion -or (Normalize-Version ([version]$fileVersion)) -ne (Normalize-Version ([version]$version))) {
        throw "$projectName.dll has file version '$fileVersion' but plugin.json says '$version' ($manifest)"
    }

    # Pack plugins-dist/<pluginId>-<version>.zip with <pluginId>/ as the top-level folder.
    $zipName = "$id-$version.zip"
    $zip = Join-Path $distRoot $zipName
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Compress-Archive -Path $stageDir -DestinationPath $zip -CompressionLevel Optimal

    $minHost = if ($manifestJson.PSObject.Properties['minHostVersion']) { [string]$manifestJson.minHostVersion } else { $null }
    $notes = if ($manifestJson.PSObject.Properties['notes']) { [string]$manifestJson.notes } else { $null }
    $built += [pscustomobject]@{
        Id = $id; Version = $version; MinHostVersion = $minHost; Notes = $notes
        Name = [string]$manifestJson.name; Description = [string]$manifestJson.description
        Zip = $zip; ZipName = $zipName; ZipInfo = (Get-Item $zip)
    }
    Write-Host "  staged: $stageDir"
    Write-Host "  packed: $zip ($([math]::Round((Get-Item $zip).Length / 1KB, 1)) KB)"
}

# Drop zips of plugins this build no longer produces.
$builtNames = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
foreach ($name in $built.ZipName) { [void]$builtNames.Add($name) }
foreach ($stale in (Get-ChildItem $distRoot -Filter '*.zip' | Where-Object { -not $builtNames.Contains($_.Name) })) {
    Remove-Item $stale.FullName -Force
    Write-Host "  removed stale $($stale.Name)"
}

# index.json — the update feed. Uploaded next to the zips; PluginUpdateService parses it.
$index = [ordered]@{
    generatedAt = [DateTimeOffset]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
    plugins = @($built | ForEach-Object {
        $entry = [ordered]@{
            id = $_.Id
            version = $_.Version
            name = $_.Name
            description = $_.Description
            url = "$($ReleaseBaseUrl.TrimEnd('/'))/$($_.ZipName)"
            sha256 = (Get-FileHash $_.Zip -Algorithm SHA256).Hash.ToLowerInvariant()
            size = $_.ZipInfo.Length
        }
        if ($_.MinHostVersion) { $entry.minHostVersion = $_.MinHostVersion }
        if ($_.Notes) { $entry.notes = $_.Notes }
        $entry
    })
}
$indexPath = Join-Path $distRoot 'index.json'
[System.IO.File]::WriteAllText($indexPath, ($index | ConvertTo-Json -Depth 5), (New-Object System.Text.UTF8Encoding $false))

Write-Host ""
Write-Host "=== Plugins built, staged and packed ($distRoot) ==="
$built | ForEach-Object {
    Write-Host ("  {0,-18} v{1,-8} {2,-28} {3,7} KB" -f $_.Id, $_.Version, $_.ZipName, [math]::Round($_.ZipInfo.Length / 1KB, 1))
}
Write-Host "  index: $indexPath  (urls under $ReleaseBaseUrl)"
