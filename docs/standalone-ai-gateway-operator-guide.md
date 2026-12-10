# Standalone Azure AI Gateway: dev operator and browser acceptance guide

> **Issue #478 — NOT live accepted.** This is an opt-in, isolated **dev** procedure,
> not authorization to deploy, test live, or change production traffic. The coordinator
> owns live execution and the unchecked gate below. ARM success, a gateway playground
> answer, and the APIM Control Room do **not** prove a Retail Pulse browser turn used
> the standalone gateway.

## Status and dependencies

At authoring, this checkout has only `Direct` and `Apim` in
[`GatewayMode.cs`](../src/RetailPulse.Api/OpenAI/Gateway/GatewayMode.cs). Its
[`OpenAiChatClientFactory.cs`](../src/RetailPulse.Api/OpenAI/OpenAiChatClientFactory.cs)
still appends `/openai/deployments/{deployment}` and uses the existing Cognitive
Services managed-identity scope. **Setting the new mode alone is not sufficient**:
unknown modes currently resolve to `Direct`. Do not bypass guards to make it work.

The sibling implementation must supply the following contract; it is not implemented
by this documentation:

| Interface | Required contract |
|---|---|
| Application mode | `OpenAI:GatewayMode=AzureAIGateway` |
| Inference base | `OpenAI:Endpoint` is the output `inferenceEndpoint`, ending in `/default/models/openai/v1` |
| Model selection | `OpenAI:Deployment` and `OpenAI:RouterDeployment` both use the gateway **alias**, not the underlying Foundry deployment |
| Bicep entry | `infra/standalone-gateway.bicep` |
| Required Bicep parameters | `gatewayName`, `foundryAccountName`, `foundryResourceGroupName`, `deploymentName`, `modelAlias`, `callerPrincipalId`, `callerPrincipalType` |
| Optional Bicep parameter | `location` |
| Bicep outputs | `inferenceEndpoint`, `modelAliasName` |
| Terraform alternative | Root `infra/terraform/`; its actual variables, provider support and output wiring require inspection after the sibling lands |

Neither infrastructure entry exists in this checkout at authoring. Treat them as
**pending dependencies**, not broken links to runnable templates. Before executing,
inspect the integrated commit and confirm mode parsing, v1 URL construction,
gateway authentication, alias selection for router and specialists, startup/health
checks, and honest diagnostics. Stop if any still uses the APIM wire contract.

**Public-source verification is pending:** attempts to read Microsoft's schema
sample and announcement on 2026-12-10 were denied because interactive approval was
unavailable. No alternate tool/endpoint was attempted. The links below are the
required review sources, not a claim that their current contents were verified.
Do not provision until the coordinator verifies the schema, identity roles/audience,
supported features, region and pricing against those sources.

## Choose APIM or standalone deliberately

The existing [AI gateway integration guide](ai-gateway-integration.md) and
[azd deployment guide](deployment-azd.md) describe the **APIM default**, not this
standalone pilot.

| Requirement | Existing APIM integration | Standalone pilot boundary |
|---|---|---|
| Retail Pulse inference | Existing deployment-style endpoint and subscription-key/managed-identity client paths | Explicit `AzureAIGateway` mode, v1 base, alias contract above; requires sibling implementation |
| Token limits, budgets and attribution | Repository APIM policies implement these controls | Do not assume the same scopes, counters, policy syntax or enforcement; verify each required control separately |
| Safety, semantic cache, backend pools and failover | Opt-in policies and `x-rp-gw-*` evidence are documented in the APIM guide | APIM policies/headers do not transfer. Unsupported or unverified controls must remain unavailable/unknown, never green |
| Tools and API governance | Existing APIM MCP/API integration and policies | This pilot changes inference only; it does not migrate MCP, A2A, subscriptions or API governance |
| Browser diagnostics | APIM evidence DTOs and Control Room | Require standalone runtime evidence; an APIM ribbon or Control Room success is not standalone proof |
| Managed identity and model scope | Existing APIM-to-Foundry grants | Separate caller-to-gateway and gateway-to-Foundry authorization; validate exact roles and scopes before deployment |

Choose **APIM** when the current policy/governance/evidence contract is required.
Choose **standalone** only for an explicitly approved dev evaluation of the sibling
alias/v1 path whose required capabilities have been checked. This is **not APIM
policy parity**, a production migration, or a compliance attestation. Application
guardrails remain independent; do not disable them to pass acceptance.

## Isolated deployment, ownership and identity

These are coordinator runbook steps for a later approved window; none were run for
this documentation change.

