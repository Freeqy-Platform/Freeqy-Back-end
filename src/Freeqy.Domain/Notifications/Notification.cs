using Freeqy.Domain.Common;

namespace Freeqy.Domain.Notifications;

/// <summary>What a notification is about. Users can turn each type off, except the ones that need an answer.</summary>
public enum NotificationType
{
    TeamInvitationReceived = 1,
    ProjectInvitationReceived = 2,

    /// <summary>To the inviter, for team and project invitations.</summary>
    InvitationAccepted = 3,
    InvitationDeclined = 4,

    /// <summary>To the team's Owner and Admins (except the inviter, who gets <see cref="InvitationAccepted"/>).</summary>
    TeamMemberJoined = 5,

    /// <summary>To the project's Owner and Leads, and the owning team's Owner and Admins.</summary>
    ProjectMemberJoined = 6,

    RemovedFromTeam = 7,
    RemovedFromProject = 8,
    TeamRoleChanged = 9,
    ProjectRoleChanged = 10,
    TeamDeleted = 11,
    ProjectDeleted = 12,
    ProjectMovedToTeam = 13,

    /// <summary>One per conversation while unread; new messages update it.</summary>
    NewMessage = 14,

    /// <summary>To the attendees of a new meeting, and to attendees added to an existing one.</summary>
    MeetingScheduled = 15,

    /// <summary>To the attendees when the details or the time change.</summary>
    MeetingUpdated = 16,

    MeetingCancelled = 17,

    /// <summary>Sent once, shortly before the meeting starts, to attendees who didn't decline.</summary>
    MeetingReminder = 18,

    /// <summary>To the managers of the project or team when someone applies to one of its openings.</summary>
    JoinRequestReceived = 19,

    /// <summary>To the applicant (the other managers get <see cref="TeamMemberJoined"/> or <see cref="ProjectMemberJoined"/>).</summary>
    JoinRequestAccepted = 20,

    /// <summary>To the applicant, rejected by a manager or because the opening filled, closed or its project/team was deleted.</summary>
    JoinRequestRejected = 21,

    /// <summary>To users added to a task's assignees.</summary>
    TaskAssigned = 22,

    /// <summary>To a task's assignees when someone comments on it.</summary>
    TaskCommented = 23,

    /// <summary>To project members mentioned with @username in a task comment.</summary>
    TaskMentioned = 24,

    /// <summary>To the assignees of an open task, once, about a day before it is due.</summary>
    TaskDueSoon = 25,

    /// <summary>To a registered user whose email was invited to supervise a project.</summary>
    SupervisorInvitationReceived = 26,

    /// <summary>To the project's managers when someone accepts to supervise it.</summary>
    SupervisorJoined = 27,

    /// <summary>To the supervisors and managers when a milestone is submitted for review.</summary>
    MilestoneSubmitted = 28,

    /// <summary>To the managers and supervisors when a milestone is approved or changes are requested.</summary>
    MilestoneReviewed = 29,

    /// <summary>To the managers, once, about a day before an unapproved milestone is due.</summary>
    MilestoneDueSoon = 30,

    /// <summary>To a member endorsed on a project (a new endorsement, or an edited one waiting again for an answer).</summary>
    EndorsementReceived = 31,

    /// <summary>To the writer when the endorsed member accepts the endorsement.</summary>
    EndorsementAccepted = 32,

    /// <summary>To the reporter when an admin resolves or dismisses their report.</summary>
    ReportResolved = 33,

    /// <summary>To the owner of content an admin removed after a report (message, endorsement, showcase, project, team).</summary>
    ContentRemoved = 34
}

public static class NotificationTypes
{
    public static readonly IReadOnlyList<NotificationType> All = Enum.GetValues<NotificationType>();

    /// <summary>Invitations wait for an answer, and admin removals must reach the owner, so they can't be turned off.</summary>
    public static bool CanBeDisabled(NotificationType type) =>
        type is not (NotificationType.TeamInvitationReceived or NotificationType.ProjectInvitationReceived
            or NotificationType.SupervisorInvitationReceived or NotificationType.ContentRemoved);
}

/// <summary>
/// One notification for one user. The text is written when it is created; the ids let clients link to what it is about.
/// </summary>
public sealed class Notification : Entity
{
    public const int TitleMaxLength = 200;
    public const int BodyMaxLength = 500;

    private Notification() { }

    public Guid RecipientId { get; private set; }
    public NotificationType Type { get; private set; }

