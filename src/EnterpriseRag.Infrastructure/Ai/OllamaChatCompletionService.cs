using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Infrastructure.Ai;

/// <summary>
/// <see cref="IChatCompletionService"/> over Ollama <c>POST /api/chat</c> (<c>stream:false</c>, <c>think:false</c>,
/// <c>options.num_ctx</c>). At most <see cref="OllamaOptions.MaxConcurrentChats"/> calls run at once; a caller waits at most
/// <see cref="OllamaOptions.QueueWaitSeconds"/> for a slot and then gets <see cref="ServiceBusyException"/>. Register as a singleton.
/// </summary>
public sealed class OllamaChatCompletionService(OllamaHttpClient client, OllamaOptions options) : IChatCompletionService
{
    private readonly SemaphoreSlim _slots = new(options.MaxConcurrentChats, options.MaxConcurrentChats);

    public async Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken ct)
    {
        if (!await _slots.WaitAsync(TimeSpan.FromSeconds(options.QueueWaitSeconds), ct))
        {
            throw new ServiceBusyException();
        }

        try
        {
            var body = new OllamaChatRequest(
                options.ChatModel,
                request.Messages.Select(m => new OllamaChatMessage(m.Role == PromptRole.System ? "system" : "user", m.Content)).ToList(),
                Stream: false,
                Think: false,
                new OllamaChatOptions(options.NumCtx, request.MaxOutputTokens),
                options.KeepAliveRequestValue);

            // A chat call can legitimately run for minutes; retrying a timeout would triple the caller's wait.
            var response = await client.PostAsync<OllamaChatRequest, OllamaChatResponse>(
                "api/chat", body, FailureReasonCodes.ChatUnavailable, retryTimeouts: false, ct);

            if (response.Message?.Content is null)
            {
                throw new InvalidOperationException(FailureReasonCodes.AiResponseInvalid);
            }

            return new ChatCompletionResult(ThinkBlockStripper.Strip(response.Message.Content));
        }
        finally
        {
            _slots.Release();
        }
    }
}