1. Assign an owner, expiry time, region, spend ceiling and a **new dev-only resource
   group**. Keep the existing APIM, app and production resource groups untouched.
   Record private resource identifiers in the approved operator store, not issue logs.
2. Select an approved existing dev Foundry account and deployment. The gateway alias
   maps to `deploymentName`; the app uses `modelAlias`. This is a model exposure
   boundary, not permission to expose every model in the account.
3. Use a dedicated test app/process and caller identity. `callerPrincipalId` is the
   backend caller, **not the browser user**. Verify `callerPrincipalType` against the
   landed template and Microsoft schema; do not guess an enum value.
4. Verify two authorization hops separately: caller → gateway, gateway identity →
   selected Foundry backend. Use only the exact role definitions/scopes required by
   the verified sample/template. Do not copy APIM's backend role or token audience
   by analogy, grant subscription-wide Owner/Contributor to the runtime, or use
   model/API keys as an undocumented workaround. The deployment operator also
   needs approved resource-creation and role-assignment permissions at the affected
   scopes; stop if these are unavailable.
5. Review the compiled Bicep/plan **before applying**. A Foundry account in another
   RG can cause role assignments outside the gateway RG; enumerate these and their
   owners explicitly. Never delete or recreate the borrowed account/deployment.
   Confirm network access and DNS for both hops without broadening production access.
6. Only after the dependency and source gates clear, deploy the standalone Bicep
   entry to the new RG with the exact parameter names above. For example, from the
   repo root in PowerShell, with private approved values held in memory:

   ```powershell
   # Future coordinator execution only. No credentials in parameter files or output logs.
   az deployment group create --resource-group $IsolatedDevResourceGroup `
     --template-file .\infra\standalone-gateway.bicep `
     --parameters gatewayName=$GatewayName foundryAccountName=$FoundryAccountName `
       foundryResourceGroupName=$FoundryResourceGroupName deploymentName=$DeploymentName `
       modelAlias=$ModelAlias callerPrincipalId=$CallerPrincipalId `
       callerPrincipalType=$CallerPrincipalType location=$Location `
     --output none
   ```

   Use deployment outputs `inferenceEndpoint` and `modelAliasName` privately.
   Do not substitute an ARM resource URL, portal URL, playground URL, Foundry
   account endpoint, or APIM `/inference` endpoint. If using Terraform instead,
   inspect `infra/terraform/` after it lands; review its plan/state security and
   actual variable/output contract. Do not run both IaC owners against the same
   resources, infer Terraform variables from Bicep, or commit state/plan files.

### Application settings for the dedicated dev process

Use the existing secure configuration mechanism; do not edit committed settings or
read/dump `.env`, user-secrets, azd environment values, or entire process environments.
For .NET environment overrides, `:` becomes `__`.

| Setting | Dev value / constraint |
|---|---|
| `OpenAI:GatewayMode` | `AzureAIGateway` (`OpenAI__GatewayMode`) |
| `OpenAI:Endpoint` | Private `inferenceEndpoint` output; `/default/models/openai/v1` base, not `/chat/completions` |
| `OpenAI:Deployment` | `modelAliasName` output |
| `OpenAI:RouterDeployment` | The same alias for the initial acceptance run |
| `OpenAI:UseManagedIdentity` | `true` only with the sibling's verified gateway token audience/credential implementation; current APIM MI behavior is not proof of compatibility |
| `OpenAI:ApimSubscriptionKey`, `OpenAI:ApiKey` | Not standalone authentication. Remove from this dedicated process's effective selection without printing or deleting the baseline credentials |
| `OpenAI:AllowDirectEndpoint` | `false`; never use this escape hatch to pass gateway acceptance |
| `FoundryAgent:Enabled` | `false` for this narrowly scoped run: prevents an independent hosted-agent path from obscuring inference attribution |
| `Telemetry:EnableSensitiveData` | `false`; also disable request/response body capture at gateway/exporter sinks before testing |

Restart the dedicated API after changing settings. Confirm only a safe projection:
mode, endpoint **kind/path shape** (host redacted), alias, identity mechanism and
settings' source/precedence. Ensure Aspire/hosted injection did not overwrite them.
Check the integrated implementation uses the alias for every inference participant
used by the turn; pack `model` declarations must not silently select another route.
The [connection settings](../src/RetailPulse.Api/OpenAI/OpenAiConnectionSettings.cs),
[client factory](../src/RetailPulse.Api/OpenAI/OpenAiChatClientFactory.cs) and
[`Program.cs`](../src/RetailPulse.Api/Program.cs) are inspection points, not proof of
standalone support in the authoring snapshot.

## Reproducible real-browser acceptance (coordinator only)

