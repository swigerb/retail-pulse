#Requires -Version 7.0
<#
.SYNOPSIS
    Read-only verification of the Retail Pulse single-tenant Entra app registration.

.DESCRIPTION
    Confirms — WITHOUT making any changes — that the app registration and service
    principal produced by Setup-EntraAuth.ps1 satisfy the Retail Pulse auth
    contract:
      * Single tenant (signInAudience = AzureADMyOrg).
      * No client secret / password credential (PKCE public client only).
      * identifierUris contains api://{clientId} (the API audience).
      * Delegated scope (default access_as_user) is present and enabled.
      * App role (default RetailPulse.User) is present and enabled.
      * At least one SPA redirect URI is registered.
      * At least one registered SPA redirect URI ends with /redirect.html (case-insensitive):
        the MSAL Browser 5 redirect-bridge page the SPA signs in through. Always checked.
      * With -FrontendOrigin, for EACH origin both <origin>/redirect.html (sign-in) and the bare
        <origin> (post-logout redirect) are registered (exact match, case-insensitive).
      * Service principal exists with appRoleAssignmentRequired = true.

    Exits non-zero if any check fails, so it can gate a security review or CI step.
    Uses `az rest` with the caller's delegated token; prints only safe identifiers
    and check results — never secrets, tokens, or PII beyond the app config.

.PARAMETER TenantId
    Entra tenant (directory) GUID. REQUIRED.

.PARAMETER ClientId
    Application (client) ID to verify. REQUIRED.

.PARAMETER ApiScopeName
    Expected delegated scope name. Default: access_as_user.

.PARAMETER AppRoleValue
    Expected app role value. Default: RetailPulse.User.

