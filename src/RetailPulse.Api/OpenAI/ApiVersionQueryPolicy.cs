using System.ClientModel.Primitives;

namespace RetailPulse.Api.OpenAI;

/// <summary>
/// Adds the <c>api-version</c> query the APIM inference API (and the Azure OpenAI backend behind it)
/// expects. The plain OpenAI client sends no query, so this restores the wire contract the Azure client
/// produced. Registered per-call, so a retried try reuses the same URI.
/// </summary>
internal sealed class ApiVersionQueryPolicy(string apiVersion) : PipelinePolicy
{
    private readonly string _queryPair = $"api-version={Uri.EscapeDataString(apiVersion)}";

    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        Apply(message.Request);
        ProcessNext(message, pipeline, currentIndex);
    }

    public override ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        Apply(message.Request);
        return ProcessNextAsync(message, pipeline, currentIndex);
    }

    private void Apply(PipelineRequest request)
    {
        if (request.Uri is not { } uri)
        {
            return;
        }

        var builder = new UriBuilder(uri);
        string existing = builder.Query.TrimStart('?');
        builder.Query = existing.Length == 0 ? _queryPair : $"{existing}&{_queryPair}";
        request.Uri = builder.Uri;
    }
}
