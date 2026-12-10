module "gateway" {
  source          = "../modules/arm-deployment"
  name            = "retail-pulse-standalone-${var.gateway_name}"
  parent_id       = "/subscriptions/${var.subscription_id}/resourceGroups/${var.resource_group_name}"
  location        = null
  source_root     = abspath("${path.module}/../..")
  artifact_dir    = abspath("${path.module}/generated")
  entry_point     = "standalone-gateway.bicep"
  template_schema = "https://schema.management.azure.com/schemas/2019-04-01/deploymentTemplate.json#"
  parameters = merge({
    gatewayName              = var.gateway_name
    foundryAccountName       = var.foundry_account_name
    foundryResourceGroupName = var.foundry_resource_group_name
    deploymentName           = var.model_deployment
    modelAlias               = var.model_alias
    callerPrincipalId        = var.caller_principal_id
    callerPrincipalType      = var.caller_principal_type
  }, var.location == null ? {} : { location = var.location })
  output_names = ["inferenceEndpoint", "modelAliasName"]
}

output "inference_endpoint" {
  description = "OpenAI v1 base, including /default/models/openai/v1; do not append another /openai."
  value       = module.gateway.outputs.inferenceEndpoint
  precondition {
    condition     = can(regex("^https://[a-zA-Z0-9.-]+/default/models/openai/v1/?$", module.gateway.outputs.inferenceEndpoint))
    error_message = "Standalone gateway must return a credential-free HTTPS /default/models/openai/v1 base."
  }
}

output "model_alias" {
  description = "Use for both OpenAI:Deployment and OpenAI:RouterDeployment."
  value       = module.gateway.outputs.modelAliasName
  precondition {
    condition     = module.gateway.outputs.modelAliasName == var.model_alias
    error_message = "Standalone gateway returned an alias different from model_alias."
  }
}
