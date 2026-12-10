using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Agents.AI.Workflows;
using RetailPulse.Api.Approval;
using RetailPulse.Api.Budget;
using RetailPulse.Api.Charts;
using RetailPulse.Api.Hubs;
using RetailPulse.Api.Middleware;
using RetailPulse.Api.Observability;
using RetailPulse.Api.Persistence;
using RetailPulse.Contracts;
using RetailPulse.Contracts.Approval;
using RetailPulse.Contracts.Observability;
using RetailPulse.Contracts.Persistence;
using RetailPulse.Contracts.Routing;
using RetailPulse.Contracts.Tracing;

namespace RetailPulse.Api.Agents.Planning;

/// <summary>
/// Runs a validated <see cref="PlanBuildResult"/> as a Microsoft.Agents.AI.Workflows
/// workflow — one <see cref="FunctionExecutor{T}"/> per step, chained sequentially.
/// Executes on <see cref="InProcessExecution"/> with an
/// <see cref="CheckpointManager"/> so #94 (suspend/resume) can build on real
/// framework checkpoints instead of a bespoke scheduler.
/// <para>
/// Contract highlights that #93 pins:
/// </para>
/// <list type="bullet">
///   <item>A single <see cref="RequestToolContext.Begin"/> scope encloses the whole plan
///     — the specialist pipeline's own budget-scope call is a no-op inside this
///     outer scope (see <c>RequestToolContext.Begin</c>) so ADR-006's tool-context
///     budget accumulates cumulatively across all steps.</item>
///   <item>Every step invocation persists a running/completed/failed/timed_out
///     transition through <see cref="IPlanStore"/> so a mid-plan crash leaves an
///     honest terminal record instead of a "running-forever" ghost.</item>
///   <item>Per-step and plan-level cost events attribute tokens back to
///     <c>plan_id</c> and <c>plan_step_id</c> for post-hoc reconciliation.</item>
///   <item>Trace spans for the plan and each step carry
///     <c>span.type = plan</c> / <c>plan_step</c>, joining the existing conventions.</item>
/// </list>
/// </summary>
public sealed class PlanExecutor
{
    private readonly IPlanStore _planStore;
    private readonly ICostTracker _costTracker;
    private readonly ITraceCollector _traceCollector;
    private readonly PlanPersistenceOptions _options;
    private readonly ILogger<PlanExecutor> _logger;
    private readonly TokenPricing _pricing;
    private readonly TimeProvider _clock;
    private readonly PlanClarifier? _clarifier;
    private readonly PlanReviewCoordinator? _reviewCoordinator;
    private readonly IExecutionCancellationRegistry? _cancellationRegistry;

    // Fallback used when a caller (typically a test) does not supply a
    // TokenPricing instance. In production DI always resolves the singleton
    // built from IConfiguration, so this only applies to construction paths
    // that opt out of cost math.
    private static readonly TokenPricing _emptyPricing =
        TokenPricing.FromConfiguration(new ConfigurationBuilder().Build());

    public PlanExecutor(
        IPlanStore planStore,
        ICostTracker costTracker,
        ITraceCollector traceCollector,
        PlanPersistenceOptions options,
        ILogger<PlanExecutor> logger,
        PlanClarifier? clarifier = null,
        PlanReviewCoordinator? reviewCoordinator = null,
        IExecutionCancellationRegistry? cancellationRegistry = null,
        TokenPricing? pricing = null,
        TimeProvider? clock = null)
    {
        _planStore = planStore ?? throw new ArgumentNullException(nameof(planStore));
        _costTracker = costTracker ?? throw new ArgumentNullException(nameof(costTracker));
        _traceCollector = traceCollector ?? throw new ArgumentNullException(nameof(traceCollector));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _pricing = pricing ?? _emptyPricing;
        _clock = clock ?? TimeProvider.System;
        _clarifier = clarifier;
        _reviewCoordinator = reviewCoordinator;
        _cancellationRegistry = cancellationRegistry;
    }

    /// <summary>
    /// Action-prefix marker a step can use to request a mid-plan clarification.
    /// Format: <c>[[CLARIFY]] &lt;question&gt; -- rest of action</c>. The executor
    /// opens a clarification row + framework checkpoint capturing the paused
    /// plan and halts. The completion service resumes when the reviewer answers.
    /// </summary>
    public const string ClarifyMarker = "[[CLARIFY]]";

    /// <summary>
    /// Action-prefix marker a step can use to force a mid-execution replan.
    /// Format: <c>[[REPLAN]] &lt;feedback&gt; -- rest of action</c>. The executor
    /// opens a new plan-review round with the accumulated context as
    /// revision-reason and halts. The completion service picks up when the
    /// reviewer decides on the revised plan.
    /// </summary>
    public const string ReplanMarker = "[[REPLAN]]";

