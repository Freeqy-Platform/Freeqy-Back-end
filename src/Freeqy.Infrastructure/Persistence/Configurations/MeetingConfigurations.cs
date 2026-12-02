using Freeqy.Domain.Meetings;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Freeqy.Infrastructure.Persistence.Configurations;

internal sealed class MeetingConfiguration : IEntityTypeConfiguration<Meeting>
{
    // Meeting times are UTC; mark them so on read, so the API writes them with a "Z"
    private static readonly ValueConverter<DateTime, DateTime> Utc =
        new(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    public void Configure(EntityTypeBuilder<Meeting> builder)
    {
        // Exactly one of project and team is set
        builder.ToTable("Meetings", t => t.HasCheckConstraint(
            "CK_Meetings_Host",
            "([ProjectId] IS NOT NULL AND [TeamId] IS NULL) OR ([ProjectId] IS NULL AND [TeamId] IS NOT NULL)"));
        builder.HasKey(m => m.Id);

        builder.Property(m => m.Title).HasMaxLength(Meeting.TitleMaxLength).IsRequired();
        builder.Property(m => m.Description).HasMaxLength(Meeting.DescriptionMaxLength);
        builder.Property(m => m.Link).HasMaxLength(Meeting.LinkMaxLength);
        builder.Property(m => m.Location).HasMaxLength(Meeting.LocationMaxLength);
        builder.Property(m => m.LocationType).HasConversion<string>().HasMaxLength(16);
        builder.Property(m => m.Status).HasConversion<string>().HasMaxLength(16);
        builder.Property(m => m.StartsAt).HasConversion(Utc);
        builder.Property(m => m.EndsAt).HasConversion(Utc);

        // Projects and teams are soft-deleted (their meetings are cancelled); users aren't hard-deleted while they organize meetings
        builder.HasOne<Project>().WithMany().HasForeignKey(m => m.ProjectId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<Team>().WithMany().HasForeignKey(m => m.TeamId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<User>().WithMany().HasForeignKey(m => m.OrganizerId).OnDelete(DeleteBehavior.NoAction);

        builder.HasMany(m => m.Attendees).WithOne().HasForeignKey(a => a.MeetingId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(m => m.Attendees).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.HasIndex(m => new { m.ProjectId, m.StartsAt });
        builder.HasIndex(m => new { m.TeamId, m.StartsAt });
        builder.HasIndex(m => m.OrganizerId);
        builder.HasIndex(m => m.StartsAt)
            .HasFilter("[ReminderSentAt] IS NULL AND [Status] = 'Scheduled'")
            .HasDatabaseName("IX_Meetings_ReminderDue");
    }
}

internal sealed class MeetingAttendeeConfiguration : IEntityTypeConfiguration<MeetingAttendee>
{
    public void Configure(EntityTypeBuilder<MeetingAttendee> builder)
    {
        builder.ToTable("MeetingAttendees");
        builder.HasKey(a => a.Id);

        builder.Property(a => a.Response).HasConversion<string>().HasMaxLength(16);

        builder.HasOne<User>().WithMany().HasForeignKey(a => a.UserId).OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(a => new { a.MeetingId, a.UserId }).IsUnique();
        builder.HasIndex(a => a.UserId);
    }
}
