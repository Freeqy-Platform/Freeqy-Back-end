using System.Collections.Concurrent;
using Freeqy.Application.Features.Activities;
using Freeqy.Application.Features.Kanban;
using Freeqy.Domain.Kanban;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Freeqy.Api.Hubs;

/// <summary>What the server calls on clients watching a board.</summary>
public interface IBoardClient
{
    /// <summary>A task was created, or its content changed (details, assignees, labels, checklist).</summary>
    Task TaskUpserted(TaskCardResponse task);

    /// <summary>The task is now at 0-based <paramref name="position"/> of <paramref name="status"/>; shift the other cards around it.</summary>
    Task TaskMoved(Guid projectId, Guid taskId, TaskItemStatus status, int position);

    Task TaskDeleted(Guid projectId, Guid taskId);

    /// <summary>A comment was posted, edited or deleted on the task: reload its comments if they are open.</summary>
    Task TaskCommentsChanged(Guid projectId, Guid taskId);

    /// <summary>The project's labels changed: reload them (and the board, when a label was deleted).</summary>
    Task LabelsChanged(Guid projectId);

    /// <summary>Sent to the user: they are no longer a member, so the board stopped sending them events.</summary>
    Task RemovedFromBoard(Guid projectId);

    /// <summary>A new line in the project's activity log. A merged task move comes again with the same id: replace it.</summary>
    Task ActivityAdded(ActivityEntryResponse entry);
}

/// <summary>
/// Realtime boards at <c>/hubs/board</c>. Clients change tasks through the REST API and call <see cref="JoinBoard"/>
/// for each project board they have open to get its events. Only project members can join a board.
/// </summary>
[Authorize]
public sealed class BoardHub(ISender sender, BoardConnections connections) : Hub<IBoardClient>
{
    public static string GroupName(Guid projectId) => $"board:{projectId:N}";

    public override async Task OnConnectedAsync()
    {
        connections.Add(Context.UserIdentifier!, Context.ConnectionId);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        connections.Remove(Context.UserIdentifier!, Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }

    public async Task JoinBoard(Guid projectId)
    {
        var allowed = await sender.Send(new CanViewBoardQuery(projectId, Guid.Parse(Context.UserIdentifier!)), Context.ConnectionAborted);
        if (!allowed.IsSuccess || !allowed.Value)
            throw new HubException("Board not found.");

        await Groups.AddToGroupAsync(Context.ConnectionId, GroupName(projectId));
    }

    public Task LeaveBoard(Guid projectId) =>
        Groups.RemoveFromGroupAsync(Context.ConnectionId, GroupName(projectId));
}

/// <summary>
/// Open board connections per user on this server, so a user who leaves a project can be taken out of its board group.
/// In memory: fine for one instance; a scale-out needs a backplane and a shared store.
/// </summary>
public sealed class BoardConnections
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _byUser = new();

    public void Add(string userId, string connectionId) =>
        _byUser.GetOrAdd(userId, _ => new ConcurrentDictionary<string, byte>())[connectionId] = 0;

    public void Remove(string userId, string connectionId)
    {
        if (_byUser.TryGetValue(userId, out var set))
            set.TryRemove(connectionId, out _);
    }

    public IReadOnlyCollection<string> For(string userId) =>
        _byUser.TryGetValue(userId, out var set) ? set.Keys.ToList() : [];
}

public sealed class SignalRBoardNotifier(IHubContext<BoardHub, IBoardClient> hub, BoardConnections connections) : IBoardNotifier
{
    public Task TaskUpsertedAsync(TaskCardResponse card, CancellationToken cancellationToken) =>
        hub.Clients.Group(BoardHub.GroupName(card.ProjectId)).TaskUpserted(card);

    public Task TaskMovedAsync(Guid projectId, Guid taskId, TaskItemStatus status, int position, CancellationToken cancellationToken) =>
        hub.Clients.Group(BoardHub.GroupName(projectId)).TaskMoved(projectId, taskId, status, position);

    public Task TaskDeletedAsync(Guid projectId, Guid taskId, CancellationToken cancellationToken) =>
        hub.Clients.Group(BoardHub.GroupName(projectId)).TaskDeleted(projectId, taskId);

    public Task TaskCommentsChangedAsync(Guid projectId, Guid taskId, CancellationToken cancellationToken) =>
        hub.Clients.Group(BoardHub.GroupName(projectId)).TaskCommentsChanged(projectId, taskId);

    public Task LabelsChangedAsync(Guid projectId, CancellationToken cancellationToken) =>
        hub.Clients.Group(BoardHub.GroupName(projectId)).LabelsChanged(projectId);

    public Task ActivityAddedAsync(ActivityEntryResponse entry, CancellationToken cancellationToken) =>
        hub.Clients.Group(BoardHub.GroupName(entry.ProjectId)).ActivityAdded(entry);

    public async Task MemberRemovedAsync(Guid projectId, Guid userId, CancellationToken cancellationToken)
    {
        foreach (var connectionId in connections.For(userId.ToString()))
            await hub.Groups.RemoveFromGroupAsync(connectionId, BoardHub.GroupName(projectId), cancellationToken);

        await hub.Clients.User(userId.ToString()).RemovedFromBoard(projectId);
    }
}
