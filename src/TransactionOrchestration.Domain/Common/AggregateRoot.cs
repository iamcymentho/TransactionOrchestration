namespace TransactionOrchestration.Domain.Common;

/// <summary>
/// Base for aggregate roots. Collects domain events raised during a unit of work so
/// that the persistence layer can drain them into the outbox at save time.
/// </summary>
public abstract class AggregateRoot
{
    private readonly List<IDomainEvent> _domainEvents = [];

    public Guid Id { get; protected set; }

    /// <summary>
    /// Events raised since this aggregate was loaded or created. The only way to add one
    /// is <see cref="RaiseDomainEvent"/>, which is protected, so an event cannot be
    /// attached from outside the aggregate.
    /// </summary>
    /// <remarks>
    /// Returns a wrapper rather than the backing list. An <see cref="IReadOnlyList{T}"/>
    /// that is really a <c>List&lt;T&gt;</c> can be cast back to
    /// <c>ICollection&lt;T&gt;</c> and written to; here that would mean forging an
    /// integration event that no state change produced.
    /// </remarks>
    public IReadOnlyList<IDomainEvent> DomainEvents => _domainEvents.AsReadOnly();

    protected void RaiseDomainEvent(IDomainEvent domainEvent)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        _domainEvents.Add(domainEvent);
    }

    /// <summary>
    /// Called by the persistence layer once the events have been written to the
    /// outbox, so that a second save does not duplicate them.
    /// </summary>
    public void ClearDomainEvents() => _domainEvents.Clear();
}