    /// <summary>
    /// Execute an already-validated plan against the caller-supplied specialist
    /// lookup. Returns a <see cref="PlanExecutionOutcome"/> that includes final
    /// per-step transcripts and terminal plan status. Persistence and telemetry
    /// happen inline so a mid-flight cancel still leaves an honest record.
    /// </summary>
    public async Task<PlanExecutionOutcome> ExecuteAsync(
        PlanExecutionRequest execution,
        CancellationToken ct,
        CancellationToken requestDeadline = default)
    {
        ArgumentNullException.ThrowIfNull(execution);

        var stepResults = new List<PlanStepResult>(execution.Plan.Steps.Count);
        int lastStartedStep = -1;
        var stepCosts = new ConcurrentBag<decimal>();
        Exception? gatewayFailure = null;
        var planSw = Stopwatch.StartNew();
        DateTimeOffset planStart = DateTimeOffset.UtcNow;

        // Suspension sink — set by RunOneStepAsync when it detects a
        // clarification / replan marker on a step's action.
        var suspension = new PlanExecutorSuspensionSink();

        // Zero-step short circuit — this happens on a clarification resume
        // where every step has already run (or the paused step was the last
        // one). Skip the workflow and finalise immediately as Completed.
        if (execution.Plan.Steps.Count == 0)
        {
            planSw.Stop();
            await _planStore.UpdatePlanStatusAsync(new PlanStatusUpdate
            {
                PlanId = execution.PlanId,
                Subject = execution.Subject,
                Status = PlanStatus.Completed,
                UpdatedAt = DateTimeOffset.UtcNow,
            }, CancellationToken.None).ConfigureAwait(false);
            return new PlanExecutionOutcome(
                PlanId: execution.PlanId,
                Status: PlanStatus.Completed,
                FailureReason: null,
                Steps: [],
                DurationMs: planSw.ElapsedMilliseconds);
        }

        // Build a workflow. Sequential linear graph: each executor takes the
        // accumulated context, invokes the specialist, appends its result, and
        // either forwards to the next step or yields the final output.
        var executors = new List<FunctionExecutor<PlanStepMessage>>(execution.Plan.Steps.Count);
        for (int i = 0; i < execution.Plan.Steps.Count; i++)
        {
            int stepIndex = i;
            PlannerStep planned = execution.Plan.Steps[stepIndex];
            string stepId = execution.StepIds[stepIndex];
            string executorId = $"plan-{execution.PlanId}-step-{stepIndex}";

            executors.Add(new FunctionExecutor<PlanStepMessage>(
                id: executorId,
                handlerAsync: async (message, context, stepCt) =>
                {
                    lastStartedStep = stepIndex;
                    PlanStepResult result;
                    try
                    {
                        result = await RunOneStepAsync(
                            execution, planned, stepIndex, stepId, message, suspension, stepCosts, stepCt).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (OpenAI.AzureAiGatewayException.Contains(ex))
                    {
                        gatewayFailure = ex;
                        // Persist the failed step before propagating; it was attempted, not skipped.
                        stepResults.Add(new PlanStepResult(
                            execution.StepIndexOffset + stepIndex, stepId, planned.SpecialistKey, planned.Intent, planned.Action,
                            PlanStepStatus.Failed, "", "Azure AI Gateway call failed.", 0, 0, 0, 0));
                        await _planStore.UpdateStepAsync(new PlanStepUpdate
                        {
                            StepId = stepId,
                            PlanId = execution.PlanId,
                            Subject = execution.Subject,
                            Status = PlanStepStatus.Failed,
                            Error = "Azure AI Gateway call failed.",
                            CompletedAt = DateTimeOffset.UtcNow,
                        }, CancellationToken.None).ConfigureAwait(false);
                        throw;
                    }
                    stepResults.Add(result);

                    bool shouldContinue = string.Equals(result.Status, PlanStepStatus.Completed, StringComparison.Ordinal);
                    bool isLast = stepIndex == execution.Plan.Steps.Count - 1;

                    if (!shouldContinue || isLast)
                    {
                        // Terminal — hand the accumulated results out through the workflow output stream.
                        await context.YieldOutputAsync(new PlanTerminalMessage(result.Status), stepCt).ConfigureAwait(false);
                        return;
                    }

                    // Forward to the next step; propagate the accumulated transcript.
                    var next = new PlanStepMessage(
                        Request: message.Request,
                        History: message.History,
                        User: message.User,
                        AccumulatedResults: [.. message.AccumulatedResults, result]);

                    // targetId=null broadcasts the message to every connected
                    // executor via the edge set below. Since we build a strictly
                    // sequential graph (i -> i+1), this delivers exactly to the
                    // next step.
                    await context.SendMessageAsync(next, targetId: null, stepCt).ConfigureAwait(false);
                },
                options: null,
                sentMessageTypes: [typeof(PlanStepMessage)],
                outputTypes: [typeof(PlanTerminalMessage)]));
        }

        WorkflowBuilder builder = new(executors[0]);
        for (int i = 0; i < executors.Count - 1; i++)
        {
            builder.AddEdge(executors[i], executors[i + 1]);
        }
        Workflow workflow = builder.Build();

        // Root plan span.
        Activity? planActivity = AgentTelemetry.Source.StartActivity("plan.execute", ActivityKind.Internal);
        planActivity?.SetTag("plan.id", execution.PlanId);
        planActivity?.SetTag("plan.step_count", execution.Plan.Steps.Count);

        // Enclose the whole plan in ONE budget scope. RequestToolContext.Begin
        // is idempotent w.r.t. an existing scope (see the nesting comment
        // there), so per-step specialist invocations that also call Begin
        // will reuse this outer scope rather than resetting the counters.
        //
        // ADR-006 chart-intent preservation (#93): compute the explicit chart
        // request flag ONCE from the raw user request and set it on the outer
        // plan scope. Nested per-step Begin() calls in specialist agents will
        // detect the outer scope and reuse it via NestedScope (see
        // RequestToolContext.Begin), so every step across a multi-domain chart
        // request sees the tighter chart cap — not just whichever specialist
        // opens the scope first, which would silently lose chart intent for
        // the rest of the plan.
        bool planIsChartIntent = ChartRequestDetector.Detect(execution.Request).IsExplicitChartRequest;
        using IDisposable planBudget = RequestToolContext.Begin(
            execution.PrincipalKey,
            isChartIntent: planIsChartIntent);

        // Overall plan timeout: prevents a rogue specialist from stalling the
        // whole request forever if the per-step timeout was set generously.
        using CancellationTokenSource deadline = CreateDeadline(_options.PlanTimeout);
        using var planCts = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token, requestDeadline);

        // Register the plan CTS for user-initiated cancellation (issue #92).
        // Scope = "plan" keyed on the plan id so POST /api/plans/{planId}/cancel
        // can end an in-flight plan run — including any tool invocation the
        // running specialist is blocked in, because every specialist and tool
        // call receives planCts.Token via the workflow.
        using IDisposable? planCancelHandle = _cancellationRegistry?.Register(
            ExecutionCancellationRegistry.PlanScope,
            execution.PlanId,
            execution.Subject,
            planCts);

        string terminalStatus = PlanStatus.Completed;
        string? failureReason = null;
        bool timedOut = false;

        try
        {
            var initial = new PlanStepMessage(
                Request: execution.Request,
                History: execution.History,
                User: execution.User,
                AccumulatedResults: []);

            var checkpointManager = CheckpointManager.CreateInMemory();
            Run run = await InProcessExecution
                .RunAsync(workflow, initial, checkpointManager, execution.PlanId, planCts.Token)
                .ConfigureAwait(false);
            // The workflow yields a PlanTerminalMessage; we already track terminality
            // from the step results, so simply reading run status is enough.
            _ = await run.GetStatusAsync(planCts.Token).ConfigureAwait(false);
            planCts.Token.ThrowIfCancellationRequested();
            // The workflow can represent a handler exception as a failed run instead of throwing.
            if (gatewayFailure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(gatewayFailure).Throw();
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested
            && (deadline.IsCancellationRequested || requestDeadline.IsCancellationRequested))
        {
            terminalStatus = PlanStatus.Failed;
            timedOut = true;
            failureReason = requestDeadline.IsCancellationRequested ? "plan exceeded request timeout" : "plan exceeded overall timeout";
            _logger.LogWarning("Plan {PlanId} timed out: {Reason}.", execution.PlanId, failureReason);
        }
        catch (OperationCanceledException) when (planCts.IsCancellationRequested)
        {
            terminalStatus = PlanStatus.Cancelled;
            failureReason = "cancelled by caller";
            if (ct.IsCancellationRequested)
                throw;
        }
        catch (Exception ex)
        {
            terminalStatus = PlanStatus.Failed;
            failureReason = ex.Message;
            _logger.LogError(ex, "Plan {PlanId} execution failed.", execution.PlanId);
            if (OpenAI.AzureAiGatewayException.Contains(ex))
            {
                throw;
            }
        }
        finally
        {
            // Derive the plan's terminal status from the final observed step
            // when we didn't crash out early.
            if (failureReason is null && stepResults.Count > 0)
            {
                PlanStepResult last = stepResults[^1];
                terminalStatus = last.Status switch
                {
                    PlanStepStatus.Completed => PlanStatus.Completed,
                    PlanStepStatus.Failed => PlanStatus.Failed,
                    PlanStepStatus.TimedOut => PlanStatus.Failed,
                    PlanStepStatus.Cancelled => PlanStatus.Cancelled,
                    PlanStepStatus.Unusable => PlanStatus.Unusable,
                    _ => PlanStatus.Completed,
                };
                if (!string.Equals(terminalStatus, PlanStatus.Completed, StringComparison.Ordinal))
                    failureReason ??= last.Error ?? $"step {last.StepIndex} ended in {last.Status}";
            }

            // Suspension overrides the derived terminal status: the plan is
            // NOT terminal — it is waiting for reviewer input via the durable
            // approval row + framework checkpoint the suspension helper wrote.
            if (suspension.ClarificationHandle is not null)
            {
                terminalStatus = PlanStatus.AwaitingClarification;
                failureReason = null;
            }
            else if (suspension.ReviewHandle is not null)
            {
                terminalStatus = PlanStatus.AwaitingReview;
                failureReason = null;
            }

            // A plan-wide deadline or caller abort interrupts an attempted step;
            // only the unstarted tail was actually skipped.
            for (int i = stepResults.Count; i < execution.Plan.Steps.Count; i++)
            {
                string status = (i == lastStartedStep, timedOut, terminalStatus) switch
                {
                    (true, true, _) => PlanStepStatus.TimedOut,
                    (true, _, PlanStatus.Cancelled) => PlanStepStatus.Cancelled,
                    _ => PlanStepStatus.Skipped,
                };
                await _planStore.UpdateStepAsync(new PlanStepUpdate
                {
                    StepId = execution.StepIds[i],
                    PlanId = execution.PlanId,
                    Subject = execution.Subject,
                    Status = status,
                    Error = status == PlanStepStatus.Skipped ? null : failureReason,
                    CompletedAt = DateTimeOffset.UtcNow,
                }, CancellationToken.None).ConfigureAwait(false);
            }

            planSw.Stop();
            int totalIn = stepResults.Sum(r => r.InputTokens);
            int totalOut = stepResults.Sum(r => r.OutputTokens);
            int totalTokens = stepResults.Sum(r => r.TotalTokens);

            await _planStore.UpdatePlanStatusAsync(new PlanStatusUpdate
            {
                PlanId = execution.PlanId,
                Subject = execution.Subject,
                Status = terminalStatus,
                FailureReason = failureReason,
                TotalInputTokens = totalIn,
                TotalOutputTokens = totalOut,
                TotalTokens = totalTokens,
                TotalDurationMs = planSw.ElapsedMilliseconds,
                UpdatedAt = DateTimeOffset.UtcNow,
            }, CancellationToken.None).ConfigureAwait(false);

            EmitPlanSpan(execution, planStart, planSw, terminalStatus, totalTokens, stepCosts.Sum());
            planActivity?.SetTag("plan.status", terminalStatus);
            planActivity?.Dispose();
        }

        return new PlanExecutionOutcome(
            PlanId: execution.PlanId,
            Status: terminalStatus,
            FailureReason: failureReason,
            Steps: stepResults,
            DurationMs: planSw.ElapsedMilliseconds)
        {
            TimedOut = timedOut || stepResults.Any(s => s.Status == PlanStepStatus.TimedOut),
            ClarificationHandle = suspension.ClarificationHandle,
            ReviewHandle = suspension.ReviewHandle,
        };
    }

    private CancellationTokenSource CreateDeadline(TimeSpan timeout) =>
        new(timeout > TimeSpan.Zero ? timeout : Timeout.InfiniteTimeSpan, _clock);

    private async Task<PlanStepResult> RunOneStepAsync(
        PlanExecutionRequest execution,
        PlannerStep planned,
        int stepIndex,
        string stepId,
        PlanStepMessage message,
        PlanExecutorSuspensionSink suspension,
        ConcurrentBag<decimal> stepCosts,
        CancellationToken workflowCt)
    {
        DateTimeOffset stepStart = DateTimeOffset.UtcNow;
        var sw = Stopwatch.StartNew();

        // Cumulative index for consumer-visible reporting (span tags,
        // PlanStepResult.StepIndex). Zero-shifted on the fast/initial path;
        // shifted on the resume path so the emitted index matches the plan
        // store's cumulative step keying (finding 1a, #145).
        int reportedIndex = stepIndex + execution.StepIndexOffset;

        // Mid-plan clarification / replan signals — detected from a marker
        // prefix on the step's action so specialists don't need a new
        // interface. Both suspend the plan through the same durable
        // Approval/Checkpoint pair the plan-review gate uses.
        if (planned.Action.TrimStart().StartsWith(ClarifyMarker, StringComparison.Ordinal)
            && _clarifier is not null)
        {
            return await SuspendForClarificationAsync(
                execution, planned, stepIndex, stepId, message, suspension, sw, stepStart)
                .ConfigureAwait(false);
        }

        if (planned.Action.TrimStart().StartsWith(ReplanMarker, StringComparison.Ordinal)
            && _reviewCoordinator is not null)
        {
            return await SuspendForMidPlanReviewAsync(
                execution, planned, stepIndex, stepId, message, suspension, sw, stepStart)
                .ConfigureAwait(false);
        }

        // Look up the specialist afresh at execution time so the roster the
        // planner saw and the roster we dispatch through are the same one.
        if (!execution.SpecialistLookup.TryGetValue(planned.SpecialistKey, out ISpecialistAgent? specialist))
        {
            await _planStore.UpdateStepAsync(new PlanStepUpdate
            {
                StepId = stepId,
                PlanId = execution.PlanId,
                Subject = execution.Subject,
                Status = PlanStepStatus.Unusable,
                Error = $"specialist '{planned.SpecialistKey}' is no longer registered",
                StartedAt = stepStart,
                CompletedAt = DateTimeOffset.UtcNow,
            }, CancellationToken.None).ConfigureAwait(false);

            return new PlanStepResult(
                reportedIndex, stepId, planned.SpecialistKey, planned.Intent, planned.Action,
                PlanStepStatus.Unusable, "", $"specialist '{planned.SpecialistKey}' not registered",
                0, 0, 0, sw.ElapsedMilliseconds);
        }

        // Mark running.
        await _planStore.UpdateStepAsync(new PlanStepUpdate
        {
            StepId = stepId,
            PlanId = execution.PlanId,
            Subject = execution.Subject,
            Status = PlanStepStatus.Running,
            StartedAt = stepStart,
        }, CancellationToken.None).ConfigureAwait(false);

        // Weave the action into the request so the specialist sees a scoped
        // sub-question rather than the raw multi-domain message. Prior step
        // transcripts are appended to the history so later steps can build on
        // earlier evidence.
        string stepMessage = string.IsNullOrWhiteSpace(planned.Action)
            ? message.Request
            : $"{planned.Action} — original user request: {message.Request}";

        var stepHistory = new List<ChatHistoryMessage>();
        if (message.History is { Count: > 0 })
            stepHistory.AddRange(message.History);
        foreach (PlanStepResult prior in message.AccumulatedResults)
        {
            if (!string.IsNullOrWhiteSpace(prior.Result))
            {
                stepHistory.Add(new ChatHistoryMessage(
                    "assistant",
                    $"[{prior.SpecialistKey}] {prior.Result}"));
            }
        }

        var scopedRequest = new ChatRequest(
            Message: stepMessage,
            SessionId: execution.SessionId,
            User: message.User,
            History: stepHistory,
            // Chart intent must come from what the USER asked for, not from the step
            // action woven into the message above — otherwise a step phrased as
            // "…as a bar chart" overrides the user's "create a table …" (issue #172).
            OriginalMessage: message.Request);

        using CancellationTokenSource stepDeadline = CreateDeadline(_options.StepTimeout);
        using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(workflowCt, stepDeadline.Token);

        ChatResponse? response = null;
        string status = PlanStepStatus.Completed;
        string? error = null;

        try
        {
            ChatResponse completed = await specialist.HandleAsync(scopedRequest, stepCts.Token).ConfigureAwait(false);
            stepCts.Token.ThrowIfCancellationRequested();
            response = completed;
        }
        catch (OperationCanceledException) when (stepDeadline.IsCancellationRequested && !workflowCt.IsCancellationRequested)
        {
            status = PlanStepStatus.TimedOut;
            error = $"step {stepIndex} timed out after {_options.StepTimeout}";
            _logger.LogWarning(
                "Plan {PlanId} step {StepIndex} ({Key}) timed out after {Timeout}.",
                execution.PlanId, stepIndex, planned.SpecialistKey, _options.StepTimeout);
        }
        catch (OperationCanceledException)
        {
            status = PlanStepStatus.Cancelled;
            error = "cancelled";
            throw;
        }
        catch (Exception ex) when (!OpenAI.AzureAiGatewayException.Contains(ex))
        {
            status = PlanStepStatus.Failed;
            error = ex.Message;
            _logger.LogError(
                ex, "Plan {PlanId} step {StepIndex} ({Key}) failed.",
                execution.PlanId, stepIndex, planned.SpecialistKey);
        }
        finally
        {
            sw.Stop();
        }

        int input = response?.TokenUsage?.InputTokens ?? 0;
        int output = response?.TokenUsage?.OutputTokens ?? 0;
        int total = response?.TokenUsage?.TotalTokens ?? (input + output);

        // Step cost — model-aware, sourced from the same TokenPricing table
        // ICostTracker uses, so the plan-step and plan spans agree with the
        // /api/costs dashboard for the exact same UsageEvent (#300).
        decimal stepCost = _pricing.Calculate(new UsageEvent(
            AgentId: specialist.Key,
            Model: specialist.Model,
            InputTokens: input,
            OutputTokens: output,
            ToolName: null,
            Timestamp: DateTime.UtcNow,
            CacheHit: false,
            PlanId: execution.PlanId,
            PlanStepId: stepId));
        stepCosts.Add(stepCost);

        await _planStore.UpdateStepAsync(new PlanStepUpdate
        {
            StepId = stepId,
            PlanId = execution.PlanId,
            Subject = execution.Subject,
            Status = status,
            Result = response?.Reply,
            Error = error,
            InputTokens = input,
            OutputTokens = output,
            TotalTokens = total,
            DurationMs = sw.ElapsedMilliseconds,
            CompletedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None).ConfigureAwait(false);

        // Attribute usage to the step (and plan) so audit reconciles.
        try
        {
            await _costTracker.TrackUsageAsync(new UsageEvent(
                AgentId: specialist.Key,
                Model: specialist.Model,
                InputTokens: input,
                OutputTokens: output,
                ToolName: null,
                Timestamp: DateTime.UtcNow,
                CacheHit: false,
                PlanId: execution.PlanId,
                PlanStepId: stepId), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to record cost for plan {PlanId} step {StepIndex}.", execution.PlanId, stepIndex);
        }

        EmitStepSpan(execution, reportedIndex, stepId, planned, status, stepStart, sw, input, output, stepCost);

        // Forward the specialist's Charts verbatim (see PlanStepResult.Charts):
        // the plan-first path must not silently drop specialist charts.
        return new PlanStepResult(
            reportedIndex, stepId, planned.SpecialistKey, planned.Intent, planned.Action,
            status, response?.Reply ?? "", error, input, output, total, sw.ElapsedMilliseconds)
        {
            Charts = response?.Charts is { Count: > 0 } charts
                ? [.. charts]
                : null,
        };
    }

    private void EmitPlanSpan(
        PlanExecutionRequest execution,
        DateTimeOffset planStart,
        Stopwatch planSw,
        string status,
        int totalTokens,
        decimal totalCostUsd)
    {
        var tags = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["span.type"] = "plan",
            ["plan.id"] = execution.PlanId,
            ["plan.status"] = status,
            ["plan.step_count"] = execution.Plan.Steps.Count.ToString(CultureInfo.InvariantCulture),
        };

        _traceCollector.CaptureSpan(new TraceSpan(
            SpanId: Guid.NewGuid().ToString("N")[..16],
            TraceId: execution.TraceId,
            ParentSpanId: execution.ParentSpanId,
            OperationName: "plan.execute",
            StartTime: planStart,
            EndTime: DateTimeOffset.UtcNow,
            DurationMs: planSw.Elapsed.TotalMilliseconds,
            InputTokens: 0,
            OutputTokens: totalTokens,
            EstimatedCostUsd: totalCostUsd,
            Tags: tags));
    }

    private void EmitStepSpan(
        PlanExecutionRequest execution,
        int stepIndex,
        string stepId,
        PlannerStep planned,
        string status,
        DateTimeOffset stepStart,
        Stopwatch sw,
        int input,
        int output,
        decimal estimatedCostUsd)
    {
        var tags = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["span.type"] = "plan_step",
            ["plan.id"] = execution.PlanId,
            ["plan.step_id"] = stepId,
            ["plan.step_index"] = stepIndex.ToString(CultureInfo.InvariantCulture),
            ["plan.step_status"] = status,
            ["plan.step_specialist"] = planned.SpecialistKey,
            ["plan.step_intent"] = planned.Intent,
        };

        _traceCollector.CaptureSpan(new TraceSpan(
            SpanId: Guid.NewGuid().ToString("N")[..16],
            TraceId: execution.TraceId,
            ParentSpanId: execution.ParentSpanId,
            OperationName: $"plan.step.{planned.SpecialistKey}",
            StartTime: stepStart,
            EndTime: DateTimeOffset.UtcNow,
            DurationMs: sw.Elapsed.TotalMilliseconds,
            InputTokens: input,
            OutputTokens: output,
            EstimatedCostUsd: estimatedCostUsd,
            Tags: tags));
    }

    // ── Suspension helpers ───────────────────────────────────────────────

    private async Task<PlanStepResult> SuspendForClarificationAsync(
        PlanExecutionRequest execution,
        PlannerStep planned,
        int stepIndex,
        string stepId,
        PlanStepMessage message,
        PlanExecutorSuspensionSink suspension,
        Stopwatch sw,
        DateTimeOffset stepStart)
    {
        int reportedIndex = stepIndex + execution.StepIndexOffset;
        string question = ExtractQuestion(planned.Action, ClarifyMarker);

        IReadOnlyList<PlanReviewStepDto> remaining =
        [
            .. execution.Plan.Steps.Skip(stepIndex).Select(s => new PlanReviewStepDto
            {
                SpecialistKey = s.SpecialistKey,
                Intent = s.Intent,
                Action = s.Action,
            }),
        ];

        IReadOnlyList<PlanReviewCompletedStep> completed =
        [
            .. message.AccumulatedResults.Select(r => new PlanReviewCompletedStep
            {
                StepIndex = r.StepIndex,
                SpecialistKey = r.SpecialistKey,
                Intent = r.Intent,
                Action = r.Action,
                Result = r.Result,
                InputTokens = r.InputTokens,
                OutputTokens = r.OutputTokens,
                TotalTokens = r.TotalTokens,
                DurationMs = r.DurationMs,
                // Persist Charts across the clarification checkpoint so a
                // chart emitted BEFORE the [[CLARIFY]] pause survives the
                // resume — the clarification-resume path currently skips
                // downstream execution, so any specialist chart already in
                // hand would be lost silently without this (#137).
                Charts = r.Charts is { Count: > 0 } charts ? [.. charts] : null,
            }),
        ];

        PlanClarificationHandle handle = await _clarifier!.OpenAsync(new PlanClarificationOpenInput
        {
            PlanId = execution.PlanId,
            Subject = execution.Subject,
            SessionId = execution.SessionId,
            Request = execution.Request,
            SpecialistKey = planned.SpecialistKey,
            Question = question,
            PausedAtStepIndex = reportedIndex,
            // Persist the paused step id so the resume path can transition
            // that specific row out of Pending on answer (finding 1b, #145).
            PausedStepId = stepId,
            RemainingSteps = remaining,
            SpecialistKeys = [.. execution.SpecialistLookup.Keys],
            CompletedSteps = completed,
            TraceId = execution.TraceId,
            ParentSpanId = execution.ParentSpanId,
            PrincipalKey = execution.PrincipalKey,
        }, CancellationToken.None).ConfigureAwait(false);

        suspension.ClarificationHandle = handle;

        sw.Stop();
        await _planStore.UpdateStepAsync(new PlanStepUpdate
        {
            StepId = stepId,
            PlanId = execution.PlanId,
            Subject = execution.Subject,
            Status = PlanStepStatus.Pending,
            StartedAt = stepStart,
        }, CancellationToken.None).ConfigureAwait(false);

        _logger.LogInformation(
            "Plan {PlanId} step {StepIndex} suspended for clarification (requestId={RequestId}).",
            execution.PlanId, reportedIndex, handle.RequestId);

        // Return a non-Completed status so the workflow halts here — the
        // executor closure sees the status and yields terminal.
        return new PlanStepResult(
            reportedIndex, stepId, planned.SpecialistKey, planned.Intent, planned.Action,
            PlanStepStatus.Pending, "", null, 0, 0, 0, sw.ElapsedMilliseconds);
    }

    private async Task<PlanStepResult> SuspendForMidPlanReviewAsync(
        PlanExecutionRequest execution,
        PlannerStep planned,
        int stepIndex,
        string stepId,
        PlanStepMessage message,
        PlanExecutorSuspensionSink suspension,
        Stopwatch sw,
        DateTimeOffset stepStart)
    {
        int reportedIndex = stepIndex + execution.StepIndexOffset;
        string feedback = ExtractQuestion(planned.Action, ReplanMarker);

        IReadOnlyList<PlanReviewStepDto> remaining =
        [
            .. execution.Plan.Steps.Skip(stepIndex + 1).Select(s => new PlanReviewStepDto
            {
                SpecialistKey = s.SpecialistKey,
                Intent = s.Intent,
                Action = s.Action,
            }),
        ];

        // Preserve the completed prefix (steps that ran before the [[REPLAN]]
        // marker) across the reviewer round-trip. Without this the resume
        // path silently drops those specialist replies and charts from the
        // final broadcast even though they already succeeded (finding 2, #145).
        IReadOnlyList<PlanReviewCompletedStep> completed =
        [
            .. message.AccumulatedResults.Select(r => new PlanReviewCompletedStep
            {
                StepIndex = r.StepIndex,
                SpecialistKey = r.SpecialistKey,
                Intent = r.Intent,
                Action = r.Action,
                Result = r.Result,
                InputTokens = r.InputTokens,
                OutputTokens = r.OutputTokens,
                TotalTokens = r.TotalTokens,
                DurationMs = r.DurationMs,
                Charts = r.Charts is { Count: > 0 } charts ? [.. charts] : null,
            }),
        ];

        PlanReviewRoundHandle handle = await _reviewCoordinator!.OpenRoundAsync(new PlanReviewOpenInput
        {
            PlanId = execution.PlanId,
            Subject = execution.Subject,
            SessionId = execution.SessionId,
            Request = execution.Request,
            CurrentSteps = remaining,
            SpecialistKeys = [.. execution.SpecialistLookup.Keys],
            DetectedIntents = [],
            RoundNumber = 0,
            RevisionReason = "Mid-execution revision requested: " + feedback,
            TraceId = execution.TraceId,
            ParentSpanId = execution.ParentSpanId,
            PrincipalKey = execution.PrincipalKey,
            CompletedSteps = completed,
        }, CancellationToken.None).ConfigureAwait(false);

        suspension.ReviewHandle = handle;

        sw.Stop();
        _logger.LogInformation(
            "Plan {PlanId} step {StepIndex} suspended for mid-execution review (requestId={RequestId}).",
            execution.PlanId, reportedIndex, handle.RequestId);

        await _planStore.UpdateStepAsync(new PlanStepUpdate
        {
            StepId = stepId,
            PlanId = execution.PlanId,
            Subject = execution.Subject,
            Status = PlanStepStatus.Pending,
            StartedAt = stepStart,
        }, CancellationToken.None).ConfigureAwait(false);

        return new PlanStepResult(
            reportedIndex, stepId, planned.SpecialistKey, planned.Intent, planned.Action,
            PlanStepStatus.Pending, "", null, 0, 0, 0, sw.ElapsedMilliseconds);
    }

    private static string ExtractQuestion(string action, string marker)
    {
        string trimmed = action.TrimStart();
        if (!trimmed.StartsWith(marker, StringComparison.Ordinal))
            return action;
        string rest = trimmed[marker.Length..].TrimStart();
        return string.IsNullOrWhiteSpace(rest) ? "(no question)" : rest;
    }
}

/// <summary>
/// Mutable sink populated by <see cref="PlanExecutor.RunOneStepAsync"/> when
/// it detects a clarification / mid-plan replan marker. The presence of a
/// non-null handle here shifts the final <see cref="PlanExecutionOutcome"/>
/// away from a terminal status and toward one of the awaiting-* statuses,
/// which the completion service picks up as a suspension.
/// </summary>
internal sealed class PlanExecutorSuspensionSink
{
    public PlanClarificationHandle? ClarificationHandle { get; set; }
    public PlanReviewRoundHandle? ReviewHandle { get; set; }
}

/// <summary>Input envelope for <see cref="PlanExecutor.ExecuteAsync"/>.</summary>
public sealed record PlanExecutionRequest
{
    public required string PlanId { get; init; }
    public required string Subject { get; init; }
    public required string PrincipalKey { get; init; }
    public string? SessionId { get; init; }
    public required string TraceId { get; init; }
    public string? ParentSpanId { get; init; }
    public required string Request { get; init; }
    public IReadOnlyList<ChatHistoryMessage>? History { get; init; }
    public UserContext? User { get; init; }
    public required PlanBuildResult Plan { get; init; }
    public required IReadOnlyList<string> StepIds { get; init; }
    public required IReadOnlyDictionary<string, ISpecialistAgent> SpecialistLookup { get; init; }

