using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using RetailPulse.Api.Agents.Planning;
using RetailPulse.Api.Configuration;
using RetailPulse.Api.Hubs;
using RetailPulse.Api.Middleware;
using RetailPulse.Api.Observability;
using RetailPulse.Api.OpenAI;
using RetailPulse.Api.Persistence;
using RetailPulse.Contracts;
using RetailPulse.Contracts.Approval;
using RetailPulse.Contracts.Observability;
using RetailPulse.Contracts.Persistence;
using RetailPulse.Contracts.Routing;

namespace RetailPulse.Api.Approval;

/// <summary>
/// Owns the plan-review resume path. Called by the decision / clarification-
/// answer endpoints after they record the reviewer response, and by
/// <see cref="PlanReviewRestartRecoveryService"/> at boot for decisions that
/// arrived while the API was down.
///
/// <para>
/// Semantics on entry:
/// </para>
/// <list type="bullet">
///   <item>The plan record is in <c>AwaitingReview</c> or
///     <c>AwaitingClarification</c>.</item>
///   <item>The latest approval row (kind = plan_review or clarification) for
///     the plan carries a terminal <see cref="ApprovalDecision"/>.</item>
///   <item>The framework checkpoint at <see cref="PlanReviewCheckpointService.SessionIdFor"/>
///     holds a <see cref="PlanReviewCheckpointState"/> the coordinator wrote
///     at suspension.</item>
/// </list>
///
/// <para>
/// Semantics on exit:
/// </para>
/// <list type="bullet">
///   <item>Approve / edit → the effective plan is executed via
///     <see cref="PlanExecutor"/>; the composed reply is filtered through
///     <see cref="GuardrailsMiddleware.FilterOutputAsync"/>; audit,
///     conversation-export, and session-turn writes fire; the final response
///     is persisted onto the plan record's <c>FailureReason</c> column
///     (which now doubles as <c>FinalReply</c> for review-driven turns) and
///     broadcast over the SignalR hub as <c>plan_final_response</c> to the
///     <b>owning session's group only</b> (never <c>Clients.All</c>) — see
///     <see cref="SendToOwningSessionAsync"/>. Plan status transitions to
///     <c>Completed</c> / <c>Failed</c>.</item>
///   <item>Reject with cap remaining → the replanner produces a revised step
///     list, a new plan-review row + checkpoint open for round N+1, and a
///     <c>plan_review_next_round</c> hub event fires against the owning
///     session group so the reviewer UI can surface the new request id
///     without leaking to any other connected client.</item>
///   <item>Terminal without execution → plan status transitions to
///     <c>Failed</c> with the terminal reason; the failure reply is persisted
///     and broadcast to the owning session group.</item>
/// </list>
///
/// <para>
/// <b>Broadcast scoping (#141).</b> Every SignalR event this service emits
/// carries subject-identifying content (<c>subject</c>, <c>reply</c>,
/// <c>charts</c>) and MUST be delivered only to the plan's owning session
/// group. Missing / whitespace session identity fails closed: the broadcast
/// is suppressed with a warning, never falling back to
/// <c>Clients.All</c>. The client-side <see cref="TelemetryHub.JoinSession"/>
/// binding — gated by <see cref="ISessionOwnershipRegistry"/> — is the sole
/// route by which a connection joins the group, so this delivery contract
/// composes with the existing hostile-rejoin protection (#92).
/// </para>
///
/// <para>
/// The completion service is idempotent: if the plan is already Completed or
/// Failed, ResolveAsync short-circuits. This lets the restart recovery
/// service race the endpoint without duplicating work.
/// </para>
/// </summary>
public sealed class PlanReviewCompletionService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PlanReviewCompletionService> _logger;

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public PlanReviewCompletionService(
        IServiceScopeFactory scopeFactory,
        ILogger<PlanReviewCompletionService> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Drive the plan through its next terminal or intermediate state after a
    /// reviewer decision has been recorded on the approval row. Returns a
    /// summary of the transition — Executed / SuspendedForNextRound /
    /// SuspendedForClarification / TerminatedWithoutExecution / NoOp.
    /// </summary>
    public async Task<PlanReviewCompletionResult> ResolveAsync(
        string planId, string subject, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(planId);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);

        await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
        IServiceProvider sp = scope.ServiceProvider;

        IPlanStore planStore = sp.GetRequiredService<IPlanStore>();
        PlanDetailDto? plan = await planStore.GetPlanAsync(subject, planId, ct);
        if (plan is null)
        {
            _logger.LogWarning("Resolve requested for missing plan {PlanId}/{Subject}.", planId, subject);
            return PlanReviewCompletionResult.NoOp("plan not found");
        }

        // Idempotency guard: once we've moved to a terminal status, ignore
        // subsequent resolve calls so the endpoint and restart recovery can
        // race safely.
        if (plan.Status is PlanStatus.Completed or PlanStatus.Failed
            or PlanStatus.Cancelled or PlanStatus.Unusable)
        {
            return PlanReviewCompletionResult.NoOp("plan already terminal");
        }

        PlanReviewCheckpointService checkpoints = sp.GetRequiredService<PlanReviewCheckpointService>();
        PlanReviewCheckpointState? state = await checkpoints.LoadLatestAsync(planId, ct);
        if (state is null)
        {
            _logger.LogError(
                "Plan {PlanId} has no framework checkpoint at resume time; terminating as failed.",
                planId);
            await FinaliseAsFailedAsync(planStore, plan, subject,
                $"{PlanReviewTerminalReason.ReviewTimedOut}: no checkpoint present at resume time.",
                sp, ct);
            return PlanReviewCompletionResult.TerminatedWithoutExecution(
                PlanReviewTerminalReason.ReviewTimedOut,
                "no checkpoint present at resume time");
        }

        return state.Kind switch
        {
            PlanCheckpointKind.Review =>
                await ResolveReviewAsync(sp, planStore, plan, state, ct),
            PlanCheckpointKind.Clarification =>
                await ResolveClarificationAsync(sp, planStore, plan, state, ct),
            _ => PlanReviewCompletionResult.NoOp($"unknown checkpoint kind '{state.Kind}'"),
        };
    }

    // ── Review branch ────────────────────────────────────────────────────

    private async Task<PlanReviewCompletionResult> ResolveReviewAsync(
        IServiceProvider sp,
        IPlanStore planStore,
        PlanDetailDto plan,
        PlanReviewCheckpointState state,
        CancellationToken ct)
    {
        IApprovalGate gate = sp.GetRequiredService<IApprovalGate>();
        PlanReviewCoordinator coord = sp.GetRequiredService<PlanReviewCoordinator>();

        ApprovalRequest? row = await FindLatestRowForPlanAsync(
            gate, plan.PlanId, state.Subject, ApprovalKind.PlanReview, ct);
        if (row is null)
        {
            return PlanReviewCompletionResult.NoOp("no plan-review row for plan yet");
        }
        if (row.Decision == ApprovalDecision.Pending)
        {
            // Row exists but has not decided yet — nothing to do; the sweep
            // or the endpoint will call us back after the decision lands.
            return PlanReviewCompletionResult.NoOp("review row still pending");
        }

        ApprovalResult result = new(
            row.RequestId, row.Decision, row.Comment, row.RespondedAt,
            row.TerminalReason, row.ResponsePayload);

        PlanReviewContinuation continuation = coord.EvaluateDecision(new PlanReviewEvaluationInput
        {
            PlanId = state.PlanId,
            RoundNumber = state.RoundNumber,
            CurrentSteps = state.Steps,
            SpecialistKeys = state.SpecialistKeys,
        }, result);

        switch (continuation.Kind)
        {
            case PlanReviewContinuationKind.Approved:
                return await ExecuteApprovedPlanAsync(
                    sp, planStore, plan, state,
                    continuation.ApprovedSteps ?? state.Steps,
                    continuation.TerminalReason, ct,
                    // Preserve the completed prefix produced before a mid-plan
                    // [[REPLAN]] suspension (or a previous replan round). The
                    // executor only runs the reviewer-approved remainder, so
                    // ExecuteApprovedPlanAsync flattens this prefix's results
                    // and charts into the final broadcast (finding 2, #145).
                    resumeCompletedSteps: state.CompletedSteps);

            case PlanReviewContinuationKind.Terminal:
                await FinaliseAsFailedAsync(planStore, plan, state.Subject,
                    $"{continuation.TerminalReason}: {continuation.FailureMessage}", sp, ct);
                await BroadcastFinalAsync(sp, plan.PlanId, state.Subject, state.SessionId,
                    BuildTerminalReply(continuation.TerminalReason), continuation.TerminalReason);
                return PlanReviewCompletionResult.TerminatedWithoutExecution(
                    continuation.TerminalReason,
                    continuation.FailureMessage);

            case PlanReviewContinuationKind.NeedsReplan:
                {
                    // Rehydrate the roster from the current process's DI so we
                    // replan against the same specialists the executor will run.
                    IReadOnlyList<ISpecialistAgent> roster =
                        [.. sp.GetRequiredService<IEnumerable<ISpecialistAgent>>()];
                    PlanBuildResult? replanned;
                    try
                    {
                        replanned = await coord.ReplanAsync(
                            state.Request, continuation.RejectionFeedback,
                            roster, state.DetectedIntents, ct);
                    }
                    catch (Exception ex) when (AzureAiGatewayException.Contains(ex))
                    {
                        // The rejection is already durable: there is no pending review
                        // to resume if the gateway cannot generate the next proposal.
                        const string reason = PlanReviewTerminalReason.ReplanFailed;
                        const string reply = "The plan could not be revised because the AI gateway call failed.";
                        _logger.LogWarning(ex, "Gateway replan failed for plan {PlanId}.", plan.PlanId);
                        await FinaliseAsFailedAsync(planStore, plan, state.Subject, $"{reason}: {reply}", sp, ct);
                        await BroadcastFinalAsync(sp, plan.PlanId, state.Subject, state.SessionId, reply, reason);
                        return PlanReviewCompletionResult.TerminatedWithoutExecution(reason, reply);
                    }
                    if (replanned is null || replanned.IsUnusable)
                    {
                        string msg = replanned?.UnusableReason ?? "planner unavailable";
                        await FinaliseAsFailedAsync(planStore, plan, state.Subject,
                            $"{PlanReviewTerminalReason.ReplanExhausted}: {msg}", sp, ct);
                        await BroadcastFinalAsync(sp, plan.PlanId, state.Subject, state.SessionId,
                            BuildTerminalReply(PlanReviewTerminalReason.ReplanExhausted),
                            PlanReviewTerminalReason.ReplanExhausted);
                        return PlanReviewCompletionResult.TerminatedWithoutExecution(
                            PlanReviewTerminalReason.ReplanExhausted, msg);
                    }

                    var nextSteps = replanned.Steps
                        .Select(s => new PlanReviewStepDto
                        {
                            SpecialistKey = s.SpecialistKey,
                            Intent = s.Intent,
                            Action = s.Action,
                        })
                        .ToList();

                    PlanReviewRoundHandle nextHandle = await coord.OpenRoundAsync(new PlanReviewOpenInput
                    {
                        PlanId = state.PlanId,
                        Subject = state.Subject,
                        SessionId = state.SessionId,
                        TenantId = state.TenantId,
                        Request = state.Request,
                        CurrentSteps = nextSteps,
                        SpecialistKeys = state.SpecialistKeys,
                        DetectedIntents = state.DetectedIntents,
                        RoundNumber = state.RoundNumber + 1,
                        RevisionReason = string.IsNullOrWhiteSpace(continuation.RejectionFeedback)
                            ? "Reviewer rejected the previous plan."
                            : "Reviewer feedback: " + continuation.RejectionFeedback,
                        TraceId = state.TraceId,
                        ParentSpanId = state.ParentSpanId,
                        PrincipalKey = state.PrincipalKey,
                        // Carry the completed prefix into the next round so a
                        // multi-round replan chain never drops results that
                        // succeeded before an earlier [[REPLAN]] suspension
                        // (finding 2, #145).
                        CompletedSteps = state.CompletedSteps,
                    }, ct);

                    // Broadcast that a new review round is waiting.
                    IHubContext<TelemetryHub>? hub = sp.GetService<IHubContext<TelemetryHub>>();
                    // Session-scoped delivery (#141): the next-round event
                    // reveals the plan id and reviewer request id of another
                    // subject's in-flight plan and MUST NOT reach other
                    // clients. Route it through the owning session's group;
                    // fail closed on missing identity.
                    await SendToOwningSessionAsync(
                        hub, state.SessionId, "plan_review_next_round", new
                        {
                            planId = state.PlanId,
                            requestId = nextHandle.RequestId,
                            round = nextHandle.RoundNumber,
                        }, ct);

                    return PlanReviewCompletionResult.SuspendedForNextRound(
                        nextHandle.RequestId, nextHandle.RoundNumber);
                }

            default:
                return PlanReviewCompletionResult.NoOp($"unknown continuation kind {continuation.Kind}");
        }
    }

    // ── Clarification branch ─────────────────────────────────────────────

    private async Task<PlanReviewCompletionResult> ResolveClarificationAsync(
        IServiceProvider sp,
        IPlanStore planStore,
        PlanDetailDto plan,
        PlanReviewCheckpointState state,
        CancellationToken ct)
    {
        IApprovalGate gate = sp.GetRequiredService<IApprovalGate>();
        ApprovalRequest? row = await FindLatestRowForPlanAsync(
            gate, plan.PlanId, state.Subject, ApprovalKind.Clarification, ct);
        if (row is null)
            return PlanReviewCompletionResult.NoOp("no clarification row for plan yet");
        if (row.Decision == ApprovalDecision.Pending)
            return PlanReviewCompletionResult.NoOp("clarification row still pending");

        ApprovalResult result = new(
            row.RequestId, row.Decision, row.Comment, row.RespondedAt,
            row.TerminalReason, row.ResponsePayload);
        PlanClarificationResult clarification = PlanClarifier.InterpretAnswer(result);

        if (!clarification.IsAnswered)
        {
            await FinaliseAsFailedAsync(planStore, plan, state.Subject,
                $"{clarification.TerminalReason}: reviewer did not provide a usable answer.",
                sp, ct);
            await BroadcastFinalAsync(sp, plan.PlanId, state.Subject, state.SessionId,
                BuildTerminalReply(clarification.TerminalReason), clarification.TerminalReason);
            return PlanReviewCompletionResult.TerminatedWithoutExecution(
                clarification.TerminalReason, "no usable clarification answer");
        }

        // Substitute the answer as the paused step's Result, then execute the
        // remaining steps AFTER the paused step.
        //
        // Index-rebase note (#141): the executor stores <c>state.Steps</c>
        // rebased to start at the pause — see PlanExecutor.SuspendForClarificationAsync
        // which writes <c>execution.Plan.Steps.Skip(stepIndex)</c>. Element 0
        // of <c>state.Steps</c> IS the paused (CLARIFY) step; elements 1..N
        // are the post-pause specialists that still need to run.
        //
        // The previous implementation indexed <c>state.Steps</c> with
        // <c>state.PausedAtStepIndex</c> — the ORIGINAL plan index — so on any
        // plan that paused past index 0 it (a) recorded the wrong step as the
        // "answer" transcript and (b) skipped the first post-pause specialist
        // entirely. Rebase against element 0 instead, and take the true
        // remaining as <c>Skip(1)</c>. The persisted
        // <see cref="PlanReviewCompletedStep.StepIndex"/> keeps the original
        // index so downstream numbering is unchanged.
        int pauseIndex = state.PausedAtStepIndex ?? 0;
        List<PlanReviewCompletedStep> priorCompleted =
            [.. state.CompletedSteps ?? []];

        PlanReviewStepDto paused = state.Steps.Count > 0
            ? state.Steps[0]
            : new PlanReviewStepDto
            {
                SpecialistKey = "clarification",
                Intent = "clarification",
                Action = "clarification",
            };
        priorCompleted.Add(new PlanReviewCompletedStep
        {
            StepIndex = pauseIndex,
            SpecialistKey = paused.SpecialistKey,
            Intent = paused.Intent,
            Action = paused.Action,
            Result = clarification.Answer ?? string.Empty,
            InputTokens = 0,
            OutputTokens = 0,
            TotalTokens = 0,
            DurationMs = 0,
        });

        // Transition the persisted step row that was paused mid-plan out of
        // Pending. Without this, a subsequent GET /api/plans/{planId} keeps
        // reporting an answered clarification as awaiting reviewer input,
        // which breaks downstream reconciliation (finding 1b, #145). The
        // update is best-effort: a store fault must not derail the resume
        // path itself (the completion is finalized further down).
        if (!string.IsNullOrWhiteSpace(state.PausedStepId))
        {
            try
            {
                await planStore.UpdateStepAsync(new PlanStepUpdate
                {
                    StepId = state.PausedStepId,
                    PlanId = plan.PlanId,
                    Subject = state.Subject,
                    Status = PlanStepStatus.Completed,
                    Result = clarification.Answer ?? string.Empty,
                    CompletedAt = DateTimeOffset.UtcNow,
                }, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Could not transition paused step {StepId} to Completed on clarification resume for plan {PlanId}.",
                    state.PausedStepId, plan.PlanId);
            }
        }

        IReadOnlyList<PlanReviewStepDto> remaining =
            [.. state.Steps.Skip(1)];
        return await ExecuteApprovedPlanAsync(
            sp, planStore, plan, state,
            remaining,
            PlanReviewTerminalReason.ReviewerApproved,
            ct,
            resumeCompletedSteps: priorCompleted);
    }

    // ── Shared execute path ──────────────────────────────────────────────

    private async Task<PlanReviewCompletionResult> ExecuteApprovedPlanAsync(
        IServiceProvider sp,
        IPlanStore planStore,
        PlanDetailDto plan,
        PlanReviewCheckpointState state,
        IReadOnlyList<PlanReviewStepDto> effectiveSteps,
        string terminalReason,
        CancellationToken ct,
        IReadOnlyList<PlanReviewCompletedStep>? resumeCompletedSteps = null)
    {
        // Move plan to Running and materialise step ids so the executor and
        // store agree on the same shape.
        var effectivePlan = new PlanBuildResult
        {
            Steps = [.. effectiveSteps.Select(s => new PlannerStep
            {
                SpecialistKey = s.SpecialistKey,
                Intent = s.Intent,
                Action = s.Action,
            })],
        };

        // Reuse the CANONICAL step ids the plan was created with
        // (`{planId}-s{index}`) rather than minting a round-scoped
        // `{planId}-r{round}-s{index}` set.
        //
        // The round-scoped scheme assumed the resume path would persist a
        // parallel set of step rows, but it never did — the writes were built
        // and dropped. The executor therefore issued UpdateStepAsync against
        // ids with no matching row (a silent no-op, since the UPDATE matches on
        // StepId AND PlanId), the original rows stayed Pending, and the
        // terminal-status sweep in SqlitePlanStore swept them to Skipped. Net
        // effect: an approved plan that really ran — real tool calls, real
        // tokens, real answer — reported 0/N progress with every step "skipped".
        //
        // Reusing the canonical ids makes the executor drive the rows that
        // actually exist: Pending -> Running -> Completed. The sweep then finds
        // nothing Pending/Running at terminal time and leaves them alone.
        //
        // Per-round step history is not lost by this: only the final approved
        // round ever executes. Earlier rejected rounds never advance a step
        // beyond Pending, so there is no per-round result to preserve.
        //
        // Limitation: if a reviewer EDITS the plan to have more steps than the
        // original, ids past the original count have no row and those updates
        // still no-op. That was already true before this change.
        var stepIds = new List<string>(effectivePlan.Steps.Count);
        int offset = resumeCompletedSteps?.Count ?? 0;
        for (int i = 0; i < effectivePlan.Steps.Count; i++)
        {
            stepIds.Add($"{plan.PlanId}-s{offset + i}");
        }

        // Persist the resolved (edited/approved) plan onto the same row.
        await planStore.UpdatePlanStatusAsync(new PlanStatusUpdate
        {
            PlanId = plan.PlanId,
            Subject = state.Subject,
            Status = PlanStatus.Running,
            UpdatedAt = DateTimeOffset.UtcNow,
        }, ct);

        // Roster + lookup from the CURRENT process's DI so the resume is
        // self-contained (no cross-process handle references).
        IReadOnlyList<ISpecialistAgent> roster =
            [.. sp.GetRequiredService<IEnumerable<ISpecialistAgent>>()];
        var lookup = roster.ToDictionary(s => s.Key, s => s, StringComparer.OrdinalIgnoreCase);

        var executionRequest = new PlanExecutionRequest
        {
            PlanId = plan.PlanId,
            Subject = state.Subject,
            PrincipalKey = state.PrincipalKey ?? state.Subject,
            SessionId = state.SessionId,
            TraceId = state.TraceId ?? Guid.NewGuid().ToString("N"),
            ParentSpanId = state.ParentSpanId,
            Request = state.Request,
            History = null,
            User = null,
            Plan = effectivePlan,
            StepIds = stepIds,
            SpecialistLookup = lookup,
            // Cumulative offset so emitted span tags and PlanStepResult
            // indices report the true step position (offset+i), not the
            // local 0-based index into the post-resume slice (finding 1a, #145).
            StepIndexOffset = offset,
        };

        PlanExecutor executor = sp.GetRequiredService<PlanExecutor>();
        PlanExecutionOutcome outcome;
        try
        {
            outcome = await executor.ExecuteAsync(executionRequest, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Genuine caller cancel — propagate. The caller's cancellation
            // path takes responsibility for the plan record.
            throw;
        }
        catch (Exception ex)
        {
            // The plan row was just claimed as Running above. If the executor
            // (or its finally block, which writes the terminal status) throws
            // and we return without settling the row, the plan strands in
            // Running forever — the restart-recovery sweep only picks up
            // Awaiting* rows (finding 3, #145). Finalize the row as Failed
            // and broadcast a terminal reply so the reviewer surface stops
            // waiting. Both writes are best-effort to survive a nested store
            // fault.
            _logger.LogError(ex,
                "PlanExecutor.ExecuteAsync threw for plan {PlanId} after the Running claim; finalizing as Failed.",
                plan.PlanId);
            const string reason = PlanReviewTerminalReason.ExecutionFailed;
            const string reply = "The plan failed during execution.";
            try
            {
                await FinaliseAsFailedAsync(planStore, plan, state.Subject, $"{reason}: {reply}", sp, ct);
            }
            catch (Exception nested)
            {
                _logger.LogError(nested,
                    "Failed to persist Failed status for plan {PlanId} after executor fault; restart recovery must clean up.",
                    plan.PlanId);
            }
            try
            {
                await BroadcastFinalAsync(sp, plan.PlanId, state.Subject, state.SessionId, reply, reason);
            }
            catch (Exception nested)
            {
                _logger.LogWarning(nested,
                    "Failed to broadcast terminal reply for plan {PlanId} after executor fault.",
                    plan.PlanId);
            }
            return PlanReviewCompletionResult.ExecutionStopped(reason, reply);
        }

        // If the executor asks to pause for clarification / replan, hand off.
        if (outcome.Status == PlanStatus.AwaitingClarification
            && outcome.ClarificationHandle is { } clarHandle)
        {
            return PlanReviewCompletionResult.SuspendedForClarification(
                clarHandle.RequestId, clarHandle.CheckpointId);
        }

        if (outcome.Status == PlanStatus.AwaitingReview
            && outcome.ReviewHandle is { } reviewHandle)
        {
            return PlanReviewCompletionResult.SuspendedForNextRound(
                reviewHandle.RequestId, reviewHandle.RoundNumber);
        }

        if (outcome.FailureReply is { } failure)
        {
            // ExecuteAsync has already persisted the failed plan and individual
            // step outcomes. Never replace that failure with an approved transcript.
            string reason = outcome.Status == PlanStatus.Cancelled
                ? PlanReviewTerminalReason.ExecutionCancelled : PlanReviewTerminalReason.ExecutionFailed;
            await BroadcastFinalAsync(sp, plan.PlanId, state.Subject, state.SessionId, failure, reason);
            return PlanReviewCompletionResult.ExecutionStopped(reason, failure, outcome);
        }

        // Compose the final reply from step transcripts (approved-review path
        // + any resumed clarification prefixes).
        string composed = ComposeFinalReply(resumeCompletedSteps, outcome);

        // Output guardrail + PII filter — parity with /api/chat single-
        // specialist path.
        GuardrailsMiddleware guardrails = sp.GetRequiredService<GuardrailsMiddleware>();
        string filtered = await guardrails.FilterOutputAsync(composed, state.Subject, ct);

        // Chart propagation on the resume path (#137): specialists on an
        // approved / edited / clarification-resumed plan emit ChartSpecs
        // exactly the same way they do on the fast path and on the
        // immediate plan-first branch. Prior to this change, the resume
        // path composed the final reply text but silently dropped every
        // chart the executor produced — the SignalR broadcast delivered
        // <c>reply</c> only, so ADR-006's "9 chart types render on both
        // paths" invariant broke as soon as a plan needed reviewer
        // approval. We flatten Charts in specialist order (mirroring
        // <see cref="PlanOrchestrationResult.Charts"/>) so a plan resumed
        // by the reviewer surface delivers the same chart list a plan
        // that never needed review would.
        //
        // On the clarification-resume path, <paramref name="resumeCompletedSteps"/>
        // carries the pre-suspend transcript. Those steps' charts must survive
        // the pause too, so they're flattened ahead of the post-resume outcome
        // steps to preserve specialist order.
        IReadOnlyList<ChartSpec> planCharts =
        [
            .. (resumeCompletedSteps ?? []).SelectMany(s => s.Charts ?? []),
            .. outcome.Steps.SelectMany(s => s.Charts ?? []),
        ];

        await FinaliseAsCompletedAsync(planStore, plan.PlanId, state.Subject,
            filtered, terminalReason, outcome, ct);

        // Chat-turn parity — mirror the trio the single-specialist branch fires.
        await ApplyChatTurnParityAsync(sp, plan, state, filtered, outcome, ct);

        await BroadcastFinalAsync(sp, plan.PlanId, state.Subject, state.SessionId,
            filtered, terminalReason, planCharts);

        return PlanReviewCompletionResult.Executed(filtered, outcome, planCharts);
    }

    private static string ComposeFinalReply(
        IReadOnlyList<PlanReviewCompletedStep>? resumeCompletedSteps,
        PlanExecutionOutcome outcome)
    {
        // #301: two-step plans used to concatenate raw specialist replies with
        // a bare `---`, producing two independently-written whole answers —
        // each with its own "Bottom line" and follow-up pitch — that read as
        // the assistant answering twice and contradicting itself. Composition
        // now goes through PlanAnswerComposer, which attributes each step,
        // strips trailing "If you want, I can also…" offers, and keeps a
        // single-step reply natural and unattributed.
        string composed = PlanAnswerComposer.Compose(resumeCompletedSteps, outcome);
        return composed.Length > 0 ? composed : "The plan-first orchestrator produced no output.";
    }

    private static string BuildTerminalReply(string terminalReason) => terminalReason switch
    {
        PlanReviewTerminalReason.ReviewTimedOut =>
            "The plan was not executed because reviewer approval timed out.",
        PlanReviewTerminalReason.ReplanExhausted =>
            "The plan was not executed because the reviewer rejected every revision within the configured limit.",
        PlanReviewTerminalReason.EditedToEmpty =>
            "The plan was not executed because the reviewer edited it down to zero steps.",
        PlanReviewTerminalReason.EditInvalid =>
            "The plan was not executed because the reviewer's edited step list referenced an unknown specialist.",
        PlanReviewTerminalReason.ClarificationInvalid =>
            "The plan was not executed because the mid-plan clarification response was not usable.",
        _ => "The plan was not executed because the reviewer declined to approve it.",
    };

    private static async Task<ApprovalRequest?> FindLatestRowForPlanAsync(
        IApprovalGate gate, string planId, string subject, string kind, CancellationToken ct)
    {
        IReadOnlyList<ApprovalRequest> pending = await gate.GetPendingAsync(subject, ct);
        ApprovalRequest? bestPending = pending
            .Where(r => string.Equals(r.Context.PlanId, planId, StringComparison.Ordinal)
                && string.Equals(r.Context.Kind, kind, StringComparison.Ordinal))
            .OrderByDescending(r => r.Context.RoundNumber)
            .ThenByDescending(r => r.CreatedAt)
            .FirstOrDefault();
        if (bestPending is not null) return bestPending;

        IReadOnlyList<ApprovalRequest> history = await gate.GetHistoryAsync(500, ct);
        return history
            .Where(r => string.Equals(r.Context.PlanId, planId, StringComparison.Ordinal)
                && string.Equals(r.Context.UserId, subject, StringComparison.Ordinal)
                && string.Equals(r.Context.Kind, kind, StringComparison.Ordinal))
            .OrderByDescending(r => r.Context.RoundNumber)
            .ThenByDescending(r => r.RespondedAt ?? r.CreatedAt)
            .FirstOrDefault();
    }

    private static async Task FinaliseAsFailedAsync(
        IPlanStore planStore,
        PlanDetailDto plan,
        string subject,
        string failureReason,
        IServiceProvider sp,
        CancellationToken ct)
    {
        await planStore.UpdatePlanStatusAsync(new PlanStatusUpdate
        {
            PlanId = plan.PlanId,
            Subject = subject,
            Status = PlanStatus.Failed,
            FailureReason = failureReason,
            UpdatedAt = DateTimeOffset.UtcNow,
        }, ct);
    }

    private static async Task FinaliseAsCompletedAsync(
        IPlanStore planStore,
        string planId,
        string subject,
        string finalReply,
        string terminalReason,
        PlanExecutionOutcome outcome,
        CancellationToken ct)
    {
        // Preserve the reply on the plan record so a later GET /api/plans/{id}
        // returns the same text the reviewer/subject saw on the SignalR
        // broadcast. The FailureReason column doubles as the terminal transcript
        // marker keyed by <c>PlanReviewFinalReply</c> prefix so downstream
        // consumers don't need a schema change.
        string payload = "PlanReviewFinalReply::" + terminalReason + "::" + finalReply;
        await planStore.UpdatePlanStatusAsync(new PlanStatusUpdate
        {
            PlanId = planId,
            Subject = subject,
            Status = outcome.Status is PlanStatus.Completed
                or PlanStatus.Failed or PlanStatus.Cancelled
                    ? outcome.Status : PlanStatus.Completed,
            FailureReason = payload,
            TotalInputTokens = outcome.Steps.Sum(s => s.InputTokens),
            TotalOutputTokens = outcome.Steps.Sum(s => s.OutputTokens),
            TotalTokens = outcome.Steps.Sum(s => s.TotalTokens),
            TotalDurationMs = outcome.DurationMs,
            UpdatedAt = DateTimeOffset.UtcNow,
        }, ct);
    }

    private async Task ApplyChatTurnParityAsync(
        IServiceProvider sp,
        PlanDetailDto plan,
        PlanReviewCheckpointState state,
        string filteredReply,
        PlanExecutionOutcome outcome,
        CancellationToken ct)
    {
        try
        {
            IAuditLog auditLog = sp.GetRequiredService<IAuditLog>();
            ConversationExporter exporter = sp.GetRequiredService<ConversationExporter>();
            ISessionStore? sessionStore = sp.GetService<ISessionStore>();
            IOptions<SessionPersistenceOptions>? sessionOpts =
                sp.GetService<IOptions<SessionPersistenceOptions>>();
            ITenantProvider tenantProvider = sp.GetRequiredService<ITenantProvider>();

            int totalTokens = outcome.Steps.Sum(s => s.TotalTokens);
            var duration = TimeSpan.FromMilliseconds(outcome.DurationMs);

            await auditLog.LogAsync(new AuditEntry(
                Guid.NewGuid().ToString("N"),
                DateTime.UtcNow, state.Subject, "planner",
                $"chat.plan.review.resolve",
                state.Request[..Math.Min(200, state.Request.Length)],
                filteredReply[..Math.Min(200, filteredReply.Length)],
                totalTokens, duration), ct);

            string? sessionId = state.SessionId;
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                await exporter.TrackMessageAsync(sessionId, new TrackedMessage
                {
                    Role = "user",
                    Content = state.Request,
                }, ct);
                await exporter.TrackMessageAsync(sessionId, new TrackedMessage
                {
                    Role = "assistant",
                    Content = filteredReply,
                    AgentId = "planner",
                    DurationMs = outcome.DurationMs,
                    Tokens = totalTokens,
                }, ct);

                bool persistenceEnabled = sessionStore is not null
                    && sessionOpts is not null
                    && sessionOpts.Value.Enabled;
                if (persistenceEnabled)
                {
                    string? tenantId = tenantProvider.GetTenant()?.Company;
                    DateTimeOffset now = DateTimeOffset.UtcNow;
                    await sessionStore!.PersistTurnAsync(new SessionTurnWrite
                    {
                        SessionId = sessionId,
                        Subject = state.Subject,
                        TenantId = tenantId,
                        Role = "user",
                        Content = state.Request,
                        RoutingIntent = "plan",
                        RoutingAgentKey = "planner",
                        RoutingConfidence = 0,
                        Timestamp = now,
                    }, ct);
                    await sessionStore.PersistTurnAsync(new SessionTurnWrite
                    {
                        SessionId = sessionId,
                        Subject = state.Subject,
                        TenantId = tenantId,
                        Role = "assistant",
                        Content = filteredReply,
                        AgentId = "planner",
                        RoutingIntent = "plan",
                        RoutingAgentKey = "planner",
                        RoutingConfidence = 0,
                        InputTokens = outcome.Steps.Sum(s => s.InputTokens),
                        OutputTokens = outcome.Steps.Sum(s => s.OutputTokens),
                        TotalTokens = totalTokens,
                        SpanSummary = JsonSerializer.Serialize(new
                        {
                            agent = "planner",
                            planId = plan.PlanId,
                            status = outcome.Status,
                            steps = outcome.Steps.Count,
                            durationMs = outcome.DurationMs,
                        }),
                        Timestamp = now,
                    }, ct);
                }
            }
        }
        catch (Exception ex)
        {
            // Chat-turn parity is best-effort by design (mirrors ChatEndpoints).
            _logger.LogWarning(ex,
                "Chat-turn parity write failed for plan {PlanId}; final response was still delivered.",
                plan.PlanId);
        }
    }

    private async Task BroadcastFinalAsync(
        IServiceProvider sp, string planId, string subject, string? sessionId,
        string reply, string terminalReason,
        IReadOnlyList<ChartSpec>? charts = null)
    {
        IHubContext<TelemetryHub>? hub = sp.GetService<IHubContext<TelemetryHub>>();
        // Session-scoped delivery (#141): the plan_final_response payload
        // carries subject-identifying content — subject id, the full reply
        // text, and any specialist chart data — so it MUST be delivered to
        // the owning session's group only. See <see cref="SendToOwningSessionAsync"/>
        // for the fail-closed semantics on missing session identity.
        //
        // Charts flattened in specialist order — matches the
        // ChatResponse.Charts contract on the fast path so the client
        // renders identical charts regardless of whether the plan was
        // executed immediately or resumed via the review surface. Null
        // or empty means the specialists produced no charts on this
        // turn. Non-terminal (early replan / clarification) broadcasts
        // don't reach this method — those go via plan_review_next_round
        // instead.
        await SendToOwningSessionAsync(
            hub, sessionId, "plan_final_response", new
            {
                planId,
                subject,
                reply,
                terminalReason,
                charts = charts is { Count: > 0 } ? charts : null,
            });
    }

    /// <summary>
    /// Session-scoped SignalR delivery for plan-path events (#141). Sends the
    /// payload to <c>Clients.Group(sessionId)</c> — the same group the
    /// <see cref="TelemetryHub.JoinSession"/> ownership gate populates — so
    /// only the plan's owning subject receives it. A null/whitespace
    /// <paramref name="sessionId"/> fails closed: the send is suppressed with
    /// a warning and the caller MUST NOT fall back to <c>Clients.All</c> or
    /// any other broadcast surface. That matches the existing session-scoped
    /// telemetry model (see <c>ISessionOwnershipRegistry</c>, issue #92) and
    /// contains any regression that lets a plan record land without a
    /// session id.
    /// </summary>
    private async Task SendToOwningSessionAsync(
        IHubContext<TelemetryHub>? hub,
        string? sessionId,
        string method,
        object payload,
        CancellationToken ct = default)
    {
        if (hub is null)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            _logger.LogWarning(
                "Plan-path SignalR event {Method} suppressed: session identity is missing on the resolved plan; refusing to broadcast to Clients.All to avoid cross-session leak.",
                method);
            return;
        }
        await hub.Clients.Group(sessionId).SendAsync(method, payload, ct);
    }
}

