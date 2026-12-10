function Assert-StandaloneGatewayContract {
    param([Parameter(Mandatory)][System.Collections.IDictionary]$Template)

    if ($Template['$schema'] -ne 'https://schema.management.azure.com/schemas/2019-04-01/deploymentTemplate.json#') {
        throw 'Standalone gateway must be a resource-group-scoped Bicep entry point.'
    }
    $requiredParameters = @('gatewayName', 'foundryAccountName', 'foundryResourceGroupName',
        'deploymentName', 'modelAlias', 'callerPrincipalId', 'callerPrincipalType')
    foreach ($name in $requiredParameters) {
        if (-not $Template.parameters.Contains($name) -or $Template.parameters[$name].type -ne 'string') {
            throw "Standalone gateway contract requires string parameter '$name'."
        }
    }
    foreach ($name in $Template.parameters.Keys) {
        if ($name -notin $requiredParameters -and $name -ne 'location') {
            throw "Standalone gateway contract has an unsupported parameter '$name'."
        }
    }
    if ($Template.parameters.Contains('location') -and
        ($Template.parameters.location.type -ne 'string' -or -not $Template.parameters.location.Contains('defaultValue'))) {
        throw 'Standalone gateway location must be an optional string.'
    }
    foreach ($name in @('inferenceEndpoint', 'modelAliasName')) {
        if (-not $Template.outputs.Contains($name) -or $Template.outputs[$name].type -ne 'string') {
            throw "Standalone gateway contract requires string output '$name'."
        }
    }
}
