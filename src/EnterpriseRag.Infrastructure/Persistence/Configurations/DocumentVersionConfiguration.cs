using EnterpriseRag.Domain.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EnterpriseRag.Infrastructure.Persistence.Configurations;

public sealed class DocumentVersionConfiguration : IEntityTypeConfiguration<DocumentVersion>
{
    public const string ActiveHashIndexName = "IX_DocumentVersions_KnowledgeBaseId_Sha256";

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
        builder.Property(v => v.RowVersion).IsRowVersion();
        builder.Property(v => v.CreatedBy).HasMaxLength(200);
        builder.Property(v => v.UpdatedBy).HasMaxLength(200);

        builder.HasIndex(v => new { v.DocumentId, v.VersionNumber }).IsUnique();

        // Duplicate-content backstop for concurrent uploads: one Uploaded version per (knowledge base, SHA-256).
        // KnowledgeBaseId is a denormalised copy of the document's (set by Document.AddVersion) because a filtered index
        // cannot join. Status 2 = Uploaded. Soft-deleting a document moves its versions to Deleting, so they leave the
        // index. PHASE 4 MUST extend this filter (via a migration) to every status that keeps the content active, e.g.
        // [Status] IN (2, 3, 4) for Uploaded/Processing/Indexed — the Application duplicate check already uses that set.
        builder.HasIndex(v => new { v.KnowledgeBaseId, v.Sha256 })
            .IsUnique()
            .HasFilter("[Status] = 2 AND [Sha256] IS NOT NULL")
            .HasDatabaseName(ActiveHashIndexName);
    }
}
