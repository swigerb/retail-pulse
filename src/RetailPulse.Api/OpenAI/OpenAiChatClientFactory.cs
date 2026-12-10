using System.ClientModel;
using System.ClientModel.Primitives;
using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using RetailPulse.Api.OpenAI.Gateway;

namespace RetailPulse.Api.OpenAI;

/// <summary>
/// Builds chat clients for APIM's Azure OpenAI deployment route or the standalone gateway's
/// OpenAI v1 endpoint and model aliases, from the non-experimental
/// public and protected OpenAI and System.ClientModel APIs only. It replaces <c>Azure.AI.OpenAI</c>, whose
/// 2.1.0 client is binary-incompatible with the OpenAI version the rest of the dependency graph resolves.
/// </summary>
internal sealed class OpenAiChatClientFactory
{
    /// <summary>The api-version the Azure.AI.OpenAI 2.1.0 chat client sent, kept so the wire contract does not change.</summary>
    internal const string ApiVersion = "2024-10-21";

    internal const string ManagedIdentityScope = "https://cognitiveservices.azure.com/.default";
    internal const string AzureAiGatewayScope = "https://ai.gateway.azure.com/.default";

    // NetworkTimeout caps a single HTTP attempt (one LLM roundtrip) to the AI Gateway.
    // 45s accommodates complex reasoning chains and tool-augmented responses that
    // legitimately take 15-30s. The 90s request-level timeout in /api/chat is the ceiling.
    internal static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(45);

    // RetryPolicy: 2 retries with exponential backoff (respects Retry-After headers from
    // APIM). This handles transient 429 bursts from multi-tool queries (e.g. cross-region
    // comparisons that generate 4+ sequential LLM calls) without burning the full request
    // budget. The SDK's exponential backoff starts at ~800ms and caps individual waits at
    // ~4s, so 2 retries add at most ~8s — well within the 90s request-level ceiling.
    internal const int MaxRetries = 2;

    private readonly string _endpoint;
    private readonly GatewayMode _gatewayMode;
    private readonly PipelineTransport? _transport;
    private readonly AuthenticationPolicy _authentication;

    /// <param name="settings">Validated endpoint and credential selection (key precedence, managed identity).</param>
    /// <param name="transport">Test seam: replaces the default HTTP transport.</param>
    /// <param name="credential">Test seam: replaces <see cref="DefaultAzureCredential"/> in managed-identity mode.</param>
    public OpenAiChatClientFactory(
        OpenAiConnectionSettings settings,
        PipelineTransport? transport = null,
        TokenCredential? credential = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        _endpoint = new Uri(settings.Endpoint).GetLeftPart(UriPartial.Path).TrimEnd('/');
        _gatewayMode = settings.GatewayMode;
        _transport = transport;
        _authentication = CreateAuthenticationPolicy(settings, credential);
    }

    /// <summary>Creates a client using the configured deployment name or standalone model alias.</summary>
    public ChatClient CreateChatClient(string deployment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deployment);

        OpenAIClientOptions options = CreateOptions(deployment);
        var pipeline = ClientPipeline.Create(
            options,
            perCallPolicies: [],
            perTryPolicies: [_authentication],
            beforeTransportPolicies: []);

        return new GatewayChatClient(pipeline, deployment, options);
    }

    public IChatClient CreateIChatClient(string deployment)
    {
        IChatClient client = CreateChatClient(deployment).AsIChatClient();
        return _gatewayMode == GatewayMode.AzureAIGateway
            ? new AzureAiGatewayChatClient(client)
            : client;
    }

    // The api-key header needs a custom auth policy, which ChatClient only accepts through its experimental
    // constructor or its protected pipeline constructor. Deriving reaches the latter without an experimental API.
    private sealed class GatewayChatClient(ClientPipeline pipeline, string deployment, OpenAIClientOptions options)
        : ChatClient(pipeline, deployment, options);

    // Pipeline options freeze once a client is built from them, so every deployment gets its own instance.
    internal OpenAIClientOptions CreateOptions(string deployment)
    {
        var options = new OpenAIClientOptions
        {
            Endpoint = _gatewayMode == GatewayMode.AzureAIGateway
                ? new Uri(_endpoint)
                : new Uri($"{_endpoint}/openai/deployments/{Uri.EscapeDataString(deployment)}"),
            NetworkTimeout = NetworkTimeout,
            RetryPolicy = _gatewayMode == GatewayMode.AzureAIGateway
                ? new ClientRetryPolicy(MaxRetries)
                : new BudgetAwareRetryPolicy(MaxRetries)
        };

        if (_gatewayMode != GatewayMode.AzureAIGateway)
        {
            options.AddPolicy(new ApiVersionQueryPolicy(ApiVersion), PipelinePosition.PerCall);
        }
        options.AddGatewayEvidence(_gatewayMode);

        if (_transport is not null)
        {
            options.Transport = _transport;
        }

        return options;
    }

    private static AuthenticationPolicy CreateAuthenticationPolicy(OpenAiConnectionSettings settings, TokenCredential? credential) =>
        settings.AuthenticationMode switch
        {
            // APIM authenticates the subscription key from the api-key header, not a Bearer token.
            OpenAiAuthenticationMode.ApiKey => ApiKeyAuthenticationPolicy.CreateHeaderApiKeyPolicy(
                new ApiKeyCredential(settings.ApiKey!),
                OpenAiConnectionSettings.ApimSubscriptionKeyHeaderName),
            OpenAiAuthenticationMode.ManagedIdentity => new BearerTokenPolicy(
                credential ?? new DefaultAzureCredential(),
                ManagedIdentityScope),
            OpenAiAuthenticationMode.EntraId => new BearerTokenPolicy(
                credential ?? new DefaultAzureCredential(),
                AzureAiGatewayScope),
            _ => throw new InvalidOperationException($"Unsupported OpenAI authentication mode '{settings.AuthenticationMode}'.")
        };
}
