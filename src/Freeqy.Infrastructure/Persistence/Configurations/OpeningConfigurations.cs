using Freeqy.Domain.Catalog;
using Freeqy.Domain.Openings;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Freeqy.Infrastructure.Persistence.Configurations;

internal sealed class OpeningConfiguration : IEntityTypeConfiguration<Opening>
{
    // Closing dates are UTC; mark them so on read, so the API writes them with a "Z"
    private static readonly ValueConverter<DateTime?, DateTime?> Utc =
        new(v => v, v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);

    public void Configure(EntityTypeBuilder<Opening> builder)
    {
        // Exactly one of project and team is set
        builder.ToTable("Openings", t =>
        {
            t.HasCheckConstraint(
                "CK_Openings_Host",
                "([ProjectId] IS NOT NULL AND [TeamId] IS NULL) OR ([ProjectId] IS NULL AND [TeamId] IS NOT NULL)");
            t.HasCheckConstraint("CK_Openings_Seats", $"[Seats] BETWEEN {Opening.MinSeats} AND {Opening.MaxSeats} AND [FilledSeats] BETWEEN 0 AND [Seats]");
        });
        builder.HasKey(o => o.Id);

        builder.Property(o => o.Title).HasMaxLength(Opening.TitleMaxLength).IsRequired();
        builder.Property(o => o.Description).HasMaxLength(Opening.DescriptionMaxLength);
        builder.Property(o => o.Status).HasConversion<string>().HasMaxLength(16);
        builder.Property(o => o.ClosesAt).HasConversion(Utc);

        // Projects and teams are soft-deleted (their openings are closed); users aren't hard-deleted while they created openings
        builder.HasOne<Project>().WithMany().HasForeignKey(o => o.ProjectId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<Team>().WithMany().HasForeignKey(o => o.TeamId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<User>().WithMany().HasForeignKey(o => o.CreatedById).OnDelete(DeleteBehavior.NoAction);

        builder.HasMany(o => o.Skills).WithOne().HasForeignKey(s => s.OpeningId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(o => o.Requests).WithOne().HasForeignKey(r => r.OpeningId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(o => o.Skills).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Navigation(o => o.Requests).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.HasIndex(o => new { o.ProjectId, o.Status });
        builder.HasIndex(o => new { o.TeamId, o.Status });
        builder.HasIndex(o => new { o.Status, o.CreatedAt });
        builder.HasIndex(o => o.CreatedById);
    }
}

internal sealed class OpeningSkillConfiguration : IEntityTypeConfiguration<OpeningSkill>
{
    public void Configure(EntityTypeBuilder<OpeningSkill> builder)
    {
        builder.ToTable("OpeningSkills");
        builder.HasKey(s => new { s.OpeningId, s.SkillId });

        // Skills are deactivated; merging moves the links first
        builder.HasOne<Skill>().WithMany().HasForeignKey(s => s.SkillId).OnDelete(DeleteBehavior.NoAction);
        builder.HasIndex(s => s.SkillId);
    }
}

internal sealed class JoinRequestConfiguration : IEntityTypeConfiguration<JoinRequest>
{
    public void Configure(EntityTypeBuilder<JoinRequest> builder)
    {
        builder.ToTable("JoinRequests");
        builder.HasKey(r => r.Id);

        builder.Property(r => r.Message).HasMaxLength(Opening.MessageMaxLength);
        builder.Property(r => r.RejectionReason).HasMaxLength(Opening.ReasonMaxLength);
        builder.Property(r => r.Status).HasConversion<string>().HasMaxLength(16);

        builder.HasOne<User>().WithMany().HasForeignKey(r => r.ApplicantId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<User>().WithMany().HasForeignKey(r => r.RespondedById).OnDelete(DeleteBehavior.NoAction);

        // One pending request per user and opening
        builder.HasIndex(r => new { r.OpeningId, r.ApplicantId })
            .IsUnique()
            .HasFilter("[Status] = 'Pending'")
            .HasDatabaseName("IX_JoinRequests_OnePending");
        builder.HasIndex(r => new { r.OpeningId, r.Status });
        builder.HasIndex(r => new { r.ApplicantId, r.CreatedAt });
    }
}
