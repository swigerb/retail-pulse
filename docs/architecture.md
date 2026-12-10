# Retail Pulse — Architecture

> Technical architecture for the Retail Pulse agentic analytics platform

---

## Component Diagram

![Retail Pulse Architecture](retail-pulse-component-diagram.png)

The component diagram shows the five-service architecture orchestrated by .NET Aspire:

- **React Frontend** — Chat UI, telemetry dashboard, agent routing indicators, streaming message display, collaborative cards
- **RetailPulse API** — Composition root with endpoint group extensions (`Endpoints/*.cs`), multi-agent router pipeline, guardrails/cache/streaming middleware, bounded telemetry and memory channels, rate limiting (4 tiers), observability suite (cost tracking, audit log, conversation export)
- **MCP Server** — REST + MCP dual endpoints for all domain tools (depletions, shipments, sentiment, demand, promo, competitive, store ops, margin), SQLite data store with deterministic seeding from the active content pack (`packs/<Packs:Active>/pack.yaml` + `packs/<Packs:Active>/seed/scenario.yaml`, loaded by `PackTenantLoader.LoadFromPackDirectory` in `RetailPulse.McpServer.Program.cs`)
- **Teams Bot** — Adaptive Card rendering, SSO via `TeamsSsoHandler` with `StrictTenantValidation`, configurable health checks (`HealthMode: fail-fast | degraded`), `DevelopmentAuthHandler` bypass in local dev
- **Aspire AppHost** — Non-containerized orchestration, OpenTelemetry, service discovery, health endpoints

---

## Data Flow

### Request Flow: User Question → Answer

![Retail Pulse Request Flow](retail-pulse-request-flow.png)

### Telemetry Flow: Agent → Dashboard

![Retail Pulse Telemetry Flow](retail-pulse-telemetry-flow.png)

### Data Flow: Agent Analyzing Data

When a user asks a question like *"Compare depletion trends across all regions"*, the agent orchestrates a multi-step data flow across four services. Here is the complete lifecycle:

```
Browser (ChatPanel) → POST /api/chat → RetailPulseAgent
  → configured inference gateway (APIM or standalone Azure AI Gateway) → Foundry model selects tools
  → MAF tool-calling loop → API proxy tools → MCP Server
  → RetailPulseDb (SQLite) → results back up the chain
```

#### Step-by-Step Flow

