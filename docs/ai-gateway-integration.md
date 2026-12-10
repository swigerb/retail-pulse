# AI Gateway Integration

## Overview

Retail Pulse's default deployment routes LLM calls through Azure API Management (APIM) configured as an **AI Gateway**. This provides:

- **Token metering and cost attribution** per request
- **Rate limiting and quota management** (tokens per minute)
- **Full request/response tracing** with prompt/completion capture
- **Circuit breaker** protection against 429 throttling
- **Managed identity authentication** — no AI model keys in application code

The AI Gateway pattern places APIM between the Retail Pulse API and Azure AI Foundry, giving operators visibility and control over every LLM interaction.

For the separate opt-in dev path, see the
[Standalone Azure AI Gateway operator guide](standalone-ai-gateway-operator-guide.md).
It documents the sibling mode/v1/alias contract, isolated deployment, identity,
privacy-safe browser/runtime acceptance, rollback and cleanup. Its dependency and
live gates remain unchecked. The APIM policies, telemetry and Control Room described
on this page are **not** claims of standalone feature or policy parity.

See [ADR-010](adr/010-content-safety-layering.md) for the optional Azure AI
Content Safety second layer that complements this gateway on the input,
output, retrieved-knowledge, and tool-result seams.

## Gateway content safety (#331)

Optional defense in depth that runs **before** the application-level input, output, RAG and
tool-result checks (all of which remain). Enable with `AZURE_CONTENT_SAFETY_ENABLED=true` and
`AZURE_APIM_GATEWAY_SAFETY_ENABLED=true` (mode: `AZURE_APIM_GATEWAY_SAFETY_MODE=demo|regulated`).

- **Resources:** reuses the provisioned Content Safety account. APIM's system-assigned identity gets
  the resource-scoped *Cognitive Services User* role (`a97b65f3-24c7-4388-baec-2e87135dc908`) on that
  account only (deterministic role-assignment name, so redeploys are idempotent). Token audience is
  `https://cognitiveservices.azure.com`; REST version `2024-09-01` (Prompt Shields `text:shieldPrompt`, `text:analyze`).
- **Why send-request:** the native `llm-content-safety` policy exposes no result variable, so category/severity
  evidence and normal-vs-regulated dependency behaviour use an explicit managed-identity `send-request`.
- **Inbound:** user text (and up to 5 tool results as documents) is checked by Prompt Shields and text harm
  analysis before backend selection and the token limiter. A prompt attack or severity at/above the threshold
  (default 4) returns **403** `gateway_safety_blocked`; the model is never invoked. The body shape and
  `x-rp-gw-safety-*` headers distinguish this from an application-layer block.
- **Outbound:** buffered 200 completions are analyzed before delivery or any caching; a block returns 403.
- **Failure behaviour:** only a *confirmed* Content Safety HTTP 408/429/5xx → *demo*: continue, evidence
  `allowed_on_safety_error`; *regulated*: generic **503** `gateway_safety_unavailable`. Everything else fails closed
  with the same generic 503 before the model call / client delivery: null responses (timeout, DNS, TLS, connectivity),
  malformed or incomplete 200 JSON, parse errors, 400/401/403/other 4xx, RBAC/config errors and a missing token.
- **Limits, never truncation:** content is not truncated. User text over 10,000 characters, a tool result over 10,000,
  more than 5 tool results / 10,000 characters of tool text, a tool-only request with no user text (never checked against a placeholder prompt), an unparseable request, or a buffered completion over
  10,000 characters is rejected (**400** `gateway_safety_rejected` inbound, generic **503** outbound) rather than partially checked.
  `x-rp-gw-safety-output-checked` is `true` only after a valid parsed 200 output analysis.
- **Logging:** when gateway safety is enabled, APIM diagnostics and LLM logs capture no request/response bodies or
  message content (metadata and token metrics still flow). Disabled behaviour is unchanged.
- **Streaming limitation:** `stream: true` responses are checked on input only
  (`x-rp-gw-safety-output-checked: false`). Once chunks are emitted the gateway never claims a final 403 or a
  `passed` result; regulated deployments should disable streaming.
