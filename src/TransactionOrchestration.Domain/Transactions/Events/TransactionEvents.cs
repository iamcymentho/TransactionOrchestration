using TransactionOrchestration.Domain.Common;
using TransactionOrchestration.Domain.ValueObjects;

namespace TransactionOrchestration.Domain.Transactions.Events;

/// <summary>
/// Shared shape for the integration events this domain publishes.
/// </summary>
/// <remarks>
/// <para>
/// Six concrete events rather than one generic <c>StatusChanged</c>, because a
/// consuming channel subscribes to what it cares about. A mobile app wants
/// <c>transaction.succeeded</c>; making it subscribe to every status change and filter
/// client-side moves our coupling into their codebase.
/// </para>
/// <para>
/// They are kept in one file on purpose: six records of four lines each spread over six
/// files is worse to review than one file you can read top to bottom.
/// </para>
/// </remarks>
public abstract record TransactionEvent : IDomainEvent
{
    protected TransactionEvent(Transaction transaction, AuditContext context)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(context);

        EventId = Guid.NewGuid();
        TransactionId = transaction.Id;
        TransactionType = transaction.Type;
        CustomerId = transaction.CustomerId;
        Reference = transaction.Reference;
        Amount = transaction.Amount;
        Channel = transaction.Channel;
        Status = transaction.Status;
        OriginalTransactionId = transaction.OriginalTransactionId;
        CorrelationId = context.CorrelationId;
        OccurredAt = context.OccurredAt;
    }

    public Guid EventId { get; }

    public abstract string EventType { get; }

    public DateTimeOffset OccurredAt { get; }

    public string CorrelationId { get; }

    public Guid TransactionId { get; }

    public TransactionType TransactionType { get; }

    public CustomerId CustomerId { get; }

    public TransactionReference Reference { get; }

    public Money Amount { get; }

    public Channel Channel { get; }

    /// <summary>The status of the transaction <i>after</i> the change.</summary>
    public TransactionStatus Status { get; }

    public Guid? OriginalTransactionId { get; }
}

/// <summary>A transaction was accepted and persisted as Pending.</summary>
public sealed record TransactionInitiated(Transaction Transaction, AuditContext Context)
    : TransactionEvent(Transaction, Context)
{
    public override string EventType => "transaction.initiated.v1";
}

/// <summary>Settlement confirmed. For a reversal, the funds have been returned.</summary>
public sealed record TransactionSucceeded(Transaction Transaction, AuditContext Context)
    : TransactionEvent(Transaction, Context)
{
    public override string EventType => "transaction.succeeded.v1";
}

/// <summary>Settlement was refused. Terminal.</summary>
public sealed record TransactionFailed(Transaction Transaction, AuditContext Context)
    : TransactionEvent(Transaction, Context)
{
    public override string EventType => "transaction.failed.v1";
}

/// <summary>
/// Settlement gave no answer. Consumers must not treat this as either outcome — it is
/// published so that a channel can show "we are checking" rather than guessing.
/// </summary>
public sealed record TransactionOutcomeUncertain(Transaction Transaction, AuditContext Context)
    : TransactionEvent(Transaction, Context)
{
    public override string EventType => "transaction.outcome-uncertain.v1";
}

/// <summary>A reversal has been initiated against a payment. Carries the payment.</summary>
public sealed record ReversalInitiated(Transaction Transaction, AuditContext Context)
    : TransactionEvent(Transaction, Context)
{
    public override string EventType => "transaction.reversal-initiated.v1";
}

/// <summary>The reversal settled and the payment is now Reversed. Carries the payment.</summary>
public sealed record TransactionReversed(Transaction Transaction, AuditContext Context)
    : TransactionEvent(Transaction, Context)
{
    public override string EventType => "transaction.reversed.v1";
}

/// <summary>
/// The reversal did not go through and the payment stands. Carries the payment, which
/// is back in <see cref="TransactionStatus.Successful"/> and may be reversed again.
/// </summary>
/// <remarks>
/// This event exists because the payment's <c>ReversalPending -&gt; Successful</c> edge
/// needs one, and <see cref="TransactionSucceeded"/> would be a lie: it would tell a
/// channel that the payment just succeeded, when in fact it succeeded some time ago and
/// what actually happened is that an attempt to undo it failed. A consumer that showed
/// "payment successful" here would be showing the customer the wrong story.
/// </remarks>
public sealed record ReversalFailed(Transaction Transaction, AuditContext Context)
    : TransactionEvent(Transaction, Context)
{
    public override string EventType => "transaction.reversal-failed.v1";
}
