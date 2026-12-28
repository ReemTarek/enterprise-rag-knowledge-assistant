using EnterpriseRag.Application.Auth;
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
        services.AddScoped<PurgeDeletedDocumentsHandler>();

        // Needs OllamaOptions (AddOllamaAi), RagOptions and IVectorStore (AddQdrantVectorStore) in the host: resolved only by the
        // hosts that index or query (the API answer endpoint and the Worker), not at startup.
        services.AddScoped<IndexConfigurationService>();
        services.AddScoped<IndexDocumentVersionHandler>();
        services.AddScoped<ReconcileVectorsHandler>();
        services.AddScoped<RebuildIndexHandler>();
        return services;
    }
}
