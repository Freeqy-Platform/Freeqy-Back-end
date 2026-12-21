using Freeqy.Domain.Activities;
using Freeqy.Domain.Catalog;
using Freeqy.Domain.Endorsements;
using Freeqy.Domain.Files;
using Freeqy.Domain.Kanban;
using Freeqy.Domain.Legal;
using Freeqy.Domain.Meetings;
using Freeqy.Domain.Milestones;
using Freeqy.Domain.Moderation;
using Freeqy.Domain.Messaging;
using Freeqy.Domain.Notifications;
using Freeqy.Domain.Openings;
using Freeqy.Domain.Portfolios;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Showcases;
using Freeqy.Domain.Teams;
using Freeqy.Domain.Users;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Abstractions.Data;

/// <summary>
/// The persistence surface handlers work with. Implemented by the EF Core DbContext in Infrastructure.
/// Handlers query DbSets directly (no generic repositories) and call SaveChangesAsync once per use case.
/// </summary>
public interface IApplicationDbContext
{
    DbSet<User> Users { get; }
    DbSet<RefreshToken> RefreshTokens { get; }
    DbSet<UserSkill> UserSkills { get; }

    /// <summary>Identity's role tables (declared by IdentityDbContext), for admin queries.</summary>
    DbSet<IdentityRole<Guid>> Roles { get; }
    DbSet<IdentityUserRole<Guid>> UserRoles { get; }
    DbSet<IdentityUserLogin<Guid>> UserLogins { get; }
    DbSet<IdentityUserClaim<Guid>> UserClaims { get; }
    DbSet<IdentityUserToken<Guid>> UserTokens { get; }

    DbSet<Track> Tracks { get; }
    DbSet<Skill> Skills { get; }
    DbSet<Technology> Technologies { get; }
    DbSet<Category> Categories { get; }

    DbSet<Team> Teams { get; }
    DbSet<TeamMember> TeamMembers { get; }
    DbSet<TeamInvitation> TeamInvitations { get; }

    DbSet<Project> Projects { get; }
    DbSet<ProjectMember> ProjectMembers { get; }
    DbSet<ProjectInvitation> ProjectInvitations { get; }
    DbSet<ProjectTechnology> ProjectTechnologies { get; }
    DbSet<ProjectSupervisor> ProjectSupervisors { get; }
    DbSet<SupervisorInvitation> SupervisorInvitations { get; }

    DbSet<Conversation> Conversations { get; }
    DbSet<ConversationParticipant> ConversationParticipants { get; }
    DbSet<Message> Messages { get; }

    DbSet<Notification> Notifications { get; }
    DbSet<NotificationPreference> NotificationPreferences { get; }

    DbSet<Meeting> Meetings { get; }
    DbSet<MeetingAttendee> MeetingAttendees { get; }

    DbSet<Opening> Openings { get; }
    DbSet<OpeningSkill> OpeningSkills { get; }
    DbSet<JoinRequest> JoinRequests { get; }

    DbSet<TaskItem> TaskItems { get; }
    DbSet<TaskAssignee> TaskAssignees { get; }
    DbSet<TaskItemLabel> TaskItemLabels { get; }
    DbSet<TaskChecklistItem> TaskChecklistItems { get; }
    DbSet<TaskLabel> TaskLabels { get; }
    DbSet<TaskComment> TaskComments { get; }

    DbSet<Milestone> Milestones { get; }
    DbSet<MilestoneDeliverable> MilestoneDeliverables { get; }
    DbSet<MilestoneComment> MilestoneComments { get; }

    DbSet<ProjectResource> ProjectResources { get; }
    DbSet<TaskAttachment> TaskAttachments { get; }
    DbSet<MessageAttachment> MessageAttachments { get; }

    DbSet<ActivityEntry> ActivityEntries { get; }

    DbSet<PortfolioHiddenProject> PortfolioHiddenProjects { get; }

    DbSet<Endorsement> Endorsements { get; }
    DbSet<EndorsementSkill> EndorsementSkills { get; }

    DbSet<ProjectShowcase> ProjectShowcases { get; }
    DbSet<ShowcaseImage> ShowcaseImages { get; }
    DbSet<ShowcaseLink> ShowcaseLinks { get; }

    DbSet<Report> Reports { get; }
    DbSet<UserBlock> UserBlocks { get; }

    DbSet<LegalDocument> LegalDocuments { get; }
    DbSet<LegalAcceptance> LegalAcceptances { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>Runs <paramref name="work"/> (bulk statements and SaveChanges) in one transaction, retried as a whole.</summary>
    Task ExecuteInTransactionAsync(Func<CancellationToken, Task> work, CancellationToken cancellationToken = default);
}
