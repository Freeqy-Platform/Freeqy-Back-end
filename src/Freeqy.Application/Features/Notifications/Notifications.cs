using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Freeqy.Application.Features.Notifications;

// ---------- List mine ----------

/// <summary>The caller's notifications, latest first.</summary>
public sealed record ListNotificationsQuery(bool UnreadOnly = false, int Page = 1, int PageSize = Paging.DefaultPageSize)
    : IQuery<PagedResponse<NotificationResponse>>;

internal sealed class ListNotificationsQueryValidator : AbstractValidator<ListNotificationsQuery>
{
    public ListNotificationsQueryValidator() => this.ValidPaging(x => x.Page, x => x.PageSize);
}

public sealed class ListNotificationsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<ListNotificationsQuery, PagedResponse<NotificationResponse>>
{
    public async ValueTask<Result<PagedResponse<NotificationResponse>>> Handle(ListNotificationsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var mine = db.Notifications.Where(n => n.RecipientId == userId);
        if (query.UnreadOnly)
            mine = mine.Where(n => n.ReadAt == null);

        return await mine
            .OrderByDescending(n => n.OccurredAt)
            .ThenByDescending(n => n.Id)
            .ToResponses(db)
            .ToPagedAsync(query.Page, query.PageSize, cancellationToken);
    }
}

// ---------- Unread count ----------

public sealed record GetUnreadNotificationCountQuery : IQuery<UnreadCountResponse>;

public sealed class GetUnreadNotificationCountQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<GetUnreadNotificationCountQuery, UnreadCountResponse>
{
    public async ValueTask<Result<UnreadCountResponse>> Handle(GetUnreadNotificationCountQuery query, CancellationToken cancellationToken) =>
        new UnreadCountResponse(await db.UnreadCountAsync(currentUser.Id!.Value, cancellationToken));
}

// ---------- Mark as read ----------

/// <summary>Someone else's notification is "not found". Reading a read notification again does nothing.</summary>
public sealed record MarkNotificationReadCommand(Guid NotificationId) : ICommand;

public sealed class MarkNotificationReadCommandHandler(
    IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider, NotificationDispatcher dispatcher)
    : ICommandHandler<MarkNotificationReadCommand>
{
    public async ValueTask<Result> Handle(MarkNotificationReadCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var notification = await db.Notifications
            .FirstOrDefaultAsync(n => n.Id == command.NotificationId && n.RecipientId == userId, cancellationToken);
        if (notification is null)
            return NotificationErrors.NotFound;

        if (notification.MarkRead(timeProvider.GetUtcNow().UtcDateTime))
        {
            await db.SaveChangesAsync(cancellationToken);
            await dispatcher.PushUnreadCountAsync(userId, cancellationToken);
        }

        return Result.Success();
    }
}

public sealed record MarkAllNotificationsReadCommand : ICommand;

public sealed class MarkAllNotificationsReadCommandHandler(
    IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider, NotificationDispatcher dispatcher)
    : ICommandHandler<MarkAllNotificationsReadCommand>
{
    public async ValueTask<Result> Handle(MarkAllNotificationsReadCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var updated = await db.Notifications
            .Where(n => n.RecipientId == userId && n.ReadAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, now), cancellationToken);

        if (updated > 0)
            await dispatcher.PushUnreadCountAsync(userId, cancellationToken);

        return Result.Success();
    }
}

// ---------- Delete ----------

public sealed record DeleteNotificationCommand(Guid NotificationId) : ICommand;

public sealed class DeleteNotificationCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, NotificationDispatcher dispatcher)
    : ICommandHandler<DeleteNotificationCommand>
{
    public async ValueTask<Result> Handle(DeleteNotificationCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var notification = await db.Notifications
            .FirstOrDefaultAsync(n => n.Id == command.NotificationId && n.RecipientId == userId, cancellationToken);
        if (notification is null)
            return NotificationErrors.NotFound;

        db.Notifications.Remove(notification);
        await db.SaveChangesAsync(cancellationToken);

        if (!notification.IsRead)
            await dispatcher.PushUnreadCountAsync(userId, cancellationToken);

        return Result.Success();
    }
}

/// <summary>Deletes the caller's read notifications, or all of them with <paramref name="All"/>.</summary>
public sealed record DeleteNotificationsCommand(bool All = false) : ICommand;

