using Freeqy.Application.Abstractions.Data;
using Freeqy.Domain.Activities;
using Freeqy.Domain.Catalog;
using Freeqy.Domain.Endorsements;
using Freeqy.Domain.Files;
using Freeqy.Domain.Kanban;
using Freeqy.Domain.Legal;
using Freeqy.Domain.Meetings;
using Freeqy.Domain.Milestones;
using Freeqy.Domain.Moderation;
using Freeqy.Domain.Common;
using Freeqy.Domain.Messaging;
using Freeqy.Domain.Notifications;
using Freeqy.Domain.Openings;
using Freeqy.Domain.Portfolios;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Showcases;
using Freeqy.Domain.Teams;
using Freeqy.Domain.Users;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Infrastructure.Persistence;

public sealed class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
    : IdentityDbContext<User, IdentityRole<Guid>, Guid>(options), IApplicationDbContext, IDataProtectionKeyContext
{
    /// <summary>ASP.NET Data Protection keys (Identity email/reset tokens, OAuth cookies) survive restarts and deploys.</summary>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<UserSkill> UserSkills => Set<UserSkill>();

    public DbSet<Track> Tracks => Set<Track>();
    public DbSet<Skill> Skills => Set<Skill>();
    public DbSet<Technology> Technologies => Set<Technology>();
    public DbSet<Category> Categories => Set<Category>();

    public DbSet<Team> Teams => Set<Team>();
    public DbSet<TeamMember> TeamMembers => Set<TeamMember>();
    public DbSet<TeamInvitation> TeamInvitations => Set<TeamInvitation>();

    public DbSet<Project> Projects => Set<Project>();
    public DbSet<ProjectMember> ProjectMembers => Set<ProjectMember>();
    public DbSet<ProjectInvitation> ProjectInvitations => Set<ProjectInvitation>();
    public DbSet<ProjectTechnology> ProjectTechnologies => Set<ProjectTechnology>();
    public DbSet<ProjectSupervisor> ProjectSupervisors => Set<ProjectSupervisor>();
    public DbSet<SupervisorInvitation> SupervisorInvitations => Set<SupervisorInvitation>();

    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<ConversationParticipant> ConversationParticipants => Set<ConversationParticipant>();
    public DbSet<Message> Messages => Set<Message>();

    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<NotificationPreference> NotificationPreferences => Set<NotificationPreference>();

    public DbSet<Meeting> Meetings => Set<Meeting>();
    public DbSet<MeetingAttendee> MeetingAttendees => Set<MeetingAttendee>();

    public DbSet<Opening> Openings => Set<Opening>();
    public DbSet<OpeningSkill> OpeningSkills => Set<OpeningSkill>();
    public DbSet<JoinRequest> JoinRequests => Set<JoinRequest>();

    public DbSet<TaskItem> TaskItems => Set<TaskItem>();
    public DbSet<TaskAssignee> TaskAssignees => Set<TaskAssignee>();
    public DbSet<TaskItemLabel> TaskItemLabels => Set<TaskItemLabel>();
    public DbSet<TaskChecklistItem> TaskChecklistItems => Set<TaskChecklistItem>();
    public DbSet<TaskLabel> TaskLabels => Set<TaskLabel>();
    public DbSet<TaskComment> TaskComments => Set<TaskComment>();

    public DbSet<Milestone> Milestones => Set<Milestone>();
    public DbSet<MilestoneDeliverable> MilestoneDeliverables => Set<MilestoneDeliverable>();
    public DbSet<MilestoneComment> MilestoneComments => Set<MilestoneComment>();

    public DbSet<ProjectResource> ProjectResources => Set<ProjectResource>();
    public DbSet<TaskAttachment> TaskAttachments => Set<TaskAttachment>();
    public DbSet<MessageAttachment> MessageAttachments => Set<MessageAttachment>();
    public DbSet<ActivityEntry> ActivityEntries => Set<ActivityEntry>();

    public DbSet<PortfolioHiddenProject> PortfolioHiddenProjects => Set<PortfolioHiddenProject>();

    public DbSet<Endorsement> Endorsements => Set<Endorsement>();
    public DbSet<EndorsementSkill> EndorsementSkills => Set<EndorsementSkill>();

    public DbSet<ProjectShowcase> ProjectShowcases => Set<ProjectShowcase>();
    public DbSet<ShowcaseImage> ShowcaseImages => Set<ShowcaseImage>();
    public DbSet<ShowcaseLink> ShowcaseLinks => Set<ShowcaseLink>();

    public DbSet<Report> Reports => Set<Report>();
    public DbSet<UserBlock> UserBlocks => Set<UserBlock>();

    public DbSet<LegalDocument> LegalDocuments => Set<LegalDocument>();
    public DbSet<LegalAcceptance> LegalAcceptances => Set<LegalAcceptance>();

    public Task ExecuteInTransactionAsync(Func<CancellationToken, Task> work, CancellationToken cancellationToken = default) =>
        Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            await using var transaction = await Database.BeginTransactionAsync(ct);
            await work(ct);
            await transaction.CommitAsync(ct);
        }, cancellationToken);

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.ApplyConfigurationsFromAssembly(typeof(ApplicationDbContext).Assembly);

        // Entity ids are Guid v7 created in code. Telling EF they are not database-generated makes it
        // treat a new entity added through a navigation as Added (not as an existing row to update).
        foreach (var entityType in builder.Model.GetEntityTypes().Where(t => typeof(Entity).IsAssignableFrom(t.ClrType)))
        {
            builder.Entity(entityType.ClrType).Property(nameof(Entity.Id)).ValueGeneratedNever();
        }
    }
}
