using Freeqy.Domain.Common;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Freeqy.Infrastructure.Persistence;

/// <summary>
/// Fills CreatedAt / UpdatedAt and turns deletes of <see cref="ISoftDeletable"/> entities into updates.
/// </summary>
internal sealed class AuditingInterceptor(TimeProvider timeProvider) : SaveChangesInterceptor
{
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is not null)
            Apply(eventData.Context);

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        if (eventData.Context is not null)
            Apply(eventData.Context);

        return base.SavingChanges(eventData, result);
    }

    private void Apply(DbContext context)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;

        foreach (var entry in context.ChangeTracker.Entries<IAuditable>())
        {
            if (entry.State == EntityState.Added)
                entry.Entity.CreatedAt = now;
            else if (entry.State == EntityState.Modified)
                entry.Entity.UpdatedAt = now;
        }

        foreach (var entry in context.ChangeTracker.Entries<ISoftDeletable>().Where(e => e.State == EntityState.Deleted))
        {
            entry.State = EntityState.Modified;
            entry.Entity.DeletedAt = now;
        }
    }
}

/// <summary>
/// Publishes domain events after the transaction commits, so handlers (notifications, emails,
/// realtime pushes) never act on changes that were rolled back.
/// </summary>
internal sealed class DomainEventsInterceptor(IPublisher publisher) : SaveChangesInterceptor
{
    // Events of hard-deleted entities: they are detached once saved, so they are taken before saving
    private List<IDomainEvent> _ofDeleted = [];

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is not null)
        {
            var deleted = eventData.Context.ChangeTracker.Entries<IHasDomainEvents>()
                .Where(e => e.State == EntityState.Deleted && e.Entity.DomainEvents.Count > 0)
                .Select(e => e.Entity)
                .ToList();

            _ofDeleted.AddRange(deleted.SelectMany(e => e.DomainEvents));
            deleted.ForEach(e => e.ClearDomainEvents());
        }

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is not null)
        {
            var sources = eventData.Context.ChangeTracker.Entries<IHasDomainEvents>()
                .Select(e => e.Entity)
                .Where(e => e.DomainEvents.Count > 0)
                .ToList();

            List<IDomainEvent> events = [.. _ofDeleted, .. sources.SelectMany(e => e.DomainEvents)];
            _ofDeleted = [];
            sources.ForEach(e => e.ClearDomainEvents());

            foreach (var domainEvent in events)
                await publisher.Publish(domainEvent, cancellationToken);
        }

        return await base.SavedChangesAsync(eventData, result, cancellationToken);
    }

    // The deletion didn't happen, so its events must not go out
    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        _ofDeleted = [];
        return base.SaveChangesFailedAsync(eventData, cancellationToken);
    }
}
