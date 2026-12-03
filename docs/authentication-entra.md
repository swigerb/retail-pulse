# Entra Authentication (SPA + API)

> How Retail Pulse authenticates users end‑to‑end with Microsoft Entra ID:
> an MSAL React sign‑in gate on the SPA, bearer tokens on every protected REST
> call and both SignalR hubs, and pinned JWT validation on the API.

---

## Architecture at a glance

```
Browser (React SPA)                       Azure Container Apps (API)
┌───────────────────────────┐            ┌────────────────────────────────┐
│ MSAL (PKCE, no secret)     │  bearer    │ JwtBearer                       │
│  AuthGate  → sign-in       │──────────▶ │  authority pinned to tenant     │
│  installAuthorizedFetch()  │  Authorization: Bearer …     audience api://{clientId}
│   → /api/**  + VITE_API_*  │            │  issuer  https://login…/{tid}/v2.0
│  SignalR accessTokenFactory│  ?access_token (hubs only)   │
│   → /hubs/telemetry        │──────────▶ │  RequireAuthorization + app role │
└───────────────────────────┘            └────────────────────────────────┘
        single-tenant Entra app registration (SPA + API in one app)
```

**One app registration** fronts both the SPA and the API:

- **Single tenant** (`signInAudience = AzureADMyOrg`).
- **Public SPA client** — PKCE, **no client secret / password credential**.
- **Delegated scope** `access_as_user`, exposed as `api://{clientId}/access_as_user`.
- **App role** `RetailPulse.User` (allowedMemberTypes `User`), **required** for all
  protected API endpoints and hubs.
- **Service principal** with `appRoleAssignmentRequired = true` (users must be
  explicitly assigned the role to sign in).

---

## Frontend (SPA)

The auth module lives in `src/RetailPulse.Web/src/auth/`:

| File | Responsibility |
|------|----------------|
| `authConfig.ts` | Builds MSAL config from `VITE_ENTRA_*` (`redirectUri` = `<origin>/redirect.html`, `postLogoutRedirectUri` = `<origin>`); `isConfigured` gate. |
| `redirectBridge.ts` | Entry module of `redirect.html` (web-app root), the MSAL Browser 5 redirect bridge that receives the sign-in response. Contains no app or provider code; `public/staticwebapp.config.json` serves it with `Cache-Control: no-store`. |
| `msalInstance.ts` | Lazy, idempotent `PublicClientApplication` init. |
| `tokenService.ts` | `acquireApiToken()` (silent→interactive, `forceRefresh`); `getHubAccessToken()`. |
| `authorizedFetch.ts` | Wraps `window.fetch` to attach the bearer to every `/api`, `/hubs`, and `VITE_API_ORIGIN` request; 401 → refresh + one retry → `AUTH_REQUIRED_EVENT`; 403 → `AUTH_FORBIDDEN_EVENT`. |
| `AuthGate.tsx` | Polished Fluent sign‑in gate; access‑denied on 403; **pass‑through when unconfigured**. |

Both SignalR clients (`services/telemetryHub.ts`,
`components/cards/AdaptiveCardPanel.tsx`) set `accessTokenFactory: getHubAccessToken`,
so the token rides the `?access_token` query string the API honours **only** on `/hubs`.

**Local dev / not‑yet‑provisioned:** when `VITE_ENTRA_TENANT_ID` / `_CLIENT_ID`
are empty, `isConfigured` is `false` — no MSAL is loaded, `AuthGate` renders its
children directly, and the API's Development auth handler stamps a local identity.
There is **no anonymous fallback in Production**: `infra/modules/container-apps.bicep`
pins `Security__RequireAuth=true` and `ASPNETCORE_ENVIRONMENT=Production` directly on
the API Container App.

---

## API (backend)

`src/RetailPulse.Api/Security/AuthenticationSetup.cs` + `EntraAuthOptions.cs`:

- JwtBearer **authority/issuer/audience pinned** to the configured tenant and
  `api://{clientId}` — validates issuer, audience, lifetime, and signing key.
- The default authorization policy requires an **authenticated user + the
  `RetailPulse.User` app role + the `access_as_user` scope**. It is never
  permissive (`RequireAssertion(_ => true)` is intentionally absent).
