using Freeqy.Domain.Activities;
using Freeqy.Domain.Projects;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeqy.Infrastructure.Persistence.Configurations;

internal sealed class ActivityEntryConfiguration : IEntityTypeConfiguration<ActivityEntry>
{
    public void Configure(EntityTypeBuilder<ActivityEntry> builder)
    {
        builder.ToTable("ActivityEntries");
        builder.HasKey(e => e.Id);

        builder.Property(e => e.Type).HasConversion<string>().HasMaxLength(40);
        builder.Property(e => e.Category).HasConversion<string>().HasMaxLength(20);
        builder.Property(e => e.Title).HasMaxLength(ActivityEntry.TitleMaxLength);
        builder.Property(e => e.Detail).HasMaxLength(ActivityEntry.DetailMaxLength);

        // Projects are soft-deleted and their entries stay (hidden). The item ids aren't foreign keys: entries outlive
        // deleted tasks, milestones, resources and meetings. Users aren't either, so the log never blocks account deletion.
        builder.HasOne<Project>().WithMany().HasForeignKey(e => e.ProjectId).OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(e => new { e.ProjectId, e.OccurredAt });
        builder.HasIndex(e => new { e.ProjectId, e.Category, e.OccurredAt });
        builder.HasIndex(e => e.TaskId).HasFilter("[TaskId] IS NOT NULL");
        builder.HasIndex(e => e.ActorId);
    }
}