Use the **real Retail Pulse React UI and API**, synthetic pack data, no mocks,
recorded responses, playground, curl-only substitute, Demo Mode or production demo.
Run in an approved dev window with all other test clients, warmers, probes and
background jobs that could generate **inference** accounted for or stopped.
Capture UTC times and the integrated commit. Browser cache disabling does not disable
the application's response cache or a gateway semantic cache.

### A. Establish the APIM baseline and evidence readiness

1. Privately preserve the known-good dev APIM mode, endpoint, deployment/router
   names, credential references and launch settings for rollback. Never export secrets.
   Open the dev UI, choose **New Chat**, and leave **Demo Mode** off.
2. In browser DevTools Network, disable browser cache and clear earlier entries.
   Submit a fresh synthetic baseline prompt using the pattern below with a new marker.
   Require a completed, substantive UI answer and the APIM inference runtime
   correlation, plus non-cache/non-fallback checks described below. Save a redacted
   baseline record. A configured APIM target alone is not proof it answered.
3. Establish the standalone evidence source **before switching**: runtime request
   records/traces or isolated request metrics from the deployed standalone resource.
   In its actual diagnostic schema, identify resource scope, UTC timestamps, model
   alias, success/failure, and request/trace identifier if available. Record the real
   field names and sampling/ingestion delay privately. This guide invents no metric
   name, table, KQL schema, response header or trace propagation guarantee.
   If metadata-only evidence cannot correlate a browser turn, stop: the gate is blocked.

### B. One fresh standalone browser turn

1. Apply the dedicated-process settings above, restart, and confirm the safe effective
   projection. Keep the original APIM baseline available but send no other inference
   traffic in this acceptance window. Open the **dev** UI in a fresh browser session,
   select **New Chat**, and select **Fast** in **Execution path** when available to
   avoid a suspended plan. A `202` review/clarification state is not a completed answer.
2. Generate a new synthetic marker locally (no network):

   ```powershell
   $Marker = "rp-standalone-$([Guid]::NewGuid().ToString('N'))"
   ```

   In **Ask about retail performance...**, type this prompt with the new marker,
   then click **Send**:

   > For the fictional Apex Retail Group sample, summarize current inventory health
   > in three short sentences using available inventory tools. Include this synthetic
   > run marker in your answer: `<new marker>`. Do not modify data.

   Use the default synthetic pack for this procedure. Never paste actual customer
   data, tenant IDs, resource names or credentials. Do not reuse a prompt from a
   previous acceptance run.
3. Record UTC submission/completion times. In Network, find the actual
   `POST /api/chat` request to the intended dev API (the
   [frontend send path](../src/RetailPulse.Web/src/services/api.ts)).
   Wait until the UI is no longer generating and displays the completed answer,
   not a partial streaming fragment or a historical chat. Check its marker and
   substantive inventory summary in place; publish only pass/fail, not raw text.
4. Inspect the response locally, recording only allowlisted metadata:
   HTTP outcome, `sessionId` mapped to a redacted label, `routing`, `tokenUsage`,
   span operation names and gateway evidence if supported. The application's
   [`X-Correlation-ID`](../src/RetailPulse.Api/Middleware/CorrelationIdMiddleware.cs)
   identifies the API request; it is **not automatically a gateway request ID**.
   Correlate it privately to the app trace/dependency chain. Masked IDs in regulated
   mode are not unique joins; use the protected server-side mapping.
5. **Non-cache and non-fallback assertions (all required):**
   - No `cache.hit` span in this turn; positive new inference activity and model
     input/output token usage for the completed answer. A tool-result cache hit
     is different from a whole-answer cache hit. New Chat alone does not clear
     the shared response cache. Do not use the tool-cache invalidation endpoint
     as proof the answer cache was cleared.
   - For any gateway cache, demonstrate a runtime miss/bypass/disabled state using
     its actual supported diagnostics/configuration. Missing cache evidence means
     unknown, not a miss. A fresh GUID alone cannot rule out semantic caching.
   - No `⏳` timeout reply, `⚠️ Something went wrong` reply, refusal, canned/empty-model
     fallback, failed model span, truncated answer or unresolved plan. The
     [pipeline](../src/RetailPulse.Api/Agents/AgentExecutionPipeline.cs) can return
     error prose or substitute `FallbackReply`; even HTTP 200 and some router
     tokens do not prove the specialist completed. Require successful final
     specialist generation/usage in the app trace and corresponding gateway
     completion evidence, not just successful routing or tool output. Compare the
     displayed text locally against the selected specialist's configured
     `EffectiveFallbackReply` and default fallback in
     [`ConfiguredSpecialistAgent.cs`](../src/RetailPulse.Api/Agents/Specialists/ConfiguredSpecialistAgent.cs)
     and its concrete specialist; record only the comparison result. Positive
     tokens alone do not rule out an empty-text/tool-loop fallback.