- `?access_token` is read **only** for `/hubs/*` requests.
- Every protected endpoint and hub calls `.RequireAuthorization()`. Health and
  `/alive` stay anonymous by design (the app sets `DefaultPolicy`, not
  `FallbackPolicy`). A source‑scan test
  (`tests/RetailPulse.Tests/Security/EndpointAuthorizationCoverageTests.cs`)
  guards against a future endpoint group forgetting `RequireAuthorization`.
- Config binds `MicrosoftEntra:*` (TenantId/ClientId/ApiScope/AppRole) and
  **fails fast in Production** if required values are missing.

---

## Provider-neutral mode contract

Entra is now selected through an explicit, provider-neutral **mode contract**
(the Sprint 0 foundation — see
[ADR-005](adr/005-provider-neutral-authentication.md) and the
[authentication matrix](authentication-matrix.md)). `Program.cs` calls
`AddProviderNeutralAuthentication`, which resolves the `Authentication:Mode`
configuration key and dispatches to a mode-specific wiring path:

- **`Entra`** routes to the existing, unchanged Entra boundary above. Security
  semantics are identical to before the contract existed. This is the only
  live/production mode.
- **`GitHub`** (confidential OAuth BFF, Sprint 2) and **`Anonymous`**
  (server-minted session, Sprint 1) are fully implemented but remain **opt-in,
  fail-closed capabilities for non-production environments only — never
  deployed**. A hosted GitHub/Anonymous deployment additionally fails startup
  unless its complete validated configuration is present. Selecting any missing,
  unknown, or malformed mode fails startup — it never falls through to Entra,
  Development, or anonymous access.

Resolution is deterministic and never auto-detects a provider:

- an explicit recognized mode (case-insensitive `Entra`, `GitHub`, `Anonymous`)
  is honored as-is;
- a missing mode defaults to `Entra` **only in Development** (documented default);
- a missing mode outside Development, an unknown value, or a bare number **fails
  startup — the app fails closed**.

Production pins `Authentication__Mode=Entra` explicitly in
`appsettings.Production.json` and in the shipped Bicep
(`infra/modules/container-apps.bicep` sets the env var on the API Container App); it
never merely defaults to it.
The normalized principal seam (`IPrincipalNormalizer` / `NormalizedPrincipal`)
maps Entra claims to a provider-neutral identity for future providers without
changing the `RetailPulse.User` + `access_as_user` requirement.

---

## Environment / config contract

| azd env var (operator sets) | Bicep param | Frontend build var | API env var |
|-----------------------------|-------------|--------------------|-------------|
| `RETAIL_PULSE_ENTRA_TENANT_ID` | `entraTenantId` | `VITE_ENTRA_TENANT_ID` | `MicrosoftEntra__TenantId` |
| `RETAIL_PULSE_ENTRA_CLIENT_ID` | `entraClientId` | `VITE_ENTRA_CLIENT_ID` | `MicrosoftEntra__ClientId` |
| `RETAIL_PULSE_ENTRA_API_SCOPE` | `entraApiScope` | `VITE_ENTRA_API_SCOPE` | `MicrosoftEntra__ApiScope` |
| `RETAIL_PULSE_ENTRA_AUDIENCE` | `entraAudience` | `VITE_ENTRA_AUDIENCE` | (derived `api://{clientId}`) |
| (pinned, not operator-set) | — | — | `Authentication__Mode=Entra` |

- `infra/main.bicepparam` reads the `RETAIL_PULSE_ENTRA_*` env vars; `infra/main.bicep`
  round‑trips them as `VITE_ENTRA_*` outputs, which azd exposes to the Static Web
  App (Vite) build — exactly like `VITE_API_ORIGIN`.
- The API values are pinned directly on the Container App revision template by
  `infra/modules/container-apps.bicep` (which also sets `Security__RequireAuth=true`
  and `ASPNETCORE_ENVIRONMENT=Production`). The `azd-hooks/postprovision.*` hooks
  then **disable ACA Easy Auth** so it can't interfere with the in-process JWT
  boundary.
- All of these are **public identifiers — never secrets**.

---

## Provisioning the app registration (idempotent, non‑secret)

