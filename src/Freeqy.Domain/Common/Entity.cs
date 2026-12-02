namespace Freeqy.Domain.Common;

/// <summary>
/// Something that happened in the domain. Raised by entities and published after SaveChanges succeeds.
/// </summary>
public interface IDomainEvent : Mediator.INotification;

/// <summary>
/// Timestamps filled in automatically by the persistence layer on insert and update.
/// </summary>
public interface IAuditable
{
    DateTime CreatedAt { get; set; }
    DateTime? UpdatedAt { get; set; }
}

/// <summary>
/// Entities that are hidden instead of deleted. A global query filter excludes them.
/// </summary>
public interface ISoftDeletable
{
    DateTime? DeletedAt { get; set; }
}

/// <summary>
/// Anything that can raise domain events (entities and the Identity user, which can't inherit Entity).
/// </summary>
public interface IHasDomainEvents
{
    IReadOnlyCollection<IDomainEvent> DomainEvents { get; }
    void ClearDomainEvents();
}

public abstract class Entity : IHasDomainEvents
{
    private readonly List<IDomainEvent> _domainEvents = [];

    public Guid Id { get; protected init; } = Guid.CreateVersion7();

    public IReadOnlyCollection<IDomainEvent> DomainEvents => _domainEvents.AsReadOnly();

    protected void Raise(IDomainEvent domainEvent) => _domainEvents.Add(domainEvent);

    public void ClearDomainEvents() => _domainEvents.Clear();
}
