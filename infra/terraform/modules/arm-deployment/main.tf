terraform {
  required_providers {
    azapi = {
      source  = "Azure/azapi"
      version = "= 2.8.0"
    }
  }
}

locals {
  template = try(jsondecode(file("${var.artifact_dir}/template.json")), {})
  manifest = try(jsondecode(file("${var.artifact_dir}/manifest.json")), {})
}

resource "azapi_resource" "deployment" {
  type                      = "Microsoft.Resources/deployments@2022-09-01"
  name                      = var.name
  parent_id                 = var.parent_id
  location                  = var.location
  schema_validation_enabled = false
  response_export_values    = [for name in var.output_names : "properties.outputs.${name}"]
  body = {
    properties = {
      mode       = "Incremental"
      template   = local.template
      parameters = { for name, value in var.parameters : name => { value = value } }
    }
  }

  lifecycle {
    precondition {
      condition = (
        try(local.manifest.wrapper_version == 1, false) &&
        try(local.manifest.bicep_version == "0.47.16", false) &&
        try(local.manifest.entry_point == var.entry_point, false) &&
        try(local.template["$schema"] == var.template_schema, false) &&
        try(local.manifest.template_sha256 == filesha256("${var.artifact_dir}/template.json"), false)
      )
      error_message = "Missing, incompatible or modified prepared template. Run Prepare.ps1 for this entry point with Bicep 0.47.16."
    }
    precondition {
      condition = try(contains(keys(local.manifest.sources), var.entry_point) && alltrue([
        for name, hash in local.manifest.sources : filesha256("${var.source_root}/${name}") == hash
      ]), false)
      error_message = "Bicep source/dependencies changed or are unavailable. Re-run Prepare.ps1 before planning."
    }
    precondition {
      condition     = alltrue([for name in var.output_names : contains(keys(try(local.template.outputs, {})), name)])
      error_message = "The Bicep entry point does not satisfy this wrapper's output contract."
    }
    precondition {
      condition     = alltrue([for name in nonsensitive(keys(var.parameters)) : contains(keys(try(local.template.parameters, {})), name)])
      error_message = "An input is not a parameter of the compiled Bicep entry point."
    }
    precondition {
      condition = alltrue([
        for name, definition in try(local.template.parameters, {}) :
        contains(keys(definition), "defaultValue") || contains(nonsensitive(keys(var.parameters)), name)
      ])
      error_message = "A required parameter of the compiled Bicep entry point has not been supplied."
    }
  }

  timeouts {
    create = "120m"
    update = "120m"
    delete = "30m"
  }
}

output "outputs" {
  description = "Only explicitly allowlisted ARM output values."
  value       = { for name in var.output_names : name => azapi_resource.deployment.output.properties.outputs[name].value }
}
