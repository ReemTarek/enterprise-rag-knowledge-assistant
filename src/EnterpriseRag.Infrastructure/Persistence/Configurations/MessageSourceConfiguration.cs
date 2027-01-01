using EnterpriseRag.Domain.Conversations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EnterpriseRag.Infrastructure.Persistence.Configurations;

public sealed class MessageSourceConfiguration : IEntityTypeConfiguration<MessageSource>
{
    public void Configure(EntityTypeBuilder<MessageSource> builder)
    {
        builder.ToTable("MessageSources");
        builder.HasKey(s => new { s.MessageId, s.Marker });

        // Purging a document deletes the rows that cite it.
        builder.HasIndex(s => s.DocumentId);

        // DocumentId and VersionId are plain ids with NO foreign key on purpose: a purge of a document (or version) must never be
        // blocked by, and must never silently cascade into, a saved conversation. Title and heading are not stored at all.
    }
}
