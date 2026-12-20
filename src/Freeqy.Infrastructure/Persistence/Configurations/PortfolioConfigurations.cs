using Freeqy.Domain.Portfolios;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeqy.Infrastructure.Persistence.Configurations;

internal sealed class PortfolioHiddenProjectConfiguration : IEntityTypeConfiguration<PortfolioHiddenProject>
{
    public void Configure(EntityTypeBuilder<PortfolioHiddenProject> builder)
    {
        builder.ToTable("PortfolioHiddenProjects");
        builder.HasKey(h => h.Id);

        // Projects are soft-deleted, so the row just stops mattering; deleting an account removes its rows
        builder.HasOne<User>().WithMany().HasForeignKey(h => h.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Project>().WithMany().HasForeignKey(h => h.ProjectId).OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(h => new { h.UserId, h.ProjectId }).IsUnique();
        builder.HasIndex(h => h.ProjectId);
    }
}
