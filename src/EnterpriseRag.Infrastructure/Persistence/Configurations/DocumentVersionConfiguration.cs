using EnterpriseRag.Domain.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EnterpriseRag.Infrastructure.Persistence.Configurations;

public sealed class DocumentVersionConfiguration : IEntityTypeConfiguration<DocumentVersion>
{
    public const string ActiveHashIndexName = "IX_DocumentVersions_KnowledgeBaseId_Sha256";
    public const string PendingWorkIndexName = "IX_DocumentVersions_Status_CreatedAt_PendingWork";

    public void Configure(EntityTypeBuilder<DocumentVersion> builder)
    {
        builder.ToTable("DocumentVersions");
        builder.HasKey(v => v.Id);
        builder.Property(v => v.Id).ValueGeneratedNever();
        builder.Property(v => v.OriginalFileName).IsRequired().HasMaxLength(DocumentVersion.MaxFileNameLength);
        builder.Property(v => v.FileType); // int
        builder.Property(v => v.ContentType).IsRequired().HasMaxLength(128);
        builder.Property(v => v.StorageKey).IsRequired().HasMaxLength(DocumentVersion.MaxStorageKeyLength);
        builder.Property(v => v.Sha256).HasMaxLength(64).IsFixedLength().IsUnicode(false);
        builder.Property(v => v.Status); // int
        builder.Property(v => v.ErrorCode).HasMaxLength(DocumentVersion.MaxErrorCodeLength);
        builder.Property(v => v.WarningCode).HasMaxLength(DocumentVersion.MaxErrorCodeLength);
        builder.Property(v => v.ProcessingAttempts).HasDefaultValue(0);
        builder.Property(v => v.RowVersion).IsRowVersion();
        builder.Property(v => v.CreatedBy).HasMaxLength(200);
        builder.Property(v => v.UpdatedBy).HasMaxLength(200);

        builder.HasIndex(v => new { v.DocumentId, v.VersionNumber }).IsUnique();

        // The Worker claim and stale-sweep queries only look at versions waiting for (or in) processing: Uploaded, Processing, Failed.
        // A filtered index keeps them cheap however many Indexed versions pile up.
        builder.HasIndex(v => new { v.Status, v.CreatedAt })
            .HasFilter("[Status] IN (2, 3, 5)")
            .HasDatabaseName(PendingWorkIndexName);

        // Duplicate-content backstop for concurrent uploads: one active version per (knowledge base, SHA-256).
        // KnowledgeBaseId is a denormalised copy of the document's (set by Document.AddVersion) because a filtered index
        // cannot join. Status 2/3/4 = Uploaded/Processing/Indexed, the set DocumentUploadPipeline.ActiveStatuses uses; Failed,
        // Deleting and Deleted versions leave the index (soft-deleting a document moves its versions to Deleting).
        builder.HasIndex(v => new { v.KnowledgeBaseId, v.Sha256 })
            .IsUnique()
            .HasFilter("[Status] IN (2, 3, 4) AND [Sha256] IS NOT NULL")
            .HasDatabaseName(ActiveHashIndexName);
    }
}
