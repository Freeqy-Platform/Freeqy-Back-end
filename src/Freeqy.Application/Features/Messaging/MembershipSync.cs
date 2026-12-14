using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Storage;
using Freeqy.Application.Features.Teams;
using Freeqy.Domain.Messaging;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Messaging;

/// <summary>
/// Keeps team and project conversations in line with team and project membership. Every sync recomputes the
/// participant list from the source of truth, so it is safe to run again (the team conversation and project
/// channel endpoints do, to repair any drift).
/// </summary>
internal static class ConversationSync
{
    /// <summary>Creates the team's conversation if needed and syncs it; archives it when the team is deleted.</summary>
    public static async Task SyncTeamConversationAsync(this IApplicationDbContext db, Guid teamId, DateTime now, CancellationToken cancellationToken)
    {
        var team = await db.Teams.IgnoreQueryFilters().Include(t => t.Members).FirstOrDefaultAsync(t => t.Id == teamId, cancellationToken);
        if (team is null)
            return;

        var conversation = await db.Conversations
            .Include(c => c.Participants)
            .FirstOrDefaultAsync(c => c.Type == ConversationType.Team && c.TeamId == teamId, cancellationToken);

        if (team.DeletedAt is not null)
        {
            conversation?.Archive(now);
            return;
        }

        var members = team.Members.Select(m => m.UserId).ToHashSet();
        if (conversation is null)
            db.Conversations.Add(Conversation.ForTeam(teamId, members, now));
        else
            conversation.SyncParticipants(members, now);
    }

    /// <summary>
    /// Creates #general if needed and syncs it and every channel of the project (private channels only lose people
    /// who left the project). Archives them all when the project is deleted.
    /// </summary>
    public static async Task SyncProjectConversationsAsync(this IApplicationDbContext db, Guid projectId, DateTime now, CancellationToken cancellationToken)
    {
        var project = await db.Projects.IgnoreQueryFilters().Include(p => p.Members).FirstOrDefaultAsync(p => p.Id == projectId, cancellationToken);
        if (project is null)
            return;

        var conversations = await db.Conversations
            .Include(c => c.Participants)
            .Where(c => c.ProjectId == projectId)
            .ToListAsync(cancellationToken);

        if (project.DeletedAt is not null)
        {
            conversations.ForEach(c => c.Archive(now));
            return;
        }

        Team? team = project.OwnerTeamId is { } teamId ? await db.LoadTeamAsync(teamId, cancellationToken) : null;
        var participants = ConversationQueries.ProjectParticipants(project, team);

        if (conversations.All(c => c.Type != ConversationType.Project))
            db.Conversations.Add(Conversation.ForProject(projectId, participants, now));

        foreach (var conversation in conversations)
            conversation.SyncParticipants(participants, now);
    }

    /// <summary>Team Owners/Admins take part in the team's projects, so team changes reach those conversations too.</summary>
    public static async Task SyncTeamProjectsAsync(this IApplicationDbContext db, Guid teamId, DateTime now, CancellationToken cancellationToken)
    {
        var projectIds = await db.Projects.Where(p => p.OwnerTeamId == teamId).Select(p => p.Id).ToListAsync(cancellationToken);
        foreach (var projectId in projectIds)
            await db.SyncProjectConversationsAsync(projectId, now, cancellationToken);
    }
}