    /// <summary>
    /// Cumulative index of <see cref="Plan"/>'s step 0 within the ORIGINAL
    /// plan. Zero on the fast path and on the initial-plan run. Set to the
    /// count of already-completed prefix steps when the completion service
    /// resumes execution after a clarification / mid-plan replan pause, so
    /// telemetry (<c>plan.step_index</c> tags on emitted step spans and
    /// <see cref="PlanStepResult.StepIndex"/>) reports the cumulative index
    /// consumers can join back to persisted step rows — not the local
    /// 0-based index of the post-pause slice (finding 1a, #145).
    /// </summary>
    public int StepIndexOffset { get; init; }
}

/// <summary>Terminal outcome returned to the chat endpoint.</summary>
public sealed record PlanExecutionOutcome(
    string PlanId,
    string Status,
    string? FailureReason,
    IReadOnlyList<PlanStepResult> Steps,
    long DurationMs)
{
    public bool TimedOut { get; init; }

    // Keep diagnostics and partial results in the plan store, not in an answer.
    public string? FailureReply => Status switch
    {
        PlanStatus.Failed when TimedOut => "The plan timed out before it could finish.",
        PlanStatus.Failed => "The plan failed before it could finish.",
        PlanStatus.Cancelled => "The plan was cancelled.",
        _ => null,
    };

    /// <summary>
    /// Set when the executor paused a plan for a mid-plan clarification
    /// ([[CLARIFY]] step marker). Non-null implies <see cref="Status"/> is
    /// <c>PlanStatus.AwaitingClarification</c> and the caller must NOT
    /// treat the outcome as terminal — the resume path continues from the
    /// paused step after the reviewer answers.
    /// </summary>
    public PlanClarificationHandle? ClarificationHandle { get; init; }

    /// <summary>
    /// Set when the executor paused a plan for a mid-execution replan
    /// ([[REPLAN]] step marker). Non-null implies <see cref="Status"/> is
    /// <c>PlanStatus.AwaitingReview</c> and a new plan-review round is
    /// waiting for the reviewer.
    /// </summary>
    public PlanReviewRoundHandle? ReviewHandle { get; init; }
}

/// <summary>Per-step transcript captured during workflow execution.</summary>
public sealed record PlanStepResult(
    int StepIndex,
    string StepId,
    string SpecialistKey,
    string Intent,
    string Action,
    string Status,
    string Result,
    string? Error,
    int InputTokens,
    int OutputTokens,
    int TotalTokens,
    long DurationMs)
{
    /// <summary>
    /// Charts emitted by the specialist for this step, forwarded verbatim so
    /// the plan path preserves the fast-path invariant that a
    /// <see cref="ChartSpec"/> produced by a specialist reaches the
    /// client. Prior to this addition the plan orchestrator dropped charts
    /// silently — every specialist chart on a plan turn was lost — so the
    /// "all 9 chart types from both paths" acceptance gate in #97 was
    /// unenforceable. Kept as an init-only optional so existing positional
    /// <c>new PlanStepResult(...)</c> constructions in tests keep compiling.
    /// </summary>
    public IReadOnlyList<ChartSpec>? Charts { get; init; }
}

/// <summary>Message carried between step executors on the workflow bus.</summary>
public sealed record PlanStepMessage(
    string Request,
    IReadOnlyList<ChatHistoryMessage>? History,
    UserContext? User,
    IReadOnlyList<PlanStepResult> AccumulatedResults);

/// <summary>Terminal signal yielded to the workflow output stream.</summary>
public sealed record PlanTerminalMessage(string TerminalStepStatus);