| Step | Component | What Happens |
|------|-----------|-------------|
| **1. User sends message** | `ChatPanel.tsx` | Frontend sends `POST /api/chat` with `{ message, sessionId, history }`. Conversation history (up to 10 turns) is included for context continuity. |
| **2. Agent builds prompt** | `RetailPulseAgent.cs` | Assembles a message array: system prompt (resolved by `PromptTemplateEngine` from the active content pack's `agents.yaml` — the roster loaded into `PromptConfiguration` via `activePack.Agents` in `Program.cs`) + conversation history + current user message. Starts a `Stopwatch` to measure wall-clock duration. |
| **3. Model inference** | Retail Pulse API → selected gateway → model | `OpenAiChatClientFactory` builds the client for one route: the APIM inference API in the hosted baseline, or an OpenAI v1 endpoint and model alias on standalone Azure AI Gateway. Both gateways use their own managed identities to call Foundry. |
| **4. Tool selection** | Azure OpenAI | The model examines the user's question and the available tool schemas, then decides which tools to call and with what parameters. For a portfolio-wide question, it may call `GetPortfolioDepletionStats`; for a single brand, `GetDepletionStats`. |
| **5. Tool execution loop** | MAF (`UseFunctionInvocation`) | Microsoft.Extensions.AI middleware intercepts each tool call. It invokes the registered `AITool` implementation, captures the result, and sends it back to the model. The model may call additional tools or generate its final response. Tools execute sequentially within a single turn. |
| **6. API proxy call** | e.g., `DepletionStatsTool.cs` | Each tool is an HTTP proxy. It calls the MCP Server's REST endpoint (e.g., `GET /api/depletion-stats?brand=X&region=Y&period=Z`). If the MCP Server is unreachable, the tool returns hardcoded fallback data and logs a warning. |
| **7. Data retrieval** | `RetailPulseDb.cs` | The MCP Server's singleton SQLite service queries (or updates) the data. Data is seeded from the active content pack (`packs/<Packs:Active>/pack.yaml` for the tenant model — 12 brands, 6 regions, 3 channels in the shipped `default` pack — plus `packs/<Packs:Active>/seed/scenario.yaml` for deterministic starting metrics) using deterministic algorithms. The `UpdateMetrics` tool can also write to the database, enabling real-time data mutations by the agent. |
| **8. Response assembly** | `RetailPulseAgent.cs` | After the model produces its final text response, the agent packages it with telemetry spans, chart data (if any), and `TotalDurationMs` (from the `Stopwatch`). |
| **9. Frontend rendering** | `ChatPanel.tsx` | The response is displayed as formatted markdown. Charts render via `ChartRenderer` (Recharts). Telemetry spans stream to `TelemetryPanel` via SignalR for real-time display. |

#### Where the Data Resides

| Data | Location | Persistence |
|------|----------|-------------|
| **Depletion metrics** (sales velocity, YoY trends, inventory) | `RetailPulseDb` → SQLite `Depletions` table, keyed by `(Brand, Region)` | On disk (`%TEMP%/retailpulse/retailpulse.db`). Seeded from the active content pack (`packs/<Packs:Active>/pack.yaml` + `packs/<Packs:Active>/seed/scenario.yaml`) on first run; persists AI mutations across restarts. |
| **Shipment data** (distribution, fill rates) | `RetailPulseDb` → SQLite `Shipments` table | Same as above. |
| **Field sentiment** (rep feedback, scores) | `RetailPulseDb` → SQLite `Sentiment` table | Same as above. |
| **Tenant configuration** (brands, regions, channels) | `packs/<Packs:Active>/pack.yaml` (`tenant:` block) → loaded by `PackTenantProvider` (constructed with the `LoadedPack` returned by `PackLoader.ForDirectory(...).Load(activePack)` in `Program.cs`) | On disk. Single source of truth for the business domain. Editing the active pack's `pack.yaml` or any file under `packs/<Packs:Active>/seed/` changes the content-hash the MCP server records and triggers a database re-seed on next restart. The legacy root `tenant.yaml` is retained for byte-equivalence tests only and is not read at runtime. |
| **Conversation history** | Frontend state (`ChatPanel.tsx`) → sent with each request; optionally mirrored to the durable server-side session store when `SessionPersistence:Enabled=true` (issue #90). | Browser session only by default. When enabled, sessions and turns for **authenticated** subjects are persisted to `data/sessions.db` via `SqliteSessionStore`, so a browser refresh can rehydrate the last conversation. Anonymous sessions are **never** persisted (see Session Persistence below). |
| **Telemetry spans** | Frontend state (`Dashboard.tsx`) via SignalR | Browser session only. Resets on "Clear Telemetry" or "+ New Chat". |

> **Key insight:** The analytics dataset lives in a SQLite database (`%TEMP%/retailpulse/retailpulse.db` in the MCP server), seeded deterministically from the active content pack. Unlike the earlier in-memory approach, the agent can now **read and write** data via the `UpdateMetrics` MCP tool — enabling real-time scenario modeling, what-if analysis, and live data updates during demos. The database re-seeds automatically when the active `packs/<Packs:Active>/pack.yaml` or any file under `packs/<Packs:Active>/seed/` changes (tracked via a content hash covering both). Switching `Packs:Active` resolves to a different pack directory and therefore a different hash, so the store re-seeds against the new tenant. To reset to baseline, delete the database file and restart. Swapping to production data sources requires only replacing the MCP Server tool implementations.

---

## Technology Choices & Rationale

### .NET Aspire — Orchestration & Observability

| Decision | Rationale |
|----------|-----------|
| **Why Aspire over Docker Compose?** | Single `dotnet run` starts everything. Type-safe resource definitions in C#. Built-in dashboard with no YAML configuration. Same definitions work locally and deploy to Azure Container Apps. |
| **Why not Kubernetes locally?** | Unnecessary complexity for a demo. Aspire abstracts container orchestration while still supporting K8s deployment in production. |
| **Service defaults pattern** | `AddServiceDefaults()` ensures every service gets OpenTelemetry, health checks, resilience, and service discovery with one line. Consistency without boilerplate. |

### Microsoft Agent Framework (MAF) — AI Agent

| Decision | Rationale |
|----------|-----------|
| **Why MAF over LangChain/Semantic Kernel?** | Native .NET integration. Built on `Microsoft.Extensions.AI` abstraction — works with any `IChatClient` implementation. OpenTelemetry tracing is built in, not bolted on. |
| **Why GPT-5.4-mini?** | Best balance of reasoning quality, speed, and cost for tool-calling scenarios. Architecture is model-agnostic — swap via the `model:` field on an entry in the active pack's `packs/<pack>/agents.yaml`. |
| **Prompt configuration in YAML** | Separates prompt engineering from code. Non-developers can iterate on prompts without touching C#. Supports multiple agent definitions. |

#### MAF & Microsoft.Extensions.AI package versions

Central package management (`Directory.Packages.props`) pins the MAF stack to the
following floors. A contract test (`MafPackageVersionContractTests`) fails CI on
any accidental downgrade.

| Package | Version |
|---------|---------|
| `Microsoft.Agents.AI` | 1.18.0 |
| `Microsoft.Agents.AI.Abstractions` | 1.18.0 |
| `Microsoft.Agents.AI.OpenAI` | 1.18.0 |
| `Microsoft.Agents.AI.Workflows` | 1.18.0 |
| `Microsoft.Extensions.AI` | 10.9.0 |

`Microsoft.Agents.AI.Workflows` is referenced by `RetailPulse.Api` so the workflow
primitives resolve alongside the existing `AIAgent` / `ChatClientAgent` surface;
behavioural adoption of the workflow APIs lands in a separate issue.

#### MAF execution model — `MafAgentInvoker` seam

Every agent-style LLM call in Retail Pulse — the 10 specialists routed through
`AgentExecutionPipeline`, the router's LLM intent classification in
`RetailOpsRouter`, and the consensus council's per-agent votes plus the
synthesizer pass in `ConsensusOrchestrator` — flows through a single shared
adapter, `RetailPulse.Api.Agents.MafAgentInvoker`. That adapter constructs a
per-invocation MAF `ChatClientAgent`, wraps the caller-supplied `ChatOptions`
in a `ChatClientAgentRunOptions`, and calls
`ChatClientAgent.RunAsync(messages, session: null, runOptions, ct)`, returning
the real MAF `AgentResponse`. Downstream helpers convert to
`Microsoft.Extensions.AI.ChatResponse` through the documented shallow-copy
`AgentResponseExtensions.AsChatResponse()`, so the existing chart, tool-span
and token-cost helpers see the exact same `Messages`/`Usage` references without
re-materialising the payload.

A key invariant: `MafAgentInvoker` sets
`ChatClientAgentOptions.UseProvidedChatClientAsIs = true`. The production DI
container in `Program.cs` already wraps the base `IChatClient` with
`UseFunctionInvocation(client => client.MaximumIterationsPerRequest = 3)`
(ADR-006), `UseOpenTelemetry(...)`, and the MCP HTTP retry/circuit-breaker
stack. Letting MAF add its own `FunctionInvokingChatClient` on top would
silently override the ADR-006 iteration cap, duplicate OpenTelemetry spans,
and short-circuit MCP resilience. `UseProvidedChatClientAsIs = true` keeps the
caller's decorator stack intact end-to-end. The seam is proven by
`MafPrimitivesCharacterizationTests`: those tests inject a probe `IChatClient`
that walks the managed stack on every call and asserts a
`Microsoft.Agents.AI.*` frame is present, so future refactors that quietly
bypass MAF and go straight to `IChatClient.GetResponseAsync` will fail the
build.

The structural rationale — why `ChatClientAgent` + `UseProvidedChatClientAsIs`
is the durable execution model, and why the alternatives were rejected — is
captured in [`ADR-007: MAF agent primitives for specialist/router/council execution`](./adr/007-maf-agent-primitives.md).

### Model Context Protocol (MCP) — Tool Access

| Decision | Rationale |
|----------|-----------|
| **Why MCP over direct HTTP calls?** | MCP is an emerging standard. Today's tools query a SQLite database; tomorrow, swap to real APIs without changing agent code. Any MCP-compatible agent can use these tools. |
| **REST + MCP dual endpoints** | MCP SSE for agent communication. REST endpoints (`/api/depletion-stats`) for direct testing and integration. Same backing data, two access patterns. |
| **SQLite data store** | Enables demo without real data dependencies. Seeded from the active content pack (`packs/<Packs:Active>/pack.yaml` + `packs/<Packs:Active>/seed/scenario.yaml`) with rich, realistic patterns. Supports **read + write** — the agent can update data in real time via the `UpdateMetrics` tool. |

### React + Vite + TypeScript — Frontend

| Decision | Rationale |
|----------|-----------|
| **Why React over Blazor?** | Broader ecosystem for rapid UI development. SignalR client library works seamlessly. Most frontend developers know React. |
| **SignalR for telemetry** | Real-time span streaming without polling. WebSocket transport for low latency. Graceful fallback to Server-Sent Events. |
| **Component architecture** | `ChatPanel` (input/output), `TelemetryPanel` (metrics), `SpanTimeline` (visual trace) — each independently testable. |

### Inference gateway selection

| Decision | Rationale |
|----------|-----------|
| **Why APIM in `azd up`?** | The hosted demo exercises APIM subscription policies, scoped token budgets and diagnostics. `scripts/Verify-ApimAiGateway.ps1` verifies that APIM configuration, not the standalone resource. |
| **Why choose standalone Azure AI Gateway?** | A dedicated AI resource publishes the Foundry deployment behind a stable alias. The app authenticates with Entra ID and needs no APIM subscription key. The MCP tool path stays unchanged. See the [comparison and deployment choices](../README.md#azure-ai-gateway-vs-azure-api-management). |

---

## Observability Architecture

![Retail Pulse Observability Architecture](retail-pulse-observability-architecture.png)

### Span Hierarchy Example

**Default (Foundry disabled):**

![Span Hierarchy - Default](span-hierarchy-default.png)

**With Foundry Shipment Agent enabled (`FoundryAgent:Enabled: true`):**

![Span Hierarchy - With Foundry Shipment Agent](span-hierarchy-foundry.png)

---

## APIM AI Gateway Pattern

The request flow below is specific to the default [Azure API Management integration](ai-gateway-integration.md). For the standalone route and its OpenAI v1 request format, see [Connect the API](standalone-ai-gateway-operator-guide.md#connect-the-api).

### Request Flow

1. **RetailPulse API** sends chat completion requests to the deployment-style route on APIM using the OpenAI chat client
2. **APIM** validates the `api-key` header (subscription key)
3. **AI Gateway policies** apply (see [`infra/modules/apim-openai-policy.xml`](../infra/modules/apim-openai-policy.xml)):
   - `llm-token-limit`: Rate limits to **80,000 tokens per minute** per subscription (one counter per store/channel/application/B2B scope, see [token-budgets.md](token-budgets.md)) by default (`tokensPerMinute` param in `infra/modules/apim-openai-api.bicep`)
   - `azure-openai-emit-token-metric`: Emits token usage metrics to Application Insights `customMetrics`
   - Circuit breaker: Trips on 429s for 1 minute
4. **APIM** forwards to Azure AI Foundry using its managed identity (no keys in transit)
5. **Azure AI Foundry** processes with the `gpt-5.4-mini` deployment

### URL Pattern

```
POST {apim_gateway}/inference/openai/deployments/{model}/chat/completions?api-version={version}
```

Example:
```
POST ${AZURE_APIM_INFERENCE_ENDPOINT}/openai/deployments/gpt-5.4-mini-2026-03-17/chat/completions?api-version=2025-03-01-preview
```

Retrieve `AZURE_APIM_INFERENCE_ENDPOINT` from `azd env get-values` after `azd provision`; there is no longer a repo-wide hardcoded APIM hostname.

### Why APIM as AI Gateway?

| Capability | Value |
|-----------|-------|
| **Token Rate Limiting** | Prevent runaway costs — cap TPM per consumer |
| **Token Metrics** | Monitor token usage in Azure Monitor / App Insights |
| **Managed Identity** | No API keys in application code |
| **Circuit Breaker** | Graceful degradation when backend is throttled |
| **Centralized Governance** | One gateway for all AI model access |
| **Dev Portal** | Self-service API key management for consumers |

---

## Security Considerations

| Concern | Mitigation |
|---------|-----------|
| API key storage | User secrets locally; Azure Key Vault in production |
| API key in transit | HTTPS enforced; APIM terminates TLS |
| Prompt injection | Agent has constrained system prompt; tools only return structured data; GuardrailsMiddleware blocks jailbreak patterns |
| Data access | MCP server can enforce row-level security per user/role |
| Audit trail | OpenTelemetry traces + APIM logs + InMemoryAuditLog capture every interaction |
| Rate limiting | Four-tier rate limiting: `strict` (10/min) for AI routes, `upload` (5/min), `moderate` (30/min), `relaxed` (100/min). Configured via `AddRateLimiter` + `UseRateLimiter`. |
| Content safety | APIM content filtering policies (Azure AI Content Safety) |
| Authentication | `DevelopmentAuthHandler` in dev (bypass); JWT Bearer + `TeamsSsoHandler` in production |
| Tenant isolation | `StrictTenantValidation` enforces `tid` claim in JWT against configured `MicrosoftEntra:TenantId` |

> **Auth model:** In development, `DevelopmentAuthHandler` bypasses all auth so contributors can run the sample without an identity provider. In production, JWT Bearer authentication is active on the API (`Security:JwtAuthority`, `Security:JwtAudience`), and the Teams bot uses `TeamsSsoHandler` with required `MicrosoftEntra:TenantId` and optional `StrictTenantValidation` flag. See [Teams Setup Guide](teams-setup.md) for configuration details.

---

## Endpoint Extensions Pattern (Sprint 2)

`Program.cs` is a composition-only root that delegates to dedicated endpoint group classes in `src/RetailPulse.Api/Endpoints/`:

| Endpoint Group | File | Routes |
|---|---|---|
| Chat | `ChatEndpoints.cs` | `/api/chat`, `/api/chat/stream` |
| Cards | `CardEndpoints.cs` | `/api/cards`, `/api/cards/{id}`, `/api/cards/{id}/action`, `/api/cards/{id}/archive` |
| Observability | `ObservabilityEndpoints.cs` | `/api/observability/costs`, `/audit`, `/export` |
| Alerts | `AlertEndpoints.cs` | `/api/alerts/active`, `/api/alerts/history`, `/api/alerts/{id}/snooze`, `/api/alerts/{id}/dismiss` |
| Approvals | `ApprovalEndpoints.cs` | Approval gate routes |
| Knowledge | `KnowledgeEndpoints.cs` | `/api/knowledge/upload`, `/api/knowledge/search` |
| Guardrails | `GuardrailEndpoints.cs` | `/api/guardrails/log`, `/api/guardrails/stats`, `/api/guardrails/config` |
| Escalation | `EscalationEndpoints.cs` | `/api/escalate` |
| Scorecard | `ScorecardEndpoints.cs` | `/api/scorecard` |
| Promo | `PromoEndpoints.cs` | `/api/taskmodule/promo` |
| Supply | `SupplyEndpoints.cs` | Supply chain routes |
| Store Ops | `StoreEndpoints.cs` | `/api/stores/performance`, planogram, stockout |
| Margin | `MarginEndpoints.cs` | `/api/margin/{brandId}`, drivers, trend, risks |

Each endpoint group uses `MapGroup()` with route-specific rate limiting policies (e.g., `RequireRateLimiting("strict")` on chat routes).

---

## Bounded Channels & Backpressure (Sprint 3)

Fire-and-forget patterns from Sprints 1–2 have been replaced with bounded `Channel<T>` queues processed by hosted background services:

### Telemetry Push Channel

- **File:** `src/RetailPulse.Api/Tracing/TelemetryPushChannel.cs`
- **Type:** `Channel<TelemetryPushItem>` with `BoundedChannelOptions { Capacity = 1000 }`
- **Behavior:** When the channel is full, `TryWrite()` drops the item and increments `DroppedCount`. A `TelemetryPushBackgroundService` reads items and pushes them via SignalR.
- **Why:** Replaces per-span fire-and-forget `Task.Run` calls that could create unbounded background work under load.

### Memory Extraction Channel

- **File:** `src/RetailPulse.Api/Memory/MemoryExtractionChannel.cs`
- **Type:** `Channel<MemoryWorkItem>` with `BoundedChannelOptions { Capacity = 1000 }`
- **Behavior:** Memory extraction work items are enqueued after each response. A background service processes them with proper cancellation and error handling.
- **Why:** Replaces `Task.Run` with `CancellationToken.None` that ignored request cancellation and could run LLM work for already-cancelled requests.

Both channels expose `DroppedCount` metrics so degradation is visible in monitoring.

---

## Resilience Patterns

### Tool Errors: Fallback With Logging

Every MCP-backed tool (`DepletionStatsTool`, `ShipmentStatsTool`,
`FieldSentimentTool`) and the optional `FoundryShipmentAgent` follow the
**same fallback-with-logging contract**:

1. **Try the upstream call** (MCP server, Foundry agent, etc.).
2. **On failure, log the exception** with the tool name, parameters, and
   correlation IDs via `ILogger`. This surfaces in App Insights and the
   Aspire dashboard so operators see the outage instead of having it
   swallowed.
3. **Return a typed, empty/neutral payload** (e.g., zero-value stats with
   an `error` field) so the LLM can keep reasoning and tell the user that
   "shipment data is currently unavailable" rather than crashing the turn.

This pattern is intentional — the agent loop is more useful degraded than
broken. It is **not** a license to silently swallow exceptions: any new
tool added to the agent must log first, then fall back.

---

## Multi-Agent Router Architecture

Retail Pulse routes every `/api/chat` turn through three layers that are wired together at startup: the LLM-based **Router**, the pure **HybridExecutionDecider** admission gate, and a pool of **specialists** (data-driven + a handful of bespoke ones). A dedicated **Portfolio Health Council** and the durable **plan-first orchestrator** (ADR-014) sit alongside the fast single-shot path — the admission gate chooses between them.

### Router → HybridExecutionDecider → Fast / Plan / Council

```
User Message → GuardrailsMiddleware (input filter)
  → Cache Check (SHA256 key of normalized query)
  → ConversationMemoryMiddleware (inject prior context)
  → RetailOpsRouter (LLM classification, temp 0.1)
        → RoutingDecision { agentKey, intent, confidence, detectedIntents[] }
  → HybridExecutionDecider.Decide(decision, message, ctx, options)
        ├── Fast    → single specialist via AgentExecutionPipeline → MafAgentInvoker
        ├── Plan    → PlanOrchestrator → planner → (optional plan review, ADR-014) → PlanExecutor
        └── Council → ConsensusOrchestrator (portfolio-health dedicated trigger)
  → Response Assembly (charts, telemetry, cost tracking)
  → GuardrailsMiddleware (output PII redaction)
  → Cache Store (deterministic queries only)
  → Return   (fast: 200 OK; plan-with-review: 202 Accepted)
```

The `RetailOpsRouter` uses a dedicated low-temperature classification prompt (`agents.router` in the active pack's `agents.yaml`) that returns JSON with `intent`, `confidence`, and — critically — `detectedIntents` (every domain the LLM found in the message). Intent strings use slash-separated format (e.g., `demand/forecasting`) for future sub-categorization.

`HybridExecutionDecider` (`src/RetailPulse.Api/Agents/Routing/HybridExecutionDecider.cs`) is a pure static function on the hot path. Its precedence, top to bottom:

1. **Explicit user override** — an authenticated caller may force `Fast` or `Plan`, but only when the requested path is reachable (a `Plan` force with no planner registered is ignored).
2. **Council intent** — the portfolio-health intent always resolves to `Council` when no valid override wins.
3. **Planner unavailable** — anonymous callers, plan orchestrator not registered, or empty `DetectedIntents` → `Fast`. The plan path simply is not a destination for that request.
4. **Multi-domain** — `DetectedIntents.Count >= PlanPersistence:MinDetectedIntentsForPlan` (default 2) → `Plan`.
5. **Low confidence** — router confidence strictly below `PlanPersistence:MinConfidenceForFastPath` (default 0.6) → `Plan`.
6. **Advisory / diagnostic phrases** — configured phrases in `PlanPersistence:AdvisoryPhrases` → `Plan`.
7. Otherwise → `Fast`.

### Specialist Registry (data-driven — ADR-008)

Specialists are no longer one-class-per-domain. The active content pack's `packs/<pack>/agents.yaml` declares each specialist with a `key`, `intents[]`, `model`, `temperature`, prompt bindings, and — for domains that use tools — `tool_bindings`. `ConfiguredSpecialistAgent` (`src/RetailPulse.Api/Agents/Specialists/ConfiguredSpecialistAgent.cs`) binds a definition to the shared `MafAgentInvoker` at startup. Adding a new specialist is a config change: append a new entry to `agents.yaml`, restart, and the new key is discovered by the router and by `IEnumerable<ISpecialistAgent>` DI. See `docs/tenant-configuration.md` for the schema and a worked example.

The shipped `default` pack registers the following specialists (see `packs/default/agents.yaml` for the authoritative list; each also declares its intents and tool bindings):

| Agent Key | Purpose | Path |
|-----------|---------|------|
| `router` | Intent classification (JSON output) | data-driven |
| `demand-forecasting` | Demand forecasts, seasonality, demand risk | data-driven |
| `promo-planning` | Promo lift, ROI, timing evaluation | data-driven (bespoke helper for lift math) |
| `competitive-intel` | Competitor pricing, market share, threats | data-driven (bespoke helper for landscape rollup) |
| `supply-chain` | Shipment health, disruptions, fulfilment | data-driven |
| `store-ops` | Store performance, stockout risk | data-driven |
| `planogram` | Shelf layout, planogram optimisation | data-driven |
| `margin` | Margin drivers, trends, risks | data-driven |
| `memory-management` | User-facing memory ("forget everything") | bespoke (`MemoryManagementAgent`) |
| `general` | Fallback when no specialist matches | data-driven |

Bespoke C# specialists remain for behaviour that cannot be expressed as a
prompt + tool binding (memory GDPR flows, some competitive/promo helper
math). Every specialist — data-driven or bespoke — goes through
`MafAgentInvoker` on invocation, so token accounting, tracing, tool
budgets, and content safety apply uniformly.

### Agent-definition safety validation (ADR-011)

`AgentDefinitionValidator` runs at load time and scans every parsed
`AgentDefinition` against `Guardrails:AgentDefinition:*`
(allowed-models list, allowed-tools list, privileged-tools list,
temperature bounds, max system-prompt length, max keyword-fast-path
length, optional Content Safety pre-flight on the system prompt). The
default policy is `RefuseStartup` — the API refuses to start with a
violation. See `docs/adr/011-agent-definition-safety-validation.md`.

---

## Plan-first orchestration + review gate (ADR-014)

When `HybridExecutionDecider` returns `Plan` and `PlanPersistence:Enabled=true`,
the request is lifted onto the plan-first orchestrator instead of running a
single specialist inline.

```
POST /api/chat (multi-domain / low-confidence / advisory)
  → PlanOrchestrator → planner (MAF ChatClientAgent) → typed Plan { steps[] }
  → PlanStore.PersistAsync — status = awaiting_review (or ready_to_run)

  If PlanReview:Enabled=true:
    → PlanReviewCoordinator.OpenRoundAsync
        ├── writes a genuine Microsoft.Agents.AI.Workflows checkpoint
        │   (ICheckpointStore<JsonElement>, JSON store rooted at
        │    {data-dir}/plan-reviews)
        └── opens a Pending approval row (Kind = "plan_review")
    → /api/chat returns 202 Accepted { planId, reviewRequestId, round, sessionId }
    → Reviewer decides via POST /api/plans/{planId}/reviews/{requestId}/decision
        ├── approve / edit → PlanExecutor runs the effective plan
        ├── reject         → planner replans, new checkpoint, next review round
        └── timeout        → PlanReviewTimeoutBackgroundService trips the row
  Else:
    → PlanExecutor runs the plan directly (200 OK envelope)

PlanExecutor
  = Microsoft.Agents.AI.Workflows.InProcessExecution
  + CheckpointManager (JSON checkpoint per step)
  + step edges wired 1 → 2 → ... → 5 (max plan width per ADR-014)
  + each step invokes the target specialist through the same MafAgentInvoker seam
  + [[CLARIFY]] / [[REPLAN]] markers pause the workflow durably
```

The 202 handoff, review decision, mid-plan clarification, and replan
lifecycle are exhaustively documented in `docs/API.md` (see
"Non-blocking suspend/resume" and `POST /api/plans/{planId}/reviews/{requestId}/decision`).

The pre-#94 hot path is preserved byte-for-byte when `PlanReview:Enabled = false`:
the plan runs inline and `/api/chat` returns the standard `200 OK`
`ChatResponse` envelope. When `PlanPersistence:Enabled = false`, the plan
path is unreachable — `HybridExecutionDecider` treats the planner as
unavailable and always returns `Fast`.

### Related durable state

- `data/plans.db` — plans, steps, review rows, clarifications
- `{data-dir}/plan-reviews/*.json` — framework checkpoints for suspend/resume
- `data/approvals.db` — Wave-1 approval gate (see below), also carries `Kind = "plan_review"` and `Kind = "clarification"` rows

---

## Escalation Chain (legacy — compatibility only)

> **Deprecated.** `/api/chat` no longer routes through this path. Multi-domain
> admission is owned by `HybridExecutionDecider` and lifted onto the
> plan-first orchestrator (see the section above and ADR-014). `/api/escalate`
> is retained for callers that opt in explicitly.

Historically, when a query exceeded what a single specialist could handle,
the `EscalationOrchestrator` coordinated a legacy L1→L2→L3 fan-out:

```
User Query → Router → L1 (Single Specialist)
  ├── Resolved within 8s → Return response
  └── Timeout or complexity flag → L2 Escalation
      ├── L2: Fan-out to multiple specialists (15s timeout)
      │   ├── Specialist A (parallel)
      │   ├── Specialist B (parallel)
      │   └── Specialist C (parallel)
      │   → Synthesize cross-domain response
      └── L2 unresolved → L3: Flag for human review
```

| Level | Behavior | Timeout | When |
|-------|----------|---------|------|
| **L1** | Single specialist handles the query | 8 seconds | Default for all routed queries |
| **L2** | Multiple specialists fan out in parallel | 15 seconds | When L1 times out, or query explicitly spans domains |
| **L3** | Flags for human review | N/A | When L2 cannot reach confident resolution |

The escalation endpoint is `POST /api/escalate`. Each level's activity is
traced as OTel spans with escalation metadata. See
[`EscalationEndpoints`](../src/RetailPulse.Api/Endpoints/EscalationEndpoints.cs)
— the class documentation explicitly labels this path legacy and points at
`HybridExecutionDecider` for the current admission logic.

---

## Portfolio Health Council (Consensus Pattern)

The council is a structured multi-agent consensus mechanism for brand-level assessments:

```
Council Request (brand)
  → Fan-out to N specialists (Demand, Supply, Competitive, Margin)
  → Each specialist independently assesses the brand
  → Assessments compared: agreements + disagreements surfaced
  → Consensus synthesized → Executive brief generated via LLM
  → Collaborative Adaptive Card auto-created
      → Initial votes seeded from agent assessments
      → Team members vote / comment / escalate
```

The Scorecard Orchestrator (`ScorecardOrchestrator`) drives portfolio-wide scoring across five weighted dimensions:

| Dimension | Weight | Source Agent |
|-----------|--------|-------------|
| Demand | 0.25 | DemandForecastAgent |
| Competitive | 0.20 | CompetitiveIntelAgent |
| Supply | 0.20 | Supply Chain |
| Store Execution | 0.20 | StoreOpsAgent |
| Margin | 0.15 | MarginAgent |

Output types: `BrandScore` (per-brand, per-dimension scores) and `PortfolioScorecard` (ranked composite).

---

## Memory Middleware Pipeline

Conversation memory enables cross-session continuity scoped per user:

```
Incoming Request
  → ConversationMemoryMiddleware.BuildMemoryContextAsync()
      → Query SqliteConversationMemory for user's relevant memories
      → Keyword-based relevance scoring with phrase matching
      → Inject ~500 token memory context as prepended history message
  → Router → Agent → Response
  → ConversationMemoryMiddleware.ExtractAndStoreAsync() (fire-and-forget)
      → MemoryExtractionService (LLM-based)
      → Extract: ConversationSummary, UserPreference, EntityMention
      → Store to SqliteConversationMemory (WAL mode, per-user scoping)
```

| Memory Type | TTL | Example |
|-------------|-----|---------|
| `ConversationSummary` | 30 days | "Discussed Sierra Gold Tequila Northeast pipeline concerns" |
| `UserPreference` | 90 days | "Focuses on premium Spirits, especially tequila positioning" |
| `EntityMention` | 90 days | "Sierra Gold Tequila, Ridgeline Bourbon, Northeast region" |

The `MemoryManagementAgent` handles privacy: "forget everything" wipes all user data (GDPR-ready). Memory DB is at `data/memory.db`.

---

## Durable Session Persistence (Issue #90)

Chat sessions and turns can optionally survive an API restart, so a browser
refresh rehydrates the last conversation rather than starting from scratch.
The store follows the same pattern as `SqliteConversationMemory`,
`SqliteApprovalGate`, and `SqliteAlertService`: SQLite in the shared writable
data directory, opened through the centralized `SqliteMount` helper
(`busy_timeout=10000`, `journal_mode=DELETE`, `synchronous=FULL`).

### Pipeline

```
POST /api/chat (authenticated, non-anonymous, SessionPersistence:Enabled=true)
  → ChatEndpoints resolves subject via UserIdentity.Resolve
  → SessionOwnershipRegistry binds sessionId → subject
  → Router → Agent → Response
  → SqliteSessionStore.PersistTurnAsync (user turn + assistant turn, one transaction)
       ├── Upserts Sessions row (subject fixed at first write)
       └── Appends SessionTurns row (role, content, agent, routing, tokens, chart specs, span summary)

GET  /api/sessions          → list caller's sessions (newest activity first)
GET  /api/sessions/{id}     → rehydrate one session, capped at MaxTurnsPerRehydrate
DELETE /api/sessions/{id}   → cascade-delete (turns then session), single transaction
```

### Configuration (`SessionPersistence` section, defaults)

| Setting | Default | Purpose |
|---------|---------|---------|
| `Enabled` | `false` | Master switch. Off = no store singleton, no cleanup service, no DB file, no `/api/sessions/*` routes — Wave 1 behaviour is preserved bit-for-bit. |
| `RetentionTtl` | `30.00:00:00` (30 days) | Sessions inactive for longer are purged by the background cleanup service. |
| `CleanupInterval` | `01:00:00` (1 hour) | How often the sweep runs. Driven by `TimeProvider` so tests use a deterministic clock rather than sleeps. |
| `RedactPiiOnWrite` | `true` | Apply the shared `PiiRedactor` (same seam the output guardrail uses) to turn content before writing. |
| `MaxTurnsPerRehydrate` | `200` | Hard cap on `GET /api/sessions/{id}` so a single rehydrate cannot materialise unbounded content. Newest turns win. |
| `MaxSessionsPerList` | `200` | Hard cap on `GET /api/sessions`. |

### Privacy guarantees (see `docs/security.md` for the full contract)

- **Anonymous sessions are NEVER persisted.** The chat endpoint short-circuits
  writes via `IAnonymousChatPolicy`, and `/api/sessions/*` refuse anonymous
  callers at entry with `403 session_persistence_unavailable`. Proved by the
  strict-mock `AnonymousChatDoesNotPersistTests` regression.
- **Subject-scoped SQL.** Every read/delete WHERE-clause filters on the
  resolved subject; a cross-subject read resolves to `null`, which the
  endpoint layer surfaces as `404` (never an oracle, never a silent empty).
- **Ownership pinned at first write.** The `Sessions` upsert uses
  `INSERT ... ON CONFLICT DO UPDATE ... WHERE Sessions.Subject = excluded.Subject`,
  so a replayed session id cannot change owners. A turn write into a
  foreign-owned session is rolled back rather than dropped as an orphan.
- **Complete deletion.** `DELETE /api/sessions/{id}` removes the child
  `SessionTurns` rows before the parent, in a single transaction, so an
  interrupted purge cannot leave orphans.
- **Observable retention.** `SessionCleanupBackgroundService` logs the
  per-sweep `SessionsDeleted` and `TurnsDeleted` counts at `Information` so
  retention is visible in production logs.

### Schema

```sql
Sessions       (SessionId PK, Subject NOT NULL COLLATE NOCASE, TenantId, CreatedAt, LastActivityAt)
SessionTurns   (TurnId PK, SessionId FK, Role, Content, AgentId,
                RoutingIntent, RoutingAgentKey, RoutingConfidence,
                InputTokens, OutputTokens, TotalTokens,
                ChartSpecsJson, SpanSummary, Timestamp)
```

Indexes cover `(Subject, LastActivityAt DESC)` for the list query,
`(LastActivityAt)` for the retention sweep, and `(SessionId, Timestamp)` for
rehydrate ordering.

### Deployment note

Production ships `Enabled=false` today: the deployed synthetic demo runs on
ephemeral per-replica storage (see `DataDirectoryResolver` and the note
below), so persistence would only survive within one replica's lifetime.
Once a policy-compatible durable volume is available, flip
`SessionPersistence__Enabled=true` in the environment override and the DB
file joins the other durable stores under the same mount.

---

## Guardrails, Cache & Streaming Pipeline

Enterprise middleware runs on every request in a defined pipeline order:

```
Request In
  │
  ├─ 1. GuardrailsMiddleware (INPUT)
  │     ├── Jailbreak detection (compiled regex via GuardrailPatterns)
  │     ├── SQL injection detection (substring matching)
  │     ├── Input length gate (GuardrailsConfig.MaxInputLength)
  │     └── PII detection logging
  │
  ├─ 2. Cache Check
  │     ├── CacheHelpers.NormalizeQuery() — lowercase, trim, collapse whitespace
  │     ├── CacheHelpers.BuildCacheKey() — SHA256 of normalized query
  │     ├── CacheHelpers.IsCacheable() — rejects forecasts/recommendations/opinions
  │     └── Hit? → Return cached response (skip routing + agent entirely)
  │
  ├─ 3. Memory Injection → Router → Agent → Response
  │
  ├─ 4. Cache Store (deterministic queries only)
  │
  ├─ 5. GuardrailsMiddleware (OUTPUT)
  │     └── PII redaction: [REDACTED:EMAIL], [REDACTED:SSN], etc.
  │
  └─ 6. Return (or stream via SignalR)
```

### Streaming

The `/api/chat/stream` endpoint pushes tokens via SignalR as they are generated:

- `StreamingMiddleware.StreamResponseAsync()` — real IChatClient streaming
- `StreamingMiddleware.StreamResponseFallbackAsync()` — splits pre-computed responses on word boundaries for simulated streaming UX
- Clients subscribe to `stream:{sessionId}` SignalR group for progressive token delivery

### Caching

- **Key generation:** SHA256 of `pre-route|normalized_query` — same key regardless of which agent handles it
- **Smart exclusion:** Forecasts, recommendations, and opinions are never cached (`IsCacheable()` check)
- **LRU eviction** with configurable TTL and background cleanup

### Observability Suite

| Component | Storage | Endpoint |
|-----------|---------|----------|
| **Cost Tracker** | SQLite (`costs.db` in the data directory), bounded by `MaxCostEvents` + TTL pruning | `GET /api/observability/costs`, `/costs/agents`, `/costs/trend` |
| **Audit Log** | SQLite (`audit.db` in the data directory), hash-chained append-only | `GET /api/observability/audit`, `/audit/stats` |
| **Conversation Export** | ConcurrentDictionary (in-memory, bounded) | `GET /api/observability/export/sessions`, `GET /api/observability/export/{id}/preview`, `POST /api/observability/export/{id}` |

Model pricing table: gpt-5.4-mini ($0.15/$0.60 per 1M tokens), gpt-4o ($2.50/$10.00), claude-sonnet ($3.00/$15.00).

> **Cost tracking:** Cost history is written to a SQLite file
> (`DurableCostTracker`) in the shared writable data directory, alongside
> `audit.db`, `memory.db`, `approvals.db`, and `alerts.db`. It therefore inherits
> the **same persistence model as the audit log**: history survives process
> restarts and in-process lifecycle churn (GC, request bursts) that used to wipe
> the in-memory `ConcurrentBag` tracker. Cache hits are recorded as real requests
> but with zero new model tokens and zero cost, so the dashboard reflects true
> consumption. Each usage event is priced with `specialist.Model` (the actual
> model that served the turn), not a hardcoded model name. Writes are serialized
> through a semaphore and bounded on every insert (TTL prune + row cap), matching
> the in-memory tracker's bounds.
>
> **Storage lifetime in the deployed demo (no durable volume):** The deployed API
> writes these SQLite stores to the container's local temp directory. **There is
> no Azure Files mount** in the deployed stack: this tenant's governance policy
> forces new storage accounts to `allowSharedKeyAccess=false` and
> `publicNetworkAccess=Disabled`, and ACA managed-environment Azure Files
> registration authenticates with an account key, so a key-based CIFS mount fails
> (`Permission denied`) and takes the API down. The mount was therefore removed
> (see the incident note in `docs/deployment-azd.md`). Consequently observability
> history — cost, audit, memory, approvals, alerts — **lives only within the
> current API replica and resets when that replica is replaced** (new revision,
> deploy, restart, or scale-to-zero cold start). Export, audit, and cost
> functionality all still work against the live replica's data; only cross-replica
> durability is not guaranteed. The data directory is still resolved by
> `DataDirectoryResolver`; the deployed demo runs `ASPNETCORE_ENVIRONMENT=Production`
> under Entra auth with **no** durable data directory set, so it **explicitly** sets
> `RETAIL_PULSE_ALLOW_EPHEMERAL_STORAGE=true` to use the writable temp fallback rather
> than being forced to a missing mount path or failing closed.
>
> **Fail-closed behavior is retained for a future durable path:** `DataDirectoryResolver`
> still **fails fast** (it never silently falls back to ephemeral storage) when a
> durable path is *explicitly* required — i.e. when `RETAIL_PULSE_DATA_DIRECTORY`
> is set but unwritable, when `RETAIL_PULSE_REQUIRE_DURABLE_STORAGE` is truthy (which
> always wins over the ephemeral opt-out), or in `Production` **without** the explicit
> `RETAIL_PULSE_ALLOW_EPHEMERAL_STORAGE=true` opt-out. The auth cutover (this PR) flips
> the API to `Production` and resolves the resulting fail-closed startup by explicitly
> acknowledging non-durable storage for the synthetic demo, **not** by reintroducing
> Azure Files. This preserves the guarantee for any future policy-compatible durable
> backing (see the ranked options in `docs/deployment-azd.md`), which can drop the
> opt-out and supply a real durable path instead.
>
> **Single-writer & SMB-safe pragmas (retained helper):** The API runs
> `minReplicas: 0`, `maxReplicas: 1`, so a single SQLite writer owns the files.
> Every store still opens its connection through the centralized `SqliteMount`
> helper, which applies, in order, `busy_timeout=10000`, then `journal_mode=DELETE`,
> then `synchronous=FULL`. These pragmas are safe on both local disk and any future
> network-filesystem backing (WAL's `-shm` shared-memory file is unsupported over
> SMB), so the helper is kept even though no SMB share is mounted today. It is
> **not** multi-replica-safe; do not raise `maxReplicas` while the stores share one
> directory.

### Collaborative Adaptive Cards

Cards enable team-based decision-making on AI-generated insights:

- **State machine:** Active → Voting → Decided → Archived
- **Actions:** Vote, Comment, Drill-down, Escalate
- **Escalation rule:** Split vote (50/50) blocks auto-decide — requires explicit resolution
- **SignalR events:** `card:created`, `card:action`, `card:lifecycle` for real-time sync
- **Council integration:** Portfolio Health Council verdicts auto-create Voting cards with agent-seeded initial votes

Endpoints: `POST /api/cards`, `GET /api/cards`, `GET /api/cards/{id}`, `POST /api/cards/{id}/action`, `POST /api/cards/{id}/archive`.

---

## Decision Explainability

The `ExplainabilityService` captures the full reasoning chain during complex operations (scorecard generation, escalation, council consensus):

```
Operation Start → ExplainabilityService.StartTrace(traceId)
  → Each tool call recorded as ExplanationStep (tool, input, output)
  → Each routing decision recorded (agent, confidence, reasoning)
  → Each agent response recorded (specialist key, assessment)
  → Operation Complete → BuildExplanation(traceId)
      → Human-readable explanation with:
         ├── Data sources consulted
         ├── Tool calls and results
         ├── Reasoning chain
         └── Weighted scoring breakdown (for scorecard)
```

Endpoint: `GET /api/explain/{traceId}` — returns `ExplanationChain` with ordered `ExplanationStep` records.

---

## Deployment Topology

### Local Development

![Local Development Topology](deployment-local.png)

### Azure Production (Target)

![Azure Production Topology](deployment-azure.png)

---

## Middleware Pipeline (Sprint 2-4)

The API processes requests through a layered middleware pipeline:

```
Request
  │
  ├─→ CorrelationIdMiddleware      Assign/propagate X-Correlation-ID
  ├─→ SecurityHeadersMiddleware    Add CSP, HSTS, X-Frame-Options
  ├─→ ExceptionHandlingMiddleware  Catch unhandled → RFC 7807 Problem Details
  ├─→ Rate Limiter                 4-tier rate limiting (strict/standard/relaxed/upload)
  ├─→ API surface                  Unversioned (`/api/*`); backwards-compatible evolution
  ├─→ ChatRequestValidator         Input validation (length, XSS, format)
  │
  └─→ Endpoint Handler (ChatEndpoints)
        ├─→ Intent Classification (RetailOpsRouter)
        │     ├── Keyword fast-path (deterministic, 0.95 confidence)
        │     └── LLM classification (fallback)
        ├─→ Context Loading (memory, RAG — only AFTER routing)
        └─→ Agent Execution (AgentExecutionPipeline)
              └── SignalR progress events at each phase
```

---

## Agent Architecture (Sprint 1, 5)

### Specialist Agents

Each agent owns specific intents and has a scoped tool set:

| Agent | Intents | Tools | Purpose |
|-------|---------|-------|---------|
| GeneralAgent | General | All 7 MCP tools | Catch-all for unrouted queries |
| FieldSentimentAgent | SentimentField | GetFieldSentiment, CreateChart | Dedicated sentiment analysis |
| CompetitiveAgent | CompetitivePricing | GetCompetitivePricing, CreateChart | Pricing analysis |
| DemandForecastAgent | DemandForecasting | GetDemandForecast, CreateChart | Demand/depletion forecasting |
| SupplyChainAgent | SupplyChain | GetShipmentAnalysis, CreateChart | Supply chain and shipments |
| PortfolioHealthAgent | PortfolioHealth | All tools (council) | Multi-agent fan-out voting |

### Keyword Fast-Path Router

Before invoking the LLM for intent classification, `TryKeywordClassify` checks for deterministic keyword patterns:

```
"sentiment" / "field rep" → SentimentField (0.95)
"competitive" / "pricing position" → CompetitivePricing (0.95)
"supply chain" / "shipment" → SupplyChain (0.95)
"portfolio" / "health" → PortfolioHealth (0.95)
```

This saves one LLM roundtrip (~1-3s) for ~60% of queries.

### Lightweight Council Voting

The `ConsensusOrchestrator` uses direct LLM calls (not full agent execution) for voting:

- Temperature: 0 (deterministic)
- Response format: JSON (structured vote)
- Timeout: 10 seconds per vote
- No tool execution during voting phase
- Full agent execution only for the winning specialist

---

## Knowledge Providers (RAG)

`IKnowledgeBase` (in `RetailPulse.Contracts.Rag`) is the single surface
every RAG consumer talks to (`RagContextProvider`, `/api/knowledge/*`
endpoints, and the Teams message extension). The concrete provider is
selected by configuration and materialised by
`KnowledgeProviderSelector` + `KnowledgeProviderRegistry`. A
`DegradingKnowledgeBase` decorator applies the configured
`KnowledgeDegradationMode` policy so an unreachable backend either
propagates loudly or falls back to the in-memory provider — it never
silently returns an empty result.

| Mode | Persistent | Cloud dep | Relevance | Use when |
|---|---|---|---|---|
| `InMemory` (default) | ❌ (volatile, seeded at startup) | ❌ | Lexical BM25 | Laptop demo, tests, default `azd up` |
| `AzureAISearch` | ✅ | ✅ (Search + APIM embeddings) | Hybrid vector + BM25, optional semantic reranker | Real semantic retrieval over a substantial corpus |
| `FoundryIQ` | ✅ (read-only, corpus owned outside Retail Pulse) | ✅ (Foundry file_search + managed identity) | Semantic file_search score in `[0..1]`, not comparable across providers | Grounding on a Foundry-managed vector store that another team curates |

**Optional-default guarantee.** With no configuration a clean `dotnet
run --project src/RetailPulse.AppHost` uses `InMemory`, boots without
any cloud resource, and passes the full test suite. Selecting
`AzureAISearch` (or `FoundryIQ`) without setting the corresponding
`Knowledge:AzureAISearch:Endpoint` / `Knowledge:FoundryIQ:ProjectEndpoint`
fails startup with a clear message
from `KnowledgeProviderRegistry` — never a silent degradation.

**Honest capability signalling.** `KnowledgeBaseCapabilities` carries a
`SupportsMutation` flag. Read-only providers (Foundry IQ today) throw
`NotSupportedException` on ingest/delete rather than pretending the
call succeeded; the shared conformance suite gates its mutation tests
on the flag and adds a dedicated `NotSupportedException` assertion so
the contract is verifiable, not documentation-only.

**Consistent chunking.** Every provider chunks with the same
`DocumentChunker`, so chunk boundaries stay portable across providers.

**Score semantics.** Scores are provider-local and NOT comparable
across providers. Consumers rank within a single provider's result set
only; the contract exposes `KnowledgeBaseCapabilities.ScoreSemantics`
for UI copy.

See ADR-009 (seam), ADR-012 (Azure AI Search implementation), and
ADR-013 (Foundry IQ implementation) for the full design. Reindex and
lifecycle procedure lives in `docs/rag/azure-ai-search-index.md`;
Foundry IQ operator setup and cost-attribution gap lives in
`docs/rag/foundry-iq-provider.md`.

---

## Caching Architecture (Sprint 1)

### MCP Response Cache

`McpResponseCachingHandler` (DelegatingHandler on the MCP HttpClient):

- **Cache key:** HTTP method + full URL
- **TTL:** 60 seconds
- **Storage:** IMemoryCache (in-process)
- **Scope:** Only GET requests (mutations bypass cache)
- **Header:** `X-MCP-Cache: HIT|MISS` on responses

### Cache Warming

`CacheWarmingService` (IHostedService) fires demo queries on startup to pre-populate the cache, ensuring first-request performance matches subsequent requests.

---

## Tool-Context Budget (compaction boundary)

Caching reduces network latency but not the number of tokens entering model context — a
cache hit still injects the same full payload, which `FunctionInvokingChatClient`
re-sends on every iteration (`MaximumIterationsPerRequest = 3`). A centralized,
typed **tool-context budget** addresses the token dimension.

Every tool is wrapped with `BudgetedAIFunction` at the single `AgentExecutionPipeline`
tool-wrap choke point (outermost, after `TimedAIFunction`/`InstrumentedAIFunction`), so
the boundary covers the entire tool catalog automatically. Per result, in order:

1. **Request-scoped dedup** — `RequestToolContext` (`AsyncLocal`, per-request,
   principal-keyed) short-circuits identical `principal + tool + normalized-args` calls.
2. **Distinct-call cap** (`MaxToolCalls`).
3. **Per-result compaction** (`ToolResultBudget`) — tool-specific summarizers
   (`IToolResultCompactor`) → generic array truncation with explicit metadata →
   guaranteed-valid hard clip.
4. **Cumulative per-request budget** (`MaxCumulativeChars`).

`CreateChart` is exempt (its canonical `ChartSpec` is what the frontend renders) and
never counts toward the budget. Prefetched results pass through the same boundary before
injection. Telemetry records sizes/flags only (no payload/PII).

Impact on the depletion-comparison baseline: **74,868 → 1,412 est. tokens** per
occurrence (≈98%), with correctness preserved (summary totals + `by_region` points kept;
grouped-bar chart still renders two series / six bars). See
[`tool-context-budget.md`](./tool-context-budget.md) and ADR-006.

---

## Prompt Management (Sprint 5)

`PromptTemplateEngine` centralizes all tenant placeholder substitution:

```csharp
var hydrated = engine.Hydrate(agentDefinition);
// Replaces {tenant.company}, {tenant.brands}, {tenant.regions}, etc.
```

This replaced 8 repetitive `.Replace()` chains in Program.cs with a single DRY call. The engine consumes the hydrated `PromptConfiguration` loaded from the active content pack (`activePack.Agents`) and applies tenant configuration from `PackTenantProvider(activePack)`. The legacy root `tenant.yaml` and `src/RetailPulse.Api/prompts.yaml` files are retained on disk for byte-equivalence tests only — the engine no longer reads them.

---

## Observability (Sprint 3)

### Custom Metrics

`RetailPulseMetrics` emits business-level OpenTelemetry metrics:

- `retailpulse.intent_classification_total` — Intent classifications (with fast_path_hit dimension)
- `retailpulse.cache_hit_total` / `cache_miss_total` — MCP cache effectiveness
- `retailpulse.tool_call_duration_ms` — Per-tool latency histogram
- `retailpulse.agent_execution_duration_ms` — End-to-end agent timing
- `retailpulse.request_total` / `request_duration_ms` — SLI metrics

### Structured Logging

All log messages use `[LoggerMessage]` source-generated methods for zero-allocation structured logging with consistent event IDs.

### Progress Events (SignalR)

The frontend receives real-time progress instead of static "Thinking...":

```
routing → agent_start → thinking → tool_call(name) → synthesizing → complete
```
