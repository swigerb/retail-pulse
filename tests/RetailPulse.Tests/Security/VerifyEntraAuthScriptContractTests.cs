using FluentAssertions;

namespace RetailPulse.Tests.Security;

/// <summary>
/// Contract tests for <c>scripts/Verify-EntraAuth.ps1</c>. The SPA signs in through <c>&lt;origin&gt;/redirect.html</c>
/// (the MSAL Browser 5 redirect bridge) and logs out to the bare origin, so the script fails when no bridge URI is
/// registered and, with <c>-FrontendOrigin</c>, checks both URIs of every origin.
///
/// The SPA redirect check block is cut out of the real script and run in PowerShell 7 under StrictMode against fake
/// app registrations (no network, no <c>az</c>, no tenant). Those tests are skipped where <c>pwsh</c> is not installed.
/// </summary>
public sealed class VerifyEntraAuthScriptContractTests
{
    internal const string AnyUriCheck = "At least one SPA redirect URI registered";
    internal const string BridgeUriCheck = "SPA redirect-bridge URI (/redirect.html) registered";

    // Replaces the real Test-Check (which writes to the host and counts failures) with one that prints "PASS|FAIL <name>".
    internal const string StatusTestCheck = """
        function Test-Check([string]$name, [bool]$ok, [string]$detail = '') {
            $status = if ($ok) { 'PASS' } else { 'FAIL' }
            "$status $name"
        }
        """;

    private const string StartMarker = "# SPA redirect URIs.";
    private const string EndMarker = "# Service principal.";
    private const string Swa = "https://swa.example";
    private const string Local = "http://localhost:5173";
    private const string NoOrigins = "@()";

    private static readonly string ScriptPath = Path.Combine(
        FindRepoRoot(), "scripts", "Verify-EntraAuth.ps1");

    private static readonly string ScriptText = File.ReadAllText(ScriptPath);

    // Verify-ProductionAuth.ps1 calls this script without -FrontendOrigin.
    [Fact]
    public void FrontendOriginParameter_IsAnOptionalStringArray_SoCallersWithoutItKeepWorking() =>
        ScriptShouldContain("[string[]]$FrontendOrigin = @()", "the origin checks must stay opt-in");

    [Fact]
    public void SpaRedirectBlock_IsDelimitedByTheMarkerCommentsTheBehaviourTestsCutOn()
    {
        string block = SpaRedirectCheckBlock();

        block.Should().Contain("'*/redirect.html'", "the baseline check looks for any registered /redirect.html URI");
        block.Should().Contain("Setup-EntraAuth.ps1 -FrontendOrigin <origin> -Apply",
            "the bridge check must tell the operator how to register the missing URI");
    }

    [Fact]
    public void FailureAdvice_TellsTheOperatorToListEveryOriginInOneRun()
    {
        ScriptShouldContain("-FrontendOrigin <origin>[,<origin>...] -Apply", "the closing advice must show the multi-origin form");
        ScriptShouldContain("list ALL origins in one run: the redirect URI list is replaced, not merged",
            "re-running Setup with one origin would otherwise drop the others");
    }

    [PwshFact]
    public async Task SpaRedirectChecks_FailWithoutThrowing_WhenTheAppHasNoSpaRedirectUris()
    {
        string noUris = SpaApp();
        CaseRow[] rows =
        [
            Check("A1", "{}", NoOrigins, Lines(Fail(AnyUriCheck), Fail(BridgeUriCheck))),
            Check("A2", /*lang=json,strict*/ """{"spa":null}""", NoOrigins, Lines(Fail(AnyUriCheck), Fail(BridgeUriCheck))),
            Check("A3", /*lang=json,strict*/ """{"spa":{}}""", NoOrigins, Lines(Fail(AnyUriCheck), Fail(BridgeUriCheck))),
            Check("A4", noUris, Origins(Swa, Local), Lines(
                Fail(AnyUriCheck), Fail(BridgeUriCheck),
                Fail(SignIn(Swa)), Fail(PostLogout(Swa)),
                Fail(SignIn(Local)), Fail(PostLogout(Local)))),
        ];

        await PwshHarness.AssertRowsAsync(Definitions(StatusTestCheck), rows);
    }

    [PwshFact]
    public async Task SpaRedirectChecks_RequireTheBridgeUri_AndBothUrisOfEveryExpectedOrigin()
    {
        string bareOnly = SpaApp(Swa, Local);
        string bareAndBridge = SpaApp(Swa, Swa + "/redirect.html", Local, Local + "/redirect.html");
        string localhostWithoutBridge = SpaApp(Swa, Swa + "/redirect.html", Local);
        CaseRow[] rows =
        [
            // Registered before the bridge existed: a SPA redirect URI is present but the sign-in URI is not.
            Check("B1", bareOnly, NoOrigins, Lines(Pass(AnyUriCheck), Fail(BridgeUriCheck))),
            Check("B2", bareOnly, Origins(Swa, Local), Lines(
                Pass(AnyUriCheck), Fail(BridgeUriCheck),
                Fail(SignIn(Swa)), Pass(PostLogout(Swa)),
                Fail(SignIn(Local)), Pass(PostLogout(Local)))),
            Check("C1", bareAndBridge, NoOrigins, Lines(Pass(AnyUriCheck), Pass(BridgeUriCheck))),
            Check("C2", bareAndBridge, Origins(Swa, Local), AllChecksPass(Swa, Local)),
            // One origin missing its bridge URI fails only that origin's sign-in check.
            Check("E1", localhostWithoutBridge, Origins(Swa, Local), Lines(
                Pass(AnyUriCheck), Pass(BridgeUriCheck),
                Pass(SignIn(Swa)), Pass(PostLogout(Swa)),
                Fail(SignIn(Local)), Pass(PostLogout(Local)))),
            // Without -FrontendOrigin the baseline only needs some bridge URI, and adds no per-origin checks.
            Check("E2", localhostWithoutBridge, NoOrigins, Lines(Pass(AnyUriCheck), Pass(BridgeUriCheck))),
        ];

        await PwshHarness.AssertRowsAsync(Definitions(StatusTestCheck), rows);
    }

