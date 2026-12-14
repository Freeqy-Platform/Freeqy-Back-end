using Freeqy.Domain.Kanban;
using Freeqy.Domain.Milestones;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Freeqy.Infrastructure.Persistence.Configurations;

internal sealed class TaskItemConfiguration : IEntityTypeConfiguration<TaskItem>
{
    // Task times are UTC; mark them so on read, so the API writes them with a "Z"
    private static readonly ValueConverter<DateTime?, DateTime?> Utc =
        new(v => v, v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);

    public void Configure(EntityTypeBuilder<TaskItem> builder)
    {
        builder.ToTable("Tasks");
        builder.HasKey(t => t.Id);

        builder.Property(t => t.Title).HasMaxLength(TaskItem.TitleMaxLength).IsRequired();
        builder.Property(t => t.Description).HasMaxLength(TaskItem.DescriptionMaxLength);
        builder.Property(t => t.Status).HasConversion<string>().HasMaxLength(16);
        builder.Property(t => t.Priority).HasConversion<string>().HasMaxLength(16);
        builder.Property(t => t.DueDate).HasConversion(Utc);
        builder.Property(t => t.CompletedAt).HasConversion(Utc);
        builder.Ignore(t => t.IsOpen);

        // Projects are soft-deleted (their board just becomes unreachable); users aren't hard-deleted while they created tasks
        builder.HasOne<Project>().WithMany().HasForeignKey(t => t.ProjectId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<User>().WithMany().HasForeignKey(t => t.CreatedById).OnDelete(DeleteBehavior.NoAction);
        // Deleting a milestone unlinks its tasks
        builder.HasOne<Milestone>().WithMany().HasForeignKey(t => t.MilestoneId).OnDelete(DeleteBehavior.SetNull);
        builder.HasIndex(t => t.MilestoneId);

        builder.HasMany(t => t.Assignees).WithOne().HasForeignKey(a => a.TaskId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(t => t.Labels).WithOne().HasForeignKey(l => l.TaskId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(t => t.Checklist).WithOne().HasForeignKey(i => i.TaskId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(t => t.Assignees).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Navigation(t => t.Labels).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Navigation(t => t.Checklist).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.HasQueryFilter(t => t.DeletedAt == null);

        builder.HasIndex(t => new { t.ProjectId, t.Status, t.Position }).HasFilter("[DeletedAt] IS NULL");
        builder.HasIndex(t => t.DueDate)
            .HasFilter("[ReminderSentAt] IS NULL AND [DeletedAt] IS NULL AND [Status] <> 'Done'")
            .HasDatabaseName("IX_Tasks_ReminderDue");
    }
}

internal sealed class TaskAssigneeConfiguration : IEntityTypeConfiguration<TaskAssignee>
{
    public void Configure(EntityTypeBuilder<TaskAssignee> builder)
    {
        builder.ToTable("TaskAssignees");
        builder.HasKey(a => a.Id);

        builder.HasOne<User>().WithMany().HasForeignKey(a => a.UserId).OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(a => new { a.TaskId, a.UserId }).IsUnique();
        builder.HasIndex(a => a.UserId);
    }
}

internal sealed class TaskItemLabelConfiguration : IEntityTypeConfiguration<TaskItemLabel>
{
    public void Configure(EntityTypeBuilder<TaskItemLabel> builder)
    {
        builder.ToTable("TaskItemLabels");
        builder.HasKey(l => l.Id);

        // Deleting a label takes it off every task
        builder.HasOne<TaskLabel>().WithMany().HasForeignKey(l => l.LabelId).OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(l => new { l.TaskId, l.LabelId }).IsUnique();
        builder.HasIndex(l => l.LabelId);
    }
}

internal sealed class TaskChecklistItemConfiguration : IEntityTypeConfiguration<TaskChecklistItem>
{
    public void Configure(EntityTypeBuilder<TaskChecklistItem> builder)
    {
        builder.ToTable("TaskChecklistItems");
        builder.HasKey(i => i.Id);

        builder.Property(i => i.Text).HasMaxLength(TaskChecklistItem.TextMaxLength).IsRequired();
        builder.HasIndex(i => new { i.TaskId, i.Position });
    }
}

internal sealed class TaskLabelConfiguration : IEntityTypeConfiguration<TaskLabel>
{
    public void Configure(EntityTypeBuilder<TaskLabel> builder)
    {
        builder.ToTable("TaskLabels");
        builder.HasKey(l => l.Id);

        builder.Property(l => l.Name).HasMaxLength(TaskLabel.NameMaxLength).IsRequired();
        builder.Property(l => l.NormalizedName).HasMaxLength(TaskLabel.NameMaxLength).IsRequired();
        builder.Property(l => l.Color).HasMaxLength(7).IsFixedLength().IsRequired();

        builder.HasOne<Project>().WithMany().HasForeignKey(l => l.ProjectId).OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(l => new { l.ProjectId, l.NormalizedName }).IsUnique();
    }
}

internal sealed class TaskCommentConfiguration : IEntityTypeConfiguration<TaskComment>
{
    public void Configure(EntityTypeBuilder<TaskComment> builder)
    {
        builder.ToTable("TaskComments");
        builder.HasKey(c => c.Id);

        builder.Property(c => c.Content).HasMaxLength(TaskComment.ContentMaxLength).IsRequired();

        // Comments stay with soft-deleted tasks
        builder.HasOne<TaskItem>().WithMany().HasForeignKey(c => c.TaskId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<User>().WithMany().HasForeignKey(c => c.AuthorId).OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(c => new { c.TaskId, c.CreatedAt });
        builder.HasIndex(c => c.AuthorId);
    }
}
