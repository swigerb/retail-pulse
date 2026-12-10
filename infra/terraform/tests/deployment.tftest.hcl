# Uses the REAL compiled baseline, but never authenticates or invokes Azure.
mock_provider "azapi" {
  mock_resource "azapi_resource" {
    defaults = {
      output = {
        properties = {
          outputs = {
            AZURE_API_APP_URL                     = { value = "https://api.example.invalid" }
            AZURE_APIM_INFERENCE_ENDPOINT         = { value = "https://gateway.example.invalid/inference" }
            APPLICATIONINSIGHTS_CONNECTION_STRING = { value = "synthetic-not-for-export" }
          }
        }
      }
    }
  }
}

variables {
  name            = "retail-pulse-offline-test"
  parent_id       = "/subscriptions/00000000-0000-0000-0000-000000000000"
  location        = "northcentralus"
  source_root     = ".."
  artifact_dir    = "generated"
  entry_point     = "main.bicep"
  template_schema = "https://schema.management.azure.com/schemas/2018-05-01/subscriptionDeploymentTemplate.json#"
  parameters = {
    environmentName    = "offline-test"
    location           = "northcentralus"
    mcpGatewayAudience = "11111111-1111-1111-1111-111111111111"
  }
  output_names = ["AZURE_API_APP_URL", "AZURE_APIM_INFERENCE_ENDPOINT"]
}

run "retail_pulse_root_plan" {
  command = plan
  variables {
    subscription_id             = "00000000-0000-0000-0000-000000000000"
    environment_name            = "offline-root-test"
    foundry_account_name        = "synthetic-foundry"
    foundry_resource_group_name = "synthetic-foundry-rg"
    model_deployment            = "synthetic-chat"
    entra_tenant_id             = "11111111-1111-1111-1111-111111111111"
    entra_client_id             = "22222222-2222-2222-2222-222222222222"
    mcp_gateway_audience        = "33333333-3333-3333-3333-333333333333"
    images = {
      api       = "registry.example.invalid/api:test"
      mcpserver = "registry.example.invalid/mcp:test"
      teamsbot  = "registry.example.invalid/bot:test"
    }
    additional_parameters = {
      environmentName      = "must-not-override-core-input"
      contentSafetyEnabled = true
      apimTokenBudgetScopes = [
        { kind = "store", id = "synthetic-store", displayName = "Synthetic store" }
      ]
    }
  }
  assert {
    condition = (
      local.parameters.environmentName == "offline-root-test" &&
      local.parameters.aiFoundryAccountName == "synthetic-foundry" &&
      local.parameters.openAiDeployment == "synthetic-chat" &&
      local.parameters.apiImageName == "registry.example.invalid/api:test" &&
      local.parameters.contentSafetyEnabled == true &&
      local.parameters.apimTokenBudgetScopes[0].id == "synthetic-store"
    )
    error_message = "The real baseline root must forward typed optional settings/images while preserving authoritative core inputs."
  }
}

run "baseline_plan" {
  command = plan
  module {
    source = "./modules/arm-deployment"
  }

  assert {
    condition = (
      azapi_resource.deployment.parent_id == var.parent_id &&
      azapi_resource.deployment.body.properties.mode == "Incremental" &&
      azapi_resource.deployment.body.properties.parameters.environmentName.value == "offline-test"
    )
    error_message = "The baseline must be an incremental subscription deployment with ARM parameter envelopes."
  }
  assert {
    condition = (
      azapi_resource.deployment.body.properties.template.resources.rg.type == "Microsoft.Resources/resourceGroups" &&
      azapi_resource.deployment.body.properties.template.resources.apim.type == "Microsoft.Resources/deployments" &&
      length([
        for app in azapi_resource.deployment.body.properties.template.resources.containerApps.properties.template.resources :
        app if app.type == "Microsoft.App/containerApps" && app.identity.type == "SystemAssigned"
      ]) == 3 &&
      contains(keys(azapi_resource.deployment.body.properties.template.resources), "apimOpenAiApi") &&
      contains(keys(azapi_resource.deployment.body.properties.template.resources), "containerRegistry") &&
      contains(keys(azapi_resource.deployment.body.properties.template.resources), "staticWebApp")
    )
    error_message = "The real compiled baseline must include all three managed-identity apps, ACR, SWA and the existing APIM inference gateway."
  }
  assert {
    condition = (
      filesha256("${var.artifact_dir}/modified-template/template.json") != jsondecode(file("${var.artifact_dir}/modified-template/manifest.json")).template_sha256 &&
      jsondecode(file("${var.artifact_dir}/modified-template/manifest.json")).template_sha256 == filesha256("${var.artifact_dir}/template.json") &&
      filesha256("${var.artifact_dir}/stale-source/template.json") == jsondecode(file("${var.artifact_dir}/stale-source/manifest.json")).template_sha256 &&
      jsondecode(file("${var.artifact_dir}/stale-source/manifest.json")).sources["main.bicep"] != filesha256("${var.source_root}/main.bicep")
    )
    error_message = "Mutation cases require real prepared artifacts with isolated checksum/source mismatches, not missing-preparation failures. Run Test-PreparedBaseline.ps1."
  }
}

run "safe_output_projection" {
  # This is a local MOCK apply, not a cloud apply; it exercises computed outputs.
  command = apply
  module {
    source = "./modules/arm-deployment"
  }
  assert {
    condition = (
      output.outputs.AZURE_API_APP_URL == "https://api.example.invalid" &&
      output.outputs.AZURE_APIM_INFERENCE_ENDPOINT == "https://gateway.example.invalid/inference" &&
      !contains(keys(output.outputs), "APPLICATIONINSIGHTS_CONNECTION_STRING") &&
      length(azapi_resource.deployment.response_export_values) == 2
    )
    error_message = "Only allowlisted endpoints may escape the ARM output projection."
  }
}

run "reject_missing_preparation" {
  command = plan
  module {
    source = "./modules/arm-deployment"
  }
  variables {
    artifact_dir = "tests/not-prepared"
  }
  expect_failures = [azapi_resource.deployment]
}

run "reject_modified_compiled_template" {
  command = plan
  module {
    source = "./modules/arm-deployment"
  }
  variables {
    artifact_dir = "generated/modified-template"
  }
  expect_failures = [azapi_resource.deployment]
}

run "reject_stale_source_fingerprint" {
  command = plan
  module {
    source = "./modules/arm-deployment"
  }
  variables {
    artifact_dir = "generated/stale-source"
  }
  expect_failures = [azapi_resource.deployment]
}

run "reject_wrong_entry_point" {
  command = plan
  module {
    source = "./modules/arm-deployment"
  }
  variables {
    entry_point = "standalone-gateway.bicep"
  }
  expect_failures = [azapi_resource.deployment]
}

run "reject_unknown_parameter" {
  command = plan
  module {
    source = "./modules/arm-deployment"
  }
  variables {
    parameters = { inventedParameter = "must-not-reach-arm" }
  }
  expect_failures = [azapi_resource.deployment]
}

run "reject_missing_required_parameter" {
  command = plan
  module {
    source = "./modules/arm-deployment"
  }
  variables {
    parameters = { environmentName = "offline-test", location = "northcentralus" }
  }
  expect_failures = [azapi_resource.deployment]
}
