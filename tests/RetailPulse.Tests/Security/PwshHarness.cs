using System.Diagnostics;
using System.Text;
using FluentAssertions;
using Xunit.Sdk;

namespace RetailPulse.Tests.Security;

/// <summary>One harness case: a PowerShell body, and the single line of text it must print.</summary>
internal sealed record CaseRow(string Id, string Body, string Expected = "");

internal readonly record struct PwshResult(int ExitCode, string StdOut, string StdErr);

/// <summary>
/// Runs small PowerShell 7 harnesses for the Entra script contract tests. Each run gets its own temp directory
/// (deleted afterwards), touches no network, no <c>az</c> and no tenant, and is killed after a timeout.
/// </summary>
internal static class PwshHarness
{
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromSeconds(90);

    // Same strictness as the real scripts. Every case runs in its own try/catch and prints one TAB-separated row, so
    // a failing case cannot hide the others and an unexpected PowerShell error becomes data instead of a dead harness.
    private const string Preamble = """
        Set-StrictMode -Version Latest
        $ErrorActionPreference = 'Stop'
        function Invoke-Case([string]$Id, [scriptblock]$Body) {
            try { $out = @(& $Body *>&1) -join '|' }
            catch { $out = 'THREW: ' + $_.Exception.Message }
            "$Id`t" + ($out -replace '\s*\r?\n\s*', ' / ')
        }

        """;

    public static bool IsAvailable()
    {
        string executable = OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh";
        return (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, executable)));
    }

    /// <summary>A JSON string array exactly as <c>ConvertTo-Json -Compress</c> prints it for plain URIs.</summary>
    public static string Json(params string[] items) =>
        "[" + string.Join(",", items.Select(static item => "\"" + item + "\"")) + "]";

    /// <summary>Runs every row and asserts that its printed line equals the expected text, reporting all mismatches at once.</summary>
    public static async Task AssertRowsAsync(string definitions, IReadOnlyList<CaseRow> rows)
    {
        IReadOnlyDictionary<string, string> actual = await RunRowsAsync(definitions, rows);

        List<string> mismatches = [];
        foreach (CaseRow row in rows)
        {
            if (!actual.TryGetValue(row.Id, out string? printed))
            {
                mismatches.Add($"{row.Id}: the harness printed no row");
            }
            else if (printed != row.Expected)
            {
                mismatches.Add($"{row.Id}: expected <{row.Expected}> but got <{printed}>");
            }
        }

        mismatches.Should().BeEmpty("every harness row must print exactly the contract output");
    }

    /// <summary>Runs every row (after the shared <paramref name="definitions"/>) and returns the printed line per row id.</summary>
    public static async Task<IReadOnlyDictionary<string, string>> RunRowsAsync(string definitions, IReadOnlyList<CaseRow> rows)
    {
        string script = Preamble + definitions + "\n"
            + string.Concat(rows.Select(static row => "Invoke-Case '" + row.Id + "' {\n" + row.Body + "\n}\n"));
        PwshResult result = await RunAsync(script);

        result.ExitCode.Should().Be(0, "the harness script must run to the end. {0}", Describe(result));
        result.StdErr.Should().BeEmpty("the harness must not write to stderr. {0}", Describe(result));

        Dictionary<string, string> printed = [];
        foreach (string line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            int tab = line.IndexOf('\t');
            tab.Should().BeGreaterThan(0, "every stdout line must be an '<id>, TAB, <text>' row. {0}", Describe(result));
            printed[line[..tab]] = line[(tab + 1)..];
        }

        return printed;
    }

    public static async Task<PwshResult> RunAsync(string script)
    {
        string temp = Path.Combine(Path.GetTempPath(), "rp-pwsh-harness-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            string path = Path.Combine(temp, "harness.ps1");
            await File.WriteAllTextAsync(path, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var psi = new ProcessStartInfo("pwsh")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WorkingDirectory = temp,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(path);

            using Process process = Process.Start(psi) ?? throw new XunitException("pwsh could not be started.");
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(ProcessTimeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw new XunitException($"The pwsh harness did not finish within {ProcessTimeout.TotalSeconds:0}s and was killed.");
            }

            return new PwshResult(process.ExitCode, Normalize(await stdout), Normalize(await stderr));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string Describe(PwshResult result) =>
        $"exit code {result.ExitCode}; stdout: <{result.StdOut}>; stderr: <{result.StdErr}>";
}

/// <summary>A <c>[Fact]</c> that is reported as skipped, never failed, where PowerShell 7 is not installed.</summary>
public sealed class PwshFactAttribute : FactAttribute
{
    public PwshFactAttribute()
    {
        if (!PwshHarness.IsAvailable())
        {
            Skip = "PowerShell 7 (pwsh) is not on PATH, so the script behaviour harness cannot run.";
        }
    }
}
