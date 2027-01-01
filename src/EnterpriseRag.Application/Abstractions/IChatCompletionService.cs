namespace EnterpriseRag.Application.Abstractions;

public enum PromptRole
{
    System,
    User,
}

public sealed record PromptMessage(PromptRole Role, string Content);

public sealed record ChatCompletionRequest(IReadOnlyList<PromptMessage> Messages, int? MaxOutputTokens = null);

/// <summary>The model reply. <see cref="Text"/> never contains <c>&lt;think&gt;</c> blocks.</summary>
public sealed record ChatCompletionResult(string Text);

/// <summary>
/// An open streaming chat call. The chat slot is held from <see cref="IChatCompletionService.OpenStreamAsync"/> until <see cref="IAsyncDisposable.DisposeAsync"/>;
/// no HTTP request has been sent before the first <see cref="ReadAsync"/>. Dispose aborts the call and frees the slot (idempotent).
/// </summary>
public interface IChatStream : IAsyncDisposable
{
    /// <summary>
    /// Text pieces in order, free of <c>&lt;think&gt;</c> text. Failures surface while enumerating:
    /// <see cref="Common.DependencyUnavailableException"/> (<c>chat_unavailable</c>, or <c>timeout</c> for the total deadline or the idle timeout),
    /// <see cref="InvalidOperationException"/> (<c>ai_request_rejected</c>, <c>ai_response_invalid</c>); a cancelled <paramref name="ct"/> is an
    /// <see cref="OperationCanceledException"/>. Read once.
    /// </summary>
    IAsyncEnumerable<string> ReadAsync(CancellationToken ct);
}

/// <summary>Generates a chat reply. The provider (Ollama today) lives in Infrastructure.</summary>
public interface IChatCompletionService
{
    /// <exception cref="Common.DependencyUnavailableException">The chat service is unreachable, slow or failing.</exception>
    /// <exception cref="Common.ServiceBusyException">The bounded chat queue did not free a slot in time.</exception>
    Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken ct);

    /// <summary>
    /// Takes a chat slot (waits at most the queue wait, else <see cref="Common.ServiceBusyException"/>) and returns a stream that has
    /// sent nothing yet. The total deadline of the stream counts from this call.
    /// </summary>
    Task<IChatStream> OpenStreamAsync(ChatCompletionRequest request, CancellationToken ct);
}
