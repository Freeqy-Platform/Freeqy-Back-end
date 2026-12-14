using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Projects;
using Freeqy.Domain.Kanban;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Kanban;

/// <summary>
/// Keeps boards in line with project membership: people who are no longer project members are unassigned from its
/// tasks and stop receiving its board events (removed supervisors stop receiving them too). Each sync recomputes from the current membership, so running it again
/// is safe. A failure is logged, not thrown: the change that raised the event is already committed.
/// </summary>
public sealed class KanbanMembershipHandler(
    IApplicationDbContext db,
    IBoardNotifier notifier,
    ILogger<KanbanMembershipHandler> logger) :
    INotificationHandler<ProjectMemberLeft>,
    INotificationHandler<TeamMemberLeft>,
    INotificationHandler<TeamMemberRoleChanged>,
    INotificationHandler<SupervisorRemoved>
{
    // A supervisor is never assigned to tasks; they only stop watching the board
    public ValueTask Handle(SupervisorRemoved notification, CancellationToken cancellationToken) =>
        Run(notification, async ct =>
        {
            var board = await db.LoadBoardAsync(notification.ProjectId, notification.UserId, ct);
            if (board is not null && !board.Scope.CanRead(notification.UserId))
                await notifier.MemberRemovedAsync(notification.ProjectId, notification.UserId, ct);
        }, cancellationToken);

    public ValueTask Handle(ProjectMemberLeft notification, CancellationToken cancellationToken) =>
        Run(notification, ct => SyncProjectAsync(notification.ProjectId, notification.UserId, ct), cancellationToken);

    // Team Owner/Admins take part in the team's projects, so leaving the team or a demotion reaches them too
    public ValueTask Handle(TeamMemberLeft notification, CancellationToken cancellationToken) =>
        Run(notification, ct => SyncTeamProjectsAsync(notification.TeamId, notification.UserId, ct), cancellationToken);

    public ValueTask Handle(TeamMemberRoleChanged notification, CancellationToken cancellationToken) =>
        Run(notification, ct => SyncTeamProjectsAsync(notification.TeamId, notification.UserId, ct), cancellationToken);

    private async Task SyncTeamProjectsAsync(Guid teamId, Guid userId, CancellationToken cancellationToken)
    {
        var projectIds = await db.Projects.Where(p => p.OwnerTeamId == teamId).Select(p => p.Id).ToListAsync(cancellationToken);
        foreach (var projectId in projectIds)
            await SyncProjectAsync(projectId, userId, cancellationToken);
    }

    private async Task SyncProjectAsync(Guid projectId, Guid userId, CancellationToken cancellationToken)
    {
        var board = await db.LoadBoardAsync(projectId, userId, cancellationToken);
        if (board is null || board.Scope.IsMember(userId))
            return;

        var tasks = await db.TaskItems
            .Include(t => t.Assignees)
            .Where(t => t.ProjectId == projectId && t.Assignees.Any(a => a.UserId == userId))
            .ToListAsync(cancellationToken);

        if (tasks.Sum(t => t.RemoveAssigneesOutside(board.Scope)) > 0)
            await db.SaveChangesAsync(cancellationToken);

        await notifier.MemberRemovedAsync(projectId, userId, cancellationToken);
        foreach (var card in await db.LoadCardsAsync(tasks.Select(t => t.Id).ToList(), cancellationToken))
            await notifier.TaskUpsertedAsync(card, cancellationToken);
    }

    private async ValueTask Run(object domainEvent, Func<CancellationToken, Task> sync, CancellationToken cancellationToken)
    {
        try
        {
            await sync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Board sync failed after {Event}", domainEvent);
        }
    }
}

/// <summary>Forwards saved board changes to the clients watching the board.</summary>
public sealed class BoardRealtimeHandler(IApplicationDbContext db, IBoardNotifier notifier, ILogger<BoardRealtimeHandler> logger) :
    INotificationHandler<TaskChanged>,
    INotificationHandler<TaskMoved>,
    INotificationHandler<TaskDeleted>,
    INotificationHandler<TaskCommentPosted>,
    INotificationHandler<TaskCommentEdited>,
    INotificationHandler<TaskCommentDeleted>,
    INotificationHandler<TaskLabelsChanged>
{
    public ValueTask Handle(TaskChanged e, CancellationToken cancellationToken) => Run(e, async ct =>
    {
        foreach (var card in await db.LoadCardsAsync([e.TaskId], ct))
            await notifier.TaskUpsertedAsync(card, ct);
    }, cancellationToken);

    public ValueTask Handle(TaskMoved e, CancellationToken cancellationToken) =>
        Run(e, ct => notifier.TaskMovedAsync(e.ProjectId, e.TaskId, e.Status, e.Position, ct), cancellationToken);

    public ValueTask Handle(TaskDeleted e, CancellationToken cancellationToken) =>
        Run(e, ct => notifier.TaskDeletedAsync(e.ProjectId, e.TaskId, ct), cancellationToken);

    public ValueTask Handle(TaskCommentPosted e, CancellationToken cancellationToken) =>
        Run(e, ct => notifier.TaskCommentsChangedAsync(e.ProjectId, e.TaskId, ct), cancellationToken);

    public ValueTask Handle(TaskCommentEdited e, CancellationToken cancellationToken) =>
        Run(e, ct => notifier.TaskCommentsChangedAsync(e.ProjectId, e.TaskId, ct), cancellationToken);

    public ValueTask Handle(TaskCommentDeleted e, CancellationToken cancellationToken) =>
        Run(e, ct => notifier.TaskCommentsChangedAsync(e.ProjectId, e.TaskId, ct), cancellationToken);

    public ValueTask Handle(TaskLabelsChanged e, CancellationToken cancellationToken) =>
        Run(e, ct => notifier.LabelsChangedAsync(e.ProjectId, ct), cancellationToken);

    // Realtime is best effort: the change is saved and clients reload it through the API
    private async ValueTask Run(object domainEvent, Func<CancellationToken, Task> push, CancellationToken cancellationToken)
    {
        try
        {
            await push(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Board push failed for {Event}", domainEvent);
        }
    }
}
