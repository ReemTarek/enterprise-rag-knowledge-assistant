using EnterpriseRag.Domain.Conversations;
using EnterpriseRag.Domain.Identity;
using EnterpriseRag.Domain.KnowledgeBases;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EnterpriseRag.Infrastructure.Persistence.Configurations;

public sealed class ConversationConfiguration : IEntityTypeConfiguration<Conversation>
{
    public void Configure(EntityTypeBuilder<Conversation> builder)
    {
        builder.ToTable("Conversations");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Title).IsRequired().HasMaxLength(Conversation.MaxTitleLength);

        // The list query: one user's conversations in one knowledge base, most recently active first.
        builder.HasIndex(c => new { c.KnowledgeBaseId, c.OwnerUserId, c.UpdatedAt }).IsDescending(false, false, true);

        // Knowledge bases and users are only ever soft-deleted: a hard delete of one that has conversations is a bug, so restrict.
        // (The purge removes the conversations of an expired knowledge base itself and never deletes the knowledge base row.)
        builder.HasOne<KnowledgeBase>().WithMany().HasForeignKey(c => c.KnowledgeBaseId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(c => c.OwnerUserId).OnDelete(DeleteBehavior.Restrict);
    }
}