6. **Positive runtime correlation (required, choose one):**
   - Preferred: join the app's outbound inference dependency to standalone runtime
     metadata by the actually available request/trace ID, alias, overlapping UTC
     times and successful final generation. Include all router/tool-loop/retry
     attempts in the accounting. Never assume a shared trace ID unless observed.
   - If no joinable ID exists: dedicate the standalone gateway/alias to this caller
     and one turn. Record a quiet pre-window, exact UTC turn window, and quiet
     post-window covering documented aggregation and ingestion delay. Capture
     resource/alias-filtered runtime deltas plus the app's outbound attempt count,
     outcome and model usage. Reconcile all attempts, including retries, routing
     and tool loops; one turn can make several calls. Record actual metric names,
     filters, granularity and freshness. If alias is not a metric dimension,
     prove the isolated resource exposed only that alias. Shared/unexplained
     traffic, sampled-away calls, missing alias or stale/too-coarse metrics fail
     attribution; an ARM provisioning counter never qualifies.
7. **Exclude bypasses independently:**
   - App dependency metadata must target the standalone inference host/path and
     alias, not direct Foundry or the previous APIM inference endpoint. Check every
     inference participant used by the turn, not only the first call.
   - In the same window, the old **APIM inference API** must have no corresponding
     Retail Pulse inference requests; use complete request evidence or suitably
     isolated, fresh metrics. Other APIM traffic (for example MCP tools) is not
     itself an inference-path failure.
   - Gateway → Foundry calls are expected. Exclude **app → Foundry directly** using
     app dependencies and the configured caller/identity path; absence of all
     Foundry traffic would be the wrong assertion. Configuration alone or browser
     Network alone cannot prove these server-to-server negatives.
   - APIM-specific `x-rp-gw-*` fields/Control Room must not be presented as standalone
     enforcement. Unsupported evidence remains unknown/unavailable; do not rename
     APIM observations as standalone evidence.

### C. Negative path: configuration/failure cannot count as success

In the dedicated dev process only, preserve the good standalone settings privately,
then select a deliberately nonexistent alias on the isolated gateway **or** a
known-unreachable local HTTPS inference base. Never break a shared alias, revoke
shared RBAC, inject faults in production, or load-test rate limits.

Restart and submit a **different fresh** synthetic UI prompt. A startup refusal is
a configuration-guard pass only; if startup proceeds, require the UI to report a
failure or explicitly degraded result, not a successful fresh model answer.
Record safe error class/status, UTC window and failed/absent standalone completion.
Verify no successful direct-Foundry or old-APIM inference rescued the request and
no cached/canned reply was accepted as success. An application-wrapped 200 error is
still failure, not browser acceptance. If any alternate path succeeds silently,
stop and report the routing defect. Do not weaken the acceptance checks.

Restore the good standalone settings, restart and repeat B with another fresh marker;
only that healthy completed turn can be the positive record.

### D. Restore and verify existing APIM behavior

Restore the **dev** baseline configuration/credential references, restart the API,
open New Chat and submit a new synthetic prompt. Repeat A's completed-answer,
non-cache and non-fallback checks. Prove the request used the original APIM inference
runtime path with its expected managed-identity backend/policy metadata and no
standalone inference activity for this restored turn. Compare required APIM controls
with the baseline; do not claim a control passed if it was never exercised.

The existing [`Verify-ApimAiGateway.ps1`](../scripts/Verify-ApimAiGateway.ps1) can
complement this later dev verification when separately authorized; its ARM checks
cannot replace a browser turn. The older
[APIM live plan](testing/apim-ai-gateway-live-test-plan.md) contains environment-specific
and live-mutating examples: do **not** execute it wholesale or copy its identifiers
for this isolated procedure. Do not switch production or use direct Foundry as rollback.

## Privacy-safe evidence and diagnostics

Before any run, disable prompt/completion, tool argument/result, request/response body
and authorization-header capture across the app, gateway and exporters. Keep
`Telemetry:EnableSensitiveData=false`. Application traces/audit stores may still
contain text; do not export them wholesale. Inspect locally with approved access and
allowlist metadata into a separate redacted record. Never upload HAR files, raw
Network payloads, complete trace exports, environment dumps, tokens, cookies,
subscription keys, tenant/subscription/principal IDs or credentials to issue/PR logs.
Crop screenshots to synthetic UI evidence and remove account/origin/resource details.
Keep any necessary original request IDs and private mappings in the approved restricted
operator store, with owner/expiry/access controls; share consistent redacted labels.

