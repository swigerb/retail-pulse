# Use the standalone Azure AI Gateway for inference

Retail Pulse supports two model routes. **APIM is the default** for `azd up` and for the existing hosted demo. Choose the [standalone Azure AI Gateway](https://learn.microsoft.com/azure/ai-gateway/quickstart-create-ai-gateway) to give the API a model alias and authenticate with Microsoft Entra ID instead of an APIM subscription key. The browser never receives a model credential.

| | Default: APIM | Standalone gateway |
|---|---|---|
| Inference | Azure deployment-style route and API version | OpenAI v1 chat completions; alias in the request body |
| App to gateway | Existing APIM configuration | Local Azure developer credential or hosted managed identity, scoped to the alias |
| Gateway to Foundry | Existing APIM policies and identity | New gateway's managed identity on the chosen account |
| Policies and evidence | Retail Pulse APIM token budgets, failover, safety, cache and Control Room | Configure standalone controls independently. APIM-only policy evidence is not proof of standalone enforcement |
| MCP and other services | Existing deployment | Unchanged; this option moves model inference only |

## Deploy an isolated gateway

You need a supported region, a chat-capable deployment on an existing Foundry account in the same subscription, and permission to create the gateway and role assignments at the two affected scopes. Use a new resource group. Keep any shared Foundry account outside it. Use [Terraform](../infra/terraform/README.md) **or** the [Bicep entry point](../infra/standalone-gateway.bicep), not two owners for the same resources.

From the repository root in PowerShell, set `$group`, `$region`, `$gateway`, `$foundryGroup`, `$foundryAccount`, and `$deployment` for your test environment. `$deployment` is the **deployment name**, which can differ from the model catalog name. Give `$gateway` a unique name of at most 24 characters.

```powershell
az group create --name $group --location $region --output none
$caller = az ad signed-in-user show --query id -o tsv
$params = @("gatewayName=$gateway", "location=$region", "foundryAccountName=$foundryAccount",
  "foundryResourceGroupName=$foundryGroup", "deploymentName=$deployment", "modelAlias=retail-pulse-chat",
  "callerPrincipalId=$caller", "callerPrincipalType=User")
az deployment group what-if -g $group -f infra/standalone-gateway.bicep -p @params
# Proceed only if the preview matches the test scope.
az deployment group create -g $group -n retailpulse-gateway -f infra/standalone-gateway.bicep -p @params -o none
if ($LASTEXITCODE) { throw 'Gateway deployment failed' }
$outputs = az deployment group show -g $group -n retailpulse-gateway --query properties.outputs -o json | ConvertFrom-Json
```

For a hosted API, use its managed identity's **principal/object ID** and `callerPrincipalType=ServicePrincipal` instead of your user. The deployment assigns **AI Gateway Models User** on the alias to the caller and **Foundry User** on the existing Foundry account to the gateway. No backend keys or new model capacity are needed. Allow time for role propagation.

## Connect the API

Use the returned endpoint, not a hostname constructed from the resource name. Set these values on the **API process**, not in the SPA:

```powershell
$env:OpenAI__GatewayMode = 'AzureAIGateway'
$env:OpenAI__Endpoint = $outputs.inferenceEndpoint.value
$env:OpenAI__Deployment = $outputs.modelAliasName.value
$env:OpenAI__RouterDeployment = $outputs.modelAliasName.value
$env:OpenAI__UseManagedIdentity = 'true'
$env:FoundryAgent__Enabled = 'false'
```

The base ends in `/default/models/openai/v1`. Do not add `/chat/completions`, an APIM `/inference` suffix, or an API version. The standalone client requests `https://ai.gateway.azure.com/.default`. An APIM key or Cognitive Services token is not a gateway credential. A hosted deployment must run the gateway-aware application image. The baseline Bicep deployment reasserts its APIM settings; keep this option on a dedicated API or explicitly manage its settings after provisioning.

For a local test, start the [MCP server, API and React development UI](../README.md#quick-start) in separate shells; apply the overrides above in the API shell. Set `RETAIL_PULSE_DATA_DIRECTORY` to a new test directory. The default development ports are 5200, 5100 and 5173 respectively. Bind to loopback. The local browser may use the repository's development identity, but the API must authenticate to the **real** gateway. For hosted use, preserve the normal SPA/API sign-in boundary.

## Prove a browser turn used the gateway

1. Use the synthetic pack. In the actual Retail Pulse UI, start a new chat in **Fast** mode. Submit a fresh question such as *“Summarize inventory health for the Apex sample in two sentences; include run marker TEST-42.”* Use a different marker on each run.
2. Verify a completed, substantive answer in the UI and a successful `POST /api/chat`. An application cache hit, sample answer, pending plan or error is not a pass. Inspect the response's routing and token usage.
3. Match the turn to server-side dependency telemetry or [gateway traces](https://github.com/Azure/aigateway/tree/main/labs/13-monitoring). Look for a successful `POST` to the **deployed** `*.ai.gateway.azure.com/default/models/openai/v1/chat/completions`, its gateway request ID, and the same trace or isolated time window. Check that the selected alias maps to the intended deployment and that no completion went directly to Foundry or the old APIM endpoint. Preserve only redacted metadata, not request bodies, headers, tokens or HARs.
4. As a negative control, a request to the same endpoint without credentials must fail (`401`); with a valid identity but an unknown alias it must not return a completion. Restore the known alias after testing. ARM success, an APIM ribbon, a playground reply or a configuration-only health check cannot substitute for step 3.

If a valid alias returns `DeploymentNotFound`, check the backend model's `deployment.modelName`: the Foundry v1 runtime needs the **deployment** name, not the underlying catalog model name. A `GET` of `/models` is not a supported proof of inference or alias authorization here.

## Roll back and clean up

Stopping the local API restores nothing on Azure. To switch an existing test API back, restore its saved APIM `/inference` endpoint, `Apim` mode, deployment/router names, authentication settings and key **references**, then restart it. Never use a direct Foundry endpoint as a fallback. No rollback is needed on an unchanged hosted demo.

Gateway usage, Foundry inference and any configured logging can incur charges. Check the [service announcement and billing dates](https://techcommunity.microsoft.com/blog/IntegrationsonAzureBlog/azure-ai-gateway-is-now-generally-available-ship-faster-stay-in-control/4572644). When you retire this option, **before deleting the group** capture and verify `$outputs.backendRoleAssignmentId.value` against the dedicated gateway identity and shared Foundry account. Remove that one assignment (`az role assignment delete --ids $outputs.backendRoleAssignmentId.value`), then delete **only** the dedicated gateway group. Do not delete the shared account or model deployment.

Related: [Microsoft's gateway quickstart](https://github.com/Azure/aigateway/tree/main/labs/quickstart) · [Publish an existing Foundry model](https://github.com/Azure/aigateway/tree/main/labs/02-first-model-call) · [Retail Pulse APIM integration](ai-gateway-integration.md).
