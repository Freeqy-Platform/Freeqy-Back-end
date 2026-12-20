using Freeqy.Domain.Common;
using Freeqy.Domain.Kanban;

namespace Freeqy.Domain.Activities;

/// <summary>What an entry is about, for filtering a feed.</summary>
public enum ActivityCategory
{
    Project = 1,
    Members = 2,
    Tasks = 3,
    Milestones = 4,
    Resources = 5,
    Meetings = 6
}

/// <summary>Something that happened in a project. Each type belongs to one <see cref="ActivityCategory"/>.</summary>
public enum ActivityType
{
    ProjectCreated = 1,
    ProjectUpdated = 2,

    /// <summary><see cref="ActivityEntry.Detail"/> is the new status.</summary>
    ProjectStatusChanged = 3,

    /// <summary><see cref="ActivityEntry.Title"/> is the team's name.</summary>
    ProjectMovedToTeam = 4,

    /// <summary><see cref="ActivityEntry.Detail"/> is the role they joined with.</summary>
    MemberJoined = 10,
    MemberLeft = 11,

    /// <summary>The actor removed <see cref="ActivityEntry.TargetUserId"/>.</summary>
    MemberRemoved = 12,

    /// <summary>The actor gave <see cref="ActivityEntry.TargetUserId"/> the role in <see cref="ActivityEntry.Detail"/>.</summary>
    MemberRoleChanged = 13,

    SupervisorJoined = 14,
    SupervisorLeft = 15,

    /// <summary>The actor removed the supervisor <see cref="ActivityEntry.TargetUserId"/>.</summary>
    SupervisorRemoved = 16,

    /// <summary><see cref="ActivityEntry.Detail"/> is the column it was created in.</summary>
    TaskCreated = 20,

    /// <summary>
    /// Moved to another column (not Done); <see cref="ActivityEntry.Detail"/> is the column. Moves of the same task by
    /// the same person within <see cref="ActivityEntry.MergeWindow"/> update one entry (<see cref="ActivityEntry.Count"/>).
    /// </summary>
    TaskMoved = 21,

    TaskCompleted = 22,
    TaskDeleted = 23,

    MilestoneCreated = 30,
    MilestoneStarted = 31,
    MilestoneSubmitted = 32,
    MilestoneApproved = 33,
    MilestoneChangesRequested = 34,
    MilestoneReopened = 35,

    /// <summary><see cref="ActivityEntry.Detail"/> is the kind (Link or File).</summary>
    ResourceAdded = 40,

    /// <summary><see cref="ActivityEntry.Detail"/> is the kind (Link or File).</summary>
    ResourceDeleted = 41,

    MeetingScheduled = 50,
    MeetingCancelled = 51
}

public static class ActivityTypes
{
    public static ActivityCategory CategoryOf(ActivityType type) => (int)type switch
    {
        < 10 => ActivityCategory.Project,
        < 20 => ActivityCategory.Members,
        < 30 => ActivityCategory.Tasks,
        < 40 => ActivityCategory.Milestones,
        < 50 => ActivityCategory.Resources,
        _ => ActivityCategory.Meetings
    };
}

/// <summary>
/// One line of a project's activity log, written from domain events after the change is saved. Rules:
/// <list type="bullet">
/// <item>Titles (task, milestone, resource, meeting, team) are copied at the time, so they stay readable after the
/// item is renamed or deleted; the ids still link to it while it exists.</item>
/// <item>Moving the same task again (to a column other than Done) within <see cref="MergeWindow"/>, by the same person
/// and with nothing else logged for the task in between, updates the last entry instead of adding one.</item>
/// <item>Entries are never deleted. Those of a deleted project stay in the database but no feed shows them.</item>
/// </list>
/// </summary>
public sealed class ActivityEntry : Entity
{
    public const int TitleMaxLength = 200;
    public const int DetailMaxLength = 50;
    public static readonly TimeSpan MergeWindow = TimeSpan.FromMinutes(10);

    private ActivityEntry() { }

    public Guid ProjectId { get; private set; }
    public ActivityType Type { get; private set; }
    public ActivityCategory Category { get; private set; }

    /// <summary>Who did it.</summary>
    public Guid ActorId { get; private set; }

    /// <summary>The member or supervisor it was done to (removals and role changes).</summary>
    public Guid? TargetUserId { get; private set; }

    public Guid? TaskId { get; private set; }
    public Guid? MilestoneId { get; private set; }
    public Guid? ResourceId { get; private set; }
    public Guid? MeetingId { get; private set; }

