using EnterpriseRag.Application.Answers;
using EnterpriseRag.Application.Auth;
using EnterpriseRag.Application.Conversations;
using EnterpriseRag.Application.Documents;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Application.KnowledgeBases;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Application.Users;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseRag.Application;

public static class DependencyInjection
{
    /// <summary>
    /// Registers the access policy and all use-case handlers (scoped). The ports (<c>IAppDbContext</c>,
    /// <c>IAsyncQueryExecutor</c>, <c>IPasswordHasher</c>, <c>ITokenService</c>, <c>IAuditLogger</c>,
    /// <c>IFileStorageService</c>, <c>IFileInspector</c>, <c>IFileScanner</c>) and the plain <c>SecurityOptions</c> and
    /// <c>StorageOptions</c> instances are registered by Infrastructure.
    /// </summary>
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddScoped<IAccessPolicy, AccessPolicy>();

        services.AddScoped<LoginHandler>();
        services.AddScoped<RefreshHandler>();
        services.AddScoped<LogoutHandler>();
        services.AddScoped<ChangePasswordHandler>();

        services.AddScoped<CreateUserHandler>();
        services.AddScoped<ListUsersHandler>();
        services.AddScoped<DeactivateUserHandler>();
        services.AddScoped<ResetPasswordHandler>();
        services.AddScoped<SearchUserDirectoryHandler>();
        services.AddScoped<GetCurrentUserHandler>();

        services.AddScoped<CreateKnowledgeBaseHandler>();
        services.AddScoped<ListKnowledgeBasesHandler>();
        services.AddScoped<GetKnowledgeBaseHandler>();
        services.AddScoped<UpdateKnowledgeBaseHandler>();
        services.AddScoped<DeleteKnowledgeBaseHandler>();
        services.AddScoped<AddMemberHandler>();
        services.AddScoped<ChangeMemberRoleHandler>();
        services.AddScoped<RemoveMemberHandler>();
        services.AddScoped<ListMembersHandler>();

        services.AddScoped<UploadDocumentHandler>();
        services.AddScoped<ReplaceDocumentVersionHandler>();
        services.AddScoped<ListDocumentsHandler>();
        services.AddScoped<GetDocumentHandler>();
        services.AddScoped<DownloadDocumentVersionHandler>();
        services.AddScoped<RenameDocumentHandler>();
        services.AddScoped<DeleteDocumentHandler>();

        services.AddScoped<MessageSourceResolver>();
        services.AddScoped<CreateConversationHandler>();
        services.AddScoped<ListConversationsHandler>();
        services.AddScoped<GetConversationHandler>();
        services.AddScoped<RenameConversationHandler>();
        services.AddScoped<DeleteConversationHandler>();
        services.AddScoped<ListMessagesHandler>();
        return services;
    }

    /// <summary>
    /// The index configuration service. Needs <c>OllamaOptions</c> (<c>AddOllamaAi</c>), <c>RagOptions</c> and <c>IVectorStore</c>
    /// (<c>AddQdrantVectorStore</c>) in the host, so it is registered only by hosts that have them (called by
    /// <see cref="AddIndexing"/> and <see cref="AddAnswering"/>, never by <see cref="AddApplication"/>: the container is validated
    /// when the API starts in Development and must not contain anything it cannot build).
    /// </summary>
    public static IServiceCollection AddIndexConfiguration(this IServiceCollection services)
    {
        services.AddScoped<IndexConfigurationService>();
        return services;
    }

    /// <summary>
    /// Worker-only handlers: indexing, rebuild, reconcile and purge (they write and delete vectors). Needs the AI, vector store,
    /// extraction and storage registrations of the Worker host. Never call this from the API host.
    /// </summary>
    public static IServiceCollection AddIndexing(this IServiceCollection services)
    {
        services.AddIndexConfiguration();
        services.AddScoped<PurgeDeletedDocumentsHandler>();
        services.AddScoped<IndexDocumentVersionHandler>();
        services.AddScoped<ReconcileVectorsHandler>();
        services.AddScoped<RebuildIndexHandler>();
        return services;
    }

    /// <summary>
    /// Retrieval and the answer use case (read-only against the index). The host must register <c>IEmbeddingService</c>,
    /// <c>IChatCompletionService</c> and <c>IVectorStore</c> (<c>AddOllamaAi</c>, <c>AddQdrantVectorStore</c>), <c>RagOptions</c> and
    /// <c>OllamaOptions</c> BEFORE the container is built; the API host calls this when it exposes the answer endpoint, together with
    /// those adapters, so that its Development container validation keeps passing.
    /// </summary>
    public static IServiceCollection AddAnswering(this IServiceCollection services)
    {
        services.AddIndexConfiguration();
        services.AddScoped<RetrievalService>();
        services.AddSingleton<PromptBuilder>();
        services.AddScoped<AnswerPreparer>();
        services.AddScoped<AnswerQuestionHandler>();
        return services;
    }
}
