using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Kanban;
using Freeqy.Domain.Activities;
using Freeqy.Domain.Files;
using Freeqy.Domain.Kanban;
using Freeqy.Domain.Meetings;
using Freeqy.Domain.Milestones;
using Freeqy.Domain.Projects;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Activities;

/// <summary>
/// Writes the activity log from domain events, after the change that raised them is saved, then pushes the entry to
/// the project's board group (<c>ActivityAdded</c>; a merged task move is pushed again with the same id). A failure
/// is logged, not thrown: the change itself is already committed. Team meetings and reorders inside a column are
/// not logged.
/// </summary>
public sealed class ActivityRecorder(
    IApplicationDbContext db,
    IBoardNotifier notifier,
    TimeProvider timeProvider,
    ILogger<ActivityRecorder> logger) :
    INotificationHandler<ProjectCreated>,
    INotificationHandler<ProjectUpdated>,
    INotificationHandler<ProjectStatusChanged>,
    INotificationHandler<ProjectMovedToTeam>,
    INotificationHandler<ProjectMemberJoined>,
    INotificationHandler<ProjectMemberLeft>,
    INotificationHandler<ProjectMemberRoleChanged>,
    INotificationHandler<SupervisorJoined>,
    INotificationHandler<SupervisorRemoved>,
    INotificationHandler<TaskCreated>,
    INotificationHandler<TaskMoved>,
    INotificationHandler<TaskDeleted>,
    INotificationHandler<MilestoneCreated>,
    INotificationHandler<MilestoneStarted>,
    INotificationHandler<MilestoneSubmitted>,
    INotificationHandler<MilestoneReviewed>,
    INotificationHandler<MilestoneReopened>,
    INotificationHandler<ProjectResourceAdded>,
    INotificationHandler<ProjectResourceDeleted>,
    INotificationHandler<MeetingScheduled>,
    INotificationHandler<MeetingCancelled>
{
    private DateTime Now => timeProvider.GetUtcNow().UtcDateTime;

    // ---------- Project ----------

    public ValueTask Handle(ProjectCreated e, CancellationToken cancellationToken) =>
        Add(e, ActivityEntry.ForProject(e.ProjectId, ActivityType.ProjectCreated, e.CreatedById, Now), cancellationToken);

    public ValueTask Handle(ProjectUpdated e, CancellationToken cancellationToken) =>
        Add(e, ActivityEntry.ForProject(e.ProjectId, ActivityType.ProjectUpdated, e.UpdatedById, Now), cancellationToken);

    public ValueTask Handle(ProjectStatusChanged e, CancellationToken cancellationToken) =>
        Add(e, ActivityEntry.ForProject(e.ProjectId, ActivityType.ProjectStatusChanged, e.ChangedById, Now, detail: e.Status.ToString()), cancellationToken);

    public ValueTask Handle(ProjectMovedToTeam e, CancellationToken cancellationToken) => Record(e, async ct =>
    {
        var teamName = await db.Teams.IgnoreQueryFilters().Where(t => t.Id == e.TeamId).Select(t => t.Name).FirstOrDefaultAsync(ct);
        return ActivityEntry.ForProject(e.ProjectId, ActivityType.ProjectMovedToTeam, e.FromUserId, Now, title: teamName);
    }, cancellationToken);

    // ---------- Members and supervisors ----------

    public ValueTask Handle(ProjectMemberJoined e, CancellationToken cancellationToken) =>
        Add(e, ActivityEntry.ForMember(e.ProjectId, ActivityType.MemberJoined, e.UserId, null, Now, e.Role.ToString()), cancellationToken);

    public ValueTask Handle(ProjectMemberLeft e, CancellationToken cancellationToken) =>
        Add(e, e.RemovedById is { } removedBy
            ? ActivityEntry.ForMember(e.ProjectId, ActivityType.MemberRemoved, removedBy, e.UserId, Now)
            : ActivityEntry.ForMember(e.ProjectId, ActivityType.MemberLeft, e.UserId, null, Now), cancellationToken);

    public ValueTask Handle(ProjectMemberRoleChanged e, CancellationToken cancellationToken) =>
        Add(e, ActivityEntry.ForMember(e.ProjectId, ActivityType.MemberRoleChanged, e.ChangedById, e.UserId, Now, e.Role.ToString()), cancellationToken);

    public ValueTask Handle(SupervisorJoined e, CancellationToken cancellationToken) =>
        Add(e, ActivityEntry.ForMember(e.ProjectId, ActivityType.SupervisorJoined, e.UserId, null, Now), cancellationToken);

    public ValueTask Handle(SupervisorRemoved e, CancellationToken cancellationToken) =>
        Add(e, e.RemovedById is { } removedBy
            ? ActivityEntry.ForMember(e.ProjectId, ActivityType.SupervisorRemoved, removedBy, e.UserId, Now)
            : ActivityEntry.ForMember(e.ProjectId, ActivityType.SupervisorLeft, e.UserId, null, Now), cancellationToken);

    // ---------- Tasks ----------

    public ValueTask Handle(TaskCreated e, CancellationToken cancellationToken) =>
        Add(e, ActivityEntry.ForTask(e.ProjectId, ActivityType.TaskCreated, e.CreatedById, e.TaskId, e.Title, Now, e.Status.ToString()), cancellationToken);

    public ValueTask Handle(TaskMoved e, CancellationToken cancellationToken) => Record(e, async ct =>
    {
        if (e.FromStatus == e.Status)
            return null; // Reordered inside its column

        var title = await db.TaskItems.IgnoreQueryFilters().Where(t => t.Id == e.TaskId).Select(t => t.Title).FirstOrDefaultAsync(ct);
        if (title is null)
            return null;

        var now = Now;
        var latest = await db.ActivityEntries
            .Where(a => a.ProjectId == e.ProjectId && a.TaskId == e.TaskId)
            .OrderByDescending(a => a.OccurredAt).ThenByDescending(a => a.CreatedAt)
            .FirstOrDefaultAsync(ct);

        return latest is not null && latest.TryMergeMove(e.MovedById, e.TaskId, title, e.Status, now)
            ? latest
            : ActivityEntry.ForTaskMove(e.ProjectId, e.MovedById, e.TaskId, title, e.Status, now);
    }, cancellationToken);

    // Tasks are soft-deleted, so the title is still there
    public ValueTask Handle(TaskDeleted e, CancellationToken cancellationToken) => Record(e, async ct =>
    {
        var title = await db.TaskItems.IgnoreQueryFilters().Where(t => t.Id == e.TaskId).Select(t => t.Title).FirstOrDefaultAsync(ct);
        return title is null ? null : ActivityEntry.ForTask(e.ProjectId, ActivityType.TaskDeleted, e.DeletedById, e.TaskId, title, Now);
    }, cancellationToken);

    // ---------- Milestones ----------

    public ValueTask Handle(MilestoneCreated e, CancellationToken cancellationToken) =>
        Add(e, ActivityEntry.ForMilestone(e.ProjectId, ActivityType.MilestoneCreated, e.CreatedById, e.MilestoneId, e.Title, Now), cancellationToken);

    public ValueTask Handle(MilestoneStarted e, CancellationToken cancellationToken) =>
        Milestone(e, e.ProjectId, e.MilestoneId, ActivityType.MilestoneStarted, e.StartedById, cancellationToken);

    public ValueTask Handle(MilestoneSubmitted e, CancellationToken cancellationToken) =>
        Milestone(e, e.ProjectId, e.MilestoneId, ActivityType.MilestoneSubmitted, e.SubmittedById, cancellationToken);

    public ValueTask Handle(MilestoneReviewed e, CancellationToken cancellationToken) =>
        Milestone(e, e.ProjectId, e.MilestoneId, e.Approved ? ActivityType.MilestoneApproved : ActivityType.MilestoneChangesRequested,
            e.ReviewedById, cancellationToken);

    public ValueTask Handle(MilestoneReopened e, CancellationToken cancellationToken) =>
        Milestone(e, e.ProjectId, e.MilestoneId, ActivityType.MilestoneReopened, e.ReopenedById, cancellationToken);

    // ---------- Resources ----------

    public ValueTask Handle(ProjectResourceAdded e, CancellationToken cancellationToken) =>
        Add(e, ActivityEntry.ForResource(e.ProjectId, ActivityType.ResourceAdded, e.AddedById, e.ResourceId, e.Title, e.Kind.ToString(), Now), cancellationToken);

    public ValueTask Handle(ProjectResourceDeleted e, CancellationToken cancellationToken) =>
        Add(e, ActivityEntry.ForResource(e.ProjectId, ActivityType.ResourceDeleted, e.DeletedById, e.ResourceId, e.Title, e.Kind.ToString(), Now), cancellationToken);

    // ---------- Meetings (project meetings only) ----------

    public ValueTask Handle(MeetingScheduled e, CancellationToken cancellationToken) =>
        Meeting(e, e.MeetingId, ActivityType.MeetingScheduled, e.ScheduledById, cancellationToken);

    public ValueTask Handle(MeetingCancelled e, CancellationToken cancellationToken) =>
        Meeting(e, e.MeetingId, ActivityType.MeetingCancelled, e.CancelledById, cancellationToken);

    private ValueTask Milestone(object e, Guid projectId, Guid milestoneId, ActivityType type, Guid actorId, CancellationToken cancellationToken) =>
        Record(e, async ct =>
        {
            var title = await db.Milestones.Where(m => m.Id == milestoneId).Select(m => m.Title).FirstOrDefaultAsync(ct);
            return title is null ? null : ActivityEntry.ForMilestone(projectId, type, actorId, milestoneId, title, Now);
        }, cancellationToken);

    private ValueTask Meeting(object e, Guid meetingId, ActivityType type, Guid actorId, CancellationToken cancellationToken) =>
        Record(e, async ct =>
        {
            var meeting = await db.Meetings.Where(m => m.Id == meetingId).Select(m => new { m.ProjectId, m.Title }).FirstOrDefaultAsync(ct);
            return meeting?.ProjectId is { } projectId
                ? ActivityEntry.ForMeeting(projectId, type, actorId, meetingId, meeting.Title, Now)
                : null;
        }, cancellationToken);

    private ValueTask Add(object domainEvent, ActivityEntry entry, CancellationToken cancellationToken) =>
        Record(domainEvent, _ => Task.FromResult<ActivityEntry?>(entry), cancellationToken);

    /// <summary>
    /// Saves the entry <paramref name="build"/> returns: a new one, or a tracked one it updated (a merged move).
    /// Null means nothing to log.
    /// </summary>
    private async ValueTask Record(object domainEvent, Func<CancellationToken, Task<ActivityEntry?>> build, CancellationToken cancellationToken)
    {
        ActivityEntry? entry = null;
        try
        {
            entry = await build(cancellationToken);
            if (entry is null)
                return;

            if (db.ActivityEntries.Entry(entry).State == EntityState.Detached)
                db.ActivityEntries.Add(entry);

            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Don't leave the entry in the shared DbContext for the next SaveChanges to pick up
            if (entry is not null)
                db.ActivityEntries.Entry(entry).State = EntityState.Detached;

            logger.LogError(ex, "Activity entry failed for {Event}", domainEvent);
            return;
        }

        try
        {
            var response = (await db.ToResponsesAsync([entry], cancellationToken))[0];
            await notifier.ActivityAddedAsync(response, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Activity push failed for {Event}", domainEvent);
        }
    }
}
