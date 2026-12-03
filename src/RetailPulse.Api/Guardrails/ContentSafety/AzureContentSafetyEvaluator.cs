using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure;
using Azure.AI.ContentSafety;
using Azure.Identity;
using Polly.CircuitBreaker;
using Polly.Timeout;
using RetailPulse.Api.Middleware;
using RetailPulse.Contracts.Guardrails;

namespace RetailPulse.Api.Guardrails.ContentSafety;

/// <summary>
/// Second-layer evaluator that calls Azure AI Content Safety through the
/// resilience pipeline. Text moderation uses the SDK's typed
/// <see cref="ContentSafetyClient"/>; Prompt Shields (jailbreak +
/// indirect-injection) use the shared <see cref="HttpClient"/> so the same
/// timeout + circuit breaker guard both paths.
/// </summary>
/// <remarks>
/// Authentication is <see cref="DefaultAzureCredential"/>-based.
/// The evaluator resolves the current
/// <see cref="ContentSafetyConfig"/> on every call from the DI-registered
/// <see cref="GuardrailsConfig"/> so runtime toggles (fail policy, thresholds,
/// stage enable flags) take effect without a restart.
/// </remarks>
internal sealed class AzureContentSafetyEvaluator : IContentSafetyEvaluator
{
    private readonly ContentSafetyClient _client;
    private readonly HttpClient _http;
    private readonly ContentSafetyTokenProvider _tokens;
    private readonly GuardrailsConfig _guardrails;
    private readonly ILogger<AzureContentSafetyEvaluator> _logger;

