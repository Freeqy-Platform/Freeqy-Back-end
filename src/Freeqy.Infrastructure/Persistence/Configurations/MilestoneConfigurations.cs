using Freeqy.Domain.Milestones;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeqy.Infrastructure.Persistence.Configurations;

internal sealed class MilestoneConfiguration : IEntityTypeConfiguration<Milestone>
{
    public void Configure(EntityTypeBuilder<Milestone> builder)
    {
        builder.ToTable("Milestones");
        builder.HasKey(m => m.Id);

        builder.Property(m => m.Title).HasMaxLength(Milestone.TitleMaxLength).IsRequired();
        builder.Property(m => m.Description).HasMaxLength(Milestone.DescriptionMaxLength);
        builder.Property(m => m.Status).HasConversion<string>().HasMaxLength(20);
        builder.Ignore(m => m.IsDone);

        // Projects are soft-deleted; their milestones just become unreachable
        builder.HasOne<Project>().WithMany().HasForeignKey(m => m.ProjectId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<User>().WithMany().HasForeignKey(m => m.ReviewedById).OnDelete(DeleteBehavior.NoAction);

        builder.HasMany(m => m.Deliverables).WithOne().HasForeignKey(d => d.MilestoneId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(m => m.Deliverables).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.HasIndex(m => new { m.ProjectId, m.Position });
        builder.HasIndex(m => m.DueDate)
            .HasFilter("[ReminderSentAt] IS NULL AND [Status] <> 'Approved'")
            .HasDatabaseName("IX_Milestones_ReminderDue");
    }
}

internal sealed class MilestoneDeliverableConfiguration : IEntityTypeConfiguration<MilestoneDeliverable>
{
    public void Configure(EntityTypeBuilder<MilestoneDeliverable> builder)
    {
        builder.ToTable("MilestoneDeliverables");
        builder.HasKey(d => d.Id);

        builder.Property(d => d.Title).HasMaxLength(Milestone.DeliverableTitleMaxLength).IsRequired();
        builder.Property(d => d.Url).HasMaxLength(Milestone.DeliverableUrlMaxLength).IsRequired();
        builder.HasIndex(d => new { d.MilestoneId, d.Position });
    }
}

internal sealed class MilestoneCommentConfiguration : IEntityTypeConfiguration<MilestoneComment>
{
    public void Configure(EntityTypeBuilder<MilestoneComment> builder)
    {
        builder.ToTable("MilestoneComments");
        builder.HasKey(c => c.Id);

        builder.Property(c => c.Content).HasMaxLength(MilestoneComment.ContentMaxLength).IsRequired();

        builder.HasOne<Milestone>().WithMany().HasForeignKey(c => c.MilestoneId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<User>().WithMany().HasForeignKey(c => c.AuthorId).OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(c => new { c.MilestoneId, c.CreatedAt });
        builder.HasIndex(c => c.AuthorId);
    }
}

