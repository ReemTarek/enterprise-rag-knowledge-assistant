using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Documents;
using EnterpriseRag.Infrastructure;

namespace EnterpriseRag.Worker;

public static class WorkerRegistration
{
    /// <summary>
    /// Everything the purge job needs and nothing the API owns: persistence, document storage, the purge handler and
    /// the hosted service. Deliberately no Jwt, Seed or identity registrations.
    /// </summary>
    public static IServiceCollection AddDocumentPurge(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<ICurrentUserService, SystemCurrentUser>();
        services.AddPersistence(configuration);
        services.AddDocumentStorage(configuration);
        services.AddScoped<PurgeDeletedDocumentsHandler>();
        services.AddSingleton<EnterpriseRag.Infrastructure.Storage.SpoolFileSweeper>();
        services.AddSingleton<DocumentPurgeService>();
        services.AddHostedService(sp => sp.GetRequiredService<DocumentPurgeService>());
        return services;
    }
}

/// <summary>The Worker acts as the system: no user id, no roles (audit entries and updates record a null actor).</summary>
public sealed class SystemCurrentUser : ICurrentUserService
{
    public string? UserId => null;

    public Guid? UserGuid => null;

    public bool IsAdmin => false;
}
