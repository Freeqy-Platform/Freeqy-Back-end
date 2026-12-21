using Freeqy.Application.Abstractions.Data;
using Freeqy.Domain.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Notifications;

public sealed record NotificationActorResponse(Guid UserId, string UserName, string FirstName, string LastName, string? PhotoUrl);

/// <param name="Count">How many events it stands for (new messages in the conversation since it was created).</param>
/// <param name="OccurredAt">The latest event; lists are sorted by it. A NewMessage notification is pushed again with the same id when it changes.</param>
public sealed record NotificationResponse(
    Guid Id,
    NotificationType Type,
    string Title,
    string Body,
    NotificationActorResponse? Actor,
    Guid? TeamId,
    Guid? ProjectId,
    Guid? ConversationId,
    Guid? InvitationId,
    Guid? MeetingId,
    Guid? OpeningId,
    Guid? JoinRequestId,
    Guid? TaskId,
    Guid? MilestoneId,
    Guid? EndorsementId,
    Guid? ReportId,
    int Count,
    bool IsRead,
    DateTime CreatedAt,
    DateTime OccurredAt,
    DateTime? ReadAt);

public sealed record UnreadCountResponse(int Count);

/// <param name="CanBeDisabled">False for invitations, which need an answer.</param>
public sealed record NotificationPreferenceResponse(NotificationType Type, bool Enabled, bool CanBeDisabled);

/// <summary>
/// Pushes notification changes to the user's connected clients. Implemented with SignalR in the Api project.
/// Best effort: callers log failures, and clients can always reload through the API.
/// </summary>
public interface INotificationPusher
{
    Task NotificationReceivedAsync(Guid userId, NotificationResponse notification, CancellationToken cancellationToken);
    Task UnreadCountChangedAsync(Guid userId, int unreadCount, CancellationToken cancellationToken);
}

public sealed class NotificationOptions
{
    public const string SectionName = "Notifications";

    /// <summary>Read notifications are deleted this many days after being read.</summary>
    public int ReadRetentionDays { get; init; } = 30;

    /// <summary>Any notification is deleted this many days after being created.</summary>
    public int RetentionDays { get; init; } = 90;

    public bool CleanupEnabled { get; init; } = true;
    public int CleanupIntervalMinutes { get; init; } = 60;
}

internal static class NotificationQueries
{
    public static IQueryable<NotificationResponse> ToResponses(this IQueryable<Notification> notifications, IApplicationDbContext db) =>
        from n in notifications
        join u in db.Users on n.ActorId equals (Guid?)u.Id into actors
        from a in actors.DefaultIfEmpty()
        select new NotificationResponse(
            n.Id,
            n.Type,
            n.Title,
            n.Body,
            a == null ? null : new NotificationActorResponse(a.Id, a.UserName!, a.FirstName, a.LastName, a.PhotoUrl),
            n.TeamId,
            n.ProjectId,
            n.ConversationId,
            n.InvitationId,
            n.MeetingId,
            n.OpeningId,
            n.JoinRequestId,
            n.TaskId,
            n.MilestoneId,
            n.EndorsementId,
            n.ReportId,
            n.Count,
            n.ReadAt != null,
            n.CreatedAt,
            n.OccurredAt,
            n.ReadAt);

    public static Task<int> UnreadCountAsync(this IApplicationDbContext db, Guid userId, CancellationToken cancellationToken) =>
        db.Notifications.CountAsync(n => n.RecipientId == userId && n.ReadAt == null, cancellationToken);

    /// <summary>The users among <paramref name="userIds"/> who haven't turned <paramref name="type"/> off.</summary>
    public static async Task<List<Guid>> WantingAsync(
        this IApplicationDbContext db, IReadOnlyCollection<Guid> userIds, NotificationType type, CancellationToken cancellationToken)
    {
        if (userIds.Count == 0)
            return [];

        // Deleted accounts never get new notifications
        var active = await db.Users
            .Where(u => userIds.Contains(u.Id) && u.AccountDeletedAt == null)
            .Select(u => u.Id)
            .ToListAsync(cancellationToken);
        if (active.Count == 0 || !NotificationTypes.CanBeDisabled(type))
            return active;

        var off = await db.NotificationPreferences
            .Where(p => p.Type == type && !p.Enabled && active.Contains(p.UserId))
            .Select(p => p.UserId)
            .ToListAsync(cancellationToken);

        return active.Except(off).ToList();
    }
}