- **Evidence:** only phase, decision (`allow`/`block`/`allowed_on_safety_error`), prompt-attack flag, highest
  category/severity, mode, latency, output-check coverage/reason and the existing request id/policy version are emitted through the
  `x-rp-gw-*` contract. Prompts, completions, documents, raw safety bodies, auth headers and matched text are never logged or echoed.

### Reading response evidence

Evidence is captured for each model attempt (including routing and tool-loop calls), retained up to 32
calls, attached to the chat/error DTO, and validated again by the web client. "Observed" means headers
were received, not that every control passed. The coarse `x-rp-gw-safety` header and detailed
`x-rp-gw-safety-*` fields describe the **same gateway layer**, not separate application checks.

- `allow` is a decision to continue, **not proof of output analysis**. Only
  `output-checked=true` proves a successful output analysis. A valid buffered message with no text
  (including a tool-call-only response) reports `output-checked=false`, `output-reason=no-text`.
  Tool arguments are not analyzed by this text check. Mixed no-text and checked-text calls display
  that scoped coverage, never "Passed (partial)" beside a warning that all output was unchecked.
- Unchecked streaming output reports `output-reason=streaming`; a non-200 backend response reports
  `backend-error`; unsuccessful output analysis reports `unavailable`. Missing/older reason headers
  remain unknown and retain the warning. A 503 safety-unavailable response is a stopped request,
  not proof that harmful content was detected. Truncated/missing call evidence cannot establish
  complete coverage. Safety, throttling, truncation and partial-evidence disclosure remain independent.
- When the Bicep render omits semantic-cache lookup/store, it emits `x-rp-gw-cache=disabled`.
  This is **policy disabled**, not a cache miss or a claim about Redis availability. Active cache
  policies retain `hit`, `miss`, and `bypass`; `not-applicable` remains distinct. An absent header
  still means unknown/not reported; the API does not infer deployment configuration.
- `x-rp-gw-backend-kind=pool` identifies a configured target pool, **not the selected member**.
  A backend alias with kind `backend` likewise names a target, not proof of a successful response.
  The normal priority pool publishes no per-request route decision, so failover stays unknown.
  Only explicit route evidence establishes primary/no-failover or successful failover; missing or
  truncated route evidence never becomes "None". The authorized demo can publish its actual backend
  and attempt evidence, but those observations do not describe automatic pool failover.
- With gateway safety disabled, rendered responses explicitly report `safety=not-applicable`.
  That does not disable, report, or certify the application's independent safety checks.

These new headers require a separately approved policy deployment before they appear at runtime.
Source tests execute the checked-in safety expressions with fake dependencies; they do not simulate
Azure APIM routing, Content Safety services, cache availability or the exact production response.

## Regulated-retail mode (#337)

An explicit, opt-in configuration posture for the **synthetic** Walgreens-style pharmacy scenario. Enable with
`azd env set AZURE_REGULATED_RETAIL_MODE true` (Bicep `regulatedRetailMode`); the API reports it at
`GET /api/gateway/profile` (`Gateway:RegulatedRetail:Enabled`) and the UI shows a "Regulated-retail mode" badge.
The default stays the clearly labelled **Synthetic demo mode**.

> **This is not HIPAA certification or attestation.** Never enter patient data, prescriptions, or identifiers of real
> people, and never request or rely on clinical advice. Use synthetic data only.