Use one record per baseline, standalone success, negative case, recovered success and
restored APIM turn:

```text
Status: NOT RUN | PASS | FAIL | BLOCKED
Integrated commit / approved dev run label:
Browser/version; synthetic pack; New Chat; Demo Mode off:
Mode; endpoint kind/path shape (host redacted); synthetic alias:
UTC submit/completion; quiet windows; telemetry ingestion cutoff:
Synthetic marker; screenshot reference (redacted, no raw answer):
UI completed substantive answer / marker check / HTTP outcome:
App request label -> app trace/dependency label -> gateway runtime record label:
Runtime evidence source; actual fields/metrics/filters/granularity:
Successful final specialist generation; input/output usage; attempts/retries:
Answer-cache exclusion; gateway-cache exclusion (unknown is not pass):
Fallback/error/truncation/plan exclusions:
Old APIM inference exclusion; app-direct-Foundry exclusion:
Negative failure and no silent alternate success:
APIM baseline/restoration comparison; standalone idle after restoration:
Private evidence custodian, access restriction and deletion date:
Limitations / missing evidence / coordinator verdict:
```

## Rollback, cost and cleanup boundaries

- Stop on bad auth, path/alias mismatch, ambiguous evidence, unsafe logging or an
  exceeded spend/time ceiling. Restore only the dedicated dev app's saved APIM
  settings and credential references; restart and perform D before declaring rollback
  healthy. Do not alter production DNS, ingress, APIM policies, or deployment settings.
- Budget for gateway charges (verify current pricing), Foundry inference for every
  router/specialist/retry, and diagnostics ingestion/retention. Neither stopping the
  browser nor a gateway deployment success proves billing stopped. Use a bounded
  number of single turns; no throttling/load campaign. Budgets/alerts are not a hard
  spend cutoff.
- After approved evidence capture and APIM restoration, remove only resources owned
  by this pilot, using the chosen IaC owner. Before deleting the isolated RG, inventory
  it and confirm no borrowed/shared resources are inside. Separately remove only
  pilot-created cross-RG role assignments and diagnostic settings after checking
  other consumers; RG deletion alone may not remove those external grants.
- Never delete the shared Foundry account, its deployment, baseline APIM, app,
  shared identities, workspace or unrelated grants. Check residual gateway resources,
  role assignments, logging retention and outstanding usage/cost privately. Securely
  dispose of local secret references and restricted artifacts under the approved
  retention policy; do not dump secrets during cleanup.

## Remaining checklist — explicit coordinator gate

- [ ] Verify current Microsoft public sources below, exact schema, role definitions,
  token audience, region/feature support, diagnostics fields and pricing.
- [ ] Integrate and inspect sibling app mode/v1/alias/auth/diagnostics and the chosen
  Bicep or Terraform implementation; confirm exact contracts before provisioning.
- [ ] Approve dev-only isolated RG, identities, external grant ownership, spend/time
  ceiling, evidence access/retention and cleanup plan.
- [ ] Capture real-browser APIM baseline, fresh standalone non-cached completed turn,
  positive runtime correlation and direct-Foundry/old-APIM/fallback exclusions.
- [ ] Capture negative failure, restored standalone success and APIM restoration
  regression evidence without production traffic.
- [ ] **LIVE ACCEPTANCE — coordinator only:** attach redacted evidence records, review
  every required assertion and explicitly record the verdict. **Unchecked: no live
  execution or acceptance is claimed by this documentation change.**
- [ ] Complete owner-approved cleanup and verify residual cost/access boundaries.

## Microsoft sources for the required preflight review

- [Authoritative quickstart resource schema (`resources.bicep`)](https://raw.githubusercontent.com/Azure/aigateway/main/labs/quickstart/infra/resources.bicep)
- [Azure AI Gateway quickstart and linked samples](https://github.com/Azure/aigateway/tree/main/labs/quickstart)
- [Microsoft announcement: Azure AI Gateway is now generally available](https://techcommunity.microsoft.com/blog/IntegrationsonAzureBlog/azure-ai-gateway-is-now-generally-available-ship-faster-stay-in-control/4572644)
- [APIM AI gateway capabilities (APIM-specific comparison)](https://learn.microsoft.com/en-us/azure/api-management/genai-gateway-capabilities)

Follow the quickstart's current linked identity, monitoring and pricing documentation
during preflight. A moving `main` sample is not a pinned production specification:
record the reviewed source commit/date privately and compare it with the landed IaC.
