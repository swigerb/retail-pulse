using System.Text.RegularExpressions;
using FluentAssertions;

namespace RetailPulse.Tests.Security;

/// <summary>
/// Static-contract tests for <c>scripts/Setup-EntraAuth.ps1</c> that lock in the safe
/// reconciliation behaviour required by the security review (Finding #1 — app hijack).
///
/// Pester is not available at a modern version on the build agents and CI does not run it, so
/// these tests read the script text and assert the security-critical invariants directly
/// (no PowerShell SDK dependency). They fail if anyone reintroduces name-based adoption, drops
/// the managed-marker / ownership / identifier-URI verification, or removes the preview
/// write-gate. The scenarios map 1:1 to the reviewer's required cases:
/// <list type="bullet">
///   <item>pre-created same-name attacker app is rejected (create-only never adopts by name)</item>
///   <item>multiple matches hard-fail rather than picking the first</item>
///   <item>an explicit client id (or app object id) is the ONLY way to adopt</item>
///   <item>a marker mismatch blocks the PATCH</item>
///   <item>preview makes no writes</item>
///   <item>a partial failure surfaces as a thrown error (no silent success)</item>
/// </list>
/// </summary>
public partial class SetupEntraAuthScriptContractTests
{
    private static readonly string ScriptPath = Path.Combine(
        FindRepoRoot(), "scripts", "Setup-EntraAuth.ps1");

    private static readonly string ScriptText = File.ReadAllText(ScriptPath);

    [GeneratedRegex(@"\[string\]\$ClientId\b")]
    private static partial Regex ClientIdParamRegex();

    [GeneratedRegex(@"\[string\]\$AppObjectId\b")]
    private static partial Regex AppObjectIdParamRegex();

    [GeneratedRegex(@"\$app\s*=\s*\$\w+\.value\[0\]")]
    private static partial Regex FirstMatchAdoptionRegex();

    [GeneratedRegex(@"tags\s*=\s*@\(\$script:ManagedTag\)")]
    private static partial Regex ManagedTagStampRegex();

    [GeneratedRegex(@"POST[\s\S]*PATCH[\s\S]*DELETE[\s\S]*-not\s+\$script:ApplyWrites[\s\S]*throw")]
    private static partial Regex PreviewWriteGateRegex();

    [GeneratedRegex(@"\$ErrorActionPreference\s*=\s*'Stop'")]
    private static partial Regex ErrorActionStopRegex();

    [GeneratedRegex(@"\bthrow\b")]
    private static partial Regex ThrowRegex();

    [GeneratedRegex(@"(?m)^function\s+Get-SpaRedirectUris\b")]
    private static partial Regex RedirectUriFunctionRegex();

    [GeneratedRegex(@"Select-Object -Unique\s*\}\s*$")]
    private static partial Regex RedirectUriFunctionEndRegex();

    [GeneratedRegex(@"\bWrite-(Host|Output|Warning|Verbose|Error|Information|Debug)\b")]
    private static partial Regex WriteCmdletRegex();

    [GeneratedRegex(@"(?m)^\$redirects = .*Get-SpaRedirectUris.*$")]
    private static partial Regex RedirectCallSiteRegex();

    [GeneratedRegex(@"(?m)^\$verifyOrigins = .+$")]
    private static partial Regex VerifyOriginsLineRegex();

    [GeneratedRegex(@"(?m)^\$verifyOriginArg = .+$")]
    private static partial Regex VerifyOriginArgLineRegex();

    [GeneratedRegex(@"(?m)^Write-Host ""Then verify with: .+$")]
    private static partial Regex VerifyHintLineRegex();

