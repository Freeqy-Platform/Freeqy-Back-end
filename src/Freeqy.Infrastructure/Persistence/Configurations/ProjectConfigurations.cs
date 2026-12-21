using Freeqy.Domain.Catalog;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeqy.Infrastructure.Persistence.Configurations;

internal sealed class ProjectConfiguration : IEntityTypeConfiguration<Project>
{
    public void Configure(EntityTypeBuilder<Project> builder)
    {
        // Exactly one owner column is set, matching OwnerType
        builder.ToTable("Projects", t => t.HasCheckConstraint(
            "CK_Projects_Owner",
            "([OwnerType] = 'User' AND [OwnerUserId] IS NOT NULL AND [OwnerTeamId] IS NULL) OR " +
            "([OwnerType] = 'Team' AND [OwnerTeamId] IS NOT NULL AND [OwnerUserId] IS NULL)"));
        builder.HasKey(p => p.Id);

        builder.Property(p => p.Name).HasMaxLength(Project.NameMaxLength).IsRequired();
        builder.Property(p => p.NormalizedName).HasMaxLength(Project.NameMaxLength).IsRequired();
        builder.Property(p => p.Description).HasMaxLength(Project.DescriptionMaxLength);
        builder.Property(p => p.Visibility).HasConversion<string>().HasMaxLength(16);
        builder.Ignore(p => p.IsSuspended);
        builder.Ignore(p => p.IsPublic);
        builder.HasIndex(p => p.SuspendedAt).HasFilter("[SuspendedAt] IS NOT NULL");
        builder.Property(p => p.Status).HasConversion<string>().HasMaxLength(16);
        builder.Property(p => p.OwnerType).HasConversion<string>().HasMaxLength(16);
        builder.Property(p => p.Type).HasConversion<string>().HasMaxLength(16);

        builder.HasQueryFilter(p => p.DeletedAt == null);

        // Users and teams are never hard-deleted while they own projects (teams are soft-deleted, and only when empty)
        builder.HasOne<User>().WithMany().HasForeignKey(p => p.OwnerUserId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<Team>().WithMany().HasForeignKey(p => p.OwnerTeamId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<Category>().WithMany().HasForeignKey(p => p.CategoryId).OnDelete(DeleteBehavior.NoAction);

        builder.HasMany(p => p.Members).WithOne().HasForeignKey(m => m.ProjectId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(p => p.Invitations).WithOne().HasForeignKey(i => i.ProjectId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(p => p.Technologies).WithOne().HasForeignKey(t => t.ProjectId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(p => p.Supervisors).WithOne().HasForeignKey(s => s.ProjectId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(p => p.SupervisorInvitations).WithOne().HasForeignKey(i => i.ProjectId).OnDelete(DeleteBehavior.Cascade);

        builder.Navigation(p => p.Members).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Navigation(p => p.Invitations).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Navigation(p => p.Technologies).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Navigation(p => p.Supervisors).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Navigation(p => p.SupervisorInvitations).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.HasIndex(p => p.OwnerUserId);
        builder.HasIndex(p => p.OwnerTeamId);
        builder.HasIndex(p => new { p.Visibility, p.Status, p.CreatedAt });
    }
}

internal sealed class ProjectMemberConfiguration : IEntityTypeConfiguration<ProjectMember>
{
    public void Configure(EntityTypeBuilder<ProjectMember> builder)
    {
        builder.ToTable("ProjectMembers");
        builder.HasKey(m => m.Id);

        builder.Property(m => m.Role).HasConversion<string>().HasMaxLength(16);

        builder.HasOne<User>().WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(m => new { m.ProjectId, m.UserId }).IsUnique();
        builder.HasIndex(m => m.UserId);
    }
}

internal sealed class ProjectInvitationConfiguration : IEntityTypeConfiguration<ProjectInvitation>
{
    public void Configure(EntityTypeBuilder<ProjectInvitation> builder)
    {
        builder.ToTable("ProjectInvitations");
        builder.HasKey(i => i.Id);

        builder.Property(i => i.Role).HasConversion<string>().HasMaxLength(16);
        builder.Property(i => i.Status).HasConversion<string>().HasMaxLength(16);

        builder.HasOne<User>().WithMany().HasForeignKey(i => i.InviteeId).OnDelete(DeleteBehavior.Cascade);
        // SQL Server allows only one cascade path from Users; the inviter link is cleaned up by hand
        builder.HasOne<User>().WithMany().HasForeignKey(i => i.InvitedById).OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(i => new { i.InviteeId, i.Status });
        builder.HasIndex(i => new { i.ProjectId, i.Status });
    }
}

internal sealed class ProjectTechnologyConfiguration : IEntityTypeConfiguration<ProjectTechnology>
{
    public void Configure(EntityTypeBuilder<ProjectTechnology> builder)
    {
        builder.ToTable("ProjectTechnologies");
        builder.HasKey(t => new { t.ProjectId, t.TechnologyId });

        // Catalog items are deactivated, never deleted
        builder.HasOne<Technology>().WithMany().HasForeignKey(t => t.TechnologyId).OnDelete(DeleteBehavior.NoAction);
        builder.HasIndex(t => t.TechnologyId);
    }
}

internal sealed class ProjectSupervisorConfiguration : IEntityTypeConfiguration<ProjectSupervisor>
{
    public void Configure(EntityTypeBuilder<ProjectSupervisor> builder)
    {
        builder.ToTable("ProjectSupervisors");
        builder.HasKey(s => s.Id);

        builder.HasOne<User>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
        // SQL Server allows only one cascade path from Users
        builder.HasOne<User>().WithMany().HasForeignKey(s => s.InvitedById).OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(s => new { s.ProjectId, s.UserId }).IsUnique();
        builder.HasIndex(s => s.UserId);
    }
}

internal sealed class SupervisorInvitationConfiguration : IEntityTypeConfiguration<SupervisorInvitation>
{
    public void Configure(EntityTypeBuilder<SupervisorInvitation> builder)
    {
        builder.ToTable("SupervisorInvitations");
        builder.HasKey(i => i.Id);

        builder.Property(i => i.Email).HasMaxLength(SupervisorInvitation.EmailMaxLength).IsRequired();
        builder.Property(i => i.NormalizedEmail).HasMaxLength(SupervisorInvitation.EmailMaxLength).IsRequired();
        builder.Property(i => i.Status).HasConversion<string>().HasMaxLength(16);

        builder.HasOne<User>().WithMany().HasForeignKey(i => i.InvitedById).OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(i => new { i.NormalizedEmail, i.Status });
        builder.HasIndex(i => new { i.ProjectId, i.Status });
    }
}
