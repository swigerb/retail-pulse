using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using RetailPulse.Api.Agents;
using RetailPulse.Api.Agents.Planning;
using RetailPulse.Api.Approval;
using RetailPulse.Api.Caching;
using RetailPulse.Api.Endpoints;
using RetailPulse.Api.Guardrails;
using RetailPulse.Api.Hubs;
using RetailPulse.Api.Memory;
using RetailPulse.Api.Middleware;
using RetailPulse.Api.Models;
using RetailPulse.Api.Observability;
using RetailPulse.Api.Persistence;
using RetailPulse.Api.Rag;
using RetailPulse.Api.Tracing;
using RetailPulse.Contracts;
using RetailPulse.Contracts.Approval;
using RetailPulse.Contracts.Caching;
using RetailPulse.Contracts.Guardrails;
using RetailPulse.Contracts.Memory;
using RetailPulse.Contracts.Observability;
using RetailPulse.Contracts.Persistence;
using RetailPulse.Contracts.Rag;
using RetailPulse.Contracts.Routing;
using RetailPulse.Contracts.Tracing;
using RetailPulse.Tests.Approval;
using RetailPulse.Tests.Fixtures;
using RetailPulse.Tests.OpenAI;
using RetailPulse.Tests.TestInfrastructure;

namespace RetailPulse.Tests.Endpoints;