    /// <summary>The name of the item at the time.</summary>
    public string? Title { get; private set; }

    /// <summary>A status, role or kind, depending on <see cref="Type"/>.</summary>
    public string? Detail { get; private set; }

    /// <summary>How many events the entry stands for (more than 1 only for merged task moves).</summary>
    public int Count { get; private set; }

    public DateTime CreatedAt { get; private set; }

    /// <summary>When it last happened (the latest move, for a merged entry). Feeds are ordered by it.</summary>
    public DateTime OccurredAt { get; private set; }

    public static ActivityEntry ForProject(Guid projectId, ActivityType type, Guid actorId, DateTime now, string? title = null, string? detail = null) =>
        Create(projectId, type, ActivityCategory.Project, actorId, now, title, detail);

    /// <param name="targetUserId">For removals and role changes; null when the actor is the person concerned.</param>
    public static ActivityEntry ForMember(Guid projectId, ActivityType type, Guid actorId, Guid? targetUserId, DateTime now, string? detail = null)
    {
        var entry = Create(projectId, type, ActivityCategory.Members, actorId, now, null, detail);
        entry.TargetUserId = targetUserId == actorId ? null : targetUserId;
        return entry;
    }

    public static ActivityEntry ForTask(Guid projectId, ActivityType type, Guid actorId, Guid taskId, string title, DateTime now, string? detail = null)
    {
        var entry = Create(projectId, type, ActivityCategory.Tasks, actorId, now, title, detail);
        entry.TaskId = taskId;
        return entry;
    }

    /// <summary>A move to another column: Done becomes <see cref="ActivityType.TaskCompleted"/>.</summary>
    public static ActivityEntry ForTaskMove(Guid projectId, Guid actorId, Guid taskId, string title, TaskItemStatus status, DateTime now) =>
        status == TaskItemStatus.Done
            ? ForTask(projectId, ActivityType.TaskCompleted, actorId, taskId, title, now)
            : ForTask(projectId, ActivityType.TaskMoved, actorId, taskId, title, now, status.ToString());

    public static ActivityEntry ForMilestone(Guid projectId, ActivityType type, Guid actorId, Guid milestoneId, string title, DateTime now)
    {
        var entry = Create(projectId, type, ActivityCategory.Milestones, actorId, now, title, null);
        entry.MilestoneId = milestoneId;
        return entry;
    }

    public static ActivityEntry ForResource(Guid projectId, ActivityType type, Guid actorId, Guid resourceId, string title, string kind, DateTime now)
    {
        var entry = Create(projectId, type, ActivityCategory.Resources, actorId, now, title, kind);
        entry.ResourceId = resourceId;
        return entry;
    }

    public static ActivityEntry ForMeeting(Guid projectId, ActivityType type, Guid actorId, Guid meetingId, string title, DateTime now)
    {
        var entry = Create(projectId, type, ActivityCategory.Meetings, actorId, now, title, null);
        entry.MeetingId = meetingId;
        return entry;
    }

    /// <summary>
    /// Folds another move of the task into this entry when this is the task's latest entry, a move to another column
    /// (not Done) by the same person less than <see cref="MergeWindow"/> ago. Returns false when a new entry is needed.
    /// </summary>
    public bool TryMergeMove(Guid actorId, Guid taskId, string title, TaskItemStatus status, DateTime now)
    {
        if (Type != ActivityType.TaskMoved || status == TaskItemStatus.Done || ActorId != actorId || TaskId != taskId ||
            now - OccurredAt > MergeWindow || now < OccurredAt)
            return false;

        Title = Cut(title, TitleMaxLength);
        Detail = status.ToString();
        Count++;
        OccurredAt = now;
        return true;
    }

    private static ActivityEntry Create(
        Guid projectId, ActivityType type, ActivityCategory category, Guid actorId, DateTime now, string? title, string? detail)
    {
        if (ActivityTypes.CategoryOf(type) != category)
            throw new ArgumentException($"{type} isn't a {category} activity.", nameof(type));

        return new ActivityEntry
        {
            ProjectId = projectId,
            Type = type,
            Category = category,
            ActorId = actorId,
            Title = Cut(title, TitleMaxLength),
            Detail = Cut(detail, DetailMaxLength),
            Count = 1,
            CreatedAt = now,
            OccurredAt = now
        };
    }

    private static string? Cut(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var trimmed = text.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}
