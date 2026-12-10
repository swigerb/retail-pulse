#Requires -Version 7.0
# Run actual plans against the root's variable declarations in isolation. No
# providers, backend, generated Bicep template, credentials or network needed.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$work = New-Item -ItemType Directory -Path (Join-Path $PWD ".gateway-inputs-$([guid]::NewGuid().ToString('N'))")
try {
    Copy-Item (Join-Path $PSScriptRoot 'standalone-gateway/variables.tf') $work
    @{
        subscription_id = '00000000-0000-0000-0000-000000000000'
        resource_group_name = 'test'
        foundry_account_name = 'test'
        foundry_resource_group_name = 'test'
        model_deployment = 'test'
        model_alias = 'test'
        caller_principal_id = '00000000-0000-0000-0000-000000000001'
        gateway_name = 'a' * 24
    } | ConvertTo-Json | Set-Content (Join-Path $work 'terraform.tfvars.json')
    @'
run "accept_24_character_name_and_default_service_principal" {
  command = plan
}
run "accept_user" {
  command = plan
  variables { caller_principal_type = "User" }
}
run "reject_25_character_name" {
  command = plan
  variables { gateway_name = "abcdefghijklmnopqrstuvwxy" }
  expect_failures = [var.gateway_name]
}
run "reject_group" {
  command = plan
  variables { caller_principal_type = "Group" }
  expect_failures = [var.caller_principal_type]
}
'@ | Set-Content (Join-Path $work 'inputs.tftest.hcl')
    terraform "-chdir=$($work.FullName)" test -no-color
    if ($LASTEXITCODE -ne 0) { throw 'Standalone gateway input plans failed.' }
} finally {
    Remove-Item -LiteralPath $work.FullName -Recurse -Force
}
