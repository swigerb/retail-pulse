#Requires -Version 7.0
<#
.SYNOPSIS
    Idempotently provisions the single-tenant Entra app registration that fronts
    the Retail Pulse SPA + API with MSAL PKCE auth.

.DESCRIPTION
    Creates and configures ONE single-tenant Entra application + service principal:
      * Public SPA client (PKCE, no client secret / no password credential).
      * Delegated API scope (default: access_as_user) exposed as api://{clientId}.
      * Pre-authorized client applications (default: the Azure CLI public client
        04b07795-8ddb-461a-bbee-02f9e1bf7b46) on the delegated API scope, so operators
        can run `az account get-access-token --scope api://{clientId}/access_as_user`
        non-interactively for headless acceptance sweeps against the deployed API.
      * App role (default: RetailPulse.User) required for API/hub authorization.
      * Service principal with appRoleAssignmentRequired = true (assignment required).
      * SPA + Web redirect URIs derived from -FrontendOrigin (and -RedirectUri). Each origin
        registers BOTH the bare origin (the post-logout redirect URI) and <origin>/redirect.html
        (the MSAL Browser 5 redirect-bridge page, the sign-in redirect URI).
      * An app-role assignment for the operator (or -AssignUserUpn) so they can sign in.

    The script is IDEMPOTENT: re-running with the SAME explicit -ClientId / -AppObjectId
    reconciles that exact app in place and never creates duplicates, extra scopes, extra
    roles, or secrets.

    SAFE RECONCILIATION (no app hijack): the script NEVER adopts an app located by display
    name. To modify an existing registration you must pass -ClientId (its appId) or
    -AppObjectId (its object id); the target is then verified to be owned by the caller, to
    carry this tool's managed marker tag (or be explicitly overridden with
    -AllowUnmarkedAdoption), and to have an identifier URI that is unset or already the
    expected api://{clientId}. With no explicit identifier the script is CREATE-ONLY and
    hard-fails if any app already uses the requested -DisplayName. Apps created here are
    stamped with the 'RetailPulseManaged' tag.

    It talks to Microsoft Graph exclusively via `az rest` using the CALLER's
    delegated Azure CLI token — it never writes secrets, never prints tokens, and
    never reads .env files. Output is limited to SAFE, PUBLIC identifiers
    (tenant ID, client/app ID, audience, scope name, app-role value) plus the
    `azd env set` commands the operator runs next.

    SAFETY: preview-by-default. No write call is made unless you pass -Apply.
    Without -Apply the script prints exactly what it WOULD create or change.

.PARAMETER TenantId
    The Entra tenant (directory) GUID to provision in. REQUIRED. The script fails
    fast if the signed-in `az` context is a different tenant.

.PARAMETER DisplayName
    Display name of the app registration. Default: 'Retail Pulse'. Used ONLY to name a newly
    created app and to detect same-name collisions in create-only mode. It is NEVER used to
    adopt an existing app (that requires -ClientId or -AppObjectId).

.PARAMETER ClientId
    appId (client id GUID) of an EXISTING app to reconcile in place. The app must be owned by
    the caller and carry the managed marker (or use -AllowUnmarkedAdoption). Mutually usable
    with -AppObjectId.

.PARAMETER AppObjectId
    Directory object id (GUID) of an EXISTING app to reconcile in place. Same ownership/marker
    verification as -ClientId.

.PARAMETER AllowUnmarkedAdoption
    Permit adoption of an owned app that lacks the 'RetailPulseManaged' marker tag. Ownership
    and identifier-URI checks still apply. Use only after confirming you targeted the right app.