// Real /api/chat, planner, specialist pipeline, OpenAI adapter, review checkpoint and SQLite.
// Only the wire is scripted: either the second call waits for cancellation, or it returns an error.
public sealed class GatewayPlanFailureTests : IDisposable
{
    private const string Subject = "plan-owner";
    private const string Session = "owner-session";
    private const string Question = "How many stores and products are there?";
    private const string Prefix = "First specialist's evidence";
    private const string PlanJson = /*lang=json,strict*/ """
        {"steps":[
          {"specialist_key":"first","intent":"stores","action":"Count stores"},
          {"specialist_key":"general","intent":"products","action":"Count products"}]}
        """;
    private readonly string _db = SqliteTestCleanup.NewDbPath("gateway_plan");
    private readonly ApprovalLifecycleTests.FakeClock _clock = new(DateTimeOffset.UnixEpoch);
    private readonly ConcurrentQueue<JsonElement> _notifications = new();
    private readonly ScriptedTransport _wire = new();
    private readonly ExecutionCancellationRegistry _cancellation = new();
    private static readonly TimeSpan StepDeadline = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData("step", HttpStatusCode.GatewayTimeout, PlanStatus.Failed, PlanStepStatus.TimedOut)]
    [InlineData("plan", HttpStatusCode.GatewayTimeout, PlanStatus.Failed, PlanStepStatus.TimedOut)]
    [InlineData("caller", (HttpStatusCode)499, PlanStatus.Cancelled, PlanStepStatus.Cancelled)]
    public async Task Second_gateway_call_distinguishes_server_deadlines_from_caller_cancel(
        string interruption, HttpStatusCode expectedHttp, string expectedPlan, string expectedStep)
    {
        TimeSpan? overallDeadline = interruption == "plan" ? StepDeadline / 2 : null;
        await using WebApplication app = await StartAsync(review: false, overallDeadline);
        using HttpClient client = app.GetTestClient();
        Task<HttpResponseMessage> post = PostChatAsync(client);
        await _wire.SecondCall.Task.WaitAsync(Watchdog);
        if (interruption == "caller")
            _cancellation.TryCancel(ExecutionCancellationRegistry.ChatScope, Session, Subject).Should().Be(ExecutionCancelResult.Cancelled);
        else
            _clock.Advance(overallDeadline ?? StepDeadline);

        using HttpResponseMessage response = await post.WaitAsync(Watchdog);
        response.StatusCode.Should().Be(expectedHttp);
        string body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain(Prefix);
        PlanDetailDto plan = await ReadOnlyPlanAsync();
        plan.Status.Should().Be(expectedPlan);
        plan.Steps[0].Result.Should().Be(Prefix);
        plan.Steps[0].Status.Should().Be(PlanStepStatus.Completed);
        plan.Steps[1].Status.Should().Be(expectedStep);
        if (interruption != "caller")
        {
            body.Should().Contain("request_timeout").And.Contain(plan.PlanId);
            plan.FailureReason.Should().Be(plan.Steps[1].Error).And.NotBeNullOrWhiteSpace();
        }
        await AssertNoSuccessfulTurnAsync(app);
    }

    [Theory]
    [InlineData(false, PlanStatus.Failed, PlanStepStatus.TimedOut, PlanReviewTerminalReason.ExecutionFailed)]
    [InlineData(true, PlanStatus.Cancelled, PlanStepStatus.Cancelled, PlanReviewTerminalReason.ExecutionCancelled)]
    public async Task Interrupted_approved_plan_notifies_owner_without_publishing_the_prefix(
        bool cancelByCaller, string expectedPlan, string expectedStep, string reason)
    {
        await using WebApplication app = await StartAsync(review: true);
        string planId = await DecideAsync(app, reject: false);
        Task<PlanReviewCompletionResult> resolve = app.Services.GetRequiredService<PlanReviewCompletionService>()
            .ResolveAsync(planId, Subject);
        await _wire.SecondCall.Task.WaitAsync(Watchdog);
        if (cancelByCaller)
            _cancellation.TryCancel(ExecutionCancellationRegistry.PlanScope, planId, Subject).Should().Be(ExecutionCancelResult.Cancelled);
        else
            _clock.Advance(StepDeadline);

        (await resolve.WaitAsync(Watchdog)).Kind.Should().Be(PlanReviewCompletionKind.ExecutionStopped);
        PlanDetailDto plan = await ReadOnlyPlanAsync();
        plan.Status.Should().Be(expectedPlan);
        plan.Steps.Select(s => s.Status).Should().Equal(PlanStepStatus.Completed, expectedStep);
        plan.FailureReason.Should().Be(plan.Steps[1].Error).And.NotBeNullOrWhiteSpace().And.NotContain(Prefix);
        AssertFailureNotification(planId, reason);
        await AssertNoSuccessfulTurnAsync(app);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Reject_with_feedback_then_gateway_failure_settles_review_once(HttpStatusCode status)
    {
        _wire.Failure = status;
        await using WebApplication app = await StartAsync(review: true);
        string planId = await DecideAsync(app, reject: true);
        PlanReviewCompletionService completion = app.Services.GetRequiredService<PlanReviewCompletionService>();
        PlanReviewCompletionResult result = await completion.ResolveAsync(planId, Subject);

        result.Kind.Should().Be(PlanReviewCompletionKind.TerminatedWithoutExecution);
        _wire.SecondBody.Should().Contain("Use the revised scope");
        PlanDetailDto plan = await ReadOnlyPlanAsync();
        plan.Status.Should().Be(PlanStatus.Failed);
        plan.FailureReason.Should().Contain(PlanReviewTerminalReason.ReplanFailed);
        plan.Steps.Should().OnlyContain(s => s.Status == PlanStepStatus.Skipped);
        (await app.Services.GetRequiredService<IApprovalGate>().GetPendingAsync(Subject)).Should().BeEmpty();
        (await completion.ResolveAsync(planId, Subject)).Kind.Should().Be(PlanReviewCompletionKind.NoOp);
        AssertFailureNotification(planId, PlanReviewTerminalReason.ReplanFailed);
    }

    private static Task<HttpResponseMessage> PostChatAsync(HttpClient client) =>
        client.PostAsJsonAsync("/api/chat", new ChatRequest(Question, SessionId: Session));

    private static async Task<string> DecideAsync(WebApplication app, bool reject)
    {
        using HttpClient client = app.GetTestClient();
        using HttpResponseMessage accepted = await PostChatAsync(client);
        accepted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        JsonElement row = await accepted.Content.ReadFromJsonAsync<JsonElement>();
        IApprovalGate gate = app.Services.GetRequiredService<IApprovalGate>();
        await gate.RespondAsync(row.GetProperty("reviewRequestId").GetString()!,
            reject ? ApprovalDecision.Rejected : ApprovalDecision.Approved, "decision",
            JsonSerializer.Serialize(new PlanReviewResponsePayload
            {
                Kind = reject ? PlanReviewKinds.Reject : PlanReviewKinds.Approve,
                Feedback = reject ? "Use the revised scope" : null,
            }));
        return row.GetProperty("planId").GetString()!;
    }

    private async Task<PlanDetailDto> ReadOnlyPlanAsync()
    {
        var reader = new SqlitePlanStore(_db, NullLogger<SqlitePlanStore>.Instance);
        PlanSummaryDto row = (await reader.ListPlansForSubjectAsync(Subject)).Should().ContainSingle().Subject;
        return (await reader.GetPlanAsync(Subject, row.PlanId))!;
    }

    private static async Task AssertNoSuccessfulTurnAsync(WebApplication app)
    {
        IResponseCache cache = app.Services.GetRequiredService<IResponseCache>();
        (await cache.GetAsync(CacheHelpers.BuildCacheKey("pre-route", Question))).Should().BeNull();
        (await app.Services.GetRequiredService<ConversationExporter>().GetPreviewAsync(Session, 10)).Should().BeNull();
    }

    private void AssertFailureNotification(string planId, string reason)
    {
        JsonElement payload = _notifications.Should().ContainSingle().Subject;
        payload.GetProperty("planId").GetString().Should().Be(planId);
        payload.GetProperty("terminalReason").GetString().Should().Be(reason);
        payload.GetProperty("reply").GetString().Should().NotBeNullOrWhiteSpace().And.NotContain(Prefix);
    }

    private async Task<WebApplication> StartAsync(bool review, TimeSpan? overallDeadline = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        IServiceCollection services = builder.Services;
        services.AddAuthorization();
        services.AddSignalR();
        services.AddSingleton<IExecutionCancellationRegistry>(_cancellation);
        services.AddSingleton<IResponseCache, InMemoryResponseCache>();
        services.AddSingleton<IKnowledgeBase, InMemoryKnowledgeBase>();
        services.AddSingleton<RagContextProvider>();
        services.AddSingleton<ISuspiciousRequestLog, InMemorySuspiciousRequestLog>();
        services.AddSingleton<GuardrailsConfig>();
        services.AddSingleton<GuardrailsMiddleware>();
        services.AddSingleton<ConversationExporter>();
        services.AddSingleton<MemoryExtractionChannel>();
        services.AddSingleton<MemoryExtractionService>();
        services.AddSingleton<ConversationMemoryMiddleware>();
        var memory = new Mock<IConversationMemory>();
        memory.Setup(m => m.RecallAsync(Subject, Question, 5, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        services.AddSingleton(memory.Object);
        services.AddSingleton<StreamingMiddleware>();
        services.AddSingleton<StreamingProgressFeature>();
        services.AddSingleton<InMemoryTraceCollector>();
        services.AddSingleton<ITraceCollector>(sp => sp.GetRequiredService<InMemoryTraceCollector>());
        services.AddSingleton(Mock.Of<ICostTracker>());
        services.AddSingleton(Mock.Of<IAuditLog>());
        services.AddSingleton(Mock.Of<ITenantProvider>(p => p.GetTenant() == new TenantConfiguration()));

        // Strict addressing: resolving All, a different group or a direct client fails the test.
        var proxy = new Mock<IClientProxy>();
        proxy.Setup(p => p.SendCoreAsync("plan_final_response", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, object?[], CancellationToken>((_, args, _) => _notifications.Enqueue(JsonSerializer.SerializeToElement(args.Single())))
            .Returns(Task.CompletedTask);
        var clients = new Mock<IHubClients>(MockBehavior.Strict);
        clients.Setup(c => c.Group(Session)).Returns(proxy.Object);
        services.AddSingleton(Mock.Of<IHubContext<TelemetryHub>>(h => h.Clients == clients.Object));
        var router = new Mock<IAgentRouter>();
        router.Setup(r => r.RouteAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<ChatHistoryMessage>?>(),
            It.IsAny<UserContext?>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RoutingDecision("first", "stores", 0.9, ["stores", "products"]));
        services.AddSingleton(router.Object);
        ISpecialistAgent first = AgentTestFixtures.CreateMockSpecialist("first", ["stores"]);
        Mock.Get(first).Setup(s => s.HandleAsync(It.IsAny<ChatRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Contracts.ChatResponse(Prefix, Session, []));
        services.AddSingleton(first);
        IChatClient gateway = OpenAiChatClientFactoryTests.StandaloneClientForTransport(_wire);
        services.AddSingleton(gateway);
        services.AddSingleton<ISpecialistAgent>(AgentTestFixtures.CreateGeneralAgent(gateway));

        var options = new PlanPersistenceOptions { Enabled = true, StepTimeout = StepDeadline };
        if (overallDeadline.HasValue)
            options.PlanTimeout = overallDeadline.Value;
        services.AddSingleton(options);
        services.AddSingleton(Options.Create(options));
        services.AddSingleton<IPlanStore>(new SqlitePlanStore(_db, NullLogger<SqlitePlanStore>.Instance));
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton(new AgentDefinition { Key = "planner", Name = "planner", SystemPrompt = "Plan." });
        services.AddSingleton<PlanBuilder>();
        services.AddSingleton<PlanExecutor>();
        services.AddSingleton<PlanOrchestrator>();
        if (review)
        {
            services.AddSingleton(Options.Create(new PlanReviewOptions { Enabled = true, MaxReplanRounds = 1 }));
            services.AddSingleton<IApprovalGate>(_ => new SqliteApprovalGate(_db, NullLogger<SqliteApprovalGate>.Instance, timeProvider: _clock));
            services.AddSingleton<ICheckpointStore<JsonElement>>(_ => new FileSystemJsonCheckpointStore(Directory.CreateDirectory(_db + ".ckpt")));
            services.AddSingleton(sp => CheckpointManager.CreateJson(sp.GetRequiredService<ICheckpointStore<JsonElement>>(), customOptions: null));
            services.AddSingleton<PlanReviewCheckpointService>();
            services.AddSingleton<IPlanReviewReplanner, PlanBuilderReplanner>();
            services.AddSingleton<PlanReviewCoordinator>();
            services.AddSingleton<PlanReviewCompletionService>();
        }

        WebApplication app = builder.Build();
        app.Use(async (http, next) =>
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", Subject)], "test"));
            await next();
        });
        app.UseAuthorization();
        app.MapChatEndpoints(new AgentDefinition { Name = "test" });
        await app.StartAsync();
        return app;
    }

    private sealed class ScriptedTransport : HttpMessageHandler
    {
        private int _calls;
        public HttpStatusCode? Failure { get; set; }
        public string? SecondBody { get; private set; }
        public TaskCompletionSource SecondCall { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) == 1)
                return OpenAiChatClientFactoryTests.Completion(PlanJson);
            SecondBody = await request.Content!.ReadAsStringAsync(ct);
            SecondCall.TrySetResult();
            if (Failure is { } status)
                return new HttpResponseMessage(status) { Content = JsonContent.Create(new { error = new { message = "gateway unavailable" } }) };

            await Task.Delay(Timeout.InfiniteTimeSpan, ct).WaitAsync(Watchdog);
            throw new InvalidOperationException("The scripted call must only end through cancellation.");
        }
    }

    public void Dispose()
    {
        _wire.Dispose();
        SqliteTestCleanup.ReleaseAndDelete(_db);
        if (Directory.Exists(_db + ".ckpt")) Directory.Delete(_db + ".ckpt", recursive: true);
    }
}