    [PwshFact]
    public async Task SpaRedirectChecks_ResolveMessyFrontendOriginValuesToTheSameChecks()
    {
        string bareAndBridge = SpaApp(Swa, Swa + "/redirect.html", Local, Local + "/redirect.html");
        CaseRow[] rows =
        [
            Check("D1", bareAndBridge, $"@(' {Swa}/ ', '', $null, '{Local}', '{Swa}')", AllChecksPass(Swa, Local)),
            Check("D2", bareAndBridge, "@('', '  ', $null)", Lines(Pass(AnyUriCheck), Pass(BridgeUriCheck))),
        ];

        await PwshHarness.AssertRowsAsync(Definitions(StatusTestCheck), rows);
    }

    [PwshFact]
    public async Task BridgeCheckFailure_TellsTheOperatorWhatToRunAndWhatIsRegistered()
    {
        // Only the bridge check's outcome and detail text are printed.
        const string detailTestCheck = """
            function Test-Check([string]$name, [bool]$ok, [string]$detail = '') {
                if ($name -like '*redirect-bridge*') { "$ok $detail" }
            }
            """;
        CaseRow[] rows =
        [
            new("N1", $"Invoke-SpaChecks ('{{}}' | ConvertFrom-Json) {NoOrigins}"),
            new("N2", $"Invoke-SpaChecks ('{SpaApp(Swa, Local)}' | ConvertFrom-Json) {NoOrigins}"),
        ];

        IReadOnlyDictionary<string, string> printed = await PwshHarness.RunRowsAsync(Definitions(detailTestCheck), rows);

        string nothingRegistered = printed.GetValueOrDefault("N1", "<no row printed>");
        nothingRegistered.Should().StartWith("False (MSAL Browser 5 redirect-bridge URI <origin>/redirect.html is missing;");
        nothingRegistered.Should().Contain("Setup-EntraAuth.ps1 -FrontendOrigin <origin> -Apply with ALL origins in one run");
        nothingRegistered.Should().EndWith("registered: (none))");

        printed.GetValueOrDefault("N2", "<no row printed>").Should().EndWith(
            $"registered: {Swa}, {Local})", "the detail must list what is registered so the operator can see the gap");
    }

    /// <summary>The expected output when every check passes: the two baseline checks, then both URIs of each origin.</summary>
    internal static string AllChecksPass(params string[] origins) => Lines(
        [Pass(AnyUriCheck), Pass(BridgeUriCheck), .. origins.SelectMany(static origin => new[] { Pass(SignIn(origin)), Pass(PostLogout(origin)) })]);

    /// <summary>The real SPA redirect check block of the script, cut between its two marker comments.</summary>
    internal static string SpaRedirectCheckBlock()
    {
        int start = ScriptText.IndexOf(StartMarker, StringComparison.Ordinal);
        int end = ScriptText.IndexOf(EndMarker, StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, "the script must keep the '{0}' marker comment the behaviour tests cut on", StartMarker);
        end.Should().BeGreaterThan(start, "the '{0}' marker comment must follow the SPA redirect block", EndMarker);
        return ScriptText[start..end];
    }

    /// <summary>
    /// Harness definitions: the given <c>Test-Check</c> plus <c>Invoke-SpaChecks</c>, which runs the real check block with
    /// the script's own variable names (<c>$app</c>, <c>$FrontendOrigin</c>).
    /// </summary>
    internal static string Definitions(string testCheck) =>
        testCheck + "\nfunction Invoke-SpaChecks($app, [string[]]$FrontendOrigin) {\n" + SpaRedirectCheckBlock() + "\n}\n";

    internal static string Pass(string checkName) => "PASS " + checkName;

    internal static string Fail(string checkName) => "FAIL " + checkName;

    internal static string Lines(params string[] lines) => string.Join('|', lines);

    private static string SignIn(string origin) => $"SPA redirect URI {origin}/redirect.html registered (sign-in)";

    private static string PostLogout(string origin) => $"SPA redirect URI {origin} registered (post-logout)";

    private static string SpaApp(params string[] redirectUris) =>
        "{\"spa\":{\"redirectUris\":" + PwshHarness.Json(redirectUris) + "}}";

    private static string Origins(params string[] origins) =>
        "@(" + string.Join(", ", origins.Select(static origin => "'" + origin + "'")) + ")";

    private static CaseRow Check(string id, string appJson, string origins, string expected) =>
        new(id, $"Invoke-SpaChecks ('{appJson}' | ConvertFrom-Json) {origins}", expected);

    private static void ScriptShouldContain(string fragment, string because) =>
        ScriptText.Contains(fragment, StringComparison.Ordinal)
            .Should().BeTrue("Verify-EntraAuth.ps1 must contain <{0}>: {1}", fragment, because);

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
