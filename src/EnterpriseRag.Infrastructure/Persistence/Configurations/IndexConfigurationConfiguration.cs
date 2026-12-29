using EnterpriseRag.Domain.Indexing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EnterpriseRag.Infrastructure.Persistence.Configurations;

public sealed class IndexConfigurationConfiguration : IEntityTypeConfiguration<IndexConfiguration>
{
    public const string SingleActiveIndexName = "UX_IndexConfigurations_SingleActive";
    public const string SingleBuildingIndexName = "UX_IndexConfigurations_SingleBuilding";

    public void Configure(EntityTypeBuilder<IndexConfiguration> builder)
    {
        builder.ToTable("IndexConfigurations");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.EmbeddingModel).IsRequired().HasMaxLength(IndexConfiguration.MaxModelLength);
        builder.Property(c => c.CollectionName).IsRequired().HasMaxLength(64).IsUnicode(false);
        builder.Property(c => c.Status); // int
        builder.Property(c => c.CreatedBy).HasMaxLength(200);
        builder.Property(c => c.UpdatedBy).HasMaxLength(200);

        builder.HasIndex(c => c.CollectionName).IsUnique();

        // At most one Active (what queries use) and at most one Building (a rebuild in progress); any number are Retired.
        // The constants are IndexConfigurationStatus.Active = 1 and Building = 0.
        builder.HasIndex(c => c.Status, SingleActiveIndexName).IsUnique().HasFilter("[Status] = 1");
        builder.HasIndex(c => c.Status, SingleBuildingIndexName).IsUnique().HasFilter("[Status] = 0");
    }
}