    /// <summary>Who caused it (the inviter, the sender of the last message...).</summary>
    public Guid? ActorId { get; private set; }

    public Guid? TeamId { get; private set; }
    public Guid? ProjectId { get; private set; }
    public Guid? ConversationId { get; private set; }
    public Guid? InvitationId { get; private set; }
    public Guid? MeetingId { get; private set; }
    public Guid? OpeningId { get; private set; }
    public Guid? JoinRequestId { get; private set; }
    public Guid? TaskId { get; private set; }
    public Guid? MilestoneId { get; private set; }
    public Guid? EndorsementId { get; private set; }
    public Guid? ReportId { get; private set; }

    public string Title { get; private set; } = string.Empty;
    public string Body { get; private set; } = string.Empty;

    /// <summary>How many events it stands for (new messages in the conversation since it was created).</summary>
    public int Count { get; private set; }

    public DateTime CreatedAt { get; private set; }

    /// <summary>The latest event it stands for. Lists are sorted by it.</summary>
    public DateTime OccurredAt { get; private set; }

    public DateTime? ReadAt { get; private set; }

    public bool IsRead => ReadAt is not null;

    public static Notification Create(Guid recipientId, NotificationContent content, DateTime now) =>
        new()
        {
            RecipientId = recipientId,
            Type = content.Type,
            ActorId = content.ActorId,
            TeamId = content.TeamId,
            ProjectId = content.ProjectId,
            ConversationId = content.ConversationId,
            InvitationId = content.InvitationId,
            MeetingId = content.MeetingId,
            OpeningId = content.OpeningId,
            JoinRequestId = content.JoinRequestId,
            TaskId = content.TaskId,
            MilestoneId = content.MilestoneId,
            EndorsementId = content.EndorsementId,
            ReportId = content.ReportId,
            Title = Truncate(content.Title, TitleMaxLength),
            Body = Truncate(content.Body, BodyMaxLength),
            Count = 1,
            CreatedAt = now,
            OccurredAt = now
        };

    /// <summary>Folds another event into an unread notification (a new message in the same conversation).</summary>
    public void Repeat(NotificationContent content, DateTime now)
    {
        if (IsRead)
            throw new InvalidOperationException("Only unread notifications take new events.");

        ActorId = content.ActorId;
        Title = Truncate(content.Title, TitleMaxLength);
        Body = Truncate(content.Body, BodyMaxLength);
        Count++;
        OccurredAt = now;
    }

    /// <summary>Returns false when it was already read.</summary>
    public bool MarkRead(DateTime now)
    {
        if (IsRead)
            return false;

        ReadAt = now;
        return true;
    }

    private static string Truncate(string text, int max)
    {
        text = text.Trim();
        return text.Length <= max ? text : string.Concat(text.AsSpan(0, max - 1), "…");
    }
}

/// <summary>What a notification says and links to.</summary>
public sealed record NotificationContent(
    NotificationType Type,
    string Title,
    string Body,
    Guid? ActorId = null,
    Guid? TeamId = null,
    Guid? ProjectId = null,
    Guid? ConversationId = null,
    Guid? InvitationId = null,
    Guid? MeetingId = null,
    Guid? OpeningId = null,
    Guid? JoinRequestId = null,
    Guid? TaskId = null,
    Guid? MilestoneId = null,
    Guid? EndorsementId = null,
    Guid? ReportId = null);

/// <summary>A type the user turned off. No row means the type is on.</summary>
public sealed class NotificationPreference : Entity
{
    private NotificationPreference() { }

    public Guid UserId { get; private set; }
    public NotificationType Type { get; private set; }
    public bool Enabled { get; private set; }

    public static Result<NotificationPreference> Create(Guid userId, NotificationType type, bool enabled)
    {
        var preference = new NotificationPreference { UserId = userId, Type = type, Enabled = true };
        var set = preference.Set(enabled);
        return set.IsFailure ? set.Error : preference;
    }

    public Result Set(bool enabled)
    {
        if (!enabled && !NotificationTypes.CanBeDisabled(Type))
            return NotificationErrors.CannotDisable(Type);

        Enabled = enabled;
        return Result.Success();
    }
}

public static class NotificationErrors
{
    public static readonly Error NotFound = Error.NotFound("Notification.NotFound", "Notification not found.");

    public static Error CannotDisable(NotificationType type) =>
        Error.Forbidden("Notification.CannotDisable", $"{type} notifications can't be turned off.");
}
