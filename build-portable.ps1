# Builds the portable (免安装) distribution: a self-contained publish of Decklet.App
# (carries its own .NET Desktop Runtime — nothing to install on the target machine),
# stages the seed plugins, and packs one zip you can copy to any x64 Windows 10+ box.
param(
    [string]$ZipPath = (Join-Path $PSScriptRoot 'decklet-portable.zip')
)
$ErrorActionPreference = 'Stop'
$repoRoot = $PSScriptRoot
$publishDir = Join-Path $repoRoot 'publish-portable'

# ── Step 1: self-contained publish ──────────────────────────────────────────
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }

Write-Host "=== Publishing self-contained (win-x64) ==="
dotnet publish (Join-Path $repoRoot 'src\Decklet.App\Decklet.App.csproj') `
    -c Release -r win-x64 `
    --self-contained true `
    /p:DebugType=none /p:DebugSymbols=false `
    -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "Publish failed" }

# Remove dev-only payloads the publish can drop; keep everything else (the runtime
# assemblies ARE the point of this distribution).
Get-ChildItem $publishDir -File |
    Where-Object { $_.Extension -in '.pdb', '.xml' } |
    Remove-Item -Force

# ── Step 2: stage seed plugins into the portable folder ─────────────────────
Write-Host ""
Write-Host "=== Staging preinstalled plugins ==="
& (Join-Path $repoRoot 'build-plugins.ps1') -PublishDir $publishDir
if ($LASTEXITCODE -ne 0) { throw "build-plugins.ps1 failed" }

# ── Step 3: pack the zip (Decklet/ as the top-level folder) ─────────────────
Write-Host ""
Write-Host "=== Packing $ZipPath ==="
if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
$stage = Join-Path $env:TEMP ("decklet-portable-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $stage | Out-Null
Copy-Item $publishDir -Destination (Join-Path $stage 'Decklet') -Recurse
Compress-Archive -Path (Join-Path $stage 'Decklet') -DestinationPath $ZipPath -CompressionLevel Optimal
Remove-Item $stage -Recurse -Force

Write-Host ""
Write-Host "=== Portable distribution complete ==="
$zipSize = [math]::Round((Get-Item $ZipPath).Length / 1MB, 1)
$dirSize = [math]::Round((Get-ChildItem $publishDir -Recurse -File | Measure-Object Length -Sum).Sum / 1MB, 1)
Write-Host ("  folder: {0}  ({1} MB)" -f $publishDir, $dirSize)
Write-Host ("  zip:    {0}  ({1} MB)" -f $ZipPath, $zipSize)
Write-Host "  Copy the zip anywhere, unzip, run Decklet\Decklet.exe — no installer, no runtime download needed."