/// <summary>Outcome of one call to <see cref="PlanReviewCompletionService.ResolveAsync"/>.</summary>
public sealed record PlanReviewCompletionResult
{
    public required PlanReviewCompletionKind Kind { get; init; }
    public string? Reply { get; init; }
    public string? TerminalReason { get; init; }
    public string? FailureMessage { get; init; }
    public string? NextRequestId { get; init; }
    public int? NextRoundNumber { get; init; }
    public string? ClarificationRequestId { get; init; }
    public string? ClarificationCheckpointId { get; init; }
    public PlanExecutionOutcome? ExecutionOutcome { get; init; }

    /// <summary>
    /// Charts collected from every executed step on the resume path,
    /// flattened in specialist order. Only populated on the
    /// <see cref="PlanReviewCompletionKind.Executed"/> branch. Empty when
    /// no specialist emitted a chart; never <see langword="null"/> so
    /// callers can iterate unconditionally.
    /// </summary>
    public IReadOnlyList<ChartSpec> Charts { get; init; } = [];

    public static PlanReviewCompletionResult Executed(
        string reply,
        PlanExecutionOutcome outcome,
        IReadOnlyList<ChartSpec>? charts = null) => new()
        {
            Kind = PlanReviewCompletionKind.Executed,
            Reply = reply,
            ExecutionOutcome = outcome,
            Charts = charts ?? [],
        };

