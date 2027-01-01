namespace EnterpriseRag.Application.Conversations;

public static class ConversationLimits
{
    public const int MaxConversationsPerUserPerKb = 100;

    /// <summary>A send adds a question and an answer, so a send that would end above this is refused before anything is saved.</summary>
    public const int MaxMessagesPerConversation = 200;

    /// <summary>At most this many answers stream for one user at once (the chat host has two slots).</summary>
    public const int MaxStreamsPerUser = 2;

    /// <summary>The final save of an answer (and its audit entry) runs on its own token so that a closed connection cannot cancel it.</summary>
    public static readonly TimeSpan FinalSaveTimeout = TimeSpan.FromSeconds(5);
}

/// <summary>Stable codes sent to clients (problem <c>code</c> extension, or the <c>error</c> event of a stream). Never a message.</summary>
public static class ConversationCodes
{
    public const string ConversationBusy = "conversation_busy";
    public const string TooManyStreams = "too_many_streams";
    public const string ConversationLimit = "conversation_limit_reached";
    public const string MessageLimit = "message_limit_reached";
    public const string Forbidden = "forbidden";
}