    [Fact]
    public void Script_Exists()
    {
        File.Exists(ScriptPath).Should().BeTrue("the setup script must be present for provisioning");
        ScriptText.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void ExplicitIdentifiers_AreTheOnlyWayToAdoptAnExistingApp()
    {
        // Adoption requires an operator-supplied appId or object id — declared as parameters.
        ClientIdParamRegex().IsMatch(ScriptText)
            .Should().BeTrue("-ClientId must be an explicit parameter used to adopt an existing app");
        AppObjectIdParamRegex().IsMatch(ScriptText)
            .Should().BeTrue("-AppObjectId must be an explicit parameter used to adopt an existing app");
    }

    [Fact]
    public void NameBasedFirstMatchAdoption_IsRemoved()
    {
        // The vulnerable pattern selected the first application returned by a displayName
        // filter and then mutated it. That must be gone entirely.
        ScriptText.Should().NotContain("$existing.value[0]",
            "adopting the first app returned by a displayName lookup is the hijack vector");

        // Guard against any variant that assigns the reconciliation target ($app) straight
        // from the first element of a query result.
        FirstMatchAdoptionRegex().IsMatch(ScriptText)
            .Should().BeFalse("the reconciliation target must never be a name-lookup first match");
    }

    [Fact]
    public void CreateOnlyMode_HardFailsWhenAnAppWithTheSameNameAlreadyExists()
    {
        // The display-name filter must exist ONLY to detect collisions and be followed by a
        // throw (never an adoption). This is the pre-created attacker-app case.
        string resolve = FunctionBody("Resolve-TargetApplication");

        resolve.Should().Contain("displayName eq",
            "create-only mode looks up the name to detect a collision");
        resolve.Should().Contain("NOT adopt an app by display name",
            "a same-name application must cause a hard failure, not adoption");
    }

    [Fact]
    public void AmbiguousMatches_HardFail_RatherThanGuessing()
    {
        string resolve = FunctionBody("Resolve-TargetApplication");
        resolve.Should().Contain("Count -gt 1", "more than one match must hard-fail");
        ThrowCount(resolve).Should().BeGreaterThanOrEqualTo(3,
            "no-match, ambiguous-match, and same-name collisions must each throw");
    }

    [Fact]
    public void Adoption_VerifiesOwnershipMarkerAndIdentifierUri_BeforeAnyMutation()
    {
        string guard = FunctionBody("Assert-SafeToAdopt");

        // (1) ownership — caller must be a registered owner.
        guard.Should().Contain("Test-AppOwnedByCaller", "adoption must confirm caller ownership");
        guard.Should().Contain("not a registered owner");

        // (2) identifier URI — never repoint another app's api:// URI.
        guard.Should().Contain("identifierUris", "adoption must verify the identifier URI matches");

        // (3) marker tag — must carry the managed marker unless explicitly overridden.
        guard.Should().Contain("ManagedTag", "adoption must verify the managed marker tag");
        guard.Should().Contain("AllowUnmarkedAdoption",
            "adopting an unmarked app must require an explicit override switch");

        // The safety gate runs before the resolver returns any explicitly-targeted app.
        string resolve = FunctionBody("Resolve-TargetApplication");
        resolve.Should().Contain("Assert-SafeToAdopt",
            "every explicit-adoption path must run the safety gate before returning the app");

        // Ownership helper actually queries the owners collection.
        FunctionBody("Test-AppOwnedByCaller").Should().Contain("/owners");
    }

    [Fact]
    public void NewlyCreatedApps_AreStampedWithTheManagedMarkerTag()
    {
        // The create body must set tags containing the managed marker so future reconciles can
        // recognise (and safely adopt) the tool's own app.
        ManagedTagStampRegex().IsMatch(ScriptText)
            .Should().BeTrue("created apps must be tagged with the managed marker");
    }

    [Fact]
    public void PreviewMode_MakesNoWrites_ViaCentralGate()
    {
        // A single choke point rejects every mutating verb unless -Apply was supplied, so
        // preview can never write even if a future guard is forgotten.
        string invokeGraph = FunctionBody("Invoke-Graph");
        invokeGraph.Should().Contain("script:ApplyWrites", "the write gate must consult the apply flag");
        PreviewWriteGateRegex().IsMatch(invokeGraph)
            .Should().BeTrue("every write verb must be blocked in preview mode");
    }

    [Fact]
    public void PreviewPlaceholders_DoNotAssignToValidatedParameterVariables()
    {
        ScriptText.Should().NotContain("$appObjectId = if",
            "PowerShell variables are case-insensitive, so assigning a preview placeholder to the validated -AppObjectId parameter fails before preview completes");
        ScriptText.Should().NotContain("$clientId = if",
            "PowerShell variables are case-insensitive, so assigning a preview placeholder to the validated -ClientId parameter fails before preview completes");
        ScriptText.Should().Contain("$resolvedAppObjectId");
        ScriptText.Should().Contain("$resolvedClientId");
    }

    [Fact]
    public void RoleAssignment_UsesSupportedUserRelationship()
    {
        ScriptText.Should().Contain("/appRoleAssignments");
        ScriptText.Should().Contain("resourceId -eq $sp.id");
        ScriptText.Should().NotContain("$graph/servicePrincipals/$($sp.id)/appRoleAssignedTo",
            "filtered appRoleAssignedTo reads are rejected in managed external tenants");
    }

    [Fact]
    public void RedirectReconciliation_UsesArrayForEmptyAndSingleResults()
    {
        ScriptText.Should().Contain("$missing = @($redirects | Where-Object",
            "StrictMode does not expose Count on null, so an idempotent rerun with no missing redirects must retain an empty array");
    }

    [Fact]
    public void PartialFailure_SurfacesAsAThrownError_NotSilentSuccess()
    {
        // Stop-on-error plus an explicit non-zero-exit throw means a failed Graph call aborts
        // the run instead of continuing to mutate or reporting success.
        ErrorActionStopRegex().IsMatch(ScriptText).Should().BeTrue();
        string invokeGraph = FunctionBody("Invoke-Graph");
        invokeGraph.Should().Contain("LASTEXITCODE -ne 0");
        invokeGraph.Should().Contain("throw");
    }

    // The MSAL Browser 5 SPA signs in through <origin>/redirect.html and signs out to the bare <origin>, so every origin
    // needs both URIs registered. The expansion is one pure function. The static tests pin the names other code depends
    // on; the [PwshFact] tests cut the real function text out of the script and run it in a throw-away PowerShell 7
    // harness (no network, no az, no tenant) and are skipped where pwsh is not installed.

    [Fact]
    public void RedirectUriHelper_IsDeclaredOnceBeforeItsCallSite()
    {
        RedirectUriFunctionRegex().Count(ScriptText).Should().Be(1,
            "the expansion must live in exactly one function, so the behaviour tests run the code the script runs");
        RedirectCallSiteRegex().Count(ScriptText).Should().Be(1, "exactly one call site feeds the reconciliation");

        ScriptLine(RedirectCallSiteRegex(), "the call site of Get-SpaRedirectUris").Should().Be(
            "$redirects = @(Get-SpaRedirectUris -Uri @($FrontendOrigin + $RedirectUri))",
            "the array wrapper keeps Count readable under StrictMode and both parameters must feed the helper");
        RedirectCallSiteRegex().Match(ScriptText).Index.Should().BeGreaterThan(
            RedirectUriFunctionRegex().Match(ScriptText).Index,
            "PowerShell can only call a function that is declared above the call");
    }

    [Fact]
    public void RedirectUriHelper_IsPure_AndItsExtractedBodyEndsAtTheRealClosingBrace()
    {
        string body = FunctionBody("Get-SpaRedirectUris");

        body.Should().NotContain("$script:", "the helper must not read or write script state");
        body.Should().NotContain("$global:", "the helper must not read or write global state");
        WriteCmdletRegex().IsMatch(body).Should().BeFalse("the helper must only return the URIs, never write to a stream");
        RedirectUriFunctionEndRegex().IsMatch(body).Should().BeTrue(
            "the naive brace matcher must close on the real end of the function, whose last statement returns the unique URIs");
    }

    [Fact]
    public void Help_ExplainsReplaceSemantics_AndTheBridgeUriRegisteredForEveryOrigin()
    {
        int helpEnd = ScriptText.IndexOf("#>", StringComparison.Ordinal);
        helpEnd.Should().BeGreaterThan(0, "the script must keep its comment-based help block");
        string help = ScriptText[..helpEnd];

        TextShouldContain(help, "REPLACE SEMANTICS", "an origin left out of a run is dropped from the registration, and operators must be told");
        TextShouldContain(help, "<origin>/redirect.html", "the help must name the sign-in URI the MSAL Browser 5 SPA needs");
    }

    [Fact]
    public void RedirectReconciliation_SendsTheWholeDesiredList_BecauseGraphReplacesTheStoredList()
    {
        TextShouldContain(ScriptText, "spa = @{ redirectUris = @($redirects) }",
            "sending only the missing URIs would drop every other registered origin");
        TextShouldContain(ScriptText, "web = @{ redirectUris = @($redirects) }",
            "the Web platform list is replaced the same way");
    }

    [PwshFact]
    public async Task RedirectUriHelper_ExpandsEveryOrigin_ToItsBareUriAndItsBridgeUri()
    {
        string a = PwshHarness.Json("https://a.example", "https://a.example/redirect.html");
        string localhost = PwshHarness.Json("http://localhost:5173", "http://localhost:5173/redirect.html");
        string both = PwshHarness.Json(
            "https://a.example", "https://a.example/redirect.html", "http://localhost:5173", "http://localhost:5173/redirect.html");
        const string nothing = "[]";
        CaseRow[] rows =
        [
            Expand("T01", "-Uri @()", nothing),
            Expand("T01b", "", nothing),
            Expand("T02", "-Uri @('', $null, '   ', '\t')", nothing),
            Expand("T03", "-Uri @('https://a.example')", a),
            Expand("T04", "-Uri @('https://a.example/')", a),
            Expand("T05", "-Uri @('https://a.example', 'https://a.example/')", a),
            Expand("T06", "-Uri @('https://a.example/redirect.html')", a),
            Expand("T07", "-Uri @('https://a.example/REDIRECT.html')", a),
            Expand("T08", "-Uri @('http://localhost:5173')", localhost),
            Expand("T09", "-Uri @(' https://a.example ', '', $null, '   ')", a),
            Expand("T10", "-Uri @('https://a.example', 'http://localhost:5173')", both),
            // Inputs that reduce to nothing, and spellings of the bridge URI that must never be doubled.
            Expand("E01", "-Uri @('/redirect.html')", nothing),
            Expand("E02", "-Uri @('/')", nothing),
            Expand("E03", "-Uri @('https://a.example/redirect.html/')", a),
            Expand("E04", "-Uri @('https://a.example//redirect.html')", a),
            Expand("E08", "-Uri @('https://a.example/Redirect.HTML')", a),
            Expand("E10", "-Uri @('https://a.example', 'https://a.example/redirect.html')", a),
        ];

        await PwshHarness.AssertRowsAsync(HelperDefinition(), rows);
    }

    [PwshFact]
    public async Task RedirectUriCallSite_YieldsAnArrayUnderStrictMode_ForEveryParameterCombination()
    {
        string callSite = ScriptLine(RedirectCallSiteRegex(), "the call site of Get-SpaRedirectUris");
        string pair = PwshHarness.Json("https://a.example", "https://a.example/redirect.html");
        string four = PwshHarness.Json(
            "https://a.example", "https://a.example/redirect.html", "http://localhost:5173", "http://localhost:5173/redirect.html");
        CaseRow[] rows =
        [
            // Nothing to register: the helper returns nothing, and the call site must still give a countable array.
            Reconcile("C01", "@()", "@()", callSite, "Count=0 Items=[]"),
            Reconcile("C02", "@('', '  ')", "@()", callSite, "Count=0 Items=[]"),
            Reconcile("C03", "@($null)", "@()", callSite, "Count=0 Items=[]"),
            Reconcile("C04", "@('https://a.example')", "@()", callSite, $"Count=2 Items={pair}"),
            Reconcile("C05", "@('https://a.example')", "@('http://localhost:5173')", callSite, $"Count=4 Items={four}"),
            Reconcile("C06", "@('https://a.example', 'http://localhost:5173')", "@()", callSite, $"Count=4 Items={four}"),
            Reconcile("C07", "@('https://a.example')", "@('https://a.example')", callSite, $"Count=2 Items={pair}"),
        ];

        await PwshHarness.AssertRowsAsync(HelperDefinition(), rows);
    }

    [PwshFact]
    public async Task FinalVerifyHint_ListsOnlyTheOrigins_NeverTheBridgeUris()
    {
        string hintScript = string.Join('\n',
            ScriptLine(RedirectCallSiteRegex(), "the call site of Get-SpaRedirectUris"),
            ScriptLine(VerifyOriginsLineRegex(), "the origin filter of the closing Verify-EntraAuth hint"),
            ScriptLine(VerifyOriginArgLineRegex(), "the origin argument of the closing Verify-EntraAuth hint"),
            ScriptLine(VerifyHintLineRegex(), "the closing Verify-EntraAuth hint"));
        CaseRow[] rows =
        [
            Hint("H01", "@('https://a.example')", "@('http://localhost:5173')", hintScript, "https://a.example,http://localhost:5173"),
            Hint("H02", "@()", "@()", hintScript, "<origin>[,<origin>...]"),
            Hint("H03", "@('https://a.example/redirect.html')", "@('http://localhost:5173/')", hintScript, "https://a.example,http://localhost:5173"),
        ];

        await PwshHarness.AssertRowsAsync(HelperDefinition(), rows);
    }

    [PwshFact]
    public async Task RegisteredUris_SatisfyEveryVerifyEntraAuthCheck_ForTheOriginsInTheFinalHint()
    {
        // Setup registers what the real call site yields; Verify then checks the origins the closing hint names.
        string setupSteps = string.Join('\n',
            ScriptLine(RedirectCallSiteRegex(), "the call site of Get-SpaRedirectUris"),
            ScriptLine(VerifyOriginsLineRegex(), "the origin filter of the closing Verify-EntraAuth hint"),
            ScriptLine(VerifyOriginArgLineRegex(), "the origin argument of the closing Verify-EntraAuth hint"));
        string expected = VerifyEntraAuthScriptContractTests.AllChecksPass("https://swa.example", "http://localhost:5173");
        CaseRow[] rows =
        [
            RegisterThenVerify("X1", "@('https://swa.example')", "@('http://localhost:5173')", setupSteps, expected),
            RegisterThenVerify("X2", "@('https://swa.example/redirect.html')", "@('http://localhost:5173/')", setupSteps, expected),
        ];

        await PwshHarness.AssertRowsAsync(
            HelperDefinition() + VerifyEntraAuthScriptContractTests.Definitions(VerifyEntraAuthScriptContractTests.StatusTestCheck),
            rows);
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Extracts the full text of a PowerShell <c>function &lt;name&gt; { ... }</c> body by
    /// brace-matching from its declaration. Keeps the contract tests self-contained without a
    /// PowerShell parser dependency.
    /// </summary>
    private static string FunctionBody(string name)
    {
        Match decl = Regex.Match(ScriptText, $@"function\s+{Regex.Escape(name)}\b");
        decl.Success.Should().BeTrue($"the script must declare function '{name}'");

        int open = ScriptText.IndexOf('{', decl.Index);
        open.Should().BeGreaterThan(-1, $"function '{name}' must have a body");

        int depth = 0;
        for (int i = open; i < ScriptText.Length; i++)
        {
            char c = ScriptText[i];
            if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return ScriptText.Substring(open, i - open + 1);
                }
            }
        }

        throw new InvalidOperationException($"Unbalanced braces while extracting function '{name}'.");
    }

