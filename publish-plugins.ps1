# Uploads plugins-dist\<id>-<version>.zip + index.json to the rolling GitHub release the
# plugin update feed downloads from (PluginUpdateService.DefaultIndexUrl), and removes
# superseded plugin zips from that release. Run build-plugins.ps1 first.
#
# Needs the GitHub CLI (gh): preinstalled on GitHub-hosted runners, which is how
# .github/workflows/publish-plugins.yml uses it. On a developer machine run
# `gh auth login` once, then:  .\build-plugins.ps1; .\publish-plugins.ps1
#
# -CheckOnly validates the dist folder and prints what would happen, without touching GitHub.

param(
    [string]$DistDir = (Join-Path $PSScriptRoot 'plugins-dist'),

    # Owner/repo that hosts the release. Defaults to the "origin" remote.
    [string]$Repo = '',

    # Rolling tag the update feed lives under. Must match the base URL build-plugins.ps1
    # baked into index.json.
    [string]$Tag = 'plugins',

    # Commit the tag is created on when the release does not exist yet.
    # Actions passes github.sha; locally it defaults to HEAD.
    [string]$Target = '',

    [switch]$CheckOnly
)

$ErrorActionPreference = 'Stop'
# gh writes progress to stderr; judge it by exit code instead of throwing on stderr.
$PSNativeCommandUseErrorActionPreference = $false

# ── Resolve repo ───────────────────────────────────────────────────────────
if (-not $Repo) {
    $origin = git -C $PSScriptRoot remote get-url origin
    if ($origin -notmatch 'github\.com[:/](?<owner>[^/]+)/(?<repo>[^/]+?)(\.git)?/?$') {
        throw "Cannot derive owner/repo from origin '$origin'; pass -Repo owner/name"
    }
    $Repo = "$($Matches.owner)/$($Matches.repo)"
}
$Repo = $Repo.Trim('/')

# ── Validate the dist folder against index.json ────────────────────────────
$indexPath = Join-Path $DistDir 'index.json'
if (-not (Test-Path $indexPath)) { throw "Nothing to publish: '$indexPath' missing. Run build-plugins.ps1 first." }
$index = [System.IO.File]::ReadAllText($indexPath, [System.Text.Encoding]::UTF8) | ConvertFrom-Json

$baseUrl = "https://github.com/$Repo/releases/download/$Tag"
$listed = @($index.plugins | ForEach-Object { [string]$_.url })
foreach ($url in $listed) {
    if (-not $url.StartsWith("$baseUrl/", [StringComparison]::OrdinalIgnoreCase)) {
        throw "index.json url '$url' is not under '$baseUrl'. Rebuild with: build-plugins.ps1 -ReleaseBaseUrl $baseUrl"
    }
}

$expected = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
foreach ($entry in $index.plugins) {
    $name = Split-Path ([string]$entry.url) -Leaf
    [void]$expected.Add($name)
    $file = Join-Path $DistDir $name
    if (-not (Test-Path $file)) { throw "index.json lists '$name' but '$DistDir' has no such zip" }
    $sha = (Get-FileHash $file -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($sha -ne ([string]$entry.sha256).ToLowerInvariant()) { throw "$($entry.id): index.json sha256 does not match '$name' on disk. Rebuild first." }
    if ((Get-Item $file).Length -ne [long]$entry.size) { throw "$($entry.id): index.json size does not match '$name' on disk. Rebuild first." }
}

$zips = @(Get-ChildItem $DistDir -Filter '*.zip')
foreach ($zip in $zips) {
    if (-not $expected.Contains($zip.Name)) { throw "'$($zip.Name)' is not listed in index.json (stale?). Rerun build-plugins.ps1." }
}

$files = @($zips | ForEach-Object FullName) + $indexPath

Write-Host "repo:   $Repo"
Write-Host "tag:    $Tag  (feed: $baseUrl/index.json)"
Write-Host "upload: $($zips.Count) zip + index.json"
foreach ($f in $files) { Write-Host ("        {0}  ({1} KB)" -f (Split-Path $f -Leaf), [math]::Round((Get-Item $f).Length / 1KB, 1)) }

if ($CheckOnly) {
    Write-Host 'CheckOnly: dist folder is consistent; GitHub not contacted.'
    return
}

# ── Talk to GitHub ─────────────────────────────────────────────────────────
if (-not (Get-Command gh -ErrorAction SilentlyContinue)) { throw 'gh (GitHub CLI) is not installed or not on PATH' }
if (-not $Target) { $Target = (git -C $PSScriptRoot rev-parse HEAD).Trim() }

$existingJson = gh release view $Tag --repo $Repo --json assets 2>$null
if ($LASTEXITCODE -ne 0) {
    # First publish: create the release. --latest=false keeps the repo's "Latest" badge
    # on the newest host release instead of this rolling feed.
    $notes = 'Rolling plugin feed. The zip files and index.json here are managed by ' +
             'publish-plugins.ps1 / the "Publish plugins" workflow. Do not edit by hand.'
    gh release create $Tag --repo $Repo --target $Target --title 'Plugins' --notes $notes --latest=false
    if ($LASTEXITCODE -ne 0) { throw "Could not create release '$Tag' on $Repo" }
    $assets = @()
}
else {
    $assets = @(($existingJson | ConvertFrom-Json).assets | ForEach-Object { [string]$_.name })
}

gh release upload $Tag @files --repo $Repo --clobber
if ($LASTEXITCODE -ne 0) { throw "Uploading to release '$Tag' failed" }

# Superseded zips: same plugin, older version (name matches <id>-<version>.zip but is not
# what this build produced). index.json and anything else on the release are left alone.
$superseded = @($assets | Where-Object { $_ -match '^(.+)-\d+(\.\d+){2,3}\.zip$' -and -not $expected.Contains($_) })
foreach ($name in $superseded) {
    gh release delete-asset $Tag $name --repo $Repo --yes
    if ($LASTEXITCODE -ne 0) { Write-Warning "Could not delete superseded asset '$name' from release '$Tag'" }
    else { Write-Host "deleted superseded $name" }
}

Write-Host ''
Write-Host "=== Published to release '$Tag' on $Repo ==="
foreach ($entry in $index.plugins) {
    Write-Host ("  {0,-18} v{1,-8} {2}" -f $entry.id, $entry.version, $entry.url)
}
