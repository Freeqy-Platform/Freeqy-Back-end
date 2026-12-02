using Microsoft.AspNetCore.SignalR;
using System.Collections.Concurrent;

namespace Freeqy_APIs.Hubs;

/// <summary>
/// SignalR hub for real-time chat functionality.
/// Supports: messaging, typing indicators, and online presence.
/// Clients connect with a JWT, passed as the <c>access_token</c> query string for WebSockets.
/// Typing and presence events only reach users who share a conversation with the sender.
/// </summary>
/// <remarks>
/// Presence is tracked in process memory, so it is only accurate on a single API instance.
/// Scaling out needs a shared store (e.g. Redis backplane + Redis presence).
/// </remarks>
[Authorize]
public class ChatHub(ApplicationDbContext dbContext) : Hub<IChatClient>
{
    // Thread-safe tracker for online users (userId → set of connectionIds)
    private static readonly ConcurrentDictionary<string, HashSet<string>> OnlineUsers = new();

    private readonly ApplicationDbContext _dbContext = dbContext;

    public override async Task OnConnectedAsync()
    {
        var userId = Context.UserIdentifier;
        if (userId is null) return;

        var cameOnline = false;
        OnlineUsers.AddOrUpdate(
            userId,
            _ =>
            {
                cameOnline = true;
                return [Context.ConnectionId];
            },
            (_, connections) =>
            {
                lock (connections) { connections.Add(Context.ConnectionId); }
                return connections;
            });

        if (cameOnline)
        {
            var contacts = await GetContactIdsAsync(userId);
            if (contacts.Count > 0)
                await Clients.Users(contacts).UserOnline(userId);
        }

        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var userId = Context.UserIdentifier;
        if (userId is not null && OnlineUsers.TryGetValue(userId, out var connections))
        {
            bool wentOffline;
            lock (connections)
            {
                connections.Remove(Context.ConnectionId);
                wentOffline = connections.Count == 0;
            }

            if (wentOffline)
            {
                OnlineUsers.TryRemove(userId, out _);

                var contacts = await GetContactIdsAsync(userId);
                if (contacts.Count > 0)
                    await Clients.Users(contacts).UserOffline(userId);
            }
        }

        await base.OnDisconnectedAsync(exception);
    }

    /// <summary>
    /// Client calls this to indicate they are typing in a conversation.
    /// Ignored unless the caller is a participant of that conversation.
    /// </summary>
    public async Task StartTyping(string conversationId)
    {
        var userId = Context.UserIdentifier;
        if (userId is null) return;

        var others = await GetOtherParticipantIdsAsync(conversationId, userId);
        if (others is null || others.Count == 0) return;

        await Clients.Users(others).UserTyping(conversationId, userId, Context.User?.Identity?.Name ?? "");
    }

    /// <summary>
    /// Client calls this to indicate they stopped typing.
    /// </summary>
    public async Task StopTyping(string conversationId)
    {
        var userId = Context.UserIdentifier;
        if (userId is null) return;

        var others = await GetOtherParticipantIdsAsync(conversationId, userId);
        if (others is null || others.Count == 0) return;

        await Clients.Users(others).UserStoppedTyping(conversationId, userId);
    }

    /// <summary>
    /// Returns which of the caller's contacts (users sharing a conversation with them) are online.
    /// </summary>
    public async Task<List<string>> GetOnlineUsers()
    {
        var userId = Context.UserIdentifier;
        if (userId is null) return [];

        var contacts = await GetContactIdsAsync(userId);
        return contacts.Where(OnlineUsers.ContainsKey).ToList();
    }

    /// <summary>
    /// Other participants of the conversation, or null when the caller is not a participant.
    /// </summary>
    private async Task<List<string>?> GetOtherParticipantIdsAsync(string conversationId, string userId)
    {
        var participantIds = await _dbContext.ConversationParticipants
            .AsNoTracking()
            .Where(cp => cp.ConversationId == conversationId)
            .Select(cp => cp.UserId)
            .ToListAsync();

        if (!participantIds.Contains(userId))
            return null;

        return participantIds.Where(id => id != userId).ToList();
    }

    /// <summary>
    /// Distinct users who share at least one conversation with the given user.
    /// </summary>
    private Task<List<string>> GetContactIdsAsync(string userId)
    {
        return _dbContext.ConversationParticipants
            .AsNoTracking()
            .Where(cp => cp.UserId == userId)
            .SelectMany(cp => cp.Conversation.Participants)
            .Where(p => p.UserId != userId)
            .Select(p => p.UserId)
            .Distinct()
            .ToListAsync();
    }
}
