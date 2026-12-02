using Freeqy.Application.Features.Notifications;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Freeqy.Api.Hubs;

/// <summary>What the server calls on connected clients.</summary>
public interface INotificationsClient
{
    /// <summary>A new notification, or an updated one (same id) when another message arrives in a conversation.</summary>
    Task NotificationReceived(NotificationResponse notification);

    /// <summary>The user's unread count changed (new notification, read, or deleted, possibly on another device).</summary>
    Task UnreadCountChanged(int unreadCount);
}

/// <summary>
/// Realtime notifications at <c>/hubs/notifications</c>. Push only: clients just listen, and every event goes to the
/// signed-in user's own connections (<c>Clients.User</c>, keyed by the <c>sub</c> claim).
/// </summary>
[Authorize]
public sealed class NotificationsHub : Hub<INotificationsClient>;

public sealed class SignalRNotificationPusher(IHubContext<NotificationsHub, INotificationsClient> hub) : INotificationPusher
{
    public Task NotificationReceivedAsync(Guid userId, NotificationResponse notification, CancellationToken cancellationToken) =>
        hub.Clients.User(userId.ToString()).NotificationReceived(notification);

    public Task UnreadCountChangedAsync(Guid userId, int unreadCount, CancellationToken cancellationToken) =>
        hub.Clients.User(userId.ToString()).UnreadCountChanged(unreadCount);
}
