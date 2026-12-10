targetScope = 'resourceGroup'

@minLength(1)
@maxLength(24)
param gatewayName string
param location string = resourceGroup().location
param foundryAccountName string
param foundryResourceGroupName string
param deploymentName string
@minLength(1)
param modelAlias string
@description('Object ID of the API managed identity or a local test user. Not an application/client ID.')
param callerPrincipalId string
@allowed(['ServicePrincipal', 'User'])
param callerPrincipalType string = 'ServicePrincipal'

resource foundry 'Microsoft.CognitiveServices/accounts@2025-06-01' existing = {
  name: foundryAccountName
  scope: resourceGroup(foundryResourceGroupName)
}
resource deployment 'Microsoft.CognitiveServices/accounts/deployments@2025-06-01' existing = {
  parent: foundry
  name: deploymentName
}

#disable-next-line BCP081
resource gateway 'Microsoft.ApiManagement/aigateways@2026-11-01' = {
  name: gatewayName
  location: location
  identity: { type: 'SystemAssigned' }
  properties: {}
}
#disable-next-line BCP081
resource workspace 'Microsoft.ApiManagement/aigateways/workspaces@2026-11-01' existing = {
  parent: gateway
  name: 'default'
}

module backendAccess 'modules/standalone-gateway-foundry-access.bicep' = {
  name: 'gateway-access-${uniqueString(gateway.id)}'
  scope: resourceGroup(foundryResourceGroupName)
  params: {
    foundryAccountName: foundryAccountName
    gatewayPrincipalId: gateway.identity.principalId
  }
}
#disable-next-line BCP081
resource modelProvider 'Microsoft.ApiManagement/aigateways/workspaces/modelProviders@2026-11-01' = {
  parent: workspace
  name: 'retail-foundry'
  dependsOn: [backendAccess]
  properties: {
    displayName: 'Retail Pulse Foundry'
    modelProviderType: 'Foundry'
    foundry: {
      endpoint: { url: foundry.properties.endpoint }
      resourceIds: [foundry.id]
    }
    authentication: { managedIdentity: { resource: 'https://cognitiveservices.azure.com/' } }
  }
}
#disable-next-line BCP081
resource model 'Microsoft.ApiManagement/aigateways/workspaces/modelProviders/models@2026-11-01' = {
  parent: modelProvider
  name: deploymentName
  properties: {
    displayName: deploymentName
    supportedEndpoints: ['/openai/v1/chat/completions']
    deployment: {
      resourceId: deployment.id
      // Foundry's v1 runtime addresses the deployment, not the underlying catalog model.
      modelName: deployment.name
      modelVersion: deployment.properties.model.version
    }
  }
}
#disable-next-line BCP081
resource alias 'Microsoft.ApiManagement/aigateways/workspaces/aliases@2026-11-01' = {
  parent: workspace
  name: modelAlias
  properties: {
    aliasName: modelAlias
    backendModels: [{ resourceId: model.id }]
  }
}
var modelsUser = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'a6b68e3d-a1f0-4c60-8678-237c050cf4ea')
resource caller 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: alias
  name: guid(alias.id, callerPrincipalId, modelsUser)
  properties: {
    roleDefinitionId: modelsUser
    principalId: callerPrincipalId
    principalType: callerPrincipalType
  }
}

output inferenceEndpoint string = 'https://${gateway.properties.frontend.defaultHostname}/default/models/openai/v1'
output modelAliasName string = modelAlias
output backendRoleAssignmentId string = backendAccess.outputs.roleAssignmentId
