namespace TransactionOrchestration.Domain.Transactions;

/// <summary>
/// One immutable record of one state change.
/// </summary>
/// <remarks>
/// <para>
/// Append-only. There is no setter, no mutating method, and no public constructor —
/// the only way one comes into existence is
/// <see cref="Transaction"/>'s private transition method, which creates it in the same
/// call that changes the status. That is the structural half of the guarantee.
/// </para>
/// <para>
/// The other half is enforced by the database (phase 3): <c>UPDATE</c>, <c>DELETE</c>
/// and <c>TRUNCATE</c> are revoked from the application role, and a
/// <c>BEFORE UPDATE OR DELETE</c> trigger raises unconditionally so that a future
/// migration granting the privileges back still cannot rewrite history.
/// </para>
/// <para>
/// <see cref="FromStatus"/> is null for the entry that records the transaction's
/// creation. Creation is not a transition, but it is the first thing an auditor wants
/// to see, so it gets an entry too.
/// </para>
/// </remarks>
public sealed class TransactionAuditEntry
{
    internal TransactionAuditEntry(
        Guid transactionId,
        TransactionStatus? fromStatus,
        TransactionStatus toStatus,
        AuditContext context)
    {
        TransactionId = transactionId;
        FromStatus = fromStatus;
        ToStatus = toStatus;
        Actor = context.Actor;
        Channel = context.Channel;
        CorrelationId = context.CorrelationId;
        Reason = context.Reason;
        OccurredAt = context.OccurredAt;
        Metadata = context.Metadata;
    }

    /// <summary>Required by the ORM for materialisation. Not used by domain code.</summary>
    private TransactionAuditEntry()
    {
        Actor = null!;
        CorrelationId = null!;
        Metadata = null!;
    }

    /// <summary>
    /// Assigned by the database, not by this domain.
    /// </summary>
    /// <remarks>
    /// A <c>bigint</c> identity rather than a UUID, and the reasoning is the mirror image
    /// of <c>ITransactionIdGenerator</c>'s. Every state change writes one of these, so
    /// this table grows several times faster than Transactions — it is the largest table
    /// in the schema by some margin. A monotonically increasing key gives perfect insert
    /// locality at the right-hand edge of the index and costs eight bytes instead of
    /// sixteen, which at this volume is measured in gigabytes.
    /// <para>
    /// The enumeration concern that rules out sequential identifiers for transactions
    /// does not apply here: an audit entry id is never exposed through the API, never
    /// appears in a URL, and is never used to look a row up. The only access path is
    /// <c>WHERE "TransactionId" = ...</c>.
    /// </para>
    /// <para>
    /// Left at its default until the row is inserted. Nothing in the domain reads it.
    /// </para>
    /// </remarks>
    public long Id { get; private set; }

    public Guid TransactionId { get; }

    /// <summary>Null only for the entry recording creation.</summary>
    public TransactionStatus? FromStatus { get; }

    public TransactionStatus ToStatus { get; }

    public string Actor { get; }

    public Channel Channel { get; }

    public string CorrelationId { get; }

    public string? Reason { get; }

    public DateTimeOffset OccurredAt { get; }

    public IReadOnlyDictionary<string, string> Metadata { get; }
}
