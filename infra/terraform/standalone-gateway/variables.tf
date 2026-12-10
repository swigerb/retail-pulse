variable "subscription_id" {
  description = "Subscription containing the existing gateway and Foundry resource groups."
  type        = string
}
variable "resource_group_name" {
  description = "Existing dedicated gateway resource group; not owned by this root."
  type        = string
}
variable "gateway_name" {
  description = "Name of the additional standalone gateway, not the baseline APIM name."
  type        = string
  validation {
    condition     = length(var.gateway_name) <= 35 && can(regex("^[a-z][a-z0-9-]+$", var.gateway_name))
    error_message = "Use 2-35 lowercase letters, digits or hyphens, starting with a letter."
  }
}
variable "foundry_account_name" {
  description = "Existing Foundry account."
  type        = string
}
variable "foundry_resource_group_name" {
  description = "Existing Foundry resource group."
  type        = string
}
variable "model_deployment" {
  description = "Existing backend model deployment name."
  type        = string
}
variable "model_alias" {
  description = "Public model alias exposed by the standalone gateway."
  type        = string
}
variable "caller_principal_id" {
  description = "Caller Entra object/principal GUID, NOT application/client ID."
  type        = string
}
variable "caller_principal_type" {
  type        = string
  description = "Entra principal type used by the Bicep role assignment."
  default     = "ServicePrincipal"
  validation {
    condition     = contains(["ServicePrincipal", "User", "Group"], var.caller_principal_type)
    error_message = "Use ServicePrincipal, User or Group."
  }
}
variable "location" {
  description = "Optional Bicep location override; null uses the entry point default."
  type        = string
  default     = null
}
