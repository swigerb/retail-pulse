variable "subscription_id" {
  description = "Target dev subscription GUID. Authentication is supplied separately to AzAPI."
  type        = string
  validation {
    condition     = can(regex("^[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$", var.subscription_id))
    error_message = "subscription_id must be a GUID."
  }
}

variable "environment_name" {
  description = "New, dedicated dev environment name; do not reuse an azd-owned environment."
  type        = string
  default     = "retail-pulse-tf-dev"
  validation {
    condition     = can(regex("^[a-z][a-z0-9-]{0,47}$", var.environment_name))
    error_message = "Use 1-48 lowercase letters, digits or hyphens, beginning with a letter."
  }
}

variable "location" {
  description = "Azure region supporting the canonical baseline services."
  type        = string
  default     = "northcentralus"
}

variable "foundry_account_name" {
  description = "Existing Foundry/OpenAI account; the baseline does not provision this account."
  type        = string
}

variable "foundry_resource_group_name" {
  description = "Existing resource group of the Foundry/OpenAI account, in the same subscription."
  type        = string
}

variable "model_deployment" {
  description = "Existing model deployment name in that account (not a model catalog name)."
  type        = string
}

variable "entra_tenant_id" {
  description = "Tenant GUID of the existing single-tenant SPA/API registration."
  type        = string
  validation {
    condition     = can(regex("^[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$", var.entra_tenant_id)) && var.entra_tenant_id != "00000000-0000-0000-0000-000000000000"
    error_message = "Supply a nonzero Entra tenant GUID; anonymous fallback is not supported here."
  }
}

variable "entra_client_id" {
  description = "Application client GUID of the existing single-tenant SPA/API registration."
  type        = string
  validation {
    condition     = can(regex("^[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$", var.entra_client_id)) && var.entra_client_id != "00000000-0000-0000-0000-000000000000"
    error_message = "Supply a nonzero Entra application client GUID."
  }
}

variable "mcp_gateway_audience" {
  description = "Gateway application client GUID from Setup-McpGatewayIdentity.ps1 -BootstrapOnly; NOT its api:// URI."
  type        = string
  validation {
    condition     = can(regex("^[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$", var.mcp_gateway_audience)) && var.mcp_gateway_audience != "00000000-0000-0000-0000-000000000000"
    error_message = "Supply the nonzero MCP gateway application client GUID."
  }
}

variable "images" {
  description = "Fully qualified application image references. Defaults only bootstrap infrastructure, NOT Retail Pulse code. Persist real immutable references after rollout."
  type = object({
    api       = string
    mcpserver = string
    teamsbot  = string
  })
  default = {
    api       = "mcr.microsoft.com/k8se/quickstart:latest"
    mcpserver = "mcr.microsoft.com/k8se/quickstart:latest"
    teamsbot  = "mcr.microsoft.com/k8se/quickstart:latest"
  }
}

variable "additional_parameters" {
  description = "Optional main.bicep parameters as plain values (not ARM value envelopes). Core inputs above take precedence. Secrets remain in state even though this input is sensitive."
  type        = any
  default     = {}
  sensitive   = true
}