/// <summary>
/// Runs the conversation sync after team and project membership changes are saved. A failure is logged, not thrown:
/// the membership change itself is already committed, and the next sync (or a visit to the team conversation or
/// project channels) repairs the conversation.
/// </summary>
public sealed class ConversationMembershipHandler(IApplicationDbContext db, TimeProvider timeProvider, ILogger<ConversationMembershipHandler> logger) :
    INotificationHandler<TeamCreated>,
    INotificationHandler<TeamMemberJoined>,
    INotificationHandler<TeamMemberLeft>,
    INotificationHandler<TeamMemberRoleChanged>,
    INotificationHandler<TeamDeleted>,
    INotificationHandler<ProjectCreated>,
    INotificationHandler<ProjectMemberJoined>,
    INotificationHandler<ProjectMemberLeft>,
    INotificationHandler<ProjectMovedToTeam>,
    INotificationHandler<ProjectDeleted>
{
    public ValueTask Handle(TeamCreated notification, CancellationToken cancellationToken) =>
        Run(notification, (now, ct) => db.SyncTeamConversationAsync(notification.TeamId, now, ct), cancellationToken);

    // A member may join as Admin, which also brings them into the team's project conversations
    public ValueTask Handle(TeamMemberJoined notification, CancellationToken cancellationToken) =>
        Run(notification, (now, ct) => SyncTeamEverywhere(notification.TeamId, now, ct), cancellationToken);

    public ValueTask Handle(TeamMemberLeft notification, CancellationToken cancellationToken) =>
        Run(notification, (now, ct) => SyncTeamEverywhere(notification.TeamId, now, ct), cancellationToken);

    public ValueTask Handle(TeamMemberRoleChanged notification, CancellationToken cancellationToken) =>
        Run(notification, (now, ct) => db.SyncTeamProjectsAsync(notification.TeamId, now, ct), cancellationToken);

    public ValueTask Handle(TeamDeleted notification, CancellationToken cancellationToken) =>
        Run(notification, (now, ct) => db.SyncTeamConversationAsync(notification.TeamId, now, ct), cancellationToken);

    public ValueTask Handle(ProjectCreated notification, CancellationToken cancellationToken) =>
        Run(notification, (now, ct) => db.SyncProjectConversationsAsync(notification.ProjectId, now, ct), cancellationToken);

    public ValueTask Handle(ProjectMemberJoined notification, CancellationToken cancellationToken) =>
        Run(notification, (now, ct) => db.SyncProjectConversationsAsync(notification.ProjectId, now, ct), cancellationToken);

    public ValueTask Handle(ProjectMemberLeft notification, CancellationToken cancellationToken) =>
        Run(notification, (now, ct) => db.SyncProjectConversationsAsync(notification.ProjectId, now, ct), cancellationToken);

    public ValueTask Handle(ProjectMovedToTeam notification, CancellationToken cancellationToken) =>
        Run(notification, (now, ct) => db.SyncProjectConversationsAsync(notification.ProjectId, now, ct), cancellationToken);

    public ValueTask Handle(ProjectDeleted notification, CancellationToken cancellationToken) =>
        Run(notification, (now, ct) => db.SyncProjectConversationsAsync(notification.ProjectId, now, ct), cancellationToken);

    private async Task SyncTeamEverywhere(Guid teamId, DateTime now, CancellationToken cancellationToken)
    {
        await db.SyncTeamConversationAsync(teamId, now, cancellationToken);
        await db.SyncTeamProjectsAsync(teamId, now, cancellationToken);
    }

    private async ValueTask Run(object domainEvent, Func<DateTime, CancellationToken, Task> sync, CancellationToken cancellationToken)
    {
        try
        {
            await sync(timeProvider.GetUtcNow().UtcDateTime, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Conversation sync failed after {Event}", domainEvent);
        }
    }
}

/// <summary>Forwards saved chat changes to connected clients.</summary>
public sealed class ChatRealtimeHandler(
    IChatNotifier notifier,
    IApplicationDbContext db,
    IFileStorage storage,
    TimeProvider timeProvider,
    ILogger<ChatRealtimeHandler> logger) :
    INotificationHandler<MessagePosted>,
    INotificationHandler<MessageEdited>,
    INotificationHandler<MessageDeleted>,
    INotificationHandler<ConversationRead>,
    INotificationHandler<ParticipantAdded>,
    INotificationHandler<ParticipantRemoved>
{
    public ValueTask Handle(MessagePosted e, CancellationToken cancellationToken) =>
        Run(e, async ct => await notifier.MessagePostedAsync(
            new MessageResponse(e.MessageId, e.ConversationId, e.SenderId, e.Content, e.SentAt, null, false, await AttachmentsOf(e.MessageId, ct)), ct), cancellationToken);

    public ValueTask Handle(MessageEdited e, CancellationToken cancellationToken) =>
        Run(e, async ct => await notifier.MessageEditedAsync(
            new MessageResponse(e.MessageId, e.ConversationId, e.SenderId, e.Content, e.SentAt, e.EditedAt, false, await AttachmentsOf(e.MessageId, ct)), ct), cancellationToken);

    private async Task<IReadOnlyList<MessageAttachmentResponse>> AttachmentsOf(Guid messageId, CancellationToken cancellationToken) =>
        (await db.AttachmentsOfAsync([messageId], storage, timeProvider.GetUtcNow().UtcDateTime, cancellationToken)).GetValueOrDefault(messageId) ?? [];

    public ValueTask Handle(MessageDeleted e, CancellationToken cancellationToken) =>
        Run(e, ct => notifier.MessageDeletedAsync(e.ConversationId, e.MessageId, ct), cancellationToken);

    public ValueTask Handle(ConversationRead e, CancellationToken cancellationToken) =>
        Run(e, ct => notifier.ConversationReadAsync(e.ConversationId, e.UserId, e.ReadAt, ct), cancellationToken);

    public ValueTask Handle(ParticipantAdded e, CancellationToken cancellationToken) =>
        Run(e, ct => notifier.ParticipantAddedAsync(e.ConversationId, e.UserId, ct), cancellationToken);

    public ValueTask Handle(ParticipantRemoved e, CancellationToken cancellationToken) =>
        Run(e, ct => notifier.ParticipantRemovedAsync(e.ConversationId, e.UserId, ct), cancellationToken);

    // Realtime is best effort: the change is saved and clients reload it through the API
    private async ValueTask Run(object domainEvent, Func<CancellationToken, Task> push, CancellationToken cancellationToken)
    {
        try
        {
            await push(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Realtime push failed for {Event}", domainEvent);
        }
    }
}
