namespace TransactionOrchestration.Domain.Common;

/// <summary>
/// Something that happened to an aggregate and that the outside world may care about.
/// </summary>
/// <remarks>
/// Domain events are raised inside the domain method that causes them, so they are
/// produced by the same call that mutates state and writes the audit entry. Phase 9
/// turns each one into an <c>OutboxMessages</c> row written in the same database
/// transaction as the state change it describes — which is only sound because the
/// event cannot be raised separately from the change.
/// <para>
/// <see cref="EventType"/> is a stable string rather than a CLR type name. Consumers
/// outside this service must not be coupled to our assembly layout, and a rename
/// refactor must not silently change the contract on the wire.
/// </para>
/// </remarks>
public interface IDomainEvent
{
    Guid EventId { get; }

    /// <summary>Stable wire identifier, e.g. <c>transaction.succeeded.v1</c>.</summary>
    string EventType { get; }

    DateTimeOffset OccurredAt { get; }

    /// <summary>Correlation identifier of the request that caused this event.</summary>
    string CorrelationId { get; }
}
