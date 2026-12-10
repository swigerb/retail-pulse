param foundryAccountName string
param gatewayPrincipalId string

resource foundry 'Microsoft.CognitiveServices/accounts@2025-06-01' existing = {
  name: foundryAccountName
}
var foundryUser = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '53ca6127-db72-4b80-b1b0-d745d6d5456d')
resource access 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: foundry
  name: guid(foundry.id, gatewayPrincipalId, foundryUser)
  properties: {
    roleDefinitionId: foundryUser
    principalId: gatewayPrincipalId
    principalType: 'ServicePrincipal'
  }
}
output roleAssignmentId string = access.id
