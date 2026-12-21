using System.Globalization;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Domain.Endorsements;
using Freeqy.Domain.Kanban;
using Freeqy.Domain.Meetings;
using Freeqy.Domain.Messaging;
using Freeqy.Domain.Moderation;
using Freeqy.Domain.Notifications;
using Freeqy.Domain.Openings;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Notifications;

/// <summary>
/// Turns saved domain events into notifications. A failure is logged, not thrown: the change that raised the event
/// is already committed, and a missing notification must not turn it into an error.
/// </summary>
public sealed class NotificationEventsHandler(
    IApplicationDbContext db,
    NotificationDispatcher dispatcher,
    TimeProvider timeProvider,
    ILogger<NotificationEventsHandler> logger) :
    INotificationHandler<TeamInvitationCreated>,
    INotificationHandler<TeamInvitationDeclined>,
    INotificationHandler<TeamMemberJoined>,
    INotificationHandler<TeamMemberLeft>,
    INotificationHandler<TeamMemberRoleChanged>,
    INotificationHandler<TeamDeleted>,
    INotificationHandler<ProjectInvitationCreated>,
    INotificationHandler<ProjectInvitationDeclined>,
    INotificationHandler<ProjectMemberJoined>,
    INotificationHandler<ProjectMemberLeft>,
    INotificationHandler<ProjectMemberRoleChanged>,
    INotificationHandler<ProjectMovedToTeam>,
    INotificationHandler<ProjectDeleted>,
    INotificationHandler<MessagePosted>,
    INotificationHandler<ConversationRead>,
    INotificationHandler<MeetingScheduled>,
    INotificationHandler<MeetingUpdated>,
    INotificationHandler<MeetingCancelled>,
    INotificationHandler<MeetingReminderDue>,
    INotificationHandler<JoinRequestCreated>,
    INotificationHandler<JoinRequestRejected>,
    INotificationHandler<TaskAssigned>,
    INotificationHandler<TaskCommentPosted>,
    INotificationHandler<TaskCommentEdited>,
    INotificationHandler<TaskDueSoon>,
    INotificationHandler<EndorsementSubmitted>,
    INotificationHandler<EndorsementAccepted>,
    INotificationHandler<ReportClosed>,
    INotificationHandler<ReportedContentRemoved>
{
    // ---------- Teams ----------

    public ValueTask Handle(TeamInvitationCreated e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        var (inviter, team) = (await NameOfUser(e.InvitedById, ct), await NameOfTeam(e.TeamId, ct));
        await dispatcher.SendAsync([e.InviteeId], new NotificationContent(
            NotificationType.TeamInvitationReceived, "Team invitation", $"{inviter} invited you to join the team {team}.",
            ActorId: e.InvitedById, TeamId: e.TeamId, InvitationId: e.InvitationId), ct);
    }, cancellationToken);

    public ValueTask Handle(TeamInvitationDeclined e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        var (invitee, team) = (await NameOfUser(e.InviteeId, ct), await NameOfTeam(e.TeamId, ct));
        await dispatcher.SendAsync([e.InvitedById], new NotificationContent(
            NotificationType.InvitationDeclined, "Invitation declined", $"{invitee} declined your invitation to the team {team}.",
            ActorId: e.InviteeId, TeamId: e.TeamId, InvitationId: e.InvitationId), ct);
    }, cancellationToken);

    /// <summary>
    /// Invitation: the inviter hears that it was accepted. Join request: the applicant hears that they are in.
    /// The other managers hear that someone joined.
    /// </summary>
    public ValueTask Handle(TeamMemberJoined e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        var (member, team) = (await NameOfUser(e.UserId, ct), await NameOfTeam(e.TeamId, ct));
        if (e.JoinRequestId is { } requestId)
        {
            var (adder, opening) = (await NameOfUser(e.AddedById, ct), await OpeningOfRequest(requestId, ct));
            await dispatcher.SendAsync([e.UserId], new NotificationContent(
                NotificationType.JoinRequestAccepted, "Join request accepted",
                $"{adder} accepted your request to join the team {team} as {opening?.Title ?? "a member"}.",
                ActorId: e.AddedById, TeamId: e.TeamId, OpeningId: opening?.Id, JoinRequestId: requestId), ct);
        }
        else
        {
            await dispatcher.SendAsync([e.AddedById], new NotificationContent(
                NotificationType.InvitationAccepted, "Invitation accepted", $"{member} accepted your invitation to the team {team}.",
                ActorId: e.UserId, TeamId: e.TeamId, InvitationId: e.InvitationId), ct);
        }

        var managers = await TeamManagers(e.TeamId, ct);
        await dispatcher.SendAsync(managers.Where(id => id != e.AddedById && id != e.UserId), new NotificationContent(
            NotificationType.TeamMemberJoined, "New team member", $"{member} joined the team {team}.",
            ActorId: e.UserId, TeamId: e.TeamId), ct);
    }, cancellationToken);

    /// <summary>Only people removed by someone else; leaving yourself notifies nobody.</summary>
    public ValueTask Handle(TeamMemberLeft e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        if (e.RemovedById is not { } removedBy)
            return;

        var team = await NameOfTeam(e.TeamId, ct);
        await dispatcher.SendAsync([e.UserId], new NotificationContent(
            NotificationType.RemovedFromTeam, "Removed from team", $"You were removed from the team {team}.",
            ActorId: removedBy, TeamId: e.TeamId), ct);
    }, cancellationToken);

    public ValueTask Handle(TeamMemberRoleChanged e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        var team = await NameOfTeam(e.TeamId, ct);
        var body = e.Role == TeamRole.Owner
            ? $"You are now the owner of the team {team}."
            : $"Your role in the team {team} is now {e.Role}.";
        await dispatcher.SendAsync([e.UserId], new NotificationContent(
            NotificationType.TeamRoleChanged, "Team role changed", body, ActorId: e.ChangedById, TeamId: e.TeamId), ct);
    }, cancellationToken);

    public ValueTask Handle(TeamDeleted e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        var (deleter, team) = (await NameOfUser(e.DeletedById, ct), await NameOfTeam(e.TeamId, ct));
        await dispatcher.SendAsync(e.MemberIds, new NotificationContent(
            NotificationType.TeamDeleted, "Team deleted", $"{deleter} deleted the team {team}.",
            ActorId: e.DeletedById, TeamId: e.TeamId), ct);
    }, cancellationToken);

    // ---------- Projects ----------

    public ValueTask Handle(ProjectInvitationCreated e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        var (inviter, project) = (await NameOfUser(e.InvitedById, ct), await NameOfProject(e.ProjectId, ct));
        await dispatcher.SendAsync([e.InviteeId], new NotificationContent(
            NotificationType.ProjectInvitationReceived, "Project invitation", $"{inviter} invited you to join the project {project}.",
            ActorId: e.InvitedById, ProjectId: e.ProjectId, InvitationId: e.InvitationId), ct);
    }, cancellationToken);

    public ValueTask Handle(ProjectInvitationDeclined e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        var (invitee, project) = (await NameOfUser(e.InviteeId, ct), await NameOfProject(e.ProjectId, ct));
        await dispatcher.SendAsync([e.InvitedById], new NotificationContent(
            NotificationType.InvitationDeclined, "Invitation declined", $"{invitee} declined your invitation to the project {project}.",
            ActorId: e.InviteeId, ProjectId: e.ProjectId, InvitationId: e.InvitationId), ct);
    }, cancellationToken);

    /// <summary>Same as <see cref="Handle(TeamMemberJoined, CancellationToken)"/>, for projects.</summary>
    public ValueTask Handle(ProjectMemberJoined e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        var (member, project) = (await NameOfUser(e.UserId, ct), await NameOfProject(e.ProjectId, ct));
        if (e.JoinRequestId is { } requestId)
        {
            var (adder, opening) = (await NameOfUser(e.AddedById, ct), await OpeningOfRequest(requestId, ct));
            await dispatcher.SendAsync([e.UserId], new NotificationContent(
                NotificationType.JoinRequestAccepted, "Join request accepted",
                $"{adder} accepted your request to join the project {project} as {opening?.Title ?? "a member"}.",
                ActorId: e.AddedById, ProjectId: e.ProjectId, OpeningId: opening?.Id, JoinRequestId: requestId), ct);
        }
        else
        {
            await dispatcher.SendAsync([e.AddedById], new NotificationContent(
                NotificationType.InvitationAccepted, "Invitation accepted", $"{member} accepted your invitation to the project {project}.",
                ActorId: e.UserId, ProjectId: e.ProjectId, InvitationId: e.InvitationId), ct);
        }

        var managers = await ProjectManagers(e.ProjectId, ct);
        await dispatcher.SendAsync(managers.Where(id => id != e.AddedById && id != e.UserId), new NotificationContent(
            NotificationType.ProjectMemberJoined, "New project member", $"{member} joined the project {project}.",
            ActorId: e.UserId, ProjectId: e.ProjectId), ct);
    }, cancellationToken);

    public ValueTask Handle(ProjectMemberLeft e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        if (e.RemovedById is not { } removedBy)
            return;

        var project = await NameOfProject(e.ProjectId, ct);
        await dispatcher.SendAsync([e.UserId], new NotificationContent(
            NotificationType.RemovedFromProject, "Removed from project", $"You were removed from the project {project}.",
            ActorId: removedBy, ProjectId: e.ProjectId), ct);
    }, cancellationToken);

    public ValueTask Handle(ProjectMemberRoleChanged e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        var project = await NameOfProject(e.ProjectId, ct);
        await dispatcher.SendAsync([e.UserId], new NotificationContent(
            NotificationType.ProjectRoleChanged, "Project role changed", $"Your role in the project {project} is now {e.Role}.",
            ActorId: e.ChangedById, ProjectId: e.ProjectId), ct);
    }, cancellationToken);

    /// <summary>To the project's members and the new team's Owner and Admins (who now manage it).</summary>
    public ValueTask Handle(ProjectMovedToTeam e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        var (mover, project, team) = (await NameOfUser(e.FromUserId, ct), await NameOfProject(e.ProjectId, ct), await NameOfTeam(e.TeamId, ct));
        var members = await db.ProjectMembers.Where(m => m.ProjectId == e.ProjectId).Select(m => m.UserId).ToListAsync(ct);
        var managers = await TeamManagers(e.TeamId, ct);

        await dispatcher.SendAsync([.. members, .. managers], new NotificationContent(
            NotificationType.ProjectMovedToTeam, "Project moved", $"{mover} moved the project {project} to the team {team}.",
            ActorId: e.FromUserId, TeamId: e.TeamId, ProjectId: e.ProjectId), ct);
    }, cancellationToken);

    public ValueTask Handle(ProjectDeleted e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        var project = await db.Projects.IgnoreQueryFilters()
            .Where(p => p.Id == e.ProjectId)
            .Select(p => new { p.Name, p.OwnerTeamId })
            .FirstOrDefaultAsync(ct);
        if (project is null)
            return;

        var managers = project.OwnerTeamId is { } teamId ? await TeamManagers(teamId, ct) : [];
        var deleter = await NameOfUser(e.DeletedById, ct);

        await dispatcher.SendAsync([.. e.MemberIds, .. managers], new NotificationContent(
            NotificationType.ProjectDeleted, "Project deleted", $"{deleter} deleted the project {project.Name}.",
            ActorId: e.DeletedById, TeamId: project.OwnerTeamId, ProjectId: e.ProjectId), ct);
    }, cancellationToken);

    // ---------- Messaging ----------

    /// <summary>One unread notification per conversation for every active participant except the sender.</summary>
    public ValueTask Handle(MessagePosted e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        var conversation = await db.Conversations
            .Where(c => c.Id == e.ConversationId)
            .Select(c => new { c.Type, c.TeamId, c.ProjectId, c.Name, c.ArchivedAt })
            .FirstOrDefaultAsync(ct);
        if (conversation is null || conversation.ArchivedAt is not null)
            return;

        var recipients = await db.ConversationParticipants
            .Where(p => p.ConversationId == e.ConversationId && p.LeftAt == null)
            .Select(p => p.UserId)
            .ToListAsync(ct);

        var sender = await db.Users.Where(u => u.Id == e.SenderId).Select(u => new { u.FirstName, u.LastName }).FirstOrDefaultAsync(ct);
        var senderName = sender is null ? "Someone" : $"{sender.FirstName} {sender.LastName}".Trim();

        var (title, body) = conversation.Type switch
        {
            ConversationType.Direct => (senderName, e.Content),
            ConversationType.Team => (await NameOfTeam(conversation.TeamId!.Value, ct), $"{sender?.FirstName ?? senderName}: {e.Content}"),
            _ => ($"{await NameOfProject(conversation.ProjectId!.Value, ct)} #{conversation.Name}", $"{sender?.FirstName ?? senderName}: {e.Content}")
        };

        await dispatcher.SendForConversationAsync(e.ConversationId, recipients, new NotificationContent(
            NotificationType.NewMessage, title, body, ActorId: e.SenderId, TeamId: conversation.TeamId,
            ProjectId: conversation.ProjectId, ConversationId: e.ConversationId), ct);
    }, cancellationToken);

    /// <summary>Reading a conversation also reads its message notification.</summary>
    public ValueTask Handle(ConversationRead e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var read = await db.Notifications
            .Where(n => n.RecipientId == e.UserId && n.ConversationId == e.ConversationId && n.Type == NotificationType.NewMessage &&
                        n.ReadAt == null && n.OccurredAt <= e.ReadAt)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, now), ct);

        if (read > 0)
            await dispatcher.PushUnreadCountAsync(e.UserId, ct);
    }, cancellationToken);

    // ---------- Meetings ----------

    public ValueTask Handle(MeetingScheduled e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        if (await MeetingInfo(e.MeetingId, ct) is not { } meeting)
            return;

        await dispatcher.SendAsync(e.AttendeeIds, Scheduled(meeting, await NameOfUser(e.ScheduledById, ct), e.ScheduledById), ct);
    }, cancellationToken);

    /// <summary>Attendees added by the change hear about it as a new meeting; the others as a change.</summary>
    public ValueTask Handle(MeetingUpdated e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        if (await MeetingInfo(e.MeetingId, ct) is not { } meeting)
            return;

        var actor = await NameOfUser(e.UpdatedById, ct);
        var body = e.TimeChanged
            ? $"{actor} moved \"{meeting.Title}\" in {meeting.HostName} to {When(meeting.StartsAt)}. Please answer again."
            : $"{actor} updated \"{meeting.Title}\" in {meeting.HostName}.";

        await dispatcher.SendAsync(e.AttendeeIds, meeting.Content(NotificationType.MeetingUpdated, "Meeting updated", body, e.UpdatedById), ct);
        await dispatcher.SendAsync(e.AddedAttendeeIds, Scheduled(meeting, actor, e.UpdatedById), ct);
    }, cancellationToken);

    public ValueTask Handle(MeetingCancelled e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        if (await MeetingInfo(e.MeetingId, ct) is not { } meeting)
            return;

        var actor = await NameOfUser(e.CancelledById, ct);
        await dispatcher.SendAsync(e.AttendeeIds, meeting.Content(
            NotificationType.MeetingCancelled, "Meeting cancelled",
            $"{actor} cancelled \"{meeting.Title}\" in {meeting.HostName}, planned for {When(meeting.StartsAt)}.", e.CancelledById), ct);
    }, cancellationToken);

    public ValueTask Handle(MeetingReminderDue e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        if (await MeetingInfo(e.MeetingId, ct) is not { } meeting)
            return;

        await dispatcher.SendAsync(e.AttendeeIds, meeting.Content(
            NotificationType.MeetingReminder, "Meeting soon",
            $"\"{meeting.Title}\" in {meeting.HostName} starts at {When(meeting.StartsAt)}.", actorId: null), ct);
    }, cancellationToken);

    private static NotificationContent Scheduled(MeetingInfoRow meeting, string actor, Guid actorId) =>
        meeting.Content(
            NotificationType.MeetingScheduled, "New meeting",
            $"{actor} invited you to \"{meeting.Title}\" in {meeting.HostName} on {When(meeting.StartsAt)}.", actorId);

    // Stored text can't follow each reader's timezone, so it says UTC; clients use MeetingId for local times
    private static string When(DateTime startsAt) =>
        startsAt.ToString("ddd d MMM yyyy, HH:mm 'UTC'", CultureInfo.InvariantCulture);

    private async Task<MeetingInfoRow?> MeetingInfo(Guid meetingId, CancellationToken ct)
    {
        var meeting = await db.Meetings
            .Where(m => m.Id == meetingId)
            .Select(m => new { m.Title, m.StartsAt, m.ProjectId, m.TeamId })
            .FirstOrDefaultAsync(ct);
        if (meeting is null)
            return null;

        var hostName = meeting.ProjectId is { } projectId ? await NameOfProject(projectId, ct) : await NameOfTeam(meeting.TeamId!.Value, ct);
        return new MeetingInfoRow(meetingId, meeting.Title, meeting.StartsAt, meeting.ProjectId, meeting.TeamId, hostName);
    }

    private sealed record MeetingInfoRow(Guid Id, string Title, DateTime StartsAt, Guid? ProjectId, Guid? TeamId, string HostName)
    {
        public NotificationContent Content(NotificationType type, string title, string body, Guid? actorId) =>
            new(type, title, body, ActorId: actorId, TeamId: TeamId, ProjectId: ProjectId, MeetingId: Id);
    }

    // ---------- Openings ----------

    /// <summary>To the managers of the opening's project or team.</summary>
    public ValueTask Handle(JoinRequestCreated e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        if (await OpeningInfo(e.OpeningId, ct) is not { } opening)
            return;

        var managers = opening.ProjectId is { } projectId ? await ProjectManagers(projectId, ct) : await TeamManagers(opening.TeamId!.Value, ct);
        var applicant = await NameOfUser(e.ApplicantId, ct);
        await dispatcher.SendAsync(managers, opening.Content(
            NotificationType.JoinRequestReceived, "New join request",
            $"{applicant} asked to join {opening.HostLabel} as {opening.Title}.", e.ApplicantId, e.JoinRequestId), ct);
    }, cancellationToken);

    /// <summary>To the applicant, whether a manager rejected it or the opening filled, closed or lost its host.</summary>
    public ValueTask Handle(JoinRequestRejected e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        if (await OpeningInfo(e.OpeningId, ct) is not { } opening)
            return;

        var body = $"Your request to join {opening.HostLabel} as {opening.Title} was declined.";
        if (e.Reason is { } reason)
            body += e.RejectedById is null ? $" {reason}" : $" Reason: {reason}";

        await dispatcher.SendAsync([e.ApplicantId], opening.Content(
            NotificationType.JoinRequestRejected, "Join request declined", body, e.RejectedById, e.JoinRequestId), ct);
    }, cancellationToken);

    private async Task<OpeningInfoRow?> OpeningInfo(Guid openingId, CancellationToken ct)
    {
        var opening = await db.Openings
            .Where(o => o.Id == openingId)
            .Select(o => new { o.Title, o.ProjectId, o.TeamId })
            .FirstOrDefaultAsync(ct);
        if (opening is null)
            return null;

        var hostLabel = opening.ProjectId is { } projectId
            ? $"the project {await NameOfProject(projectId, ct)}"
            : $"the team {await NameOfTeam(opening.TeamId!.Value, ct)}";
        return new OpeningInfoRow(openingId, opening.Title, opening.ProjectId, opening.TeamId, hostLabel);
    }

    private async Task<OpeningInfoRow?> OpeningOfRequest(Guid requestId, CancellationToken ct)
    {
        var openingId = await db.JoinRequests.Where(r => r.Id == requestId).Select(r => (Guid?)r.OpeningId).FirstOrDefaultAsync(ct);
        return openingId is null ? null : await OpeningInfo(openingId.Value, ct);
    }

    private sealed record OpeningInfoRow(Guid Id, string Title, Guid? ProjectId, Guid? TeamId, string HostLabel)
    {
        public NotificationContent Content(NotificationType type, string title, string body, Guid? actorId, Guid requestId) =>
            new(type, title, body, ActorId: actorId, TeamId: TeamId, ProjectId: ProjectId, OpeningId: Id, JoinRequestId: requestId);
    }

    // ---------- Tasks ----------

    public ValueTask Handle(TaskAssigned e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        if (await TaskInfo(e.TaskId, ct) is not { } task)
            return;

        var actor = await NameOfUser(e.AssignedById, ct);
        await dispatcher.SendAsync(e.UserIds, task.Content(
            NotificationType.TaskAssigned, "Task assigned", $"{actor} assigned you to \"{task.Title}\" in {task.ProjectName}.", e.AssignedById), ct);
    }, cancellationToken);

    /// <summary>Mentioned members get a mention; the other assignees hear about the comment.</summary>
    public ValueTask Handle(TaskCommentPosted e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        if (await TaskInfo(e.TaskId, ct) is not { } task)
            return;

        var author = await NameOfUser(e.AuthorId, ct);
        await dispatcher.SendAsync(e.MentionedIds, Mentioned(task, author, e.AuthorId), ct);
        await dispatcher.SendAsync(e.AssigneeIds.Except(e.MentionedIds), task.Content(
            NotificationType.TaskCommented, "New comment", $"{author} commented on \"{task.Title}\" in {task.ProjectName}.", e.AuthorId), ct);
    }, cancellationToken);

    public ValueTask Handle(TaskCommentEdited e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        if (e.NewlyMentionedIds.Count == 0 || await TaskInfo(e.TaskId, ct) is not { } task)
            return;

        await dispatcher.SendAsync(e.NewlyMentionedIds, Mentioned(task, await NameOfUser(e.AuthorId, ct), e.AuthorId), ct);
    }, cancellationToken);

    public ValueTask Handle(TaskDueSoon e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        if (await TaskInfo(e.TaskId, ct) is not { } task)
            return;

        await dispatcher.SendAsync(e.AssigneeIds, task.Content(
            NotificationType.TaskDueSoon, "Task due soon", $"\"{task.Title}\" in {task.ProjectName} is due {When(task.DueDate!.Value)}.", null), ct);
    }, cancellationToken);

    private static NotificationContent Mentioned(TaskInfoRow task, string author, Guid authorId) =>
        task.Content(NotificationType.TaskMentioned, "You were mentioned", $"{author} mentioned you on \"{task.Title}\" in {task.ProjectName}.", authorId);

    private async Task<TaskInfoRow?> TaskInfo(Guid taskId, CancellationToken ct)
    {
        var task = await db.TaskItems.Where(t => t.Id == taskId).Select(t => new { t.Title, t.ProjectId, t.DueDate }).FirstOrDefaultAsync(ct);
        return task is null ? null : new TaskInfoRow(taskId, task.Title, task.ProjectId, await NameOfProject(task.ProjectId, ct), task.DueDate);
    }

    private sealed record TaskInfoRow(Guid Id, string Title, Guid ProjectId, string ProjectName, DateTime? DueDate)
    {
        public NotificationContent Content(NotificationType type, string title, string body, Guid? actorId) =>
            new(type, title, body, ActorId: actorId, ProjectId: ProjectId, TaskId: Id);
    }

    // ---------- Endorsements ----------

    public ValueTask Handle(EndorsementSubmitted e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        var (author, project) = (await NameOfUser(e.AuthorId, ct), await NameOfProject(e.ProjectId, ct));
        var body = e.IsEdit
            ? $"{author} updated their endorsement of your work on {project}. Accept it to show it on your portfolio."
            : $"{author} endorsed your work on {project}. Accept it to show it on your portfolio.";
        await dispatcher.SendAsync([e.EndorsedUserId], new NotificationContent(
            NotificationType.EndorsementReceived, "New endorsement", body,
            ActorId: e.AuthorId, ProjectId: e.ProjectId, EndorsementId: e.EndorsementId), ct);
    }, cancellationToken);

    public ValueTask Handle(EndorsementAccepted e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        var (endorsed, project) = (await NameOfUser(e.EndorsedUserId, ct), await NameOfProject(e.ProjectId, ct));
        await dispatcher.SendAsync([e.AuthorId], new NotificationContent(
            NotificationType.EndorsementAccepted, "Endorsement accepted", $"{endorsed} accepted your endorsement on {project}.",
            ActorId: e.EndorsedUserId, ProjectId: e.ProjectId, EndorsementId: e.EndorsementId), ct);
    }, cancellationToken);

    // ---------- Moderation ----------

    /// <summary>The reporter hears the outcome, never the admin's note or who the admin was.</summary>
    public ValueTask Handle(ReportClosed e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        var what = WhatWasReported(e.TargetType);
        var body = e.Status == ReportStatus.Dismissed
            ? $"We reviewed your report about {what} and found no rule was broken."
            : e.Action is ReportAction.RemoveContent or ReportAction.BlockUser
                ? $"We reviewed your report about {what} and took action. Thanks for helping keep Freeqy safe."
                : $"We reviewed your report about {what}. Thanks for helping keep Freeqy safe.";
        await dispatcher.SendAsync([e.ReporterId], new NotificationContent(
            NotificationType.ReportResolved, "Report reviewed", body, ReportId: e.ReportId), ct);
    }, cancellationToken);

    /// <summary>The owner hears what was removed and why. Never who reported it.</summary>
    public ValueTask Handle(ReportedContentRemoved e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        var (title, body, projectId, teamId) = e.TargetType switch
        {
            ReportTargetType.Message => ("Message removed", "An admin removed one of your messages", (Guid?)null, (Guid?)null),
            ReportTargetType.Endorsement => ("Endorsement removed", "An admin removed one of your endorsements", null, null),
            ReportTargetType.Showcase => ("Showcase unpublished",
                $"An admin unpublished the showcase of {await NameOfProject(e.TargetId, ct)}", e.TargetId, null),
            ReportTargetType.Project => ("Project suspended",
                $"An admin suspended the project {await NameOfProject(e.TargetId, ct)}. It is hidden and read-only", e.TargetId, null),
            ReportTargetType.Team => ("Team suspended",
                $"An admin suspended the team {await NameOfTeam(e.TargetId, ct)}. It is hidden and read-only", null, e.TargetId),
            _ => ("Content removed", "An admin removed some of your content", null, null)
        };
        await dispatcher.SendAsync([e.OwnerId], new NotificationContent(
            NotificationType.ContentRemoved, title, $"{body} (reason: {e.Reason}).",
            ProjectId: projectId, TeamId: teamId, ReportId: e.ReportId), ct);
    }, cancellationToken);

    private static string WhatWasReported(ReportTargetType type) => type switch
    {
        ReportTargetType.User => "a user",
        ReportTargetType.Project => "a project",
        ReportTargetType.Team => "a team",
        ReportTargetType.Message => "a message",
        ReportTargetType.Endorsement => "an endorsement",
        _ => "a showcase"
    };

    // ---------- Helpers ----------

    private async Task<string> NameOfUser(Guid userId, CancellationToken ct)
    {
        var user = await db.Users.Where(u => u.Id == userId).Select(u => new { u.FirstName, u.LastName }).FirstOrDefaultAsync(ct);
        return user is null ? "Someone" : $"{user.FirstName} {user.LastName}".Trim();
    }

    // Deleted teams and projects keep their names
    private async Task<string> NameOfTeam(Guid teamId, CancellationToken ct) =>
        await db.Teams.IgnoreQueryFilters().Where(t => t.Id == teamId).Select(t => t.Name).FirstOrDefaultAsync(ct) ?? "a team";

    private async Task<string> NameOfProject(Guid projectId, CancellationToken ct) =>
        await db.Projects.IgnoreQueryFilters().Where(p => p.Id == projectId).Select(p => p.Name).FirstOrDefaultAsync(ct) ?? "a project";

    private Task<List<Guid>> TeamManagers(Guid teamId, CancellationToken ct) =>
        db.TeamMembers
            .Where(m => m.TeamId == teamId && (m.Role == TeamRole.Owner || m.Role == TeamRole.Admin))
            .Select(m => m.UserId)
            .ToListAsync(ct);

    /// <summary>Project Owner and Leads, plus the owning team's Owner and Admins.</summary>
    private async Task<List<Guid>> ProjectManagers(Guid projectId, CancellationToken ct)
    {
        var leads = await db.ProjectMembers
            .Where(m => m.ProjectId == projectId && (m.Role == ProjectRole.Owner || m.Role == ProjectRole.Lead))
            .Select(m => m.UserId)
            .ToListAsync(ct);

        var teamId = await db.Projects.Where(p => p.Id == projectId).Select(p => p.OwnerTeamId).FirstOrDefaultAsync(ct);
        return teamId is { } id ? [.. leads, .. await TeamManagers(id, ct)] : leads;
    }

    private async ValueTask Run(object domainEvent, Func<CancellationToken, Task> work, CancellationToken cancellationToken)
    {
        try
        {
            await work(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Creating notifications failed after {Event}", domainEvent);
        }
    }
}