.PARAMETER FrontendOrigin
    Origin(s) of the deployed SPA (e.g. https://white-sea-123.azurestaticapps.net). Each origin
    registers BOTH the bare origin (post-logout redirect) and <origin>/redirect.html (the MSAL
    Browser 5 redirect-bridge page used for sign-in); without both, sign-in or sign-out fails
    (AADSTS50011 for a missing redirect URI). Pass several origins as a comma-separated list
    (-FrontendOrigin https://app.example.net,http://localhost:5173); repeating the parameter is
    a PowerShell error. REPLACE SEMANTICS: when any desired URI is missing from the registration,
    the whole SPA + Web redirect URI list is REPLACED (not merged) by the desired list, so pass
    EVERY origin you want registered (including http://localhost:5173) in the same run.

.PARAMETER RedirectUri
    Extra explicit redirect URIs to register (e.g. http://localhost:5173 for local dev).
    Combined with the -FrontendOrigin values and handled the same way: each value registers its
    bare origin and <origin>/redirect.html. An explicit <origin>/redirect.html value is accepted
    and normalized to that same pair (never <origin>/redirect.html/redirect.html). The same
    REPLACE SEMANTICS apply: list every origin you want registered in one run.

.PARAMETER ApiScopeName
    Delegated scope name exposed by the API. Default: access_as_user.

.PARAMETER PreAuthorizedClientAppId
    appId(s) of public client applications that are pre-authorized on the delegated API
    scope. Pre-authorized clients skip the interactive user-consent prompt for the scope,
    which is what lets `az account get-access-token --scope api://{clientId}/{scope}` (and
    other headless MSAL public clients) acquire a delegated user token non-interactively.
    Default: the well-known Azure CLI first-party client (04b07795-8ddb-461a-bbee-02f9e1bf7b46).
    May be passed multiple times. Pass an empty array to disable and clear the list.

.PARAMETER AppRoleValue
    App role value required for protected API/hub access. Default: RetailPulse.User.

.PARAMETER AssignUserUpn
    UPN/email of the user to grant the app role. Default: the signed-in `az` user.

.PARAMETER Apply
    Perform the writes. Omit for a read-only preview (the default).

.EXAMPLE
    ./scripts/Setup-EntraAuth.ps1 -TenantId <guid> -FrontendOrigin https://app.example.net,http://localhost:5173
    # Plans the bare origin and <origin>/redirect.html for each origin.
    # Preview only — shows the plan, changes nothing.

.EXAMPLE
    ./scripts/Setup-EntraAuth.ps1 -TenantId <guid> -FrontendOrigin https://app.example.net -RedirectUri http://localhost:5173 -Apply
    # Provisions / reconciles the registration and grants the caller the app role.
    # Registers https://app.example.net, https://app.example.net/redirect.html,
    # http://localhost:5173 and http://localhost:5173/redirect.html.

.EXAMPLE
    ./scripts/Setup-EntraAuth.ps1 -TenantId <guid> -ClientId <appId> -FrontendOrigin https://app.example.net,http://localhost:5173 -Apply
    # Reconciles an EXISTING app in place (needs -ClientId). Run it BEFORE deploying a SPA build
    # that uses MSAL Browser 5, so <origin>/redirect.html is registered next to the bare origins.

.NOTES
    Requires: Azure CLI (az) logged in as a user who can create app registrations
    and app-role assignments in the target tenant. No secrets are created.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$TenantId,

    [string]$DisplayName = 'Retail Pulse',

    [string[]]$FrontendOrigin = @(),

    [string[]]$RedirectUri = @(),

    [string]$ApiScopeName = 'access_as_user',

    # Public client appIds that skip the interactive user-consent prompt for the delegated
    # API scope. Default = Azure CLI (04b07795-8ddb-461a-bbee-02f9e1bf7b46) so headless
    # acceptance sweeps can acquire a delegated user token via
    # `az account get-access-token --scope api://{clientId}/{scope}`.
    # GUID-validated to prevent injection into the Graph PATCH body.
    [ValidatePattern('(?i)^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$')]
    [string[]]$PreAuthorizedClientAppId = @('04b07795-8ddb-461a-bbee-02f9e1bf7b46'),

    [string]$AppRoleValue = 'RetailPulse.User',

    [string]$AssignUserUpn,

    # Explicit identifier of an EXISTING app to reconcile. Supply one of these to adopt an
    # app in place. When neither is supplied the script is CREATE-ONLY and will never adopt
    # an app located by display name (that would allow a same-name attacker app to be hijacked).
    # GUID-validated so a malformed value fails fast at binding and can never be interpolated
    # into the appId OData filter or the object-id URL path below as an injection vector.
    [ValidatePattern('(?i)^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$')]
    [string]$ClientId,

    [ValidatePattern('(?i)^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$')]
    [string]$AppObjectId,

    # Adopt an existing app that does NOT carry this tool's managed marker tag. Requires that
    # the signed-in user still owns the app and its identifier URI is unset or already correct.
    [switch]$AllowUnmarkedAdoption,

    [switch]$Apply
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$graph = 'https://graph.microsoft.com/v1.0'

# Marker tag stamped on apps this tool creates. Adoption of an existing app requires this
# marker (or an explicit -AllowUnmarkedAdoption override plus ownership + identifier-URI checks)
# so the reconciler never mutates an unrelated or attacker-planted application.
$script:ManagedTag = 'RetailPulseManaged'

# Central write-enable flag. Every Graph mutation (POST/PATCH/DELETE) is hard-gated on this so
# preview mode (no -Apply) can NEVER make a write, even if a future code path forgets a guard.
$script:ApplyWrites = [bool]$Apply

function Write-Section([string]$text) { Write-Host "`n=== $text ===" -ForegroundColor Cyan }
function Write-Plan([string]$text) { Write-Host "  [plan] $text" -ForegroundColor Yellow }
function Write-Done([string]$text) { Write-Host "  [done] $text" -ForegroundColor Green }
function Write-Skip([string]$text) { Write-Host "  [ok]   $text" -ForegroundColor DarkGray }

# --- Graph helpers (delegated az token; never prints the token) ---------------
function Invoke-Graph {
    param(
        [Parameter(Mandatory)][ValidateSet('GET', 'POST', 'PATCH', 'DELETE')][string]$Method,
        [Parameter(Mandatory)][string]$Url,
        [object]$Body
    )
    # Preview-no-writes choke point: refuse every mutating verb unless -Apply was passed.
    if ($Method -in @('POST', 'PATCH', 'DELETE') -and -not $script:ApplyWrites) {
        throw "Refusing $Method $Url in preview mode. Re-run with -Apply to perform writes."
    }
    $restArgs = @('rest', '--method', $Method.ToLower(), '--url', $Url,
        '--headers', 'Content-Type=application/json')
    if ($null -ne $Body) {
        $json = $Body | ConvertTo-Json -Depth 20 -Compress
        # Write body to a temp file to avoid shell-quoting issues on all platforms.
        $tmp = New-TemporaryFile
        try {
            Set-Content -Path $tmp -Value $json -Encoding utf8
            $restArgs += @('--body', "@$tmp")
            $out = az @restArgs 2>&1
        }
        finally { Remove-Item $tmp -ErrorAction SilentlyContinue }
    }
    else {
        $out = az @restArgs 2>&1
    }
    if ($LASTEXITCODE -ne 0) {
        throw "Graph $Method $Url failed: $out"
    }
    if ([string]::IsNullOrWhiteSpace($out)) { return $null }
    return ($out | ConvertFrom-Json)
}

# --- Safe application resolution helpers --------------------------------------
# Returns the object id of the signed-in caller (used to prove app ownership).
function Get-CallerObjectId {
    $me = Invoke-Graph -Method GET -Url "$graph/me?`$select=id"
    if (-not $me -or -not $me.id) { throw 'Unable to resolve the signed-in caller from Microsoft Graph (/me).' }
    return $me.id
}

# True when $callerId is listed among the application's registered owners.
function Test-AppOwnedByCaller {
    param([Parameter(Mandatory)][string]$AppObjectId, [Parameter(Mandatory)][string]$CallerId)
    $owners = Invoke-Graph -Method GET -Url "$graph/applications/$AppObjectId/owners?`$select=id"
    $ownerIds = @()
    if ($owners -and $owners.value) { $ownerIds = @($owners.value).id }
    return $ownerIds -contains $CallerId
}

# Reads a property off a Graph object safely under StrictMode (missing property -> $default).
function Get-Prop {
    param([Parameter(Mandatory)]$Object, [Parameter(Mandatory)][string]$Name, $Default = $null)
    if ($Object -and ($Object.PSObject.Properties.Name -contains $Name)) { return $Object.$Name }
    return $Default
}

# Gate BEFORE any mutation of an EXISTING app that was explicitly targeted for adoption.
# Refuses unless: (1) the caller owns the app, (2) its identifierUris are unset or already
# equal the expected api://{clientId} audience (never repoints another app's URI), and
# (3) it carries the managed marker tag — unless -AllowUnmarkedAdoption was supplied.
function Assert-SafeToAdopt {
    param(
        [Parameter(Mandatory)]$App,
        [Parameter(Mandatory)][string]$CallerId,
        [Parameter(Mandatory)][string]$ExpectedAudience
    )
    $objectId = Get-Prop $App 'id'

    if (-not (Test-AppOwnedByCaller -AppObjectId $objectId -CallerId $CallerId)) {
        throw "Refusing to modify application ${objectId}: the signed-in user is not a registered owner. Adopt only apps you own."
    }

    $uris = @(Get-Prop $App 'identifierUris' @())
    $uriSafe = ($uris.Count -eq 0) -or ($uris.Count -eq 1 -and $uris[0] -eq $ExpectedAudience)
    if (-not $uriSafe) {
        throw "Refusing to modify application ${objectId}: identifierUris [$($uris -join ', ')] do not match expected '$ExpectedAudience'. This app is not the Retail Pulse API."
    }

    $tags = @(Get-Prop $App 'tags' @())
    $hasMarker = $tags -contains $script:ManagedTag
    if (-not $hasMarker) {
        if (-not $AllowUnmarkedAdoption) {
            throw "Refusing to adopt application ${objectId}: it lacks the '$($script:ManagedTag)' marker (not provisioned by this tool). Verify you own the correct app, then re-run with -AllowUnmarkedAdoption to override."
        }
        Write-Warning "Application $objectId lacks the '$($script:ManagedTag)' marker; adopting anyway because -AllowUnmarkedAdoption was supplied (ownership + identifier URI already verified)."
    }
}

# Resolves the app to reconcile. Explicit -AppObjectId / -ClientId adopt a verified, owned
# app. With NO explicit identifier the script is create-only: a display-name lookup is used
# ONLY to detect a collision and HARD-FAIL — it never adopts an app located by name, which is
# what closes the same-name app-hijack hole. Returns $null to signal "create a new app".
function Resolve-TargetApplication {
    $callerId = Get-CallerObjectId
    $selectFields = 'id,appId,displayName,signInAudience,identifierUris,tags'

    if ($AppObjectId) {
        $app = Invoke-Graph -Method GET -Url "$graph/applications/$AppObjectId`?`$select=$selectFields"
        if (-not $app) { throw "No application found with object id '$AppObjectId'." }
        Assert-SafeToAdopt -App $app -CallerId $callerId -ExpectedAudience "api://$(Get-Prop $app 'appId')"
        return $app
    }

    if ($ClientId) {
        $resp = Invoke-Graph -Method GET -Url "$graph/applications?`$filter=appId eq '$ClientId'&`$select=$selectFields"
        $found = @()
        if ($resp -and $resp.value) { $found = @($resp.value) }
        if ($found.Count -eq 0) { throw "No application found with appId (client id) '$ClientId'." }
        if ($found.Count -gt 1) { throw "Ambiguous: $($found.Count) applications share appId '$ClientId'. Refusing to guess. Use -AppObjectId." }
        $app = $found[0]
        Assert-SafeToAdopt -App $app -CallerId $callerId -ExpectedAudience "api://$(Get-Prop $app 'appId')"
        return $app
    }

    # No explicit identifier -> CREATE-ONLY. Detect same-name collisions and refuse; never adopt.
    $escapedName = $DisplayName.Replace("'", "''")
    $resp = Invoke-Graph -Method GET -Url "$graph/applications?`$filter=displayName eq '$escapedName'&`$select=id,appId,displayName"
    $sameName = @()
    if ($resp -and $resp.value) { $sameName = @($resp.value) }
    if ($sameName.Count -gt 0) {
        $ids = ($sameName | ForEach-Object { "appId=$($_.appId)" }) -join ', '
        throw "Found $($sameName.Count) existing application(s) named '$DisplayName' ($ids). This tool will NOT adopt an app by display name (a same-name app may be attacker-controlled). Re-run with -ClientId <appId> or -AppObjectId <objectId> of the app you own to reconcile it, or choose a different -DisplayName to create a new one."
    }
    return $null
}

# --- 1. Validate az context + tenant -----------------------------------------
Write-Section 'Validating Azure CLI context'
$account = az account show --output json 2>$null | ConvertFrom-Json
if (-not $account) { throw 'Not logged in. Run: az login --tenant <tenantId>' }
if ($account.tenantId -ne $TenantId) {
    throw "Signed-in tenant '$($account.tenantId)' != requested -TenantId '$TenantId'. Run: az login --tenant $TenantId"
}
Write-Done "Tenant $TenantId confirmed"

if (-not $AssignUserUpn) {
    $AssignUserUpn = $account.user.name
}
Write-Skip "App-role assignee: $AssignUserUpn"
if (-not $Apply) {
    Write-Host "`nPREVIEW MODE — no changes will be made. Re-run with -Apply to provision." -ForegroundColor Magenta
}

# Expands every origin into the two SPA redirect URIs the MSAL Browser 5 SPA needs: the bare origin
# (post-logout redirect) and the origin plus /redirect.html (the sign-in redirect-bridge page).
# Pure helper: reads no script state and returns only the URIs. An explicit /redirect.html input
# is reduced to its origin first, so it never yields a doubled /redirect.html/redirect.html.
function Get-SpaRedirectUris {
    param([string[]]$Uri = @())
    $bridge = '/redirect.html'
    $result = @()
    foreach ($u in @($Uri)) {
        if ([string]::IsNullOrWhiteSpace($u)) { continue }
        $origin = $u.Trim().TrimEnd('/')
        if ($origin.EndsWith($bridge, [System.StringComparison]::OrdinalIgnoreCase)) {
            $origin = $origin.Substring(0, $origin.Length - $bridge.Length).TrimEnd('/')
        }
        if ($origin.Length -eq 0) { continue }
        $result += $origin
        $result += $origin + $bridge
    }
    $result | Select-Object -Unique
}

# Assemble redirect URIs: each origin registers the bare origin AND its /redirect.html bridge URI (de-duped).
$redirects = @(Get-SpaRedirectUris -Uri @($FrontendOrigin + $RedirectUri))
if ($redirects.Count -eq 0) {
    Write-Warning 'No -FrontendOrigin / -RedirectUri supplied. SPA redirect URIs will be left unset.'
}

# --- 2. Resolve or create the application (SAFE reconciliation) ---------------
# Never adopts by display name. Explicit -ClientId/-AppObjectId adopt an owned, verified,
# marked app; otherwise create-only after a hard-fail collision check. See helpers above.
Write-Section "Application registration '$DisplayName'"
$app = Resolve-TargetApplication

if (-not $app) {
    Write-Plan "Create single-tenant application '$DisplayName' (signInAudience=AzureADMyOrg, SPA public client, no secret, tag=$($script:ManagedTag))"
    if ($Apply) {
        $spaRedirects = @($redirects)
        $body = @{
            displayName    = $DisplayName
            signInAudience = 'AzureADMyOrg'
            tags           = @($script:ManagedTag)
            spa            = @{ redirectUris = $spaRedirects }
            web            = @{ redirectUris = $spaRedirects }
        }
        $app = Invoke-Graph -Method POST -Url "$graph/applications" -Body $body
        Write-Done "Created application appId=$($app.appId) objectId=$($app.id) (marked '$($script:ManagedTag)')"
    }
}
else {
    Write-Skip "Adopting owned+verified application: appId=$($app.appId) objectId=$($app.id)"
    if ((Get-Prop $app 'signInAudience') -ne 'AzureADMyOrg') {
        Write-Plan "Set signInAudience to AzureADMyOrg (single tenant) — currently '$(Get-Prop $app 'signInAudience')'"
        if ($Apply) {
            Invoke-Graph -Method PATCH -Url "$graph/applications/$($app.id)" -Body @{ signInAudience = 'AzureADMyOrg' } | Out-Null
            Write-Done 'signInAudience set to AzureADMyOrg'
        }
    }
}

# In preview with no pre-existing app we synthesize a placeholder so the plan reads clearly.
$resolvedAppObjectId = if ($app) { $app.id } else { '<new-app-object-id>' }
$resolvedClientId = if ($app -and $app.appId) { $app.appId } else { '<new-client-id>' }
$audience = "api://$resolvedClientId"

# --- 3. identifierUris (Application ID URI = api://{clientId}) -----------------
Write-Section 'Application ID URI (audience)'
$hasAudience = $app -and $app.identifierUris -and ($app.identifierUris -contains $audience)
if ($hasAudience) {
    Write-Skip "identifierUris already contains $audience"
}
else {
    Write-Plan "Set identifierUris = [ $audience ]"
    if ($Apply -and $app) {
        Invoke-Graph -Method PATCH -Url "$graph/applications/$($app.id)" -Body @{ identifierUris = @($audience) } | Out-Null
        Write-Done "identifierUris set to $audience"
    }
}

# --- 4. Delegated API scope (oauth2PermissionScopes) --------------------------
Write-Section "Delegated API scope '$ApiScopeName'"
$appApi = if ($app) { Invoke-Graph -Method GET -Url "$graph/applications/$($app.id)?`$select=api" } else { $null }
$scopes = @()
if ($appApi -and $appApi.api -and $appApi.api.oauth2PermissionScopes) {
    $scopes = @($appApi.api.oauth2PermissionScopes)
}
$scope = $scopes | Where-Object { $_.value -eq $ApiScopeName } | Select-Object -First 1
if ($scope) {
    Write-Skip "Scope '$ApiScopeName' exists (id=$($scope.id))"
}
else {
    $scopeId = [guid]::NewGuid().ToString()
    Write-Plan "Add delegated scope '$ApiScopeName' (id=$scopeId, adminConsent, enabled)"
    if ($Apply -and $app) {
        $newScope = @{
            id                      = $scopeId
            value                   = $ApiScopeName
            type                    = 'User'
            isEnabled               = $true
            adminConsentDisplayName = "Access Retail Pulse as the signed-in user"
            adminConsentDescription = "Allow the app to access the Retail Pulse API on behalf of the signed-in user."
            userConsentDisplayName  = "Access Retail Pulse"
            userConsentDescription  = "Allow the app to access the Retail Pulse API on your behalf."
        }
        $api = if ($appApi.api) { $appApi.api } else { @{} }
        $api = $api | Select-Object * -ExcludeProperty oauth2PermissionScopes
        $mergedScopes = @($scopes + $newScope)
        Invoke-Graph -Method PATCH -Url "$graph/applications/$($app.id)" -Body @{ api = @{ oauth2PermissionScopes = $mergedScopes } } | Out-Null
        Write-Done "Scope '$ApiScopeName' added"
    }
}

# --- 5. Pre-authorized client applications ------------------------------------
# Public clients listed here skip the interactive user-consent prompt for the delegated
# API scope. This is what enables `az account get-access-token --scope api://{clientId}/{scope}`
# to return a delegated user token non-interactively for headless acceptance sweeps.
# The list is fully reconciled to $PreAuthorizedClientAppId (SET, not merge) so removing
# an entry from the parameter removes it from the app.
Write-Section "Pre-authorized client applications on scope '$ApiScopeName'"
if (-not $appApi) {
    $appApi = if ($app) { Invoke-Graph -Method GET -Url "$graph/applications/$($app.id)?`$select=api" } else { $null }
}
$existingPreAuth = @()
if ($appApi -and $appApi.api -and $appApi.api.preAuthorizedApplications) {
    $existingPreAuth = @($appApi.api.preAuthorizedApplications)
}
$scopeIdForPreAuth = $null
if ($scope) { $scopeIdForPreAuth = $scope.id } elseif ($Apply) { $scopeIdForPreAuth = $scopeId }
$desiredPreAuth = @()
if ($scopeIdForPreAuth -and $PreAuthorizedClientAppId.Count -gt 0) {
    $desiredPreAuth = @($PreAuthorizedClientAppId | ForEach-Object {
            [pscustomobject]@{ appId = $_; delegatedPermissionIds = @($scopeIdForPreAuth) }
        })
}
function ConvertTo-PreAuthKey($entries) {
    ($entries | ForEach-Object {
        $ids = @($_.delegatedPermissionIds | Sort-Object) -join ','
        "$($_.appId)|$ids"
    } | Sort-Object) -join ';'
}
$existingKey = ConvertTo-PreAuthKey $existingPreAuth
$desiredKey = ConvertTo-PreAuthKey $desiredPreAuth
if ($existingKey -eq $desiredKey) {
    if ($desiredPreAuth.Count -gt 0) {
        Write-Skip "preAuthorizedApplications already reconciled: $(($desiredPreAuth | ForEach-Object { $_.appId }) -join ', ')"
    } else {
        Write-Skip 'preAuthorizedApplications already empty'
    }
}
else {
    $preview = if ($desiredPreAuth.Count -gt 0) { ($desiredPreAuth | ForEach-Object { $_.appId }) -join ', ' } else { '<empty>' }
    Write-Plan "Reconcile preAuthorizedApplications to: $preview (scope '$ApiScopeName')"
    if ($Apply -and $app) {
        $api = if ($appApi.api) { $appApi.api } else { @{} }
        $apiBody = @{}
        foreach ($p in $api.PSObject.Properties) {
            if ($p.Name -ne 'preAuthorizedApplications') { $apiBody[$p.Name] = $p.Value }
        }
        $apiBody['preAuthorizedApplications'] = @($desiredPreAuth)
        Invoke-Graph -Method PATCH -Url "$graph/applications/$($app.id)" -Body @{ api = $apiBody } | Out-Null
        Write-Done "preAuthorizedApplications reconciled ($preview)"
    }
}

# --- 6. App role (RetailPulse.User) -------------------------------------------
Write-Section "App role '$AppRoleValue'"
$appRoles = if ($app) {
    $r = Invoke-Graph -Method GET -Url "$graph/applications/$($app.id)?`$select=appRoles"
    @($r.appRoles)
}
else { @() }
$role = $appRoles | Where-Object { $_.value -eq $AppRoleValue } | Select-Object -First 1
if ($role) {
    Write-Skip "App role '$AppRoleValue' exists (id=$($role.id))"
}
else {
    $roleId = [guid]::NewGuid().ToString()
    Write-Plan "Add app role '$AppRoleValue' (id=$roleId, allowedMemberTypes=User, enabled)"
    if ($Apply -and $app) {
        $newRole = @{
            id                 = $roleId
            value              = $AppRoleValue
            displayName        = 'Retail Pulse User'
            description        = 'Users who may access the Retail Pulse application.'
            allowedMemberTypes = @('User')
            isEnabled          = $true
        }
        $merged = @($appRoles + $newRole)
        Invoke-Graph -Method PATCH -Url "$graph/applications/$($app.id)" -Body @{ appRoles = $merged } | Out-Null
        Write-Done "App role '$AppRoleValue' added"
    }
}

# --- 7. Redirect URIs (reconcile SPA + Web) -----------------------------------
Write-Section 'Redirect URIs'
if ($redirects.Count -gt 0 -and $app) {
    $current = Invoke-Graph -Method GET -Url "$graph/applications/$($app.id)?`$select=spa,web"
    $curSpa = @()
    if ($current.spa -and $current.spa.redirectUris) { $curSpa = @($current.spa.redirectUris) }
    $missing = @($redirects | Where-Object { $curSpa -notcontains $_ })
    if ($missing.Count -eq 0) {
        Write-Skip "SPA redirect URIs already present: $($redirects -join ', ')"
    }
    else {
        Write-Plan "Set SPA + Web redirect URIs: $($redirects -join ', ')"
        if ($Apply) {
            Invoke-Graph -Method PATCH -Url "$graph/applications/$($app.id)" -Body @{
                spa = @{ redirectUris = @($redirects) }
                web = @{ redirectUris = @($redirects) }
            } | Out-Null
            Write-Done 'Redirect URIs reconciled'
        }
    }
}
else {
    Write-Skip 'No redirect URIs to reconcile'
}

# --- 8. Service principal + assignmentRequired --------------------------------
Write-Section 'Service principal (assignment required)'
$sp = $null
if ($resolvedClientId -and $resolvedClientId -notlike '<*') {
    $spResp = Invoke-Graph -Method GET -Url "$graph/servicePrincipals?`$filter=appId eq '$resolvedClientId'&`$select=id,appId,appRoleAssignmentRequired"
    if ($spResp.value.Count -gt 0) { $sp = $spResp.value[0] }
}
if (-not $sp) {
    Write-Plan "Create service principal for appId=$resolvedClientId with appRoleAssignmentRequired=true"
    if ($Apply -and $app) {
        $sp = Invoke-Graph -Method POST -Url "$graph/servicePrincipals" -Body @{ appId = $resolvedClientId }
        Invoke-Graph -Method PATCH -Url "$graph/servicePrincipals/$($sp.id)" -Body @{ appRoleAssignmentRequired = $true } | Out-Null
        Write-Done "Service principal created (id=$($sp.id)), assignment required = true"
    }
}
else {
    Write-Skip "Service principal exists (id=$($sp.id))"
    if (-not $sp.appRoleAssignmentRequired) {
        Write-Plan 'Set appRoleAssignmentRequired = true'
        if ($Apply) {
            Invoke-Graph -Method PATCH -Url "$graph/servicePrincipals/$($sp.id)" -Body @{ appRoleAssignmentRequired = $true } | Out-Null
            Write-Done 'appRoleAssignmentRequired set to true'
        }
    }
    else {
        Write-Skip 'appRoleAssignmentRequired already true'
    }
}

# --- 9. Assign the operator the app role --------------------------------------
Write-Section "App-role assignment for $AssignUserUpn"
if ($sp -and $Apply) {
    # URL-encode the UPN before placing it in the Graph path segment so guest UPNs
    # (which contain '#', e.g. alice_contoso.com#EXT#@tenant.onmicrosoft.com) and any
    # other reserved characters resolve correctly instead of being truncated at '#'
    # or altering the request path.
    $user = Invoke-Graph -Method GET -Url "$graph/users/$([uri]::EscapeDataString($AssignUserUpn))`?`$select=id,userPrincipalName"
    # Resolve the role id from the SP's published appRoles (post-apply it exists).
    $spRoles = Invoke-Graph -Method GET -Url "$graph/servicePrincipals/$($sp.id)?`$select=appRoles"
    $targetRole = @($spRoles.appRoles) | Where-Object { $_.value -eq $AppRoleValue } | Select-Object -First 1
    if (-not $targetRole) { throw "App role '$AppRoleValue' not found on service principal yet." }
    # Query from the user's relationship. Some tenants reject filtered reads of
    # servicePrincipals/{id}/appRoleAssignedTo even though assignment writes are
    # permitted. The user relationship is broadly supported and we filter the
    # bounded assignment list locally by resource and role.
    $existingAssignments = Invoke-Graph -Method GET -Url "$graph/users/$($user.id)/appRoleAssignments?`$select=id,resourceId,appRoleId"
    $already = @($existingAssignments.value) | Where-Object {
        $_.resourceId -eq $sp.id -and $_.appRoleId -eq $targetRole.id
    }
    if ($already) {
        Write-Skip "$AssignUserUpn already assigned to '$AppRoleValue'"
    }
    else {
        Invoke-Graph -Method POST -Url "$graph/users/$($user.id)/appRoleAssignments" -Body @{
            principalId = $user.id
            resourceId  = $sp.id
            appRoleId   = $targetRole.id
        } | Out-Null
        Write-Done "Assigned $AssignUserUpn to '$AppRoleValue'"
    }
}
else {
    Write-Plan "Assign $AssignUserUpn to app role '$AppRoleValue' on the service principal"
}

# --- 10. Emit SAFE config (no secrets) -----------------------------------------
Write-Section 'Safe configuration output (non-secret)'
$finalScope = "$audience/$ApiScopeName"
[PSCustomObject]@{
    TenantId  = $TenantId
    ClientId  = $resolvedClientId
    Audience  = $audience
    ApiScope  = $ApiScopeName
    ApiScopeUri = $finalScope
    AppRole   = $AppRoleValue
} | Format-List | Out-String | Write-Host

Write-Host 'Next — wire these into azd (public identifiers only, safe to commit to your azd env):' -ForegroundColor Cyan
Write-Host "  azd env set RETAIL_PULSE_ENTRA_TENANT_ID $TenantId"
Write-Host "  azd env set RETAIL_PULSE_ENTRA_CLIENT_ID $resolvedClientId"
Write-Host "  azd env set RETAIL_PULSE_ENTRA_API_SCOPE $ApiScopeName"
Write-Host "  azd env set RETAIL_PULSE_ENTRA_AUDIENCE $audience"
Write-Host ''
$verifyOrigins = @($redirects | Where-Object { $_ -notlike '*/redirect.html' })
$verifyOriginArg = if ($verifyOrigins.Count -gt 0) { $verifyOrigins -join ',' } else { '<origin>[,<origin>...]' }
Write-Host "Then verify with: ./scripts/Verify-EntraAuth.ps1 -TenantId $TenantId -ClientId $resolvedClientId -FrontendOrigin $verifyOriginArg" -ForegroundColor Cyan
if (-not $Apply) {
    Write-Host "`nPreview complete. Re-run with -Apply to make these changes." -ForegroundColor Magenta
}
