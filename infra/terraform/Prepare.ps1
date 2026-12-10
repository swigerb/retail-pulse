#Requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('baseline', 'standalone-gateway')]
    [string]$EntryPoint = 'baseline'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$requiredBicepVersion = '0.47.16'
$infra = Split-Path $PSScriptRoot -Parent
$sourceName = if ($EntryPoint -eq 'baseline') { 'main.bicep' } else { 'standalone-gateway.bicep' }
$source = Join-Path $infra $sourceName
$artifactRoot = if ($EntryPoint -eq 'baseline') { $PSScriptRoot } else { Join-Path $PSScriptRoot 'standalone-gateway' }
$generated = Join-Path $artifactRoot 'generated'

if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
    throw "Missing infra\$sourceName. Integrate the reviewed standalone-gateway Bicep source and its dependencies before preparing this entry point. No substitute gateway is generated."
}

$version = (& az bicep version --only-show-errors | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or $version -notmatch "Bicep CLI version $([regex]::Escape($requiredBicepVersion))(\s|$)") {
    throw "Wrapper v1 requires installed Bicep $requiredBicepVersion. Install that exact version using your approved tooling source; no automatic installation is performed."
}

New-Item -ItemType Directory -Path $generated -Force | Out-Null
$templatePath = Join-Path $generated 'template.json'
$manifestPath = Join-Path $generated 'manifest.json'
# Invalidate previous preparation before compiling, including on build/contract failures.
Remove-Item -LiteralPath $manifestPath -Force -ErrorAction SilentlyContinue
& az bicep build --file $source --outfile $templatePath --no-restore --only-show-errors
if ($LASTEXITCODE -ne 0) { throw "Bicep compilation failed for infra\$sourceName." }
$template = Get-Content -LiteralPath $templatePath -Raw | ConvertFrom-Json -AsHashtable

if ($EntryPoint -eq 'standalone-gateway') {
    . (Join-Path $PSScriptRoot 'GatewayContract.ps1')
    Assert-StandaloneGatewayContract -Template $template
}

$sources = [ordered]@{}
$wrapperPrefix = $PSScriptRoot + [IO.Path]::DirectorySeparatorChar
$files = Get-ChildItem -LiteralPath $infra -File -Recurse |
    Where-Object { $_.Extension -in '.bicep', '.json', '.xml' -and -not $_.FullName.StartsWith($wrapperPrefix, [StringComparison]::OrdinalIgnoreCase) }
foreach ($file in ($files | Sort-Object FullName)) {
    $relative = [IO.Path]::GetRelativePath($infra, $file.FullName).Replace('\', '/')
    $sources[$relative] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
}
$manifest = [ordered]@{
    wrapper_version = 1
    bicep_version = $requiredBicepVersion
    entry_point = $sourceName
    template_sha256 = (Get-FileHash -LiteralPath $templatePath -Algorithm SHA256).Hash.ToLowerInvariant()
    sources = $sources
}
$manifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $manifestPath -Encoding utf8NoBOM
Write-Host "Prepared wrapper v1 / $EntryPoint using Bicep $requiredBicepVersion. Generated files are local-only; reprepare after infra changes."
