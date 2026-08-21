namespace TransactionOrchestration.Infrastructure.Persistence.Outbox;

/// <summary>
/// A domain event captured for delivery, written in the same database transaction as the
/// state change that produced it.
/// </summary>
/// <remarks>
/// <para>
/// This lives in Infrastructure, not Domain. An outbox is a reliability mechanism for
/// getting a message out of a database and onto a wire; the domain has no opinion about
/// it and would be worse for having one.
/// </para>
/// <para>
/// The atomicity guarantee is the whole point. Because these rows are inserted through
/// the same <c>DbContext</c> and the same <c>SaveChangesAsync</c> as the transaction row
/// they describe, either both exist or neither does. Phase 9 adds the interceptor that
/// drains <c>AggregateRoot.DomainEvents</c> into this table, and the test that proves a
/// failure after enqueue but before commit leaves nothing behind.
/// </para>
/// </remarks>
public sealed class OutboxMessage
{
    private OutboxMessage()
    {
        EventType = null!;
        Payload = null!;
        CorrelationId = null!;
    }

    public OutboxMessage(
        Guid eventId,
        string eventType,
        string payload,
        string correlationId,
        DateTimeOffset occurredAt)
    {
        EventId = eventId;
        EventType = eventType;
        Payload = payload;
        CorrelationId = correlationId;
        OccurredAt = occurredAt;
    }

    /// <summary>
    /// Surrogate key. A <c>bigint</c> identity, for the same reasons as
    /// <c>TransactionAuditEntry.Id</c>: append-only, never exposed, and the dispatcher
    /// wants a cheap total order to read in.
    /// </summary>
    public long Id { get; private set; }

    /// <summary>
    /// The domain event's own identifier, carried through so a consumer can deduplicate.
    /// </summary>
    /// <remarks>
    /// An outbox gives at-least-once delivery, never exactly-once: the dispatcher can
    /// publish successfully and then fail before marking the row processed, and the only
    /// safe response is to publish again. Consumers therefore need a stable key to
    /// recognise a repeat, and this is it. Unique-indexed so that a bug in the drain
    /// cannot enqueue the same event twice on our side.
    /// </remarks>
    public Guid EventId { get; private set; }

    /// <summary>Stable wire identifier, e.g. <c>transaction.succeeded.v1</c>.</summary>
    public string EventType { get; private set; }

    /// <summary>Serialised event body, stored as <c>jsonb</c>.</summary>
    public string Payload { get; private set; }

    /// <summary>
    /// Correlation id of the request that produced the event, so the eventual publish
    /// can be tied back to the inbound call that caused it.
    /// </summary>
    public string CorrelationId { get; private set; }

    public DateTimeOffset OccurredAt { get; private set; }

    /// <summary>Null until successfully published. The dispatcher's work queue is exactly the null set.</summary>
    public DateTimeOffset? ProcessedAt { get; private set; }

    public int AttemptCount { get; private set; }

    /// <summary>Last failure, kept for diagnosis. Truncated on write; see the configuration.</summary>
    public string? LastError { get; private set; }

    public void MarkProcessed(DateTimeOffset processedAt)
    {
        ProcessedAt = processedAt;
        LastError = null;
    }

    public void RecordFailure(string error)
    {
        AttemptCount++;
        LastError = error;
    }
}
