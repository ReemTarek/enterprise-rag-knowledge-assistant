using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Infrastructure.Ai;

/// <summary>
/// <see cref="IChatCompletionService"/> over Ollama <c>POST /api/chat</c> (<c>stream:false</c>, <c>think:false</c>,
/// <c>options.num_ctx</c>). At most <see cref="OllamaOptions.MaxConcurrentChats"/> calls run at once; a caller waits at most
/// <see cref="OllamaOptions.QueueWaitSeconds"/> for a slot and then gets <see cref="ServiceBusyException"/>. <see cref="OpenStreamAsync"/> takes a slot the same way and keeps it until the returned stream is disposed. Register as a singleton.
/// </summary>
public sealed class OllamaChatCompletionService(OllamaHttpClient client, OllamaOptions options) : IChatCompletionService
{
    private readonly SemaphoreSlim _slots = new(options.MaxConcurrentChats, options.MaxConcurrentChats);

    public async Task<IChatStream> OpenStreamAsync(ChatCompletionRequest request, CancellationToken ct)
    {
        if (!await _slots.WaitAsync(TimeSpan.FromSeconds(options.QueueWaitSeconds), ct))
        {
            throw new ServiceBusyException();
        }

        // From here the slot is held until the stream is disposed; its total deadline starts now. Nothing is sent yet (see OllamaChatStream).
        return new OllamaChatStream(client, ToBody(request, stream: true), options, () => _slots.Release());
    }

    public async Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken ct)
    {
        if (!await _slots.WaitAsync(TimeSpan.FromSeconds(options.QueueWaitSeconds), ct))
        {
            throw new ServiceBusyException();
        }

        try
        {
            var body = ToBody(request, stream: false);

            // A chat call can legitimately run for minutes and is never retried (maxAttempts 1): a retry after a late 5xx or a
            // connection reset would multiply the caller's wait past the reverse proxy's timeout (the worst case of one answer
            // assumes exactly one chat call, see scripts/nginx-config.test.mjs).
            var response = await client.PostAsync<OllamaChatRequest, OllamaChatResponse>(
                "api/chat", body, FailureReasonCodes.ChatUnavailable, retryTimeouts: false, ct, maxAttempts: 1);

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

    private OllamaChatRequest ToBody(ChatCompletionRequest request, bool stream) => new(
        options.ChatModel,
        request.Messages.Select(m => new OllamaChatMessage(m.Role == PromptRole.System ? "system" : "user", m.Content)).ToList(),
        Stream: stream,
        Think: false,
        new OllamaChatOptions(options.NumCtx, request.MaxOutputTokens),
        options.KeepAliveRequestValue);
}
