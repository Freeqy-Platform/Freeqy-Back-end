using Freeqy.Domain.Catalog;
using Freeqy.Domain.Endorsements;
using Freeqy.Domain.Files;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Showcases;
using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeqy.Infrastructure.Persistence.Configurations;

internal sealed class EndorsementConfiguration : IEntityTypeConfiguration<Endorsement>
{
    public void Configure(EntityTypeBuilder<Endorsement> builder)
    {
        builder.ToTable("Endorsements");
        builder.HasKey(e => e.Id);

        builder.Property(e => e.Text).HasMaxLength(Endorsement.TextMaxLength).IsRequired();
        builder.Property(e => e.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(e => e.AuthorRole).HasConversion<string>().HasMaxLength(20);

        // Projects are soft-deleted (their endorsements just stop showing); accounts aren't deleted yet
        builder.HasOne<Project>().WithMany().HasForeignKey(e => e.ProjectId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<User>().WithMany().HasForeignKey(e => e.AuthorId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<User>().WithMany().HasForeignKey(e => e.EndorsedUserId).OnDelete(DeleteBehavior.NoAction);

        builder.HasMany(e => e.Skills).WithOne().HasForeignKey(s => s.EndorsementId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(e => e.Skills).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.HasIndex(e => new { e.ProjectId, e.AuthorId, e.EndorsedUserId }).IsUnique();
        builder.HasIndex(e => new { e.EndorsedUserId, e.Status });
        builder.HasIndex(e => new { e.AuthorId, e.CreatedAt });
    }
}

internal sealed class EndorsementSkillConfiguration : IEntityTypeConfiguration<EndorsementSkill>
{
    public void Configure(EntityTypeBuilder<EndorsementSkill> builder)
    {
        builder.ToTable("EndorsementSkills");
        builder.HasKey(s => new { s.EndorsementId, s.SkillId });

        // Skills are deactivated; merging moves the links first
        builder.HasOne<Skill>().WithMany().HasForeignKey(s => s.SkillId).OnDelete(DeleteBehavior.NoAction);
        builder.HasIndex(s => s.SkillId);
    }
}

internal sealed class ProjectShowcaseConfiguration : IEntityTypeConfiguration<ProjectShowcase>
{
    public void Configure(EntityTypeBuilder<ProjectShowcase> builder)
    {
        builder.ToTable("ProjectShowcases");
        builder.HasKey(s => s.Id);

        builder.Property(s => s.Summary).HasMaxLength(ProjectShowcase.SummaryMaxLength);
        builder.Property(s => s.Body).HasMaxLength(ProjectShowcase.BodyMaxLength);
        builder.Property(s => s.DemoUrl).HasMaxLength(ProjectShowcase.UrlMaxLength);
        builder.Property(s => s.RepoUrl).HasMaxLength(ProjectShowcase.UrlMaxLength);
        builder.Ignore(s => s.Cover);

        // Projects are soft-deleted; ShowcaseCleanupHandler removes the showcase and its images
        builder.HasOne<Project>().WithMany().HasForeignKey(s => s.ProjectId).OnDelete(DeleteBehavior.NoAction);

        builder.HasMany(s => s.Images).WithOne().HasForeignKey(i => i.ShowcaseId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(s => s.Images).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.HasMany(s => s.Links).WithOne().HasForeignKey(l => l.ShowcaseId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(s => s.Links).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.HasIndex(s => s.ProjectId).IsUnique();
    }
}

internal sealed class ShowcaseImageConfiguration : IEntityTypeConfiguration<ShowcaseImage>
{
    public void Configure(EntityTypeBuilder<ShowcaseImage> builder)
    {
        builder.ToTable("ShowcaseImages");
        builder.HasKey(i => i.Id);

        builder.Property(i => i.StorageKey).HasMaxLength(FileLimits.StorageKeyMaxLength).IsRequired();
        builder.Property(i => i.Url).HasMaxLength(ProjectShowcase.UrlMaxLength).IsRequired();
        builder.Property(i => i.Caption).HasMaxLength(ProjectShowcase.CaptionMaxLength);

        builder.HasOne<User>().WithMany().HasForeignKey(i => i.UploadedById).OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(i => new { i.ShowcaseId, i.Position });
        builder.HasIndex(i => i.UploadedById);
    }
}

internal sealed class ShowcaseLinkConfiguration : IEntityTypeConfiguration<ShowcaseLink>
{
    public void Configure(EntityTypeBuilder<ShowcaseLink> builder)
    {
        builder.ToTable("ShowcaseLinks");
        builder.HasKey(l => l.Id);

        builder.Property(l => l.Label).HasMaxLength(ProjectShowcase.LinkLabelMaxLength).IsRequired();
        builder.Property(l => l.Url).HasMaxLength(ProjectShowcase.UrlMaxLength).IsRequired();
        builder.HasIndex(l => new { l.ShowcaseId, l.Position });
    }
}
