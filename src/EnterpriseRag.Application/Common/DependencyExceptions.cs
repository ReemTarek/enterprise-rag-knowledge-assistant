namespace EnterpriseRag.Application.Common;

/// <summary>
/// A required service (embedding, chat, vector store) is unavailable or too slow. <see cref="Code"/> is a stable,
/// safe value (one of <see cref="FailureReasonCodes"/> or an adapter code); the message carries the code only, never a
/// request, a response or any document or question text. The API maps it to a 503 problem.
/// </summary>
public class DependencyUnavailableException(string code, Exception? inner = null)
    : Exception("A required service is unavailable: " + code, inner)
{
    public string Code { get; } = code;
}

/// <summary>The bounded chat queue is full for longer than the configured wait. The API maps it to 429/503.</summary>
public sealed class ServiceBusyException : Exception
{
    public ServiceBusyException()
        : base("The service is busy; try again shortly.")
    {
    }
}

/// <summary>Stable failure codes stored on a failed version and returned to clients (never free text).</summary>
public static class FailureReasonCodes
{
    public const string NoText = "no_text";
    public const string ExtractionFailed = "extraction_failed";
    public const string EmbeddingUnavailable = "embedding_unavailable";
    public const string VectorStoreUnavailable = "vector_store_unavailable";
    public const string Timeout = "timeout";
    public const string WorkerLost = "worker_lost";
    public const string IndexMismatch = "index_mismatch";
    public const string Unexpected = "processing_error";

    /// <summary>The SQL database failed or timed out (a transient infrastructure problem, never a property of the document).</summary>
    public const string DatabaseUnavailable = "database_unavailable";

    /// <summary>The same content is already active in the knowledge base; the version can never be indexed and is not retried.</summary>
    public const string DuplicateContent = "duplicate_content";

    /// <summary>Chat adapter code for <see cref="DependencyUnavailableException"/>; not an ingestion failure code.</summary>
    public const string ChatUnavailable = "chat_unavailable";

    /// <summary>Ollama answered a request with a 4xx (it refused the request): a deployment or configuration problem, shown to clients as 503 with this code.</summary>
    public const string AiRequestRejected = "ai_request_rejected";

    /// <summary>Ollama answered with a body the adapter cannot read (wrong shape, wrong count): shown to clients as 503 with this code.</summary>
    public const string AiResponseInvalid = "ai_response_invalid";

    /// <summary>Transient codes are retried automatically (bounded); the others fail the version for good.</summary>
    public static readonly IReadOnlyList<string> TransientCodes = [EmbeddingUnavailable, VectorStoreUnavailable, Timeout, WorkerLost, IndexMismatch, DatabaseUnavailable];

    public static bool IsTransient(string code) =>
        TransientCodes.Contains(code);
}
