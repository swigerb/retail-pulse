using Microsoft.Extensions.AI;

namespace RetailPulse.Api.OpenAI;

/// <summary>Marks gateway failures so orchestration cannot turn them into fallback answers.</summary>
public sealed class AzureAiGatewayException(Exception innerException)
    : Exception("The Azure AI Gateway call failed. No fallback response was generated.", innerException)
{
    public static bool Contains(Exception exception) =>
        exception is AzureAiGatewayException
        || (exception is AggregateException aggregate && aggregate.InnerExceptions.Any(Contains))
        || (exception.InnerException is { } inner && Contains(inner));
}

internal sealed class AzureAiGatewayChatClient(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        ChatResponse response;
        try
        {
            response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw new AzureAiGatewayException(ex);
        }

        ThrowIfFiltered(response.FinishReason);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using IAsyncEnumerator<ChatResponseUpdate> enumerator =
            base.GetStreamingResponseAsync(messages, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            bool hasNext;
            try
            {
                hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                throw new AzureAiGatewayException(ex);
            }

            if (!hasNext)
            {
                yield break;
            }

            ChatResponseUpdate update = enumerator.Current;
            ThrowIfFiltered(update.FinishReason);
            yield return update;
        }
    }

    private static void ThrowIfFiltered(ChatFinishReason? reason)
    {
        // A filtered completion can be HTTP 200. Empty text alone isn't a failure:
        // the model may have requested a tool instead of producing its final answer.
        if (reason == ChatFinishReason.ContentFilter)
        {
            throw new AzureAiGatewayException(new InvalidOperationException("The gateway filtered the completion."));
        }
    }
}