    // Prompt Shield surface — the 1.0.0 SDK does not expose a strongly typed
    // model for text:shieldPrompt yet, so this call is issued through the
    // resilience-instrumented HttpClient. The api-version tracks the Azure
    // Content Safety GA line and matches the version used by AnalyzeText.
    private const string _promptShieldPath =
        "/contentsafety/text:shieldPrompt?api-version=2024-09-01";

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public AzureContentSafetyEvaluator(
        ContentSafetyClient client,
        HttpClient http,
        ContentSafetyTokenProvider tokens,
        GuardrailsConfig guardrails,
        ILogger<AzureContentSafetyEvaluator> logger)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(guardrails);
        ArgumentNullException.ThrowIfNull(logger);
        _client = client;
        _http = http;
        _tokens = tokens;
        _guardrails = guardrails;
        _logger = logger;
    }

    public async Task<ContentSafetyResult> EvaluateAsync(
        string text,
        ContentSafetyStage stage,
        ContentSafetyEvaluationContext context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return ContentSafetyResult.Passed;
        }

        ContentSafetyConfig config = _guardrails.ContentSafety; using Activity? activity = AgentTelemetry.Source.StartActivity(
            SpanName(stage),
            ActivityKind.Client);
        activity?.SetTag("guardrails.contentsafety.stage", stage.ToString());

        long startTicks = Stopwatch.GetTimestamp();
        string operation = "Token";
        List<ContentSafetyCategoryHit> hits = [];
        bool jailbreak = false;
        bool indirect = false;
        string? correlation = null;

        // Acquire the managed-identity bearer on its own budget, separate from the
        // scan timeout. The first token fetch after start is unprimed and must
        // reach AAD/IMDS, which routinely takes seconds; folding that into the
        // per-scan timeout is what made the very first cold-start scans fail open.
        // Priming the shared credential here also warms the SDK moderation path,
        // which fetches its token through the same credential singleton, so its
        // own fetch is a cache hit and stays out of the scan budget.
        string bearer;
        try
        {
            bearer = await AcquireBearerAsync(config, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            return ReportUnavailable(ContentSafetyFailureReason.Timeout, ex);
        }
        catch (AuthenticationFailedException ex)
        {
            return ReportUnavailable(ContentSafetyFailureReason.Authentication, ex);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(200, config.TimeoutMs)));

        try
        {
            if (context.CheckPromptShield && config.PromptShieldsEnabled)
            {
                operation = "PromptShield";
                foreach (string segment in SegmentForAnalysis(text))
                {
                    PromptShieldResult shield = await CallPromptShieldAsync(segment, stage, bearer, cts.Token).ConfigureAwait(false);
                    jailbreak |= shield.UserPromptAttackDetected;
                    indirect |= shield.DocumentAttackDetected;
                    correlation ??= shield.CorrelationId;
                }
            }

            // Azure Content Safety rejects any single AnalyzeText request over 10,000
            // characters with a 400. Sending the whole text meant the largest tool
            // results — a twelve-brand portfolio payload is ~14,000 characters — threw,
            // the tool invocation failed, and the caller silently lost every brand. The
            // curated portfolio-ranking prompt could therefore never draw its chart, and
            // the failure looked like a charting bug rather than a guardrail one.
            //
            // Scanning a truncated prefix would have been a hole in the guardrail, so the
            // text is segmented and every segment is analysed. Severity is the maximum
            // across segments: any segment tripping a category trips the whole text.
            Dictionary<string, int> maxByCategory = [with(StringComparer.OrdinalIgnoreCase)];

            foreach (string segment in SegmentForAnalysis(text))
            {
                operation = "AnalyzeText";
                AnalyzeTextResult analysis = await _client.AnalyzeTextAsync(
                    new AnalyzeTextOptions(segment),
                    cts.Token).ConfigureAwait(false);

                foreach (TextCategoriesAnalysis categoryAnalysis in analysis.CategoriesAnalysis)
                {
                    int severity = categoryAnalysis.Severity ?? 0;
                    if (severity <= 0) continue;

                    string category = categoryAnalysis.Category.ToString();
                    maxByCategory[category] = maxByCategory.TryGetValue(category, out int existing)
                        ? Math.Max(existing, severity)
                        : severity;
                }
            }

            foreach ((string category, int severity) in maxByCategory)
            {
                hits.Add(new ContentSafetyCategoryHit(category, severity));
            }

            ContentSafetyResult result = Decide(config, hits, jailbreak, indirect, startTicks, correlation);
            AnnotateActivity(activity, result);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Caller cancelled — propagate.
            throw;
        }
        catch (OperationCanceledException ex)
        {
            return ReportUnavailable(ContentSafetyFailureReason.Timeout, ex);
        }
        catch (AuthenticationFailedException ex)
        {
            // The SDK moderation path fetches its token through the same
            // credential; a rejection here is an auth failure, not a transient
            // outage, and retrying it would be pointless.
            return ReportUnavailable(ContentSafetyFailureReason.Authentication, ex);
        }
        catch (RequestFailedException ex) when (IsAuthFailure(ex))
        {
            return ReportUnavailable(ContentSafetyFailureReason.Authentication, ex);
        }
        catch (RequestFailedException ex) when (ex.Status == 400)
        {
            return ReportUnavailable(ContentSafetyFailureReason.RequestRejected, ex);
        }
        catch (RequestFailedException ex) when (IsServiceUnavailable(ex))
        {
            return ReportUnavailable(ContentSafetyFailureReason.Transport, ex);
        }
        catch (BrokenCircuitException ex)
        {
            // Polly opened the breaker — every call is short-circuited until
            // the sampling window recovers. We translate this to
            // ServiceUnavailable so the middleware's fail-open / fail-closed
            // policy decides the request outcome and the audit row is written.
            return ReportUnavailable(ContentSafetyFailureReason.CircuitOpen, ex);
        }
        catch (TimeoutRejectedException ex)
        {
            return ReportUnavailable(ContentSafetyFailureReason.Timeout, ex);
        }
        catch (HttpRequestException ex) when (IsAuthStatus(ex.StatusCode))
        {
            return ReportUnavailable(ContentSafetyFailureReason.Authentication, ex);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
        {
            return ReportUnavailable(ContentSafetyFailureReason.RequestRejected, ex);
        }
        catch (HttpRequestException ex)
        {
            return ReportUnavailable(ContentSafetyFailureReason.Transport, ex);
        }

        ContentSafetyResult ReportUnavailable(ContentSafetyFailureReason reason, Exception exception)
        {
            int? status = exception switch
            {
                RequestFailedException requestFailed => requestFailed.Status,
                HttpRequestException { StatusCode: { } code } => (int)code,
                _ => null,
            };
            // Exception messages (especially SDK failures) can contain response bodies.
            _logger.LogWarning(
                "Content Safety unavailable at {Stage}: Operation={Operation}, FailureReason={FailureReason}, " +
                "ExceptionType={ExceptionType}, CauseType={CauseType}, Status={Status}, " +
                "HttpRequestError={HttpRequestError}, SocketError={SocketError}, " +
                "ElapsedMs={ElapsedMs}, ScanTimeoutMs={ScanTimeoutMs}, TokenTimeoutMs={TokenTimeoutMs}.",
                stage, operation, reason, exception.GetType().Name, exception.GetBaseException().GetType().Name, status,
                (exception as HttpRequestException)?.HttpRequestError,
                (exception.GetBaseException() as SocketException)?.SocketErrorCode,
                (int)Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds,
                Math.Max(200, config.TimeoutMs), Math.Max(200, config.TokenTimeoutMs));
            if (jailbreak || indirect)
            {
                // A later dependency failure must not turn an already confirmed attack into a fail-open pass.
                ContentSafetyResult blocked = Decide(config, hits, jailbreak, indirect, startTicks, correlation);
                AnnotateActivity(activity, blocked);
                return blocked;
            }
            return Unavailable(activity, reason, startTicks);
        }
    }

    /// <summary>
    /// Acquires the managed-identity bearer under a budget that is independent of
    /// the scan timeout, so a slow first-token fetch cannot consume the moderation
    /// call's time.
    /// </summary>
    private async Task<string> AcquireBearerAsync(ContentSafetyConfig config, CancellationToken cancellationToken)
    {
        using var tokenCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        tokenCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(200, config.TokenTimeoutMs)));
        return await _tokens.GetBearerAsync(tokenCts.Token).ConfigureAwait(false);
    }

    private static ContentSafetyResult Unavailable(Activity? activity, ContentSafetyFailureReason reason, long startTicks)
    {
        activity?.SetTag("guardrails.contentsafety.decision", ContentSafetyDecision.ServiceUnavailable.ToString());
        activity?.SetTag("guardrails.contentsafety.failure_reason", reason.ToString());
        switch (reason)
        {
            case ContentSafetyFailureReason.Timeout:
                activity?.SetTag("guardrails.contentsafety.timeout", true);
                break;
            case ContentSafetyFailureReason.Authentication:
                activity?.SetTag("guardrails.contentsafety.auth_error", true);
                break;
            case ContentSafetyFailureReason.Transport:
                activity?.SetTag("guardrails.contentsafety.transport_error", true);
                break;
            case ContentSafetyFailureReason.CircuitOpen:
                activity?.SetTag("guardrails.contentsafety.breaker_open", true);
                break;
            case ContentSafetyFailureReason.RequestRejected:
                break;
            default:
                break;
        }

        return WithLatency(ContentSafetyResult.Unavailable(reason), startTicks);
    }

    private static ContentSafetyResult Decide(
        ContentSafetyConfig config,
        List<ContentSafetyCategoryHit> hits,
        bool jailbreak,
        bool indirect,
        long startTicks,
        string? correlation)
    {
        TimeSpan latency = Stopwatch.GetElapsedTime(startTicks);

        if (jailbreak || indirect)
        {
            return new ContentSafetyResult(
                ContentSafetyDecision.Blocked,
                hits,
                jailbreak,
                indirect,
                latency,
                correlation,
                PrimaryCategory: jailbreak
                    ? ContentSafetyDetectionTypes.PromptShield
                    : ContentSafetyDetectionTypes.IndirectInjection);
        }

        ContentSafetyCategoryHit? overThreshold = null;
        foreach (ContentSafetyCategoryHit hit in hits)
        {
            int threshold = config.Thresholds.Resolve(hit.Category);
            if (hit.Severity >= threshold)
            {
                overThreshold = hit;
                break;
            }
        }

        if (overThreshold is not null)
        {
            return new ContentSafetyResult(
                ContentSafetyDecision.Blocked,
                hits,
                jailbreak,
                indirect,
                latency,
                correlation,
                PrimaryCategory: ContentSafetyDetectionTypes.ForCategory(overThreshold.Category));
        }

        ContentSafetyDecision decision = hits.Count > 0
            ? ContentSafetyDecision.Flagged
            : ContentSafetyDecision.Passed;

        return new ContentSafetyResult(
            decision,
            hits,
            jailbreak,
            indirect,
            latency,
            correlation);
    }

    private async Task<PromptShieldResult> CallPromptShieldAsync(
        string text,
        ContentSafetyStage stage,
        string bearer,
        CancellationToken ct)
    {
        // Input is the user speaking, so it is submitted as a user prompt and
        // jailbreak detection applies. Retrieved knowledge and tool results are
        // data the model is about to read, so they are submitted as documents
        // and indirect-injection detection applies. Submitting a tool result as
        // a user prompt would look for the wrong attack entirely.
        PromptShieldRequest body = stage is ContentSafetyStage.RetrievedKnowledge or ContentSafetyStage.ToolResult
            ? new PromptShieldRequest(UserPrompt: null, Documents: [text])
            : new PromptShieldRequest(UserPrompt: text, Documents: null);

        using HttpContent content = JsonContent.Create(body, options: _jsonOptions);
        using HttpRequestMessage request = new(HttpMethod.Post, _promptShieldPath) { Content = content };
        // Managed-identity bearer, matching Bicep's disableLocalAuth=true. The
        // token is pre-acquired on a separate budget by the caller so this path
        // never pays an AAD login round-trip inside the scan timeout.
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using HttpResponseMessage response = await _http.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        response.EnsureSuccessStatusCode();
        PromptShieldResponse? parsed = await response.Content
            .ReadFromJsonAsync<PromptShieldResponse>(_jsonOptions, ct)
            .ConfigureAwait(false);

        string? correlationId = response.Headers.TryGetValues("apim-request-id", out IEnumerable<string>? apimIds)
            ? apimIds.FirstOrDefault()
            : response.Headers.TryGetValues("x-ms-request-id", out IEnumerable<string>? reqIds)
                ? reqIds.FirstOrDefault()
                : null;

        return new PromptShieldResult(
            UserPromptAttackDetected: parsed?.UserPromptAnalysis?.AttackDetected ?? false,
            DocumentAttackDetected: (parsed?.DocumentsAnalysis ?? []).Any(d => d.AttackDetected),
            CorrelationId: correlationId);
    }

    private static void AnnotateActivity(Activity? activity, ContentSafetyResult result)
    {
        if (activity is null) return;

        activity.SetTag("guardrails.contentsafety.decision", result.Decision.ToString());
        activity.SetTag("guardrails.contentsafety.latency_ms", (int)result.Latency.TotalMilliseconds);
        activity.SetTag("guardrails.contentsafety.prompt_shield.jailbreak", result.PromptShieldJailbreakDetected);
        activity.SetTag("guardrails.contentsafety.prompt_shield.indirect", result.PromptShieldIndirectInjectionDetected);
        foreach (ContentSafetyCategoryHit hit in result.Categories)
        {
            activity.SetTag($"guardrails.contentsafety.category.{hit.Category.ToLowerInvariant()}", hit.Severity);
        }
    }

    private static ContentSafetyResult WithLatency(ContentSafetyResult template, long startTicks) =>
        template with { Latency = Stopwatch.GetElapsedTime(startTicks) };

    /// <summary>
    /// Splits text into overlapping segments below both Content Safety text API limits.
    /// </summary>
    /// <remarks>
    /// The service rejects any single request over 10,000 characters with a 400, and the
    /// exception propagated out of the tool-invocation path — so an oversized tool result
    /// did not merely skip scanning, it destroyed the result. A twelve-brand portfolio
    /// payload (~14,000 characters) failed every time.
    ///
    /// Every segment is analysed rather than a truncated prefix, because scanning only the
    /// first 10,000 characters would leave the remainder unscanned — a hole in the
    /// guardrail rather than a fix for it. Segments overlap slightly so content straddling
    /// a boundary is still seen whole by at least one call.
    /// </remarks>
    internal static IEnumerable<string> SegmentForAnalysis(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= _maxAnalyzeChars)
        {
            yield return text;
            yield break;
        }

        int start = 0;
        while (start < text.Length)
        {
            int length = Math.Min(_maxAnalyzeChars, text.Length - start);
            if (start + length < text.Length
                && char.IsHighSurrogate(text[start + length - 1])
                && char.IsLowSurrogate(text[start + length]))
            {
                length--;
            }
            yield return text.Substring(start, length);

            if (start + length >= text.Length) yield break;

            // Step forward by less than a full segment so a phrase spanning the cut is
            // present in its entirety in the following segment.
            start += length - _segmentOverlapChars;
            if (char.IsLowSurrogate(text[start]) && char.IsHighSurrogate(text[start - 1]))
            {
                start--;
            }
        }
    }

    /// <summary>
    /// Conservative UTF-16 bound for the documented 10K-character shield prompt
    /// and document-total limits, as well as AnalyzeText. Surrogate pairs stay intact.
    /// </summary>
    private const int _maxAnalyzeChars = 9_000;

    /// <summary>Overlap between consecutive segments, so a boundary cannot hide content.</summary>
    private const int _segmentOverlapChars = 500;

    private static bool IsServiceUnavailable(RequestFailedException ex) =>
        ex.Status is 0 or 408 or 429 or 500 or 502 or 503 or 504;

    private static bool IsAuthFailure(RequestFailedException ex) =>
        ex.Status is 401 or 403;

    private static bool IsAuthStatus(HttpStatusCode? status) =>
        status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    private static string SpanName(ContentSafetyStage stage) => stage switch
    {
        ContentSafetyStage.Input => "guardrails.contentsafety.input",
        ContentSafetyStage.Output => "guardrails.contentsafety.output",
        ContentSafetyStage.RetrievedKnowledge => "guardrails.contentsafety.retrieved_knowledge",
        ContentSafetyStage.ToolResult => "guardrails.contentsafety.tool_result",
        ContentSafetyStage.AgentDefinition => "guardrails.contentsafety.agent_definition",
        _ => "guardrails.contentsafety",
    };

    private sealed record PromptShieldRequest(
        [property: JsonPropertyName("userPrompt")] string? UserPrompt,
        [property: JsonPropertyName("documents")] IReadOnlyList<string>? Documents);

    private sealed record PromptShieldResponse(
        [property: JsonPropertyName("userPromptAnalysis")] PromptShieldAnalysis? UserPromptAnalysis,
        [property: JsonPropertyName("documentsAnalysis")] IReadOnlyList<PromptShieldAnalysis>? DocumentsAnalysis);

    private sealed record PromptShieldAnalysis(
        [property: JsonPropertyName("attackDetected")] bool AttackDetected);

    private readonly record struct PromptShieldResult(
        bool UserPromptAttackDetected,
        bool DocumentAttackDetected,
        string? CorrelationId);

    /// <summary>
    /// Exposed for the DI extension so <see cref="IOptions{TOptions}"/> callers
    /// can validate the resolved endpoint without duplicating the check.
    /// </summary>
    internal static void ValidateEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            throw new InvalidOperationException(
                "GuardrailsConfig:ContentSafety:Endpoint is required when ContentSafety is enabled. "
                + "Set it via configuration or leave ContentSafety:Enabled=false to disable the layer.");
        }
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException(
                $"GuardrailsConfig:ContentSafety:Endpoint '{endpoint}' is not a valid absolute URI.");
        }
    }
}
