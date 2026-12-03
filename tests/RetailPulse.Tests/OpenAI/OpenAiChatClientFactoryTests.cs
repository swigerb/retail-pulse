using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Moq;
using RetailPulse.Api.OpenAI;
using RetailPulse.Api.OpenAI.Gateway;
using RetailPulse.Contracts.Gateway;
using ChatClient = OpenAI.Chat.ChatClient;
using ChatCompletion = OpenAI.Chat.ChatCompletion;
using OpenAIClientOptions = OpenAI.OpenAIClientOptions;
using StreamingChatCompletionUpdate = OpenAI.Chat.StreamingChatCompletionUpdate;
using UserChatMessage = OpenAI.Chat.UserChatMessage;

namespace RetailPulse.Tests.OpenAI;

/// <summary>
/// Drives the production <see cref="OpenAiChatClientFactory"/> (the one Program.cs registers) over a fake HTTP
/// transport, so each assertion is about the request that would reach the APIM AI Gateway. The typed
/// <c>ChatClient</c> calls are included on purpose: they are the calls that threw MissingMethodException,
/// before any request was sent, when the chat client came from Azure.AI.OpenAI 2.1.0 on OpenAI 2.15.0.
/// </summary>
public sealed class OpenAiChatClientFactoryTests
{
    private const string GatewayEndpoint = "https://apim.example.test/inference";
    private const string PrimaryDeployment = "gpt-5.4-mini-2026-03-17";
    private const string RouterDeployment = "gpt-router-mini";
    private const string DummyApimKey = "dummy-apim-key";
    private const string DummyBearerToken = "dummy-managed-identity-token";
    private const string ApiVersion = "2024-10-21";

    [Fact]
    public async Task CompleteChatAsync_PostsToTheGatewayDeploymentRoute_WithApiKeyHeader_AndParsesTheCompletion()
    {
        var handler = new RecordingHandler(_ => Completion("Hello from the gateway"));
        ChatClient client = CreateFactory(handler).CreateChatClient(PrimaryDeployment);

        ClientResult<ChatCompletion> result = await client.CompleteChatAsync(new UserChatMessage("hi"));

        result.Value.Content[0].Text.Should().Be("Hello from the gateway");
        RecordedRequest request = handler.Requests.Should().ContainSingle().Subject;
        AssertGatewayRequest(request, PrimaryDeployment);
        AssertApiKeyAuth(request, DummyApimKey);
    }

    [Fact]
    public void CompleteChat_Sync_PostsToTheGatewayDeploymentRoute_WithApiKeyHeader_AndParsesTheCompletion()
    {
        var handler = new RecordingHandler(_ => Completion("Hello from the gateway"));
        ChatClient client = CreateFactory(handler).CreateChatClient(PrimaryDeployment);

        ClientResult<ChatCompletion> result = client.CompleteChat(new UserChatMessage("hi"));

        result.Value.Content[0].Text.Should().Be("Hello from the gateway");
        RecordedRequest request = handler.Requests.Should().ContainSingle().Subject;
        AssertGatewayRequest(request, PrimaryDeployment);
        AssertApiKeyAuth(request, DummyApimKey);
    }

