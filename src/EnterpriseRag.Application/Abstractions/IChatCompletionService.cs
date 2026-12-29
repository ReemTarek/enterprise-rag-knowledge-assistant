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

/// <summary>Generates a chat reply. The provider (Ollama today) lives in Infrastructure.</summary>
public interface IChatCompletionService
{
    /// <exception cref="Common.DependencyUnavailableException">The chat service is unreachable, slow or failing.</exception>
    /// <exception cref="Common.ServiceBusyException">The bounded chat queue did not free a slot in time.</exception>
    Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken ct);
}
