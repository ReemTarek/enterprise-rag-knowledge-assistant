using Amazon.S3;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Infrastructure.Persistence;
using EnterpriseRag.Infrastructure.Security;
using EnterpriseRag.Infrastructure.Seed;
using EnterpriseRag.Infrastructure.Storage;
using EnterpriseRag.Infrastructure.Time;
using EnterpriseRag.Shared.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace EnterpriseRag.Infrastructure;

public static class DependencyInjection
{
    /// <summary>
    /// Registers infrastructure adapters for the API (persistence, security, seed). The host registers
    /// <c>ICurrentUserService</c> and calls <c>AddApplication()</c> for the use-case handlers, and
    /// <see cref="AddDocumentStorage"/> where document files are handled.
    /// </summary>
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddPersistence(configuration);
        services.AddValidatedOptions<JwtOptions>(configuration, JwtOptions.SectionName);
        services.AddValidatedOptions<SeedOptions>(configuration, SeedOptions.SectionName);
        services.AddValidatedOptions<SecurityOptions>(configuration, SecurityOptions.SectionName);
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<SecurityOptions>>().Value);

        services.AddSingleton<IPasswordHasher, IdentityPasswordHasher>();
        services.AddSingleton<ITokenService, JwtTokenService>();

        services.AddHostedService<AdminSeedHostedService>();

        services.AddHealthChecks()
            .AddDbContextCheck<AppDbContext>("sqlserver", failureStatus: HealthStatus.Unhealthy, tags: ["ready"], customTestQuery: null);

        return services;
    }

    /// <summary>
    /// Database access shared by every host: options, clock, SQL Server context with the audit/append-only interceptors,
    /// the query executor and the audit logger. The host must register <c>ICurrentUserService</c> (the Worker uses a
    /// system identity with no user).
    /// </summary>
    public static IServiceCollection AddPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddValidatedOptions<DatabaseOptions>(configuration, "Database");
        services.AddSingleton<IDateTimeProvider, SystemDateTimeProvider>();
        services.AddScoped<AuditableEntityInterceptor>();
        services.AddSingleton<AuditLogAppendOnlyInterceptor>();

        services.AddDbContext<AppDbContext>((sp, options) =>
        {
            var db = sp.GetRequiredService<IOptions<DatabaseOptions>>().Value;
            options.UseSqlServer(db.ConnectionString)
                .AddInterceptors(
                    sp.GetRequiredService<AuditableEntityInterceptor>(),
                    sp.GetRequiredService<AuditLogAppendOnlyInterceptor>());
        });
        services.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<AppDbContext>());
        services.AddSingleton<IAsyncQueryExecutor, EfAsyncQueryExecutor>();
        services.AddScoped<IAuditLogger, AuditLogger>();
        return services;
    }

    /// <summary>
    /// Document file handling: validated <c>Storage</c> options (plus the plain <see cref="StorageOptions"/> instance the
    /// handlers take), the storage adapter chosen by <c>Storage:Provider</c> (<c>Local</c> or <c>S3</c>), the file
    /// inspector and the no-op scanner. Registering S3 never contacts AWS; the client uses the SDK default credential chain.
    /// </summary>
    public static IServiceCollection AddDocumentStorage(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddValidatedOptions<StorageOptions>(configuration, StorageOptions.SectionName);
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<StorageOptions>>().Value);
        services.AddSingleton<IAmazonS3>(sp => S3ClientFactory.Create(sp.GetRequiredService<StorageOptions>().S3));
        services.AddSingleton<IFileStorageService>(sp =>
        {
            var options = sp.GetRequiredService<StorageOptions>();
            return options.IsS3
                ? new S3FileStorageService(sp.GetRequiredService<IAmazonS3>(), options.S3.BucketName)
                : new LocalFileStorageService(options.Local.RootPath);
        });
        services.AddSingleton<IFileInspector, FileInspector>();
        services.AddSingleton<IFileScanner, NoOpFileScanner>();
        return services;
    }

    /// <summary>
    /// Text extraction for the Worker: validated <c>Ingestion</c> options (plus the plain <see cref="IngestionOptions"/>
    /// instance), the <see cref="IDocumentProcessor"/> (PDF via PdfPig, DOCX via bounded zip + XmlReader, TXT) and the SQL-backed
    /// <see cref="IIngestionQueue"/> (needs <see cref="AddPersistence"/>).
    /// </summary>
    public static IServiceCollection AddDocumentExtraction(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddValidatedOptions<IngestionOptions>(configuration, IngestionOptions.SectionName);
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<IngestionOptions>>().Value);
        services.AddSingleton<IDocumentProcessor>(sp => new Extraction.DocumentProcessor(sp.GetRequiredService<IngestionOptions>()));
        services.AddScoped<IIngestionQueue, Ingestion.SqlIngestionQueue>();
        return services;
    }
}