    [Fact]
    public async Task CompleteChatStreamingAsync_PostsAStreamingRequest_AndParsesServerSentEvents()
    {
        var handler = new RecordingHandler(_ => ServerSentEvents(["Hello", " world"]));
        ChatClient client = CreateFactory(handler).CreateChatClient(PrimaryDeployment);

        var updates = new List<StreamingChatCompletionUpdate>();
        await foreach (StreamingChatCompletionUpdate update in client.CompleteChatStreamingAsync(new UserChatMessage("hi")))
        {
            updates.Add(update);
        }

        JoinText(updates).Should().Be("Hello world");
        RecordedRequest request = handler.Requests.Should().ContainSingle().Subject;
        AssertGatewayRequest(request, PrimaryDeployment);
        AssertApiKeyAuth(request, DummyApimKey);
        request.Json().GetProperty("stream").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void CompleteChatStreaming_Sync_PostsAStreamingRequest_AndParsesServerSentEvents()
    {
        var handler = new RecordingHandler(_ => ServerSentEvents(["Hello", " world"]));
        ChatClient client = CreateFactory(handler).CreateChatClient(PrimaryDeployment);

        var updates = new List<StreamingChatCompletionUpdate>();
        foreach (StreamingChatCompletionUpdate update in client.CompleteChatStreaming(new UserChatMessage("hi")))
        {
            updates.Add(update);
        }

        JoinText(updates).Should().Be("Hello world");
        RecordedRequest request = handler.Requests.Should().ContainSingle().Subject;
        AssertGatewayRequest(request, PrimaryDeployment);
        request.Json().GetProperty("stream").GetBoolean().Should().BeTrue();
    }

    // Program.cs registers CreateChatClient(...).AsIChatClient(), so this is the path production traffic takes.
    [Fact]
    public async Task AsIChatClient_GetResponseAsync_ReachesTheGateway_AndSendsOptionsAndTools()
    {
        var handler = new RecordingHandler(_ => Completion("Hello from the gateway"));
        IChatClient chat = CreateFactory(handler).CreateChatClient(PrimaryDeployment).AsIChatClient();
        var options = new ChatOptions
        {
            MaxOutputTokens = 512,
            Temperature = 0.2f,
            Tools = [AIFunctionFactory.Create(() => "sunny", "get_weather", "Gets the weather.")]
        };

        ChatResponse response = await chat.GetResponseAsync("hi", options);

        response.Text.Should().Be("Hello from the gateway");
        RecordedRequest request = handler.Requests.Should().ContainSingle().Subject;
        AssertGatewayRequest(request, PrimaryDeployment);
        AssertApiKeyAuth(request, DummyApimKey);
        JsonElement body = request.Json();
        body.GetProperty("max_completion_tokens").GetInt32().Should().Be(512);
        body.TryGetProperty("max_tokens", out _).Should().BeFalse();
        body.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString().Should().Be("get_weather");
    }

    [Fact]
    public async Task AsIChatClient_GetStreamingResponseAsync_ReachesTheGateway_ParsesUpdates_AndRecordsEvidence()
    {
        var handler = new RecordingHandler(_ => ServerSentEvents(["Hello", " world"], ("x-rp-gw-request-id", "gw-stream-1")));
        IChatClient chat = CreateFactory(handler).CreateChatClient(PrimaryDeployment).AsIChatClient();

        GatewayEvidenceCollector.Scope scope = GatewayEvidenceCollector.Begin();
        try
        {
            var text = new StringBuilder();
            await foreach (ChatResponseUpdate update in chat.GetStreamingResponseAsync("hi"))
            {
                text.Append(update.Text);
            }

            text.ToString().Should().Be("Hello world");
            RecordedRequest request = handler.Requests.Should().ContainSingle().Subject;
            AssertGatewayRequest(request, PrimaryDeployment);
            AssertApiKeyAuth(request, DummyApimKey);
            request.Json().GetProperty("stream").GetBoolean().Should().BeTrue();
            GatewayCallEvidence call = scope.Snapshot().Calls.Should().ContainSingle().Subject;
            call.StatusCode.Should().Be(200);
            call.GatewayRequestId.Should().Be("gw-stream-1");
        }
        finally
        {
            GatewayEvidenceCollector.End();
        }
    }

    [Fact]
    public async Task PrimaryAndRouterClients_FromOneFactory_TargetTheirOwnDeployment()
    {
        var handler = new RecordingHandler(_ => Completion("ok"));
        OpenAiChatClientFactory factory = CreateFactory(handler);
        IChatClient primary = factory.CreateChatClient(PrimaryDeployment).AsIChatClient();
        IChatClient router = factory.CreateChatClient(RouterDeployment).AsIChatClient();

        await primary.GetResponseAsync("answer me");
        await router.GetResponseAsync("classify me");

        handler.Requests.Should().HaveCount(2);
        AssertGatewayRequest(handler.Requests[0], PrimaryDeployment);
        AssertGatewayRequest(handler.Requests[1], RouterDeployment);
        primary.GetService<ChatClientMetadata>()!.DefaultModelId.Should().Be(PrimaryDeployment);
        router.GetService<ChatClientMetadata>()!.DefaultModelId.Should().Be(RouterDeployment);
    }

    [Theory]
    [InlineData("https://apim.example.test/inference/", "https://apim.example.test/inference")]
    [InlineData("https://apim.example.test", "https://apim.example.test")]
    [InlineData("https://apim.example.test:8443/inference", "https://apim.example.test:8443/inference")]
    [InlineData("http://localhost:5050/inference", "http://localhost:5050/inference")]
    public async Task Endpoint_TrailingSlashPortOrPlainHttp_ComposesTheDeploymentRoute_AndStillSendsTheApiKey(string configuredEndpoint, string expectedBase)
    {
        var handler = new RecordingHandler(_ => Completion("ok"));
        ChatClient client = CreateFactory(handler, endpoint: configuredEndpoint).CreateChatClient(PrimaryDeployment);

        await client.CompleteChatAsync(new UserChatMessage("hi"));

        RecordedRequest request = handler.Requests.Should().ContainSingle().Subject;
        AssertGatewayRequest(request, PrimaryDeployment, expectedBase);
        AssertApiKeyAuth(request, DummyApimKey);
    }

    [Theory]
    [InlineData("apim-subscription-key", "direct-key", "apim-subscription-key")]
    [InlineData(null, "direct-key", "direct-key")]
    public async Task ApiKeyMode_SendsTheKeyTheSettingsResolved_InTheApiKeyHeaderOnly(string? apimKey, string? directKey, string expectedKey)
    {
        var handler = new RecordingHandler(_ => Completion("ok"));
        ChatClient client = CreateFactory(handler, apimKey: apimKey, directKey: directKey).CreateChatClient(PrimaryDeployment);

        await client.CompleteChatAsync(new UserChatMessage("hi"));

        AssertApiKeyAuth(handler.Requests.Should().ContainSingle().Subject, expectedKey);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManagedIdentity_SendsABearerTokenFromTheCredential_AndNoApiKeyHeader(bool useAsync)
    {
        var credential = new FakeTokenCredential(DummyBearerToken);
        var handler = new RecordingHandler(_ => Completion("Hello from the gateway"));
        ChatClient client = CreateFactory(handler, useManagedIdentity: true, credential: credential).CreateChatClient(PrimaryDeployment);

        ClientResult<ChatCompletion> result = useAsync
            ? await client.CompleteChatAsync(new UserChatMessage("hi"))
            : client.CompleteChat(new UserChatMessage("hi"));

        result.Value.Content[0].Text.Should().Be("Hello from the gateway");
        RecordedRequest request = handler.Requests.Should().ContainSingle().Subject;
        AssertGatewayRequest(request, PrimaryDeployment);
        request.Header("Authorization").Should().Be($"Bearer {DummyBearerToken}");
        request.Header("api-key").Should().BeNull();
        credential.RequestedScopes.Should().ContainSingle().Which.Should().Equal("https://cognitiveservices.azure.com/.default");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BudgetThrottle429_IsNotRetried_AndStaysObservable(bool useAsync)
    {
        var handler = new RecordingHandler(_ => Failure(
            HttpStatusCode.TooManyRequests,
            ("x-rp-gw-quota", "throttled"),
            ("x-rp-gw-budget-scope", "store"),
            ("x-rp-gw-budget-mode", "demo"),
            ("x-rp-gw-retry-after", "30"),
            ("Retry-After", "30")));
        ChatClient client = CreateFactory(handler).CreateChatClient(PrimaryDeployment);

        GatewayEvidenceCollector.Scope scope = GatewayEvidenceCollector.Begin();
        try
        {
            ClientResultException failure = await CaptureFailureAsync(client, useAsync);

            failure.Status.Should().Be(429);
            handler.Requests.Should().ContainSingle();
            GatewayCallEvidence call = scope.Snapshot().Calls.Should().ContainSingle().Subject;
            call.StatusCode.Should().Be(429);
            call.Quota.Should().Be(GatewayOutcome.Throttled);
            call.Budget.Should().Be(new GatewayBudgetEvidence(GatewayBudgetScopeKind.Store, GatewayBudgetMode.Demo, 30));
        }
        finally
        {
            GatewayEvidenceCollector.End();
        }
    }

    [Fact]
    public async Task TransientGatewayFailure_IsRetried_AndEachTryIsRecordedAsEvidence()
    {
        var handler = new RecordingHandler(attempt => attempt == 1
            ? Failure(HttpStatusCode.ServiceUnavailable, ("x-rp-gw-request-id", "gw-try-1"))
            : Completion("Recovered", ("x-rp-gw-request-id", "gw-try-2")));
        ChatClient client = CreateFactory(handler).CreateChatClient(PrimaryDeployment);

        GatewayEvidenceCollector.Scope scope = GatewayEvidenceCollector.Begin();
        try
        {
            ClientResult<ChatCompletion> result = await client.CompleteChatAsync(new UserChatMessage("hi"));

            result.Value.Content[0].Text.Should().Be("Recovered");
            handler.Requests.Should().HaveCount(2);
            foreach (RecordedRequest request in handler.Requests)
            {
                AssertGatewayRequest(request, PrimaryDeployment);
                AssertApiKeyAuth(request, DummyApimKey);
            }

            IReadOnlyList<GatewayCallEvidence> calls = scope.Snapshot().Calls;
            calls.Select(c => c.StatusCode).Should().Equal(503, 200);
            calls.Select(c => c.GatewayRequestId).Should().Equal("gw-try-1", "gw-try-2");
        }
        finally
        {
            GatewayEvidenceCollector.End();
        }
    }

    // BudgetAwareRetryPolicy(2): the first try plus two retries.
    [Fact]
    public async Task PersistentGatewayFailure_StopsAfterTwoRetries_AndSurfacesTheProviderStatus()
    {
        var handler = new RecordingHandler(_ => Failure(HttpStatusCode.ServiceUnavailable));
        ChatClient client = CreateFactory(handler).CreateChatClient(PrimaryDeployment);

        GatewayEvidenceCollector.Scope scope = GatewayEvidenceCollector.Begin();
        try
        {
            ClientResultException failure = await CaptureFailureAsync(client, useAsync: true);

            failure.Status.Should().Be(503);
            handler.Requests.Should().HaveCount(3);
            scope.Snapshot().Calls.Should().HaveCount(3).And.OnlyContain(c => c.StatusCode == 503);
        }
        finally
        {
            GatewayEvidenceCollector.End();
        }
    }

    [Fact]
    public async Task AuthenticationFailure_IsNotRetried_AndTheProviderResponseStaysObservable()
    {
        var handler = new RecordingHandler(_ => Failure(HttpStatusCode.Unauthorized));
        ChatClient client = CreateFactory(handler).CreateChatClient(PrimaryDeployment);

        GatewayEvidenceCollector.Scope scope = GatewayEvidenceCollector.Begin();
        try
        {
            ClientResultException failure = await CaptureFailureAsync(client, useAsync: true);

            failure.Status.Should().Be(401);
            failure.GetRawResponse()!.Content.ToString().Should().Contain("gateway says no");
            handler.Requests.Should().ContainSingle();
            scope.Snapshot().Calls.Should().ContainSingle().Which.StatusCode.Should().Be(401);
        }
        finally
        {
            GatewayEvidenceCollector.End();
        }
    }

    [Fact]
    public void CreateOptions_KeepsTheGatewayTimeout_AndTheBudgetAwareRetryPolicy()
    {
        OpenAiChatClientFactory factory = CreateFactory(new RecordingHandler(_ => Completion("unused")));

        OpenAIClientOptions options = factory.CreateOptions(PrimaryDeployment);

        options.NetworkTimeout.Should().Be(TimeSpan.FromSeconds(45));
        options.RetryPolicy.Should().BeOfType<BudgetAwareRetryPolicy>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void CreateChatClient_RejectsABlankDeployment(string deployment)
    {
        OpenAiChatClientFactory factory = CreateFactory(new RecordingHandler(_ => Completion("unused")));

        Action create = () => factory.CreateChatClient(deployment);

        create.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task ApiVersionQueryPolicy_AppendsToAnExistingQuery_WithoutDroppingIt()
    {
        var handler = new RecordingHandler(_ => Completion("unused"));
        var pipeline = ClientPipeline.Create(
            new ClientPipelineOptions { Transport = new HttpClientPipelineTransport(new HttpClient(handler)) },
            [new ApiVersionQueryPolicy(ApiVersion)], [], []);
        PipelineMessage message = pipeline.CreateMessage();
        message.Request.Method = "GET";
        message.Request.Uri = new Uri("https://example.test/x?existing=1");

        await pipeline.SendAsync(message);

        handler.Requests.Should().ContainSingle().Which.Uri.Should().Be($"https://example.test/x?existing=1&api-version={ApiVersion}");
    }

    private static OpenAiChatClientFactory CreateFactory(
        RecordingHandler handler,
        string endpoint = GatewayEndpoint,
        bool useManagedIdentity = false,
        string? apimKey = DummyApimKey,
        string? directKey = null,
        TokenCredential? credential = null)
    {
        var settings = OpenAiConnectionSettings.Load(
            CreateConfig(endpoint, useManagedIdentity, directKey, apimKey),
            CreateEnvironment(isDevelopment: false));

        return new OpenAiChatClientFactory(
            settings,
            GatewayMode.Apim,
            new HttpClientPipelineTransport(new HttpClient(handler)),
            credential);
    }

    private static void AssertGatewayRequest(RecordedRequest request, string deployment, string baseEndpoint = GatewayEndpoint)
    {
        request.Method.Should().Be("POST");
        request.Uri.Should().Be($"{baseEndpoint}/openai/deployments/{deployment}/chat/completions?api-version={ApiVersion}");
        request.Json().GetProperty("model").GetString().Should().Be(deployment);
    }

    private static void AssertApiKeyAuth(RecordedRequest request, string expectedKey)
    {
        request.Header("api-key").Should().Be(expectedKey);
        request.Header("Authorization").Should().BeNull();
    }

    private static async Task<ClientResultException> CaptureFailureAsync(ChatClient client, bool useAsync)
    {
        if (useAsync)
        {
            Func<Task> sendAsync = () => client.CompleteChatAsync(new UserChatMessage("hi"));
            return (await sendAsync.Should().ThrowAsync<ClientResultException>()).Which;
        }

        Action send = () => client.CompleteChat(new UserChatMessage("hi"));
        return send.Should().Throw<ClientResultException>().Which;
    }

    private static string JoinText(IEnumerable<StreamingChatCompletionUpdate> updates) =>
        string.Concat(updates.SelectMany(update => update.ContentUpdate).Select(part => part.Text));

    private static HttpResponseMessage Completion(string text, params (string Name, string Value)[] headers) =>
        Respond(
            HttpStatusCode.OK,
            JsonSerializer.Serialize(new
            {
                id = "chatcmpl-test",
                @object = "chat.completion",
                created = 1_700_000_000,
                model = "gpt-test",
                choices = new[] { new { index = 0, message = new { role = "assistant", content = text }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 9, completion_tokens = 5, total_tokens = 14 }
            }),
            "application/json",
            headers);

    private static HttpResponseMessage ServerSentEvents(IReadOnlyList<string> deltas, params (string Name, string Value)[] headers)
    {
        var body = new StringBuilder();
        for (int i = 0; i < deltas.Count; i++)
        {
            object delta = i == 0 ? new { role = "assistant", content = deltas[i] } : new { content = deltas[i] };
            body.Append(ChunkEvent(delta, finishReason: null));
        }

        body.Append(ChunkEvent(new { }, finishReason: "stop"));
        body.Append("data: [DONE]\n\n");
        return Respond(HttpStatusCode.OK, body.ToString(), "text/event-stream", headers);
    }

    private static string ChunkEvent(object delta, string? finishReason) =>
        "data: " + JsonSerializer.Serialize(new
        {
            id = "chatcmpl-test",
            @object = "chat.completion.chunk",
            created = 1_700_000_000,
            model = "gpt-test",
            choices = new[] { new { index = 0, delta, finish_reason = finishReason } }
        }) + "\n\n";

    private static HttpResponseMessage Failure(HttpStatusCode status, params (string Name, string Value)[] headers) =>
        Respond(
            status,
            JsonSerializer.Serialize(new { error = new { message = "gateway says no", type = "gateway_error", code = (int)status } }),
            "application/json",
            headers);

    private static HttpResponseMessage Respond(HttpStatusCode status, string body, string contentType, (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, contentType) };
        foreach ((string name, string value) in headers)
        {
            response.Headers.TryAddWithoutValidation(name, value);
        }

        return response;
    }

    private static IConfiguration CreateConfig(string endpoint, bool useManagedIdentity, string? apiKey, string? apimSubscriptionKey)
    {
        var data = new Dictionary<string, string?>
        {
            ["OpenAI:Endpoint"] = endpoint,
            ["OpenAI:UseManagedIdentity"] = useManagedIdentity.ToString(),
            ["OpenAI:ApiKey"] = apiKey,
            ["OpenAI:ApimSubscriptionKey"] = apimSubscriptionKey
        };

        return new ConfigurationBuilder()
            .AddInMemoryCollection(data)
            .Build();
    }

    private static IHostEnvironment CreateEnvironment(bool isDevelopment)
    {
        var environment = new Mock<IHostEnvironment>();
        environment.SetupGet(x => x.EnvironmentName)
            .Returns(isDevelopment ? Environments.Development : Environments.Production);
        return environment.Object;
    }

    private sealed record RecordedRequest(string Method, string Uri, IReadOnlyDictionary<string, string> Headers, string Body)
    {
        public string? Header(string name) => Headers.TryGetValue(name, out string? value) ? value : null;

        public JsonElement Json() => JsonSerializer.Deserialize<JsonElement>(Body);
    }

    // Records each request fully inside the handler, because the transport disposes the request afterwards.
    // Overrides both Send and SendAsync so the sync and async client paths each reach it.
    private sealed class RecordingHandler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private readonly List<RecordedRequest> _requests = [];
        private readonly Lock _gate = new();

        public IReadOnlyList<RecordedRequest> Requests
        {
            get
            {
                lock (_gate)
                {
                    return [.. _requests];
                }
            }
        }

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = string.Empty;
            if (request.Content is not null)
            {
                using var reader = new StreamReader(request.Content.ReadAsStream(cancellationToken));
                body = reader.ReadToEnd();
            }

            return Record(request, body);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return Record(request, body);
        }

        private HttpResponseMessage Record(HttpRequestMessage request, string body)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
            {
                headers[header.Key] = string.Join(",", header.Value);
            }

            if (request.Content is not null)
            {
                foreach (KeyValuePair<string, IEnumerable<string>> header in request.Content.Headers)
                {
                    headers[header.Key] = string.Join(",", header.Value);
                }
            }

            int attempt;
            lock (_gate)
            {
                _requests.Add(new RecordedRequest(request.Method.Method, request.RequestUri!.AbsoluteUri, headers, body));
                attempt = _requests.Count;
            }

            return respond(attempt);
        }
    }

    private sealed class FakeTokenCredential(string token) : TokenCredential
    {
        public List<string[]> RequestedScopes { get; } = [];

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            RequestedScopes.Add(requestContext.Scopes);
            return new AccessToken(token, DateTimeOffset.UtcNow.AddHours(1));
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new(GetToken(requestContext, cancellationToken));
    }
}