`scripts/Setup-EntraAuth.ps1` creates/reconciles the app via Microsoft Graph
(`az rest`, caller's delegated token). It is **preview‑by‑default** — nothing is
written unless you pass `-Apply` — creates **no secrets**, and prints only safe
identifiers.

The SPA signs in through `<origin>/redirect.html` (the MSAL Browser 5 redirect-bridge
page) and signs out to the bare `<origin>`. For every origin you pass, whether through
`-FrontendOrigin` or `-RedirectUri`, the script therefore registers **both** URIs as SPA and
Web redirect URIs (for example `https://<swa>` and `https://<swa>/redirect.html`). An
explicit `<origin>/redirect.html` value is accepted and normalized to the same pair.

```powershell
# 1. Sign in to the target tenant
az login --tenant <tenantId>

# 2. Preview (no changes). For an EXISTING app also pass -ClientId <clientId>.
./scripts/Setup-EntraAuth.ps1 -TenantId <tenantId> `
  -FrontendOrigin https://<your-swa>.azurestaticapps.net `
  -RedirectUri http://localhost:5173

# 3. Apply
./scripts/Setup-EntraAuth.ps1 -TenantId <tenantId> `
  -FrontendOrigin https://<your-swa>.azurestaticapps.net `
  -RedirectUri http://localhost:5173 -Apply

# 4. Verify (read-only; exits non-zero on any gap), listing the same origins
./scripts/Verify-EntraAuth.ps1 -TenantId <tenantId> -ClientId <clientId> `
  -FrontendOrigin https://<your-swa>.azurestaticapps.net,http://localhost:5173
```

The setup script's final output includes the four `azd env set` commands and the matching
`Verify-EntraAuth.ps1` command for the origins you passed.

Before you run it:

- **Replace semantics.** When any desired redirect URI is missing, the registered SPA and
  Web lists are **replaced** by exactly the desired list (not merged), so an origin left out
  of that run is dropped. List **every** origin, including `http://localhost:5173`, in
  **one** run. When every desired URI is already registered, nothing changes.
- **`-ClientId` is required for an existing app.** Without `-ClientId` (or `-AppObjectId`)
  the script is create-only: it never adopts an app by display name and hard-fails if an app
  with the same name already exists. To reconcile an existing app, pass its `-ClientId`; the
  app must be owned by you and carry the `RetailPulseManaged` tag (or pass
  `-AllowUnmarkedAdoption`).
- **Several origins.** The one-origin-per-parameter form used above
  (`-FrontendOrigin https://<swa> -RedirectUri http://localhost:5173`) covers two origins under
  every invocation style. For more, use a comma list at an interactive PowerShell prompt
  (`-FrontendOrigin https://<swa>,http://localhost:5173`) or through
  `pwsh -NoProfile -Command "& ./scripts/Setup-EntraAuth.ps1 ... -FrontendOrigin https://<swa>,http://localhost:5173"`.
  Do **not** pass a comma list through `pwsh -File`: it arrives as ONE string. Repeating
  `-FrontendOrigin` is a PowerShell binding error. `Verify-EntraAuth.ps1` has no `-RedirectUri`,
  so give its `-FrontendOrigin` a comma list in one of those two ways.

`scripts/Verify-EntraAuth.ps1` is read-only and exits non-zero on any gap. Besides the tenant,
single-tenant, no-secret, audience, scope, app-role and service-principal checks it always
requires:

- at least one SPA redirect URI is registered, and
- at least one registered SPA redirect URI ends with `/redirect.html` (case-insensitive), the
  bridge page the SPA signs in through.

With `-FrontendOrigin <origin>[,<origin>...]` (origins, not the `/redirect.html` URI) it also
requires, for **each** origin, both `<origin>/redirect.html` (sign-in) and the bare `<origin>`
(post-logout) to be registered (exact, case-insensitive match). Without `-FrontendOrigin` only
the baseline runs, so it cannot tell whether a particular origin is covered.

`scripts/Verify-ProductionAuth.ps1` runs `Verify-EntraAuth.ps1` **without** `-FrontendOrigin`,
so its Entra step enforces only that baseline: it **fails** until at least one `/redirect.html`
SPA redirect URI is registered, and it does not check any specific origin.

---

## Cutover (wire it into azd and deploy)

Order matters. `azd deploy` publishes the SPA, which signs in through
`<origin>/redirect.html`, so register that URI and verify it **before** deploying;
otherwise sign-in fails with `AADSTS50011` until the registration catches up.

```powershell
# Public identifiers from Setup-EntraAuth.ps1 output
azd env set RETAIL_PULSE_ENTRA_TENANT_ID <tenantId>
azd env set RETAIL_PULSE_ENTRA_CLIENT_ID <clientId>
azd env set RETAIL_PULSE_ENTRA_API_SCOPE access_as_user
azd env set RETAIL_PULSE_ENTRA_AUDIENCE api://<clientId>

# 1. Provision (Bicep pins Authentication__Mode=Entra + RequireAuth=true directly on
#    the API Container App; the postprovision hook disables Easy Auth). The Static Web
#    App exists after this step; `azd env get-value RETAIL_PULSE_FRONTEND_ORIGIN` prints its URL.
azd provision

# 2. Register the redirect URIs: preview, then apply. Pass -ClientId and EVERY origin in
#    this one run (the registered lists are replaced, not merged).
./scripts/Setup-EntraAuth.ps1 -TenantId <tenantId> -ClientId <clientId> `
  -FrontendOrigin https://<swa-url> -RedirectUri http://localhost:5173
./scripts/Setup-EntraAuth.ps1 -TenantId <tenantId> -ClientId <clientId> `
  -FrontendOrigin https://<swa-url> -RedirectUri http://localhost:5173 -Apply

# 3. Verify with the same origins (read-only)
./scripts/Verify-EntraAuth.ps1 -TenantId <tenantId> -ClientId <clientId> `
  -FrontendOrigin https://<swa-url>,http://localhost:5173

# 4. Only now publish the SPA
azd deploy
```

- **Brand-new environment.** The Static Web App hostname does not exist until
  `azd provision` has run, so the first Setup run (previous section) registers only the
  origins you already know (pass at least `-RedirectUri http://localhost:5173`). Run the
  `azd env set` commands from its output, then follow steps 1 to 4. The Setup run in step 2
  targets the now-existing app, so it needs `-ClientId` and **both** origins (the SWA URL and
  `http://localhost:5173`) in the same run.
- **Existing environments MUST re-run Setup with `-Apply` (step 2) and verify (step 3)
  BEFORE this version of the SPA is deployed** (`azd deploy` or `azd up`). The previous SPA
  build signed in through the bare origin; this one signs in through `<origin>/redirect.html`.
  Rolling back to the previous SPA build stays safe afterwards: the bare origins you listed
  stay registered, and the extra `/redirect.html` entries are simply unused by the older build.

To grant additional users access: assign them the **RetailPulse.User** app role on
the enterprise application (or re‑run the setup script with `-ClientId <clientId>` and `-AssignUserUpn`).

**First deploy of this SPA build: check it by hand** (after step 4):

1. In a private window, sign in and confirm the redirect round trip lands back in the app,
   signed in.
2. Wait for (or force) token expiry and confirm silent renewal works and does not loop.
3. Sign out and confirm you land back on the bare `<origin>`.
4. `GET <origin>/redirect.html` returns `Cache-Control: no-store` (set by
   `public/staticwebapp.config.json`) and **no** `Cross-Origin-Opener-Policy` header.
5. On a `BrowserAuthError`, read `errorCode` (msal-browser 5 hashes its console logs and
   `error.message` is generic) and decode the log with
   `node node_modules/@azure/msal-browser/scripts/decode-logs.cjs <log-file>` from
   `src/RetailPulse.Web`.

Silent-renewal caveat: the CSP in `src/RetailPulse.Web/index.html` has no `frame-src`, so
`default-src 'self'` also blocks MSAL's hidden-iframe fallback to `login.microsoftonline.com`.
That is unchanged by the MSAL Browser 5 upgrade; allowing it would take
`frame-src https://login.microsoftonline.com`, a security-policy change for the owner to decide.

---

## Risks & operational notes

- **Assignment required** means every user must be granted `RetailPulse.User` or
  they'll receive a 403 (surfaced by `AuthGate` as an access‑denied message).
- **Redirect‑URI drift:** if the Static Web App hostname changes, re‑run the setup
  script with the new `-FrontendOrigin`, **every other origin** you still need (for example
  `http://localhost:5173`) and `-ClientId`, or sign‑in will fail with `AADSTS50011`.
  The registered lists are replaced, not merged, so an origin left out of that run is dropped.
- **Easy Auth must stay disabled** on the API Container App; the postprovision hook
  disables it. Re‑enabling it would double‑wrap auth and break the SPA redirect.
- **No secrets anywhere:** the SPA is a PKCE public client; the API validates
  tokens with Entra's published signing keys. Do not add a client secret.
- **Local development is unauthenticated by design** (Development handler). Never
  run the API in `Development` in a shared/hosted environment.
