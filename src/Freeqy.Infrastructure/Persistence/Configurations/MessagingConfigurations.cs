using Freeqy.Domain.Messaging;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeqy.Infrastructure.Persistence.Configurations;

internal sealed class ConversationConfiguration : IEntityTypeConfiguration<Conversation>
{
    public void Configure(EntityTypeBuilder<Conversation> builder)
    {
        builder.ToTable("Conversations");
        builder.HasKey(c => c.Id);

        builder.Property(c => c.Type).HasConversion<string>().HasMaxLength(16);
        builder.Property(c => c.DirectKey).HasMaxLength(80);
        builder.Property(c => c.Name).HasMaxLength(Conversation.ChannelNameMaxLength);
        builder.Property(c => c.NormalizedName).HasMaxLength(Conversation.ChannelNameMaxLength);
        builder.Property(c => c.Description).HasMaxLength(Conversation.ChannelDescriptionMaxLength);
        builder.Ignore(c => c.IsArchived);

        // Teams and projects are only soft-deleted, so their conversations stay readable after deletion
        builder.HasOne<Team>().WithMany().HasForeignKey(c => c.TeamId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<Project>().WithMany().HasForeignKey(c => c.ProjectId).OnDelete(DeleteBehavior.NoAction);

        // One DM per pair of users, one conversation per team, one #general per project,
        // and channel names unique among a project's live channels
        builder.HasIndex(c => c.DirectKey).IsUnique().HasFilter("[DirectKey] IS NOT NULL");
        builder.HasIndex(c => c.TeamId).IsUnique().HasFilter("[Type] = 'Team'");
        builder.HasIndex(c => c.ProjectId).IsUnique().HasFilter("[Type] = 'Project'");
        builder.HasIndex(c => new { c.ProjectId, c.NormalizedName })
            .IsUnique()
            .HasFilter("[Type] = 'Channel' AND [ArchivedAt] IS NULL")
            .HasDatabaseName("IX_Conversations_ProjectId_ChannelName");

        builder.HasMany(c => c.Participants).WithOne().HasForeignKey(p => p.ConversationId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(c => c.Participants).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

internal sealed class ConversationParticipantConfiguration : IEntityTypeConfiguration<ConversationParticipant>
{
    public void Configure(EntityTypeBuilder<ConversationParticipant> builder)
    {
        builder.ToTable("ConversationParticipants");
        builder.HasKey(p => p.Id);
        builder.Ignore(p => p.IsActive);

        builder.HasOne<User>().WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(p => new { p.ConversationId, p.UserId }).IsUnique();
        builder.HasIndex(p => p.UserId);
    }
}

internal sealed class MessageConfiguration : IEntityTypeConfiguration<Message>
{
    public void Configure(EntityTypeBuilder<Message> builder)
    {
        builder.ToTable("Messages");
        builder.HasKey(m => m.Id);

        builder.Property(m => m.Content).HasMaxLength(Message.ContentMaxLength);
        builder.Ignore(m => m.IsDeleted);

        builder.HasOne<Conversation>().WithMany().HasForeignKey(m => m.ConversationId).OnDelete(DeleteBehavior.Cascade);
        // SQL Server allows one cascade path from Users (through participants); users with messages aren't hard-deleted
        builder.HasOne<User>().WithMany().HasForeignKey(m => m.SenderId).OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(m => new { m.ConversationId, m.SentAt });

        builder.HasMany(m => m.Attachments).WithOne().HasForeignKey(a => a.MessageId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(m => m.Attachments).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}
