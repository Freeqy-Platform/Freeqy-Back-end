using Freeqy.Domain.Files;
using Freeqy.Domain.Kanban;
using Freeqy.Domain.Messaging;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeqy.Infrastructure.Persistence.Configurations;

internal sealed class ProjectResourceConfiguration : IEntityTypeConfiguration<ProjectResource>
{
    public void Configure(EntityTypeBuilder<ProjectResource> builder)
    {
        builder.ToTable("ProjectResources", t =>
            t.HasCheckConstraint("CK_ProjectResources_Kind",
                "([Kind] = 'Link' AND [Url] IS NOT NULL AND [StorageKey] IS NULL) OR ([Kind] = 'File' AND [Url] IS NULL AND [StorageKey] IS NOT NULL)"));
        builder.HasKey(r => r.Id);

        builder.Property(r => r.Kind).HasConversion<string>().HasMaxLength(10);
        builder.Property(r => r.Title).HasMaxLength(ProjectResource.TitleMaxLength).IsRequired();
        builder.Property(r => r.Description).HasMaxLength(ProjectResource.DescriptionMaxLength);
        builder.Property(r => r.Url).HasMaxLength(ProjectResource.UrlMaxLength);
        builder.Property(r => r.StorageKey).HasMaxLength(FileLimits.StorageKeyMaxLength);
        builder.Property(r => r.FileName).HasMaxLength(FileLimits.FileNameMaxLength);
        builder.Property(r => r.ContentType).HasMaxLength(FileLimits.ContentTypeMaxLength);

        // Projects are soft-deleted; FileCleanupHandler removes their resources
        builder.HasOne<Project>().WithMany().HasForeignKey(r => r.ProjectId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<User>().WithMany().HasForeignKey(r => r.CreatedById).OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(r => new { r.ProjectId, r.CreatedAt });
        builder.HasIndex(r => r.CreatedById);
    }
}

internal sealed class TaskAttachmentConfiguration : IEntityTypeConfiguration<TaskAttachment>
{
    public void Configure(EntityTypeBuilder<TaskAttachment> builder)
    {
        builder.ToTable("TaskAttachments");
        builder.HasKey(a => a.Id);

        builder.Property(a => a.StorageKey).HasMaxLength(FileLimits.StorageKeyMaxLength).IsRequired();
        builder.Property(a => a.FileName).HasMaxLength(FileLimits.FileNameMaxLength).IsRequired();
        builder.Property(a => a.ContentType).HasMaxLength(FileLimits.ContentTypeMaxLength).IsRequired();

        // Tasks are soft-deleted; FileCleanupHandler removes their attachments
        builder.HasOne<TaskItem>().WithMany().HasForeignKey(a => a.TaskId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<Project>().WithMany().HasForeignKey(a => a.ProjectId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<User>().WithMany().HasForeignKey(a => a.UploadedById).OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(a => new { a.TaskId, a.CreatedAt });
        builder.HasIndex(a => a.ProjectId);
        builder.HasIndex(a => a.UploadedById);
    }
}

internal sealed class MessageAttachmentConfiguration : IEntityTypeConfiguration<MessageAttachment>
{
    public void Configure(EntityTypeBuilder<MessageAttachment> builder)
    {
        builder.ToTable("MessageAttachments");
        builder.HasKey(a => a.Id);

        builder.Property(a => a.StorageKey).HasMaxLength(FileLimits.StorageKeyMaxLength).IsRequired();
        builder.Property(a => a.FileName).HasMaxLength(FileLimits.FileNameMaxLength).IsRequired();
        builder.Property(a => a.ContentType).HasMaxLength(FileLimits.ContentTypeMaxLength).IsRequired();

        // ConversationId and ProjectId are kept for access and storage totals, without extra cascade paths
        builder.HasOne<Conversation>().WithMany().HasForeignKey(a => a.ConversationId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<Project>().WithMany().HasForeignKey(a => a.ProjectId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<User>().WithMany().HasForeignKey(a => a.UploadedById).OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(a => a.ProjectId);
        builder.HasIndex(a => new { a.UploadedById, a.ProjectId });
    }
}
