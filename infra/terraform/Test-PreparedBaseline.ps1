#Requires -Version 7.0
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$infra = Split-Path $PSScriptRoot -Parent
$templatePath = Join-Path $PSScriptRoot 'generated\template.json'
$manifestPath = Join-Path $PSScriptRoot 'generated\manifest.json'

function Assert-Contract([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Test-PreparedContract {
    $template = Get-Content -LiteralPath $templatePath -Raw | ConvertFrom-Json -AsHashtable
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json -AsHashtable
    Assert-Contract ($manifest.wrapper_version -eq 1 -and $manifest.bicep_version -eq '0.47.16' -and
        $manifest.entry_point -eq 'main.bicep') 'Prepared manifest version/entry point mismatch.'
    Assert-Contract ($manifest.template_sha256 -eq (Get-FileHash $templatePath -Algorithm SHA256).Hash.ToLowerInvariant()) `
        'Prepared template checksum mismatch.'
    foreach ($entry in $manifest.sources.GetEnumerator()) {
        Assert-Contract ($entry.Value -eq (Get-FileHash (Join-Path $infra $entry.Key) -Algorithm SHA256).Hash.ToLowerInvariant()) `
            "Source checksum mismatch: $($entry.Key)"
    }
    Assert-Contract ($template['$schema'] -eq 'https://schema.management.azure.com/schemas/2018-05-01/subscriptionDeploymentTemplate.json#') `
        'Baseline must remain subscription-scoped.'
    $resources = $template.resources
    foreach ($name in @('monitoring', 'containerRegistry', 'containerAppsEnv', 'staticWebApp', 'apim',
            'apimOpenAiApi', 'containerApps', 'apimMcpApi')) {
        Assert-Contract ($resources.ContainsKey($name) -and $resources[$name].type -eq 'Microsoft.Resources/deployments') `
            "Compiled baseline is missing deployment '$name'."
    }
    $apps = @($resources.containerApps.properties.template.resources |
        Where-Object type -eq 'Microsoft.App/containerApps')
    Assert-Contract ($apps.Count -eq 3) 'Baseline must contain API, MCP server and Teams bot apps.'
    foreach ($app in $apps) {
        Assert-Contract ($app.identity.type -eq 'SystemAssigned') "Missing identity on $($app.name)."
    }
    $api = @($apps | Where-Object {
        $_.properties.template.containers[0].env -is [string] -and
        $_.properties.template.containers[0].env.Contains("createObject('name', 'OpenAI__Endpoint'")
    })[0]
    # Bicep emits the concatenated API env array as an ARM expression.
    $environment = [string]$api.properties.template.containers[0].env
    Assert-Contract ($environment.Contains("createObject('name', 'OpenAI__Endpoint', 'value', parameters('apimInferenceEndpoint'))")) `
        'API inference must use the baseline gateway output.'
    Assert-Contract ($environment.Contains("createObject('name', 'OpenAI__ApimSubscriptionKey', 'secretRef', variables('apimSubscriptionKeySecretName'))")) `
        'APIM caller credential must remain a Container Apps secret reference.'
    Assert-Contract ($environment.Contains("createObject('name', 'Security__RequireAuth', 'value', 'true')")) 'API must remain fail-closed.'
    Assert-Contract ($environment.Contains("createObject('name', 'Authentication__Mode', 'value', 'Entra')")) 'Baseline auth must remain Entra.'

    $wrapper = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'main.tf') -Raw
    $projection = [regex]::Match($wrapper, '(?s)output_names\s*=\s*\[(.*?)\]')
    Assert-Contract $projection.Success 'Cannot find baseline output projection.'
    $names = @([regex]::Matches($projection.Groups[1].Value, '"([^"]+)"') | ForEach-Object { $_.Groups[1].Value })
    foreach ($name in $names) {
        Assert-Contract ($template.outputs.ContainsKey($name)) "Wrapper output is not in the real compiled template: $name"
    }
    Assert-Contract ($names -notcontains 'APPLICATIONINSIGHTS_CONNECTION_STRING' -and
        -not ($names -match '(?i)secret|api.?key|connection.?string')) 'Wrapper must not export keys, secrets or connection strings.'
}

Test-PreparedContract
Write-Host 'PASS: compiled baseline topology, managed identities, inference wiring and source/template fingerprints.'

# Mutate the actual emitted artifact, prove the gate fails, and restore exact bytes.
$original = [IO.File]::ReadAllBytes($templatePath)
try {
    [IO.File]::AppendAllText($templatePath, "`n ")
    $rejected = $false
    try { Test-PreparedContract } catch {
        if ($_.Exception.Message -ne 'Prepared template checksum mismatch.') { throw }
        $rejected = $true
    }
    Assert-Contract $rejected 'The modified compiled template was not rejected.'
    Write-Host 'PASS: modified compiled template is rejected (mutation check).'
}
finally {
    [IO.File]::WriteAllBytes($templatePath, $original)
}
Test-PreparedContract

# Preserve mutations of the real emitted artifacts for the Terraform precondition tests.
$templateMutation = Join-Path $PSScriptRoot 'generated\modified-template'
$sourceMutation = Join-Path $PSScriptRoot 'generated\stale-source'
foreach ($directory in @($templateMutation, $sourceMutation)) {
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
    Copy-Item -LiteralPath $templatePath, $manifestPath -Destination $directory
}
[IO.File]::AppendAllText((Join-Path $templateMutation 'template.json'), "`n ")
$staleManifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json -AsHashtable
$staleManifest.sources['main.bicep'] = '0' * 64
$staleManifest | ConvertTo-Json -Depth 10 |
    Set-Content -LiteralPath (Join-Path $sourceMutation 'manifest.json') -Encoding utf8NoBOM
