using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Indexing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EnterpriseRag.Infrastructure.Persistence.Configurations;

public sealed class DocumentChunkConfiguration : IEntityTypeConfiguration<DocumentChunk>
{
    public void Configure(EntityTypeBuilder<DocumentChunk> builder)
    {
        builder.ToTable("DocumentChunks");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Heading).HasMaxLength(DocumentChunk.MaxHeadingLength);
        builder.Property(c => c.TextSha256).IsRequired().HasMaxLength(64).IsFixedLength().IsUnicode(false);

        // One row per (version, index configuration, chunk index): a retry or a rebuild overwrites, never duplicates.
        builder.HasIndex(c => new { c.VersionId, c.IndexConfigurationId, c.ChunkIndex }).IsUnique();
        builder.HasIndex(c => c.DocumentId);
        builder.HasIndex(c => new { c.KnowledgeBaseId, c.IndexConfigurationId });

        // Chunks go with their version (the document purge hard-deletes versions); the Document and KnowledgeBase ids are
        // plain copies (no second cascade path). A configuration with chunks cannot be deleted by accident: restrict.
        builder.HasOne<DocumentVersion>().WithMany().HasForeignKey(c => c.VersionId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<IndexConfiguration>().WithMany().HasForeignKey(c => c.IndexConfigurationId).OnDelete(DeleteBehavior.Restrict);
    }
}