public sealed class DeleteNotificationsCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, NotificationDispatcher dispatcher)
    : ICommandHandler<DeleteNotificationsCommand>
{
    public async ValueTask<Result> Handle(DeleteNotificationsCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var mine = db.Notifications.Where(n => n.RecipientId == userId);
        if (!command.All)
            mine = mine.Where(n => n.ReadAt != null);

        var deleted = await mine.ExecuteDeleteAsync(cancellationToken);
        if (command.All && deleted > 0)
            await dispatcher.PushUnreadCountAsync(userId, cancellationToken);

        return Result.Success();
    }
}

// ---------- Preferences ----------

/// <summary>Every type with whether the caller gets it. Types are on unless turned off.</summary>
public sealed record GetNotificationPreferencesQuery : IQuery<IReadOnlyList<NotificationPreferenceResponse>>;

public sealed class GetNotificationPreferencesQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<GetNotificationPreferencesQuery, IReadOnlyList<NotificationPreferenceResponse>>
{
    public async ValueTask<Result<IReadOnlyList<NotificationPreferenceResponse>>> Handle(
        GetNotificationPreferencesQuery query, CancellationToken cancellationToken) =>
        Result.Success(await db.PreferencesAsync(currentUser.Id!.Value, cancellationToken));
}

public sealed record NotificationPreferenceChange(NotificationType Type, bool Enabled);

/// <summary>
/// Turns the listed types on or off; types not listed keep their setting. Turning off an invitation type is
/// forbidden (403), and nothing is saved then.
/// </summary>
public sealed record UpdateNotificationPreferencesCommand(IReadOnlyList<NotificationPreferenceChange> Preferences)
    : ICommand<IReadOnlyList<NotificationPreferenceResponse>>;

internal sealed class UpdateNotificationPreferencesCommandValidator : AbstractValidator<UpdateNotificationPreferencesCommand>
{
    public UpdateNotificationPreferencesCommandValidator()
    {
        RuleFor(x => x.Preferences).NotEmpty()
            .Must(p => p.Select(c => c.Type).Distinct().Count() == p.Count).WithMessage("Each type can appear only once.");
        RuleForEach(x => x.Preferences).ChildRules(c => c.RuleFor(x => x.Type).IsInEnum());
    }
}

public sealed class UpdateNotificationPreferencesCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<UpdateNotificationPreferencesCommand, IReadOnlyList<NotificationPreferenceResponse>>
{
    public async ValueTask<Result<IReadOnlyList<NotificationPreferenceResponse>>> Handle(
        UpdateNotificationPreferencesCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var existing = await db.NotificationPreferences.Where(p => p.UserId == userId).ToDictionaryAsync(p => p.Type, cancellationToken);

        foreach (var change in command.Preferences)
        {
            if (existing.TryGetValue(change.Type, out var preference))
            {
                var set = preference.Set(change.Enabled);
                if (set.IsFailure)
                    return set.Error;
                continue;
            }

            var created = NotificationPreference.Create(userId, change.Type, change.Enabled);
            if (created.IsFailure)
                return created.Error;
            db.NotificationPreferences.Add(created.Value);
        }

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success(await db.PreferencesAsync(userId, cancellationToken));
    }
}

internal static class NotificationPreferenceQueries
{
    public static async Task<IReadOnlyList<NotificationPreferenceResponse>> PreferencesAsync(
        this IApplicationDbContext db, Guid userId, CancellationToken cancellationToken)
    {
        var saved = await db.NotificationPreferences
            .Where(p => p.UserId == userId)
            .ToDictionaryAsync(p => p.Type, p => p.Enabled, cancellationToken);

        return NotificationTypes.All
            .Select(t => new NotificationPreferenceResponse(t, saved.GetValueOrDefault(t, true), NotificationTypes.CanBeDisabled(t)))
            .ToList();
    }
}

// ---------- Cleanup ----------

/// <summary>
/// Deletes read notifications older than <see cref="NotificationOptions.ReadRetentionDays"/> (since being read) and any
/// notification older than <see cref="NotificationOptions.RetentionDays"/>. Run by a background job. Returns the count.
/// </summary>
public sealed record DeleteExpiredNotificationsCommand : ICommand<int>;

public sealed class DeleteExpiredNotificationsCommandHandler(
    IApplicationDbContext db, TimeProvider timeProvider, IOptions<NotificationOptions> options)
    : ICommandHandler<DeleteExpiredNotificationsCommand, int>
{
    public async ValueTask<Result<int>> Handle(DeleteExpiredNotificationsCommand command, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var readBefore = now.AddDays(-options.Value.ReadRetentionDays);
        var createdBefore = now.AddDays(-options.Value.RetentionDays);

        return await db.Notifications
            .Where(n => n.ReadAt < readBefore || n.CreatedAt < createdBefore)
            .ExecuteDeleteAsync(cancellationToken);
    }
}
