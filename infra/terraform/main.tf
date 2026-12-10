locals {
  parameters = merge(var.additional_parameters, {
    environmentName            = var.environment_name
    location                   = var.location
    aiFoundryAccountName       = var.foundry_account_name
    aiFoundryResourceGroupName = var.foundry_resource_group_name
    openAiDeployment           = var.model_deployment
    entraTenantId              = var.entra_tenant_id
    entraClientId              = var.entra_client_id
    mcpGatewayAudience         = var.mcp_gateway_audience
    apiImageName               = var.images.api
    mcpServerImageName         = var.images.mcpserver
    teamsBotImageName          = var.images.teamsbot
  })
}

module "baseline" {
  source          = "./modules/arm-deployment"
  name            = "retail-pulse-${var.environment_name}"
  parent_id       = "/subscriptions/${var.subscription_id}"
  location        = var.location
  source_root     = abspath("${path.module}/..")
  artifact_dir    = abspath("${path.module}/generated")
  entry_point     = "main.bicep"
  template_schema = "https://schema.management.azure.com/schemas/2018-05-01/subscriptionDeploymentTemplate.json#"
  parameters      = local.parameters
  output_names = [
    "AZURE_RESOURCE_GROUP",
    "AZURE_CONTAINER_REGISTRY_ENDPOINT", "AZURE_CONTAINER_REGISTRY_NAME", "AZURE_CONTAINER_REGISTRY_RESOURCE_ID",
    "AZURE_CONTAINER_APPS_ENVIRONMENT_ID", "AZURE_CONTAINER_APPS_ENVIRONMENT_NAME",
    "AZURE_API_APP_NAME", "AZURE_API_APP_URL", "AZURE_MCP_SERVER_APP_NAME", "AZURE_MCP_SERVER_APP_URL",
    "AZURE_TEAMS_BOT_APP_NAME", "AZURE_TEAMS_BOT_APP_URL",
    "AZURE_STATIC_WEB_APP_NAME", "AZURE_FRONTEND_APP_NAME", "AZURE_FRONTEND_APP_URL",
    "AZURE_APIM_NAME", "AZURE_APIM_GATEWAY_URL", "AZURE_APIM_INFERENCE_ENDPOINT",
    "AZURE_APIM_INFERENCE_API_NAME", "AZURE_APIM_INFERENCE_SUBSCRIPTION_NAME",
    "AZURE_APIM_PRINCIPAL_ID", "AZURE_APIM_MCP_ENDPOINT", "AZURE_MCP_GATEWAY_AUDIENCE",
    "AZURE_APIM_BACKEND_POOL_ENABLED", "AZURE_APIM_ROUTE_BACKEND_ID",
    "AZURE_APIM_PRIMARY_BACKEND_ID", "AZURE_APIM_SECONDARY_BACKEND_ID",
    "AZURE_LOG_ANALYTICS_WORKSPACE_ID",
    "AZURE_CONTENT_SAFETY_ENABLED", "AZURE_CONTENT_SAFETY_RESOURCE_ID", "AZURE_CONTENT_SAFETY_NAME",
    "AZURE_CONTENT_SAFETY_ENDPOINT", "AZURE_AI_SEARCH_ENABLED", "AZURE_AI_SEARCH_RESOURCE_ID",
    "AZURE_AI_SEARCH_ENDPOINT", "AZURE_AI_SEARCH_NAME",
    "AZURE_SEMANTIC_CACHE_ENABLED", "AZURE_SEMANTIC_CACHE_NAME", "AZURE_SEMANTIC_CACHE_RESOURCE_ID",
    "AZURE_SEMANTIC_CACHE_HOST", "AZURE_SEMANTIC_CACHE_TTL_SECONDS",
    "AZURE_API_CENTER_ENABLED", "AZURE_API_CENTER_NAME", "AZURE_API_CENTER_RESOURCE_ID",
    "AZURE_API_CENTER_APIM_SOURCE_NAME",
    "MCP_SERVER_BASE_URL", "RETAIL_PULSE_FRONTEND_ORIGIN", "VITE_API_ORIGIN", "VITE_AUTH_MODE",
    "VITE_ENTRA_TENANT_ID", "VITE_ENTRA_CLIENT_ID", "VITE_ENTRA_API_SCOPE", "VITE_ENTRA_AUDIENCE",
    "VITE_FEATURE_CAMPAIGN_PLANNER", "VITE_FEATURE_COMPETITIVE", "VITE_FEATURE_KNOWLEDGE_BASE",
    "VITE_FEATURE_HEALTH_COUNCIL", "VITE_FEATURE_SECURITY", "VITE_FEATURE_CARDS",
    "VITE_FEATURE_STORES", "VITE_FEATURE_FINANCIALS", "VITE_FEATURE_PORTFOLIO", "VITE_FEATURE_OBSERVABILITY",
  ]
}

output "deployment_outputs" {
  description = "Allowlisted non-secret Bicep outputs for hooks and application rollout; not the raw ARM response."
  value       = module.baseline.outputs
}
