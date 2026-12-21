using System.Collections.Concurrent;
using Freeqy.Application.Features.Messaging;
using Freeqy.Infrastructure.Authentication;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Freeqy.Api.Hubs;

/// <summary>What the server calls on connected clients.</summary>
public interface IChatClient
{
    Task MessageReceived(MessageResponse message);
    Task MessageEdited(MessageResponse message);
    Task MessageDeleted(Guid conversationId, Guid messageId);
    Task ConversationRead(Guid conversationId, Guid userId, DateTime readAt);
    Task UserTyping(Guid conversationId, Guid userId);

    /// <summary>Sent to the user: a conversation appeared in their list (or became writable again).</summary>
    Task AddedToConversation(Guid conversationId);

    /// <summary>Sent to the user: they left or lost access; the conversation is read-only for them now.</summary>
    Task RemovedFromConversation(Guid conversationId);
}

/// <summary>
/// Realtime chat at <c>/hubs/chat</c>. Clients send messages through the REST API and call
/// <see cref="JoinConversation"/> for each conversation they have open to get its events.
/// Only active participants can join a conversation's group or send typing signals.
/// </summary>
[Authorize]
public sealed class ChatHub(ISender sender, ChatConnections connections) : Hub<IChatClient>
{
    public static string GroupName(Guid conversationId) => $"conversation:{conversationId:N}";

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

    public async Task JoinConversation(Guid conversationId)
    {
        await EnsureParticipantAsync(conversationId);
        await Groups.AddToGroupAsync(Context.ConnectionId, GroupName(conversationId));
    }

    public Task LeaveConversation(Guid conversationId) =>
        Groups.RemoveFromGroupAsync(Context.ConnectionId, GroupName(conversationId));

    public async Task Typing(Guid conversationId)
    {
        await EnsureParticipantAsync(conversationId, toWrite: true);
        await Clients.OthersInGroup(GroupName(conversationId)).UserTyping(conversationId, UserId);
    }

    private Guid UserId => Guid.Parse(Context.UserIdentifier!);

    private async Task EnsureParticipantAsync(Guid conversationId, bool toWrite = false)
    {
        var allowed = await sender.Send(new CanJoinConversationQuery(conversationId, UserId, toWrite), Context.ConnectionAborted);
        if (!allowed.IsSuccess || !allowed.Value)
            throw new HubException("Conversation not found.");
    }
}

/// <summary>SignalR's user id is the JWT <c>sub</c> claim (inbound claims aren't mapped, so it isn't NameIdentifier).</summary>
public sealed class SubClaimUserIdProvider : IUserIdProvider
{
    public string? GetUserId(HubConnectionContext connection) => connection.User.FindFirst(FreeqyClaims.UserId)?.Value;
}

/// <summary>
/// Open connections per user on this server, so a user who loses access can be taken out of a conversation's group.
/// In memory: fine for one instance; a scale-out needs a backplane and a shared store.
/// </summary>
public sealed class ChatConnections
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

public sealed class SignalRChatNotifier(IHubContext<ChatHub, IChatClient> hub, ChatConnections connections) : IChatNotifier
{
    public Task MessagePostedAsync(MessageResponse message, CancellationToken cancellationToken) =>
        hub.Clients.Group(ChatHub.GroupName(message.ConversationId)).MessageReceived(message);

    public Task MessageEditedAsync(MessageResponse message, CancellationToken cancellationToken) =>
        hub.Clients.Group(ChatHub.GroupName(message.ConversationId)).MessageEdited(message);

    public Task MessageDeletedAsync(Guid conversationId, Guid messageId, CancellationToken cancellationToken) =>
        hub.Clients.Group(ChatHub.GroupName(conversationId)).MessageDeleted(conversationId, messageId);

    public Task ConversationReadAsync(Guid conversationId, Guid userId, DateTime readAt, CancellationToken cancellationToken) =>
        hub.Clients.Group(ChatHub.GroupName(conversationId)).ConversationRead(conversationId, userId, readAt);

    public Task ParticipantAddedAsync(Guid conversationId, Guid userId, CancellationToken cancellationToken) =>
        hub.Clients.User(userId.ToString()).AddedToConversation(conversationId);

    public async Task ParticipantRemovedAsync(Guid conversationId, Guid userId, CancellationToken cancellationToken)
    {
        foreach (var connectionId in connections.For(userId.ToString()))
            await hub.Groups.RemoveFromGroupAsync(connectionId, ChatHub.GroupName(conversationId), cancellationToken);

        await hub.Clients.User(userId.ToString()).RemovedFromConversation(conversationId);
    }
}
