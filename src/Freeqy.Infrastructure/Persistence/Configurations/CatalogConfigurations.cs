using Freeqy.Domain.Catalog;
using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeqy.Infrastructure.Persistence.Configurations;

/// <summary>Shared mapping for every catalog list: one table each, unique normalized name.</summary>
internal abstract class CatalogItemConfiguration<T>(string table) : IEntityTypeConfiguration<T> where T : CatalogItem
{
    public virtual void Configure(EntityTypeBuilder<T> builder)
    {
        builder.ToTable(table);
        builder.HasKey(x => x.Id);

        builder.Property(x => x.Name).HasMaxLength(CatalogItem.NameMaxLength).IsRequired();
        builder.Property(x => x.NormalizedName).HasMaxLength(CatalogItem.NameMaxLength).IsRequired();

        builder.HasIndex(x => x.NormalizedName).IsUnique();
    }
}

internal sealed class TrackConfiguration() : CatalogItemConfiguration<Track>("Tracks");

internal sealed class TechnologyConfiguration() : CatalogItemConfiguration<Technology>("Technologies");

internal sealed class CategoryConfiguration() : CatalogItemConfiguration<Category>("Categories");

internal sealed class SkillConfiguration() : CatalogItemConfiguration<Skill>("Skills")
{
    public override void Configure(EntityTypeBuilder<Skill> builder)
    {
        base.Configure(builder);

        builder.Property(s => s.Status).HasConversion<string>().HasMaxLength(16);
        builder.Ignore(s => s.IsApproved);

        // Suggestions outlive the account that made them
        builder.HasOne<User>().WithMany().HasForeignKey(s => s.SuggestedById).OnDelete(DeleteBehavior.SetNull);

        builder.HasIndex(s => new { s.Status, s.SuggestedById });
    }
}