    private static int ThrowCount(string body) => ThrowRegex().Count(body);

    private static string HelperDefinition() => "function Get-SpaRedirectUris " + FunctionBody("Get-SpaRedirectUris") + "\n";

    private static string ScriptLine(Regex pattern, string what)
    {
        Match match = pattern.Match(ScriptText);
        match.Success.Should().BeTrue("the script must contain {0}", what);
        return match.Value.TrimEnd('\r');
    }

    private static void TextShouldContain(string text, string fragment, string because) =>
        text.Contains(fragment, StringComparison.Ordinal)
            .Should().BeTrue("Setup-EntraAuth.ps1 must contain <{0}>: {1}", fragment, because);

    private static CaseRow Expand(string id, string uriArgument, string expectedJson) =>
        new(id, $"ConvertTo-Json -InputObject @(Get-SpaRedirectUris {uriArgument}) -Compress", expectedJson);

    /// <summary>The script's two typed parameters, as PowerShell literals.</summary>
    private static string Parameters(string frontendOrigin, string redirectUri) =>
        $"[string[]]$FrontendOrigin = {frontendOrigin}\n[string[]]$RedirectUri = {redirectUri}\n";

    private static CaseRow Reconcile(string id, string frontendOrigin, string redirectUri, string callSite, string expected) =>
        new(id,
            Parameters(frontendOrigin, redirectUri) + callSite
            + "\n'Count=' + $redirects.Count + ' Items=' + (ConvertTo-Json -InputObject @($redirects) -Compress)",
            expected);

    // The script prints the hint through Write-Host, so a local stub turns that line into the row's output.
    private static CaseRow Hint(string id, string frontendOrigin, string redirectUri, string hintScript, string expectedOrigins) =>
        new(id,
            "function Write-Host($Object, $ForegroundColor) { $Object }\n$TenantId = 'tenant-id'\n$resolvedClientId = 'client-id'\n"
            + Parameters(frontendOrigin, redirectUri) + hintScript,
            "Then verify with: ./scripts/Verify-EntraAuth.ps1 -TenantId tenant-id -ClientId client-id -FrontendOrigin " + expectedOrigins);

    private static CaseRow RegisterThenVerify(string id, string frontendOrigin, string redirectUri, string setupSteps, string expected) =>
        new(id,
            Parameters(frontendOrigin, redirectUri) + setupSteps
            + "\n$app = [pscustomobject]@{ spa = [pscustomobject]@{ redirectUris = @($redirects) } }"
            + "\nInvoke-SpaChecks $app @($verifyOriginArg -split ',')",
            expected);

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "RetailPulse.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate repo root (RetailPulse.slnx) from test base directory.");
    }
}
