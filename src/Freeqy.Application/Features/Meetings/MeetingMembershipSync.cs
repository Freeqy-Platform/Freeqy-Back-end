using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Teams;
using Freeqy.Domain.Meetings;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Meetings;

/// <summary>
/// Keeps meetings in line with project and team membership: a deleted project or team cancels its meetings that
/// haven't ended (no notification; the deletion has its own), and people who are no longer members leave upcoming
/// meetings. Each sync recomputes from the current membership, so running it again is safe.
/// </summary>
internal static class MeetingSync
{
    public static async Task SyncProjectMeetingsAsync(this IApplicationDbContext db, Guid projectId, DateTime now, CancellationToken cancellationToken)
    {
        var meetings = await db.Meetings
            .Include(m => m.Attendees)
            .Where(m => m.ProjectId == projectId && m.Status == MeetingStatus.Scheduled && m.EndsAt > now)
            .ToListAsync(cancellationToken);
        if (meetings.Count == 0)
            return;

        var project = await db.Projects.Include(p => p.Members).FirstOrDefaultAsync(p => p.Id == projectId, cancellationToken);
        Team? team = project?.OwnerTeamId is { } teamId ? await db.LoadTeamAsync(teamId, cancellationToken) : null;

        if (project is null || project.OwnerTeamId is not null && team is null)
        {
            meetings.ForEach(m => m.CancelWithoutNotice(now));
            return;
        }

        var scope = MeetingScope.ForProject(project, team);
        meetings.ForEach(m => m.RemoveAttendeesOutside(scope, now));
    }

    public static async Task SyncTeamMeetingsAsync(this IApplicationDbContext db, Guid teamId, DateTime now, CancellationToken cancellationToken)
    {
        var meetings = await db.Meetings
            .Include(m => m.Attendees)
            .Where(m => m.TeamId == teamId && m.Status == MeetingStatus.Scheduled && m.EndsAt > now)
            .ToListAsync(cancellationToken);
        if (meetings.Count == 0)
            return;

        var team = await db.LoadTeamAsync(teamId, cancellationToken);
        if (team is null)
        {
            meetings.ForEach(m => m.CancelWithoutNotice(now));
            return;
        }

        var scope = MeetingScope.ForTeam(team);
        meetings.ForEach(m => m.RemoveAttendeesOutside(scope, now));
    }

    /// <summary>Team Owner/Admins take part in the team's project meetings, so team changes reach them too.</summary>
    public static async Task SyncTeamProjectMeetingsAsync(this IApplicationDbContext db, Guid teamId, DateTime now, CancellationToken cancellationToken)
    {
        var projectIds = await db.Projects.Where(p => p.OwnerTeamId == teamId).Select(p => p.Id).ToListAsync(cancellationToken);
        foreach (var projectId in projectIds)
            await db.SyncProjectMeetingsAsync(projectId, now, cancellationToken);
    }
}

/// <summary>
/// Runs <see cref="MeetingSync"/> after membership changes and deletions are saved. A failure is logged, not thrown:
/// the change that raised the event is already committed.
/// </summary>
public sealed class MeetingMembershipHandler(IApplicationDbContext db, TimeProvider timeProvider, ILogger<MeetingMembershipHandler> logger) :
    INotificationHandler<TeamMemberLeft>,
    INotificationHandler<TeamMemberRoleChanged>,
    INotificationHandler<TeamDeleted>,
    INotificationHandler<ProjectMemberLeft>,
    INotificationHandler<ProjectDeleted>
{
    public ValueTask Handle(TeamMemberLeft notification, CancellationToken cancellationToken) =>
        Run(notification, async (now, ct) =>
        {
            await db.SyncTeamMeetingsAsync(notification.TeamId, now, ct);
            await db.SyncTeamProjectMeetingsAsync(notification.TeamId, now, ct);
        }, cancellationToken);

    // A demoted Admin stops managing (and taking part in) the team's projects
    public ValueTask Handle(TeamMemberRoleChanged notification, CancellationToken cancellationToken) =>
        Run(notification, (now, ct) => db.SyncTeamProjectMeetingsAsync(notification.TeamId, now, ct), cancellationToken);

    public ValueTask Handle(TeamDeleted notification, CancellationToken cancellationToken) =>
        Run(notification, (now, ct) => db.SyncTeamMeetingsAsync(notification.TeamId, now, ct), cancellationToken);

    public ValueTask Handle(ProjectMemberLeft notification, CancellationToken cancellationToken) =>
        Run(notification, (now, ct) => db.SyncProjectMeetingsAsync(notification.ProjectId, now, ct), cancellationToken);

    public ValueTask Handle(ProjectDeleted notification, CancellationToken cancellationToken) =>
        Run(notification, (now, ct) => db.SyncProjectMeetingsAsync(notification.ProjectId, now, ct), cancellationToken);

    private async ValueTask Run(object domainEvent, Func<DateTime, CancellationToken, Task> sync, CancellationToken cancellationToken)
    {
        try
        {
            await sync(timeProvider.GetUtcNow().UtcDateTime, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Meeting sync failed after {Event}", domainEvent);
        }
    }
}
