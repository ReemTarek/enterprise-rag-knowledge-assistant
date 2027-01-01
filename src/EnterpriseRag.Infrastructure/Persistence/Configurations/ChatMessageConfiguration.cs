using EnterpriseRag.Domain.Conversations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EnterpriseRag.Infrastructure.Persistence.Configurations;

public sealed class ChatMessageConfiguration : IEntityTypeConfiguration<ChatMessage>
{
    public const string NonCompleteHoldsNoTextConstraint = "CK_ChatMessages_NonComplete_HasNoText";

    public void Configure(EntityTypeBuilder<ChatMessage> builder)
    {
        // A Cancelled or Failed answer holds no text (half-streamed, unvalidated model output must never reach history): the database
        // refuses it too, not only the domain factories.
        builder.ToTable("ChatMessages", t => t.HasCheckConstraint(NonCompleteHoldsNoTextConstraint, "[Status] = 'Complete' OR [Content] = N''"));
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Id).ValueGeneratedNever();

        // Enums are stored as their names so a reader of the table (and a migration) never depends on a number.
        builder.Property(m => m.Role).HasConversion<string>().HasMaxLength(16).IsUnicode(false).IsRequired();
        builder.Property(m => m.Status).HasConversion<string>().HasMaxLength(16).IsUnicode(false).IsRequired();
        builder.Property(m => m.Language).HasMaxLength(2).IsUnicode(false).IsFixedLength().IsRequired();
        builder.Property(m => m.Content).IsRequired(); // nvarchar(max): empty for Cancelled and Failed
        builder.Property(m => m.PromptVersion).HasMaxLength(ChatMessage.MaxPromptVersionLength).IsUnicode(false);
        builder.Property(m => m.FailureCode).HasMaxLength(ChatMessage.MaxFailureCodeLength).IsUnicode(false);

        builder.HasIndex(m => new { m.ConversationId, m.CreatedAt });

        // Messages (and through them the source rows) go with their conversation.
        builder.HasOne<Conversation>().WithMany().HasForeignKey(m => m.ConversationId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(m => m.Sources).WithOne().HasForeignKey(s => s.MessageId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(m => m.Sources).HasField("_sources").UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}
