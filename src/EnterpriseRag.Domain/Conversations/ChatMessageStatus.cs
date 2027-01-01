namespace EnterpriseRag.Domain.Conversations;

/// <summary>How an assistant message ended. A user message is always <see cref="Complete"/>.</summary>
public enum ChatMessageStatus
{
    Complete = 0,

    /// <summary>The user stopped the answer (or the connection dropped). No text is stored: partial model output is unvalidated.</summary>
    Cancelled = 1,

    /// <summary>The answer could not be produced. No text is stored; <see cref="ChatMessage.FailureCode"/> says why.</summary>
    Failed = 2,
}