.PARAMETER FrontendOrigin
    Optional. Origin(s) of the deployed SPA, as a comma-separated list (for example
    https://white-sea-123.azurestaticapps.net,http://localhost:5173). For each origin the script
    also checks that <origin>/redirect.html and the bare <origin> are both registered as SPA
    redirect URIs. Pass origins, not the /redirect.html URI. Without it only the baseline checks
    run (at least one SPA redirect URI and at least one /redirect.html bridge URI).

.EXAMPLE
    ./scripts/Verify-EntraAuth.ps1 -TenantId <guid> -ClientId <appId>

.EXAMPLE
    ./scripts/Verify-EntraAuth.ps1 -TenantId <guid> -ClientId <appId> -FrontendOrigin https://app.example.net,http://localhost:5173
    # Also requires the bridge URI and the bare origin to be registered for EACH listed origin.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$TenantId,
    [Parameter(Mandatory = $true)][string]$ClientId,
    [string]$ApiScopeName = 'access_as_user',
    [string]$AppRoleValue = 'RetailPulse.User',
    [string[]]$FrontendOrigin = @()
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$graph = 'https://graph.microsoft.com/v1.0'
$failures = 0

function Test-Check([string]$name, [bool]$ok, [string]$detail = '') {
    if ($ok) {
        Write-Host "  [PASS] $name" -ForegroundColor Green
    }
    else {
        Write-Host "  [FAIL] $name $detail" -ForegroundColor Red
        $script:failures++
    }
}

function Invoke-GraphGet([string]$Url) {
    $out = az rest --method get --url $Url 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Graph GET $Url failed: $out" }
    if ([string]::IsNullOrWhiteSpace($out)) { return $null }
    return ($out | ConvertFrom-Json)
}

Write-Host "=== Verifying Entra app registration for client $ClientId ===" -ForegroundColor Cyan

# Context / tenant check.
$account = az account show --output json 2>$null | ConvertFrom-Json
if (-not $account) { throw 'Not logged in. Run: az login --tenant <tenantId>' }
Test-Check 'Signed-in tenant matches -TenantId' ($account.tenantId -eq $TenantId) "(got $($account.tenantId))"

# Application.
$appResp = Invoke-GraphGet "$graph/applications?`$filter=appId eq '$ClientId'&`$select=id,appId,displayName,signInAudience,identifierUris,api,appRoles,spa,web,passwordCredentials"
if (-not $appResp -or $appResp.value.Count -eq 0) {
    Test-Check 'Application exists' $false "(no application with appId $ClientId)"
    Write-Host "`nVerification FAILED: application not found." -ForegroundColor Red
    exit 1
}
$app = $appResp.value[0]
Test-Check 'Application exists' $true

Test-Check 'Single tenant (signInAudience = AzureADMyOrg)' ($app.signInAudience -eq 'AzureADMyOrg') "(got $($app.signInAudience))"

$hasSecret = $app.passwordCredentials -and (@($app.passwordCredentials).Count -gt 0)
Test-Check 'No client secret / password credential (PKCE public client)' (-not $hasSecret)

$audience = "api://$ClientId"
$hasAud = $app.identifierUris -and ($app.identifierUris -contains $audience)
Test-Check "identifierUris contains $audience" $hasAud "(got: $($app.identifierUris -join ', '))"

$scope = $null
if ($app.api -and $app.api.oauth2PermissionScopes) {
    $scope = @($app.api.oauth2PermissionScopes) | Where-Object { $_.value -eq $ApiScopeName } | Select-Object -First 1
}
Test-Check "Delegated scope '$ApiScopeName' present and enabled" ($scope -and $scope.isEnabled)

$role = $null
if ($app.appRoles) {
    $role = @($app.appRoles) | Where-Object { $_.value -eq $AppRoleValue } | Select-Object -First 1
}
Test-Check "App role '$AppRoleValue' present and enabled" ($role -and $role.isEnabled)

# SPA redirect URIs. StrictMode-safe: spa, or spa.redirectUris, may be missing or null.
$spaUris = @()
$spaProp = $app.PSObject.Properties['spa']
if ($spaProp -and $spaProp.Value) {
    $spaUriProp = $spaProp.Value.PSObject.Properties['redirectUris']
    if ($spaUriProp -and $spaUriProp.Value) { $spaUris = @($spaUriProp.Value) }
}
Test-Check 'At least one SPA redirect URI registered' ($spaUris.Count -gt 0)

# Baseline: MSAL Browser 5 signs in through the /redirect.html bridge page, so that URI must be registered.
$bridgeUris = @($spaUris | Where-Object { $_ -like '*/redirect.html' })
$registeredUris = if ($spaUris.Count -gt 0) { $spaUris -join ', ' } else { '(none)' }
$bridgeHint = "(MSAL Browser 5 redirect-bridge URI <origin>/redirect.html is missing; re-run Setup-EntraAuth.ps1 -FrontendOrigin <origin> -Apply with ALL origins in one run; registered: $registeredUris)"
Test-Check 'SPA redirect-bridge URI (/redirect.html) registered' ($bridgeUris.Count -gt 0) $bridgeHint

# Optional per-origin exact-match checks: the sign-in bridge URI and the bare post-logout origin.
$expectedOrigins = @($FrontendOrigin | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object { $_.Trim().TrimEnd('/') } | Where-Object { $_.Length -gt 0 } | Select-Object -Unique)
$originHint = '(missing; re-run Setup-EntraAuth.ps1 -FrontendOrigin <origin> -Apply with ALL origins in one run)'
foreach ($origin in $expectedOrigins) {
    Test-Check "SPA redirect URI $origin/redirect.html registered (sign-in)" ($spaUris -contains "$origin/redirect.html") $originHint
    Test-Check "SPA redirect URI $origin registered (post-logout)" ($spaUris -contains $origin) $originHint
}

# Service principal.
$spResp = Invoke-GraphGet "$graph/servicePrincipals?`$filter=appId eq '$ClientId'&`$select=id,appId,appRoleAssignmentRequired"
$sp = if ($spResp -and $spResp.value.Count -gt 0) { $spResp.value[0] } else { $null }
Test-Check 'Service principal exists' ($null -ne $sp)
if ($sp) {
    Test-Check 'Assignment required (appRoleAssignmentRequired = true)' ([bool]$sp.appRoleAssignmentRequired)
}

Write-Host ''
if ($failures -eq 0) {
    Write-Host "All checks PASSED. Safe config:" -ForegroundColor Green
    [PSCustomObject]@{
        TenantId = $TenantId
        ClientId = $ClientId
        Audience = $audience
        ApiScope = $ApiScopeName
        AppRole  = $AppRoleValue
    } | Format-List | Out-String | Write-Host
    exit 0
}
else {
    Write-Host "$failures check(s) FAILED. Re-run Setup-EntraAuth.ps1 -TenantId $TenantId -ClientId $ClientId -FrontendOrigin <origin>[,<origin>...] -Apply to reconcile (list ALL origins in one run: the redirect URI list is replaced, not merged)." -ForegroundColor Red
    exit 1
}
