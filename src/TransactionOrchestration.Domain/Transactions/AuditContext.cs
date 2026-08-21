using System.Collections.ObjectModel;
using TransactionOrchestration.Domain.Exceptions;

namespace TransactionOrchestration.Domain.Transactions;

/// <summary>
/// Who caused a state change, through which channel, under which correlation id, and
/// when. Every transition method takes one; there is no overload that omits it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why the caller supplies the timestamp.</b> The domain does not read the clock.
/// A single logical operation — initiating a reversal, say — changes two aggregates and
/// writes two audit entries, and those entries should carry the same instant. If each
/// entity called <c>TimeProvider.GetUtcNow()</c> for itself, the audit trail would show
/// them microseconds apart with an arbitrary ordering, which is exactly the kind of
/// detail that turns into a question during an audit. The Application layer reads the
/// clock once and passes the reading down.
/// </para>
/// <para>
/// It also makes the domain deterministic under test without a clock abstraction
/// reaching into the innermost layer.
/// </para>
/// <para>
/// <see cref="Metadata"/> is <c>IReadOnlyDictionary&lt;string, string&gt;</c> rather
/// than a JSON type so the domain keeps its zero dependencies; the persistence layer
/// serialises it into the <c>jsonb</c> column.
/// </para>
/// </remarks>
public sealed record AuditContext
{
    private AuditContext(
        string actor,
        Channel channel,
        string correlationId,
        DateTimeOffset occurredAt,
        string? reason,
        IReadOnlyDictionary<string, string> metadata)
    {
        Actor = actor;
        Channel = channel;
        CorrelationId = correlationId;
        OccurredAt = occurredAt;
        Reason = reason;
        Metadata = metadata;
    }

    /// <summary>
    /// Who acted. A channel user identity for request-driven changes, or a named
    /// system component such as <c>reconciliation-sweep</c> for worker-driven ones.
    /// Never empty — "something changed this and we do not know what" is not an
    /// acceptable audit entry.
    /// </summary>
    public string Actor { get; }

    /// <summary>
    /// The channel that caused <i>this transition</i>, which is not necessarily the
    /// channel the transaction was created through. A mobile-banking payment reconciled
    /// by the worker carries <see cref="Channel.MobileBanking"/> on the transaction and
    /// <see cref="Channel.Internal"/> on the reconciliation audit entry.
    /// </summary>
    public Channel Channel { get; }

    public string CorrelationId { get; }

    public DateTimeOffset OccurredAt { get; }

    /// <summary>Free-text explanation, e.g. a downstream decline reason.</summary>
    public string? Reason { get; }

    public IReadOnlyDictionary<string, string> Metadata { get; }

    public static AuditContext Create(
        string actor,
        Channel channel,
        string correlationId,
        DateTimeOffset occurredAt,
        string? reason = null,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        if (string.IsNullOrWhiteSpace(actor))
        {
            throw new DomainValidationException("An audit entry must record an actor.")
            {
                PropertyName = nameof(Actor),
            };
        }

        if (string.IsNullOrWhiteSpace(correlationId))
        {
            throw new DomainValidationException("An audit entry must record a correlation id.")
            {
                PropertyName = nameof(CorrelationId),
            };
        }

        if (occurredAt == default)
        {
            throw new DomainValidationException("An audit entry must record when it occurred.")
            {
                PropertyName = nameof(OccurredAt),
            };
        }

        return new AuditContext(
            actor.Trim(),
            channel,
            correlationId.Trim(),
            occurredAt.ToUniversalTime(),
            string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
            metadata ?? ReadOnlyDictionary<string, string>.Empty);
    }
}