/// <summary>
/// Creates notifications, saves them and pushes them to the recipients. Nobody is notified about their own action,
/// and users who turned a type off don't get it. Saving errors are thrown (the event handlers log them);
/// push errors are only logged.
/// </summary>
public sealed class NotificationDispatcher(
    IApplicationDbContext db,
    INotificationPusher pusher,
    TimeProvider timeProvider,
    ILogger<NotificationDispatcher> logger)
{
    public async Task SendAsync(IEnumerable<Guid> recipients, NotificationContent content, CancellationToken cancellationToken)
    {
        var wanting = await db.WantingAsync(Recipients(recipients, content), content.Type, cancellationToken);
        if (wanting.Count == 0)
            return;

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var created = wanting.Select(userId => Notification.Create(userId, content, now)).ToList();
        db.Notifications.AddRange(created);
        await SaveAsync(created, cancellationToken);

        await PushAsync(created, cancellationToken);
    }

    /// <summary>
    /// Keeps one unread notification per recipient for <paramref name="conversationId"/>: updates it if there is one,
    /// otherwise creates it.
    /// </summary>
    public async Task SendForConversationAsync(
        Guid conversationId, IEnumerable<Guid> recipients, NotificationContent content, CancellationToken cancellationToken)
    {
        var wanting = await db.WantingAsync(Recipients(recipients, content), content.Type, cancellationToken);
        if (wanting.Count == 0)
            return;

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var unread = await db.Notifications
            .Where(n => n.Type == content.Type && n.ConversationId == conversationId && n.ReadAt == null && wanting.Contains(n.RecipientId))
            .ToListAsync(cancellationToken);
        var byRecipient = unread.GroupBy(n => n.RecipientId).ToDictionary(g => g.Key, g => g.First());

        var changed = new List<Notification>();
        var created = new List<Notification>();
        foreach (var userId in wanting)
        {
            if (byRecipient.TryGetValue(userId, out var existing))
            {
                existing.Repeat(content, now);
                changed.Add(existing);
            }
            else
            {
                var notification = Notification.Create(userId, content, now);
                db.Notifications.Add(notification);
                created.Add(notification);
            }
        }

        await SaveAsync(created, cancellationToken);
        await PushAsync([.. changed, .. created], cancellationToken);
    }

    /// <summary>Tells the user's clients their new unread count (after reading or deleting).</summary>
    public async Task PushUnreadCountAsync(Guid userId, CancellationToken cancellationToken)
    {
        try
        {
            await pusher.UnreadCountChangedAsync(userId, await db.UnreadCountAsync(userId, cancellationToken), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Pushing the unread notification count failed for {UserId}", userId);
        }
    }

    private static List<Guid> Recipients(IEnumerable<Guid> recipients, NotificationContent content) =>
        recipients.Where(id => id != content.ActorId).Distinct().ToList();

    private async Task SaveAsync(IReadOnlyCollection<Notification> created, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            // The DbContext is shared with the request and the other event handlers: don't leave unsaved rows behind
            foreach (var notification in created)
                db.Notifications.Remove(notification);
            throw;
        }
    }

    private async Task PushAsync(IReadOnlyCollection<Notification> notifications, CancellationToken cancellationToken)
    {
        try
        {
            var ids = notifications.Select(n => n.Id).ToList();
            var recipients = notifications.Select(n => n.RecipientId).Distinct().ToList();

            var responses = await db.Notifications.Where(n => ids.Contains(n.Id)).ToResponses(db).ToListAsync(cancellationToken);
            var unread = await db.Notifications
                .Where(n => recipients.Contains(n.RecipientId) && n.ReadAt == null)
                .GroupBy(n => n.RecipientId)
                .Select(g => new { UserId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.UserId, x => x.Count, cancellationToken);

            foreach (var response in responses)
            {
                var userId = notifications.First(n => n.Id == response.Id).RecipientId;
                await pusher.NotificationReceivedAsync(userId, response, cancellationToken);
                await pusher.UnreadCountChangedAsync(userId, unread.GetValueOrDefault(userId), cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Pushing {Count} notifications failed", notifications.Count);
        }
    }
}
