# Terraform entry points — wrapper contract v1

**Bicep + azd remains the canonical supported deployment path**
([deployment guide](../../docs/deployment-azd.md)). This is an alternative
Terraform entry point for **a separate dev environment**, not a replacement
resource model or an application deployment engine.

| Root | Source of truth | Scope |
|---|---|---|
| `infra\terraform` (default) | `infra\main.bicep` and its modules/policies | Deploys the full hosted baseline, including an **Azure API Management service** (`Microsoft.ApiManagement/service`), its inference API, policies and role assignments. |
| `infra\terraform\standalone-gateway` (optional) | `infra\standalone-gateway.bicep` | Deploys a separate **Azure AI Gateway** (`Microsoft.ApiManagement/aigateways`) in an existing resource group, with a model alias and caller/backend role assignments. No application hosting. |

[Compare the gateways](../../README.md#azure-ai-gateway-vs-azure-api-management) before selecting a root. Deploying the standalone root does not switch an existing API to it; [configure the API](../../docs/standalone-ai-gateway-operator-guide.md#connect-the-api) separately.

**The default root does not invoke the standalone root or require a second
gateway.** It compiles and submits the actual solution baseline, not an empty
gateway. Existing Foundry/OpenAI account/model deployments, Entra registrations,
directory permissions and DNS/network access remain prerequisites, exactly as
for Bicep. It does not create an inference model or an Entra app registration.
Aspire AppHost remains a local, non-containerized orchestrator.

## Versions, preparation and review

- PowerShell 7+, Terraform `>= 1.7, < 2`, Azure CLI with **Bicep 0.47.16**,
  AzAPI provider **2.8.0** (exact constraint in both roots).
- Application rollout also needs azd, .NET 11, and the frontend toolchain
  documented in the canonical deployment guide, using approved package feeds.
- Install tools through approved sources. Preparation never installs/upgrades
  anything. If necessary, the Azure CLI version-selecting command is
  `az bicep install --version v0.47.16`; review it before executing.

`Prepare.ps1` compiles local Bicep with `--no-restore` and creates ignored
`generated\template.json` plus a manifest binding wrapper/compiler version,
entry point, template SHA-256, and hashes of infra Bicep/JSON/XML dependencies
(excluding this Terraform tree). No cloud operation occurs.
Run preparation after **every** infra change; plan rejects missing/stale/modified
artifacts, mismatched entry points/scopes, unknown ARM parameters and missing
required parameters.
This is a stale-artifact check, not an authenticity/signature boundary: use a
trusted checkout, review source changes, and never accept an untrusted manifest.

The wrapper does not load `main.bicepparam` or read azd environment files.
Required Terraform inputs deliberately override the tenant-specific defaults in
`main.bicep`; optional `additional_parameters` use Bicep names and plain values,
including booleans/arrays, not `{ value = ... }` ARM envelopes. Core named
Terraform inputs take precedence over additional parameters. Review all optional
feature costs and required hook configuration in the canonical guide.

Provider checksums belong in `.terraform.lock.hcl`, not generated binaries.
Both roots include generated AzAPI 2.8.0 provider locks; retain/review them and
use `-lockfile=readonly` for repeat initialization. An exact version constraint
alone is not a checksum lock. Tool/provider/compiler upgrades require explicit
source/lock review and rerunning preparation and the focused tests.

## Baseline: prepare, init, plan, apply

Commands are PowerShell, initially from the repository root. Replace angle-bracket
placeholders locally; none is a real subscription, account or credential.
Do not target an existing azd-owned deployment/environment.

Before provisioning, follow [Entra setup](../../docs/authentication-entra.md)
for a **dedicated dev SPA/API registration**, including delegated scope and
application roles. The deployer needs resource creation plus role-assignment
permissions at the baseline and existing Foundry scopes. The MCP bootstrap/full
hook additionally needs the Graph permissions documented in
`scripts\Setup-McpGatewayIdentity.ps1` (including admin consent).
Required resource providers must be registered by an authorized operator
(`Microsoft.App`, `Microsoft.ContainerRegistry`, `Microsoft.Web`,
`Microsoft.Insights`, `Microsoft.OperationalInsights`, `Microsoft.ApiManagement`,
`Microsoft.CognitiveServices`, and any enabled optional services).

The following authenticated commands are **operator steps**, not local tests:

```powershell
az login --tenant "<entra-tenant-guid>"
az account set --subscription "<dev-subscription-guid>"
azd auth login
azd env new retail-pulse-tf-dev
azd env set AZURE_SUBSCRIPTION_ID "<dev-subscription-guid>"
azd env set AZURE_LOCATION northcentralus
azd env set RETAIL_PULSE_ENTRA_TENANT_ID "<entra-tenant-guid>"
azd env set RETAIL_PULSE_ENTRA_CLIENT_ID "<spa-api-application-client-guid>"
# A unique URI avoids sharing another environment's gateway registration.
& .\scripts\Setup-McpGatewayIdentity.ps1 -BootstrapOnly `
    -GatewayResourceIdentifier "api://retail-pulse-tf-dev-mcp"
azd env get-value AZURE_MCP_GATEWAY_AUDIENCE
```

Copy that **application client GUID**, not the `api://` URI or service-principal
object ID, into `mcp_gateway_audience` in the local inputs below.
Bootstrap creates directory objects, not a second APIM gateway.

```powershell
Copy-Item infra\terraform\dev.tfvars.example infra\terraform\dev.tfvars
# Edit dev.tfvars: all required public IDs/account names/model deployment.
& .\infra\terraform\Prepare.ps1
& .\infra\terraform\Test-PreparedBaseline.ps1
Set-Location infra\terraform
terraform fmt -check -recursive
terraform init -backend=false
terraform validate
# Configure a backend first if using remote state (see State/security).
# Otherwise this intentionally uses local state, suitable only for isolated dev.
terraform init
terraform plan -var-file=dev.tfvars -out=dev.tfplan
# Review the plan locally, including sensitive-body change indications.
terraform apply dev.tfplan
terraform output -json deployment_outputs
Set-Location ..\..
```

`-backend=false` initializes providers/modules without initializing a backend;
it does **not** disable authentication for a real plan, make a plan offline,
or configure remote state. A real plan uses AzAPI authentication (Azure CLI in
this example, or approved workload identity). Never put credentials in HCL.
APIM can take substantial time and incur cost; the deployment has a 120-minute
create/update timeout. A successful ARM deployment is **not** application
readiness or live inference verification.

## Application artifacts, hooks and wiring (required)

**The default `k8se/quickstart` images only bootstrap resource creation. They
are not Retail Pulse code.** Terraform does not build/push containers, publish
the frontend, register a Teams bot, or run azd hooks automatically.
Leave placeholder apps out of service until completing rollout.

Use the existing azd **code-only** deployment to avoid duplicating its .NET
container publishing, Vite build, and Static Web Apps deployment pipeline.
In the same PowerShell session, from the repository root:

```powershell
$outputs = terraform -chdir=infra\terraform output -json deployment_outputs |
    ConvertFrom-Json -AsHashtable
if ($LASTEXITCODE -ne 0) { throw 'Cannot load Terraform rollout outputs.' }
# Only this allowlisted output map is handed to azd/the hooks. No raw state.
foreach ($entry in $outputs.GetEnumerator()) {
    $value = if ($entry.Value -is [bool]) { $entry.Value.ToString().ToLowerInvariant() } else { [string]$entry.Value }
    [Environment]::SetEnvironmentVariable($entry.Key, $value, 'Process')
    azd env set $entry.Key $value
    if ($LASTEXITCODE -ne 0) { throw "Cannot set azd output $($entry.Key)." }
}
$env:AZURE_SUBSCRIPTION_ID = azd env get-value AZURE_SUBSCRIPTION_ID
$env:AZURE_LOCATION = azd env get-value AZURE_LOCATION
$env:RETAIL_PULSE_ENTRA_TENANT_ID = $outputs.VITE_ENTRA_TENANT_ID
$env:RETAIL_PULSE_ENTRA_CLIENT_ID = $outputs.VITE_ENTRA_CLIENT_ID
$env:AZURE_MCP_GATEWAY_RESOURCE_IDENTIFIER = azd env get-value AZURE_MCP_GATEWAY_RESOURCE_IDENTIFIER
$env:AZURE_OPENAI_ACCOUNT_NAME = "<existing-foundry-account>"
$env:AZURE_OPENAI_RESOURCE_GROUP_NAME = "<existing-foundry-resource-group>"
& .\azd-hooks\postprovision.ps1
# Complete/verify Entra redirect URIs for both frontend origin and /redirect.html
# using scripts\Setup-EntraAuth.ps1 and the authentication guide before SPA deploy.
azd deploy
```

Keep the selected azd environment name equal to `environment_name` and its
subscription/location aligned. Service discovery uses the Bicep
`azd-env-name`/`azd-service-name` tags and the exported resource names.
**Do not run `azd up`, `azd provision`, `azd down` or `azd env refresh` against
this Terraform-owned environment.** azd is only the artifact delivery client;
its normal provision/down lifecycle is not the owner here.

The existing postprovision hook is mandatory after each infrastructure apply:
it grants `AcrPull`, binds system-identity ACR pulls, links the SWA backend,
disables duplicate ACA platform auth while retaining the API's fail-closed Entra
JWT boundary, grants optional Content Safety/Search access, sets up the APIM
MCP identity/app-role grant, and runs the existing gateway verifier.
All are authenticated writes/reads and are **not run by this wrapper or the
local validation suite**. Export optional pool/safety flags and dependencies
from the same inputs as described in the canonical guide when enabling them.
Do not treat verifier skip exit 2 as live acceptance.

After code deployment, obtain the three image references from
`azd env get-value SERVICE_API_IMAGE_NAME`, `SERVICE_MCPSERVER_IMAGE_NAME` and
`SERVICE_TEAMSBOT_IMAGE_NAME`. Persist immutable tags/digests in `images` in
`dev.tfvars` **before the next Terraform apply**, otherwise Bicep restores
placeholders. Also persist `AZURE_MCP_GATEWAY_APIM_CLIENT_ID` from azd as
`additional_parameters.mcpGatewayApimClientId`; otherwise reprovisioning clears
the API's trusted gateway client until the hook repairs it. Preserve any other
additional parameters already configured. Never copy a deployment key into inputs.

Baseline inference wiring is exactly what the current `main.bicep` emits:
APIM endpoint, model deployment/router deployment, and a Container Apps
subscription-key secret reference. This wrapper does not rewrite it to a
different gateway mode. CORS/MCP URLs and Entra settings are also Bicep-owned.
`VITE_API_ORIGIN`, `VITE_AUTH_MODE`, `VITE_ENTRA_*` and feature flags are exported
before the frontend build; changing them requires rebuilding/redeploying the SPA.
Teams bot registration/secrets are a separate optional setup; provisioning its
Container App alone does not make a working Teams channel.
Verify healthy revisions, authenticated frontend→API→gateway→model requests,
MCP authorization, and telemetry before declaring the dev environment ready.

## Optional standalone gateway

Use only when an **additional standalone Azure AI Gateway** is explicitly wanted,
for example for another existing application. It is not a prerequisite for the
default root. Use a separate state/backend key and a dedicated existing resource
group, with an existing Foundry account/model and caller identity.

`Prepare.ps1 -EntryPoint standalone-gateway` compiles the repository's
[`standalone-gateway.bicep`](../standalone-gateway.bicep). Contract v1 is
resource-group-scoped and requires these string parameters:

`gatewayName`, `foundryAccountName`, `foundryResourceGroupName`, `deploymentName`,
`modelAlias`, `callerPrincipalId`, `callerPrincipalType`; optional string
`location` with a Bicep default. Required string outputs are `inferenceEndpoint`
and `modelAliasName`. Preparation checks the contract. The endpoint must be
credential-free HTTPS with the `/default/models/openai/v1` base, and the returned
alias must equal the requested alias. The supplied entry point owns gateway
policies, model routing and grants; Terraform does not invent APIM policies.

```powershell
# From the repository root:
& .\infra\terraform\Prepare.ps1 -EntryPoint standalone-gateway
Copy-Item infra\terraform\standalone-gateway\dev.tfvars.example `
    infra\terraform\standalone-gateway\dev.tfvars
# Edit all placeholders; caller_principal_id is an OBJECT/principal GUID.
Set-Location infra\terraform\standalone-gateway
terraform fmt -check
terraform init -backend=false
terraform validate
terraform init
terraform plan -var-file=dev.tfvars -out=dev.tfplan
terraform apply dev.tfplan
terraform output
Set-Location ..\..\..
```

Wire the Retail Pulse API using these settings:

| .NET configuration | Value |
|---|---|
| `OpenAI:GatewayMode` / `OpenAI__GatewayMode` | `AzureAIGateway` |
| `OpenAI:Endpoint` / `OpenAI__Endpoint` | `inference_endpoint` output, including `/default/models/openai/v1` |
| `OpenAI:Deployment` / `OpenAI__Deployment` | `model_alias` output |
| `OpenAI:RouterDeployment` / `OpenAI__RouterDeployment` | The same `model_alias` output |

Use the caller identity authorized by the Bicep deployment. Do not append
`/openai`, replace the alias with the backend deployment name, or assume a legacy
APIM subscription key authorizes this endpoint. Follow the
[standalone gateway guide](../../docs/standalone-ai-gateway-operator-guide.md). Changing a baseline app out of
band will be overwritten by its next Bicep apply; a deliberate canonical Bicep
change is required for a durable baseline cutover.

## Ownership, drift and teardown boundaries

Terraform owns **one ARM deployment record per root**, not individually modeled
child resources. Bicep owns the child resource definitions; the existing hooks
own post-resource registry/SWA/directory glue; azd code-only deploy owns artifact
rollout. Do not import child resources into another Terraform state or alternate
azd/Bicep provision operations against the same environment.

- A Terraform plan compares the template/parameters/deployment record, **not all
  child-resource drift**. A no-change plan does not prove policies, RBAC, app
  revisions or runtime health are unchanged. Review source + compiled template;
  operators may run ARM subscription/resource-group **what-if** using the same
  template and complete parameter values, then the existing read-only verifiers.
  Do not substitute `main.bicepparam` with unrelated environment defaults.
- Deployment mode is **Incremental**. Removing a resource or setting an optional
  feature to false does **not** delete previously deployed resources. Reapplying
  unchanged Terraform does not necessarily resubmit ARM or repair drift; use a
  reviewed `terraform apply -replace=module.baseline.azapi_resource.deployment`
  (or `module.gateway.azapi_resource.deployment`) when deliberately reasserting
  Bicep, then rerun the hooks. Replacement deletes/recreates the deployment
  **record**, not its children.
- **`terraform destroy` deletes only the deployment record. It DOES NOT delete
  nested ARM resources, the baseline resource group, apps, gateways or charges.**
  Export/capture the allowlisted names/IDs and relevant grant IDs first. The
  standalone existing resource group is never owned by its Terraform root.

For intentional dev teardown, stop traffic and export needed app data first
(the default SQLite data is ephemeral). Inventory the dedicated resource group
and deployment operations, including cross-resource-group role grants. Have the
operator explicitly delete only the dedicated baseline/gateway resource group
after confirming it contains no shared resources. Separately remove only the
reviewed role-assignment IDs created on existing Foundry scopes (for example
`az role assignment delete --ids "<reviewed-assignment-resource-id>"`), and the
APIM MCP directory app-role assignment. Clean up dev-only Entra/bot registrations
only if their owner confirms they are not shared. **Never delete the existing
Foundry resource group/account/model or caller identity as generic teardown.**
Then run the matching root's `terraform destroy -var-file=dev.tfvars` to remove
the deployment record (an already deleted record can simply refresh out).
Retain protected state backups as required. Verify remaining resources/billing;
destroy success alone is not a cost-cleanup check.

## State and security

Local state is the default for isolated dev only. Both roots must have different
state paths. For a team, bootstrap a separate protected Azure Storage backend,
add a reviewed `backend.tf` in the selected root:

```hcl
terraform {
  backend "azurerm" {}
}
```

Then initialize/migrate with non-secret coordinates, for example:

```powershell
terraform init -migrate-state `
    -backend-config="resource_group_name=<state-resource-group>" `
    -backend-config="storage_account_name=<state-storage-account>" `
    -backend-config="container_name=tfstate" `
    -backend-config="key=retail-pulse/dev/baseline.tfstate" `
    -backend-config="use_azuread_auth=true"
```

Use Entra/workload identity (`use_azuread_auth = true`), least-privilege storage
data access, encryption, private access where required, locking and retention.
Use different blob keys for baseline and standalone; never share a state key.
Backend infrastructure must be outside this environment's deletion boundary.
Do not supply account keys/SAS/client secrets in backend configs or CLI arguments.

`sensitive` hides optional input values in ordinary UI; **it does not encrypt
state, plan files or provider diagnostics**. Secure Bicep parameters, ARM request
bodies and historical values may still be in state/plans. Protect local files
with OS access controls or use the encrypted remote backend. Do not publish
`terraform show -json`, raw provider output, verbose debug logs, environment
dumps or state in CI artifacts. The output map explicitly allows public
names/endpoints/IDs/flags and excludes connection strings, keys and raw ARM
outputs; that projection does not make the entire state safe to share.

`.gitignore` excludes `.terraform`, state/backups, tfvars, saved plans, crash
logs and generated templates/manifests. Examples contain placeholders only.
Keep credentials in approved identity/secret systems, not Terraform inputs where
possible. Do not add generated binaries, populated inputs or deployment secrets
to Git. Prepared artifacts are neither secrets by design nor tracked deliverables.

## Focused local validation

These commands have no cloud apply. `terraform init` still needs the provider
registry or an approved populated provider mirror/cache:

```powershell
# Repository root
& .\infra\terraform\Prepare.ps1
& .\infra\terraform\Test-PreparedBaseline.ps1
& .\infra\terraform\Test-GatewayContract.ps1
& .\infra\terraform\Test-StandaloneGatewayInputs.ps1 # providerless plans: name length and caller type
terraform fmt -check -recursive infra\terraform
Set-Location infra\terraform
terraform init -backend=false
terraform validate
terraform test
Set-Location standalone-gateway
terraform init -backend=false
terraform validate
Set-Location ..\..\..
```

The PowerShell test inspects the **real compiled baseline** for hosted apps,
managed identities and gateway/auth wiring, mutates that emitted file to prove
checksum rejection, then restores its exact bytes. Terraform tests use a mocked
AzAPI provider with that same compiled baseline: representative deployment plan,
safe-output projection (a **local mock apply**, never Azure), and rejection of
missing preparation, wrong entry point, unknown and missing required parameters. Tests require the
provider schema even when mocked. They are not inference or cloud acceptance.
Run a plan against the compiled standalone entry point to validate that path.
`Test-GatewayContract.ps1` exercises only the shared preparation-contract
validator with in-memory synthetic data, not a standalone Bicep deployment.

For the rollout's redacted browser and infrastructure validation, see [issue #478](https://github.com/swigerb/retail-pulse/issues/478).
