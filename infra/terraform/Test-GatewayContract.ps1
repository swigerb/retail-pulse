#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'GatewayContract.ps1')

# Contract-only in-memory fixtures, not a Bicep implementation or deployment proof.
$valid = @{
    '$schema' = 'https://schema.management.azure.com/schemas/2019-04-01/deploymentTemplate.json#'
    parameters = @{
        gatewayName = @{ type = 'string' }
        foundryAccountName = @{ type = 'string' }
        foundryResourceGroupName = @{ type = 'string' }
        deploymentName = @{ type = 'string' }
        modelAlias = @{ type = 'string' }
        callerPrincipalId = @{ type = 'string' }
        callerPrincipalType = @{ type = 'string' }
    }
    outputs = @{
        inferenceEndpoint = @{ type = 'string'; value = 'https://gateway.example.invalid/default/models/openai/v1' }
        modelAliasName = @{ type = 'string'; value = 'retail-chat' }
    }
}
Assert-StandaloneGatewayContract -Template $valid
$valid.parameters.location = @{ type = 'string'; defaultValue = "[resourceGroup().location]" }
Assert-StandaloneGatewayContract -Template $valid
Write-Host 'PASS: standalone contract accepts exact parameters/outputs, with or without optional location.'

$cases = @(
    @{ Name = 'missing caller principal'; Change = { param($t) $t.parameters.Remove('callerPrincipalId') | Out-Null }; Error = "Standalone gateway contract requires string parameter 'callerPrincipalId'." }
    @{ Name = 'wrong parameter type'; Change = { param($t) $t.parameters.modelAlias.type = 'array' }; Error = "Standalone gateway contract requires string parameter 'modelAlias'." }
    @{ Name = 'unknown parameter'; Change = { param($t) $t.parameters.invented = @{ type = 'string' } }; Error = "Standalone gateway contract has an unsupported parameter 'invented'." }
    @{ Name = 'required location'; Change = { param($t) $t.parameters.location.Remove('defaultValue') | Out-Null }; Error = 'Standalone gateway location must be an optional string.' }
    @{ Name = 'wrong scope'; Change = { param($t) $t['$schema'] = 'subscription-scope' }; Error = 'Standalone gateway must be a resource-group-scoped Bicep entry point.' }
    @{ Name = 'missing alias output'; Change = { param($t) $t.outputs.Remove('modelAliasName') | Out-Null }; Error = "Standalone gateway contract requires string output 'modelAliasName'." }
    @{ Name = 'wrong endpoint output type'; Change = { param($t) $t.outputs.inferenceEndpoint.type = 'secureString' }; Error = "Standalone gateway contract requires string output 'inferenceEndpoint'." }
)
foreach ($case in $cases) {
    $fixture = $valid | ConvertTo-Json -Depth 10 | ConvertFrom-Json -AsHashtable
    & $case.Change $fixture
    $rejected = $false
    try { Assert-StandaloneGatewayContract -Template $fixture } catch {
        if ($_.Exception.Message -ne $case.Error) { throw }
        $rejected = $true
    }
    if (-not $rejected) { throw "Contract accepted invalid case: $($case.Name)" }
    Write-Host "PASS: standalone contract rejects $($case.Name)."
}