    public static PlanReviewCompletionResult ExecutionStopped(string reason, string message, PlanExecutionOutcome? outcome = null) => new()
    {
        Kind = PlanReviewCompletionKind.ExecutionStopped,
        TerminalReason = reason,
        FailureMessage = message,
        ExecutionOutcome = outcome,
    };

    public static PlanReviewCompletionResult SuspendedForNextRound(string requestId, int round) => new()
    {
        Kind = PlanReviewCompletionKind.SuspendedForNextRound,
        NextRequestId = requestId,
        NextRoundNumber = round,
    };

    public static PlanReviewCompletionResult SuspendedForClarification(string requestId, string checkpointId) => new()
    {
        Kind = PlanReviewCompletionKind.SuspendedForClarification,
        ClarificationRequestId = requestId,
        ClarificationCheckpointId = checkpointId,
    };

    public static PlanReviewCompletionResult TerminatedWithoutExecution(string reason, string? failure) => new()
    {
        Kind = PlanReviewCompletionKind.TerminatedWithoutExecution,
        TerminalReason = reason,
        FailureMessage = failure,
    };

    public static PlanReviewCompletionResult NoOp(string reason) => new()
    {
        Kind = PlanReviewCompletionKind.NoOp,
        FailureMessage = reason,
    };
}

public enum PlanReviewCompletionKind
{
    Executed,
    SuspendedForNextRound,
    SuspendedForClarification,
    TerminatedWithoutExecution,
    NoOp,
    ExecutionStopped,
}