| Control | Regulated-retail behaviour |
|---|---|
| APIM diagnostics | No request/response/LLM message bodies are captured (`bytes: 0`, LLM logs disabled); token, model and outcome metadata are retained. |
| Content Safety | Content Safety and APIM gateway safety are forced on in `regulated` mode: any dependency failure returns a generic 503 (fail closed). |
| Semantic cache | Pharmacy, recall, identity, patient, clinical, health and sensitive classifications (and unknown/blank ones) always bypass the cache (`SensitiveCachePolicy`). The opt-in APIM semantic-cache policy (#339) is rendered with a fixed `regulated` decision, so every request reports `x-rp-gw-cache: bypass` and nothing is looked up or stored. |
| Identifiers | The client-visible `X-Correlation-ID` and `x-rp-gw-request-id` are masked (`abcd...yz`); server logs keep the full value. |
| Indicator | `x-rp-gw-profile: regulated-retail-non-hipaa` header and the profile endpoint label. |

## Official Microsoft resources

The resources below describe **APIM's** AI gateway capabilities. For the separate
standalone gateway sources and pending source-verification gate, use the
[standalone operator guide](standalone-ai-gateway-operator-guide.md#microsoft-sources-for-the-required-preflight-review).

- [Azure API Management overview](https://learn.microsoft.com/en-us/azure/api-management/)
- [AI gateway capabilities in Azure API Management (canonical)](https://learn.microsoft.com/en-us/azure/api-management/genai-gateway-capabilities)
- [Sample repo: Azure-Samples/AI-Gateway](https://github.com/Azure-Samples/AI-Gateway)
- [Policy reference — authentication-managed-identity](https://learn.microsoft.com/en-us/azure/api-management/authentication-managed-identity-policy)
- [Policy reference — azure-openai-token-limit (canonical id: llm-token-limit)](https://learn.microsoft.com/en-us/azure/api-management/llm-token-limit-policy)
- [Policy reference — azure-openai-emit-token-metric (canonical id: llm-emit-token-metric)](https://learn.microsoft.com/en-us/azure/api-management/llm-emit-token-metric-policy)
- [Monitor / diagnostics / LLM logging](https://learn.microsoft.com/en-us/azure/api-management/api-management-howto-use-azure-monitor)

## Architecture

![Retail Pulse AI Gateway Architecture](retail-pulse-ai-gateway.png)

### AI Gateway Request Pipeline

![Retail Pulse AI Gateway Request Pipeline](retail-pulse-ai-gateway-request-pipeline.png)

## Deployment

The APIM AI Gateway infrastructure is defined in `infra/modules/apim.bicep` and `infra/modules/apim-openai-api.bicep` and deployed as part of the primary azd infrastructure:

```powershell
azd provision
```

This deploys:

| File | Purpose |
|------|---------|
| `infra/modules/apim.bicep` | APIM instance, service diagnostic settings, and loggers |
| `infra/modules/apim-openai-api.bicep` | Inference API, backend, policies, **diagnostics**, and subscription |
| `infra/modules/apim-openai-policy.xml` | AI Gateway policies (token rate limiting, token metrics, MI auth) |
| `infra/modules/apim-openai-role-assignment.bicep` | Managed identity role assignment (APIM → Azure AI Foundry) |

### Mandatory post-provision verifier gate

`azd provision` reporting "Succeeded" only proves the ARM deployments succeeded — it does
not prove the AI Gateway invariants (backend, policy, token-limit, emit-token-metric,
diagnostics, RBAC, ACA wiring) are actually correct on the live resources. Every
`azd provision` / `azd up` therefore runs a **mandatory** live verifier from the
post-provision hook:

- `scripts/Verify-ApimAiGateway.ps1` — reads a bearer token via `az account get-access-token`
  and calls ARM REST (`Invoke-RestMethod`) directly to inspect every invariant on the live
  APIM instance. It does **not** shell out to `az apim`/`az rest` subcommands (which have a
  known Windows UTF-8 BOM crash on APIM policy responses) and it does not swallow errors.
- `azd-hooks/postprovision.ps1` and `azd-hooks/postprovision.sh` invoke the verifier and
  **fail** the whole `azd up` on any non-zero, non-skip exit. Exit `0` = PASS, exit `2` is
  a genuine environment-precondition skip (no `az` CLI / not signed in / missing azd
  outputs); every other non-zero exit is a hard fail.

The verifier is complemented by static contract tests under
`tests/RetailPulse.Tests/Deployment/`, including
`CompiledArmDeploymentGraphTests` which runs `az bicep build` and asserts on the compiled
ARM JSON so that a module-boundary regression cannot silently drop the gateway.

### `deploy/apim-ai-gateway/` — optional attach-on templates only

`deploy/apim-ai-gateway/` no longer provisions the primary Retail Pulse APIM gateway; that
is now the responsibility of `infra/modules/apim*.bicep` above. The residual file
`a2a-api.bicep` is an optional attach-on template for wiring an extra
A2A API onto an **already-existing** APIM instance in a separate workflow. The MCP runtime is no longer an attach-on: it is `infra/modules/apim-mcp-api.bicep` (ADR 017); the old `mcp-api.bicep` was removed because it could not reach the internal MCP server and sent no key. See
[`deploy/apim-ai-gateway/README.md`](../deploy/apim-ai-gateway/README.md).

---

## Observability: The Three Telemetry Layers

Getting full analytics (Requests, Tokens, Performance, Availability) in the AI Gateway Dev Portal requires **three distinct telemetry layers**. Missing any one of them results in blank dashboards.

### Layer 1: Instance-Level Diagnostic Settings

**What it provides:** Performance, Availability, and gateway-level logs.

The APIM instance must send its logs to a Log Analytics workspace. Configure this under **Monitoring → Diagnostic settings** in the Azure Portal.

**Required categories:**

| Category | Table | Purpose |
|----------|-------|---------|
| `GatewayLogs` | `ApiManagementGatewayLogs` | All HTTP requests (status codes, latency, IPs) |
| `GatewayLlmLogs` | `ApiManagementGatewayLlmLog` | LLM-specific data (tokens, model, prompts) |

> **Important:** The `GatewayLlmLogs` category (labeled "Generative AI gateway logs" in the Portal) must be **explicitly checked**. The default "all logs" setting often misses it.

### Layer 2: API-Level Application Insights Diagnostic

**What it provides:** Token usage metrics in `customMetrics`.

Each API must have Application Insights diagnostics enabled **at the API level** (not just the instance level). This is configured as a child resource of the API.

```bicep
resource apiAppInsightsDiagnostics 'Microsoft.ApiManagement/service/apis/diagnostics@2024-06-01-preview' = {
  parent: api
  name: 'applicationinsights'
  properties: {
    loggerId: appInsightsLogger.id
    sampling: {
      samplingType: 'fixed'
      percentage: 100        // Use 100% for demos; reduce in production
    }
    verbosity: 'information'  // Must be 'information', not 'error'
    logClientIp: true
  }
}
```

> **Gotcha:** Setting verbosity to `'error'` hides successful request data. Always use `'information'` for analytics.

### Layer 3: API-Level Azure Monitor Diagnostic with `largeLanguageModel`

**What it provides:** Populates the `ApiManagementGatewayLlmLog` table — the primary data source for the AI Gateway Dev Portal.

**This is the critical piece that is not documented in most guides.** Without it, APIM treats LLM traffic as generic HTTP and never writes to the `ApiManagementGatewayLlmLog` table.

When you use the Azure Portal's "Add API → Azure OpenAI Service" tile, it automatically creates an API-level diagnostic with the `largeLanguageModel` property. When deploying programmatically (Bicep, ARM, CLI), you **must** create this diagnostic explicitly.

```bicep
resource apiLlmDiagnostics 'Microsoft.ApiManagement/service/apis/diagnostics@2024-06-01-preview' = {
  parent: api
  name: 'azuremonitor'
  properties: {
    loggerId: azureMonitorLogger.id
    alwaysLog: 'allErrors'
    sampling: {
      samplingType: 'fixed'
      percentage: 100
    }
    logClientIp: true
    #disable-next-line BCP037
    largeLanguageModel: {
      logs: 'enabled'          // THE TRIGGER — tells APIM to parse LLM traffic
      requests: {
        maxSizeInBytes: 32768  // Capture prompt content (up to 32 KB)
        messages: 'all'        // Log all messages (system, user, assistant)
      }
      responses: {
        maxSizeInBytes: 32768  // Capture completion content (up to 32 KB)
        messages: 'all'
      }
    }
  }
}
```

> **Why `#disable-next-line BCP037`?** The `largeLanguageModel` property is not yet in the public Bicep type definitions. The pragma suppresses the "unknown property" warning. The property is fully supported by the ARM API at version `2024-05-01` and later.

#### What `largeLanguageModel` does

When `logs` is set to `'enabled'`, APIM shifts from treating the API as a "black-box JSON pipe" to actively **parsing the request/response bodies as LLM traffic**. This enables:

- Extraction of token counts (prompt, completion, total) from the response body
- Identification of the model name and deployment
- Capture of prompt and completion message content (subject to `maxSizeInBytes`)
- Population of the `ApiManagementGatewayLlmLog` table in Log Analytics

Without this property, the `GatewayLlmLogs` diagnostic category at the instance level has nothing to write — the gateway never generates LLM log records.

#### Setting this via CLI (without Bicep)

If you need to enable LLM logging on an existing API without redeploying:

```bash
az rest --method PUT \
  --uri "https://management.azure.com/subscriptions/{sub}/resourceGroups/{rg}/providers/Microsoft.ApiManagement/service/{apim}/apis/{apiId}/diagnostics/azuremonitor?api-version=2024-05-01" \
  --body '{
    "properties": {
      "loggerId": "/subscriptions/{sub}/resourceGroups/{rg}/providers/Microsoft.ApiManagement/service/{apim}/loggers/azuremonitor",
      "alwaysLog": "allErrors",
      "sampling": { "samplingType": "fixed", "percentage": 100 },
      "largeLanguageModel": {
        "logs": "enabled",
        "requests": { "maxSizeInBytes": 32768, "messages": "all" },
        "responses": { "maxSizeInBytes": 32768, "messages": "all" }
      }
    }
  }'
```

### Telemetry Summary

| Dashboard Metric | Policy / Setting | Destination Table |
|------------------|-----------------|-------------------|
| **Tokens** | `azure-openai-emit-token-metric` policy | App Insights: `customMetrics` |
| **Requests** | `largeLanguageModel` diagnostic | Log Analytics: `ApiManagementGatewayLlmLog` |
| **Performance** | Standard diagnostic logging | Log Analytics: `ApiManagementGatewayLogs` |
| **Availability** | Instance-level diagnostic settings | Log Analytics: `ApiManagementGatewayLogs` |

---

## AI Gateway Policies

The policies in `infra/modules/apim-openai-policy.xml`:

| Policy | Section | Description |
|--------|---------|-------------|
| `set-backend-service` | inbound | Routes to the Azure AI Foundry backend |
| `authentication-managed-identity` | inbound | Authenticates to backend via APIM managed identity |
| `llm-token-limit` | inbound | Rate limits to **80,000 TPM** per subscription scope; operator demo and reset in [token-budgets.md](token-budgets.md) (default; `tokensPerMinute` param in `infra/modules/apim-openai-api.bicep`) |
| `azure-openai-emit-token-metric` | inbound | Emits token usage to App Insights `customMetrics` |
| Circuit breaker (on backend) | — | Trips on 429 responses for 1 minute |

> **Policy naming:** Use `azure-openai-*` policies (not `llm-*`) when the backend is Azure OpenAI or Azure AI Foundry. The `azure-openai-*` variants are required for proper GenAI log integration.

### Streaming (SSE) Considerations

If your API uses streaming responses (`stream: true`), token counts may be missing from the response body unless the client includes:

```json
{ "stream_options": { "include_usage": true } }
```

Without this flag, Azure OpenAI omits the `usage` block from the final SSE chunk, and the `azure-openai-emit-token-metric` policy has nothing to report.

---

## How the App Connects

APIM is now provisioned as first-class IaC via `infra/modules/apim.bicep` (instance, identity, diagnostics, loggers) and `infra/modules/apim-openai-api.bicep` (backend, inference API, policy, diagnostics, subscription, and role assignment). `azd provision` emits the runtime values the app and scripts consume: `AZURE_APIM_GATEWAY_URL`, `AZURE_APIM_INFERENCE_ENDPOINT`, `AZURE_APIM_INFERENCE_API_NAME`, and `AZURE_APIM_INFERENCE_SUBSCRIPTION_NAME`.

In `src/RetailPulse.Api/OpenAI/OpenAiConnectionSettings.cs`, the app requires an explicit `OpenAI:Endpoint` and prefers an APIM subscription key when managed identity is disabled:

```csharp
string endpoint = configuration["OpenAI:Endpoint"]
    ?? throw new InvalidOperationException("Configuration value 'OpenAI:Endpoint' is required.");

string? apiKey = configuration["OpenAI:ApimSubscriptionKey"]
    ?? configuration["OpenAI:ApiKey"];
```

`OpenAI:ApimSubscriptionKey` is the **APIM subscription key** (not an Azure OpenAI key). APIM authenticates to the backend using its own managed identity — no AI model keys are stored in or transit through the application. `OpenAI:ApiKey` remains as the fallback when intentionally bypassing APIM.

### URL Pattern

```
POST {apim_gateway}/inference/openai/deployments/{model}/chat/completions?api-version={version}
```

Example:
```
POST https://<your-apim-gateway>.azure-api.net/inference/openai/deployments/gpt-5.4-mini-2026-03-17/chat/completions?api-version=2025-03-01-preview
```

---

## Setup Steps

### 1. Prerequisites

Before deploying, ensure your APIM instance has:

- **Managed identity** enabled (system-assigned)
- **Azure Monitor logger** named `azuremonitor` (auto-created by APIM)
- **Application Insights logger** named `appinsights-logger` (linked to your App Insights instance)
- **Diagnostic settings** with `GatewayLogs` and `GatewayLlmLogs` categories enabled, sending to a Log Analytics workspace

### 2. Deploy the APIM AI Gateway

```powershell
azd provision
```

This creates the APIM instance, instance-level diagnostic settings, loggers, inference API, backend, policies, **both API-level diagnostic resources** (Application Insights + Azure Monitor with `largeLanguageModel`), and the subscription.

To inspect the emitted endpoints:

```powershell
azd env get-values | Select-String "AZURE_APIM_(GATEWAY_URL|INFERENCE_ENDPOINT|INFERENCE_API_NAME|INFERENCE_SUBSCRIPTION_NAME)"
```

### 3. Configure Retail Pulse

For local development, set the endpoint and subscription key explicitly. The app no longer hardcodes any sandbox APIM URL:

```bash
dotnet user-secrets set "OpenAI:Endpoint" "https://<your-apim-gateway>.azure-api.net/inference" --project src/RetailPulse.Api
dotnet user-secrets set "OpenAI:ApimSubscriptionKey" "<your-apim-subscription-key>" --project src/RetailPulse.Api
```

> **Bypass APIM:** To go direct to Azure AI Foundry (e.g., for debugging):
> ```bash
> dotnet user-secrets set "OpenAI:Endpoint" "https://<your-ai-foundry>.services.ai.azure.com/api/projects/<project>/openai/v1" --project src/RetailPulse.Api
> dotnet user-secrets set "OpenAI:ApiKey" "<your-direct-openai-key>" --project src/RetailPulse.Api
> ```

### 4. Verify Analytics

After sending requests through APIM, wait 10–15 minutes for Log Analytics ingestion, then run this KQL query in your Log Analytics workspace:

```kql
ApiManagementGatewayLlmLog
| where TimeGenerated > ago(1h)
| project TimeGenerated, ApiId, ModelId, TotalTokens, PromptTokens, CompletionTokens
| order by TimeGenerated desc
```

If this returns rows, the AI Gateway Dev Portal will display analytics. If it returns nothing, check:

1. The API has the `azuremonitor` diagnostic with `largeLanguageModel.logs = 'enabled'`
2. The instance-level diagnostic settings include the `GatewayLlmLogs` category
3. Sampling is set to 100% (not a lower percentage)

### 5. Use AI Gateway Dev Portal

The `ai-gateway-dev-portal/` directory contains a clone of the [Azure AI Gateway Dev Portal](https://github.com/Azure-Samples/ai-gateway-dev-portal). This portal queries `ApiManagementGatewayLlmLog` to display:

- **Requests** — LLM request history with model, tokens, and latency
- **Tokens** — usage trends per consumer, API, and time period
- **Performance** — latency percentiles and throughput
- **Availability** — success/failure rates and error breakdowns

---

## Troubleshooting Checklist

If the AI Gateway Dev Portal shows no data, verify each layer:

| # | Check | How to verify |
|---|-------|--------------|
| 1 | **Instance diagnostic settings** | Azure Portal → APIM → Monitoring → Diagnostic settings → `GatewayLlmLogs` category is checked |
| 2 | **API-level `azuremonitor` diagnostic** | `az rest --method GET --url ".../apis/{apiId}/diagnostics/azuremonitor"` → `largeLanguageModel.logs` = `"enabled"` |
| 3 | **API-level `applicationinsights` diagnostic** | `az rest --method GET --url ".../apis/{apiId}/diagnostics/applicationinsights"` → exists with 100% sampling |
| 4 | **`azure-openai-emit-token-metric` policy** | Check `policy.xml` is applied to the API's inbound section |
| 5 | **Backend connectivity** | Send a test request through APIM → expect HTTP 200 with `usage` in the response body |
| 6 | **`ApiManagementGatewayLlmLog` table** | KQL query (above) returns rows. New tables can take 15–30 minutes to appear after first data ingestion |
| 7 | **Sampling rate** | Under heavy load with low sampling, analytics appear sparse. Use 100% for demos |

### Common Pitfalls

| Pitfall | Symptom | Fix |
|---------|---------|-----|
| Missing `largeLanguageModel` diagnostic | `ApiManagementGatewayLlmLog` table doesn't exist | Add `azuremonitor` diagnostic with `largeLanguageModel: { logs: 'enabled' }` |
| Using `llm-*` policies instead of `azure-openai-*` | Token metrics don't appear | Switch to `azure-openai-token-limit` and `azure-openai-emit-token-metric` |
| App Insights verbosity set to `'error'` | Only failed requests appear | Set verbosity to `'information'` |
| Streaming without `include_usage` | Token counts are zero | Add `stream_options: { "include_usage": true }` to client requests |
| `max_tokens` parameter | 400 Bad Request from newer models | Use `max_completion_tokens` instead |

---

## Configuration Reference

| Setting | Description | Default |
|---|---|---|
| `AZURE_APIM_GATEWAY_URL` | azd output for the APIM gateway base URL | emitted by `azd provision` |
| `AZURE_APIM_INFERENCE_ENDPOINT` | azd output for the APIM inference endpoint | emitted by `azd provision` |
| `AZURE_APIM_INFERENCE_SUBSCRIPTION_NAME` | azd output for the APIM subscription resource name | emitted by `azd provision` |
| `OpenAI:Endpoint` | Runtime endpoint used by the API (`.../inference` for APIM, or a direct Azure OpenAI endpoint when bypassing APIM) | _(required)_ |
| `OpenAI:ApimSubscriptionKey` | Primary caller credential when routing through APIM | _(required for APIM mode)_ |
| `OpenAI:ApiKey` | Fallback credential when bypassing APIM directly | _(optional fallback)_ |
| `OpenAI:UseManagedIdentity` | Uses `DefaultAzureCredential` instead of an API key when calling Azure OpenAI directly | `false` |

## Demo Flow

When presenting Retail Pulse with the AI Gateway integration:

1. **Show Retail Pulse dashboard** — demonstrate the agent working with real-time telemetry via SignalR.
2. **Switch to AI Gateway Dev Portal** — show the same requests from APIM's perspective.
3. **Highlight key metrics:**
   - Token counts (prompt + completion) per request
   - End-to-end latency vs. backend latency
   - Estimated cost per request
4. **Show observability layers:**
   - Aspire Dashboard — distributed traces from the app
   - AI Gateway Dev Portal — token analytics and LLM request logs from APIM
   - Azure Portal — diagnostic settings and Log Analytics queries
