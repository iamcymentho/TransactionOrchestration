namespace TransactionOrchestration.Application.Exceptions;

/// <summary>
/// Base for failures that are neither a domain rule nor an infrastructure fault: the
/// request was well-formed and the domain would have accepted it, but the state of the
/// system says no.
/// </summary>
public abstract class ApplicationLayerException : Exception
{
    protected ApplicationLayerException()
    {
    }

    protected ApplicationLayerException(string message)
        : base(message)
    {
    }

    protected ApplicationLayerException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// A customer already has a transaction under this reference. 409.
/// </summary>
/// <remarks>
/// Raised by the unit of work when PostgreSQL rejects the insert, not by a prior
/// existence check. A check-then-insert would be a race: two concurrent creates both see
/// no row, both proceed, and one of them still hits the index. The check exists only to
/// produce a nicer message in the uncontended case; this exception is what makes the
/// guarantee.
/// <para>
/// This is a <i>different</i> transaction wearing a name that is already taken. It is not
/// an <c>Idempotency-Key</c> replay, and answering it with a replay would be wrong.
/// </para>
/// </remarks>
public sealed class ReferenceAlreadyExistsException : ApplicationLayerException
{
    public ReferenceAlreadyExistsException()
    {
    }

    public ReferenceAlreadyExistsException(string message)
        : base(message)
    {
    }

    public ReferenceAlreadyExistsException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public string? CustomerId { get; init; }

    public string? Reference { get; init; }

    public static ReferenceAlreadyExistsException For(string customerId, string reference, Exception? cause = null)
    {
        var message = $"A transaction with reference '{reference}' already exists for this customer.";

        return cause is null
            ? new ReferenceAlreadyExistsException(message) { CustomerId = customerId, Reference = reference }
            : new ReferenceAlreadyExistsException(message, cause) { CustomerId = customerId, Reference = reference };
    }
}

/// <summary>No transaction with that identifier. 404.</summary>
public sealed class TransactionNotFoundException : ApplicationLayerException
{
    public TransactionNotFoundException()
    {
    }

    public TransactionNotFoundException(string message)
        : base(message)
    {
    }

    public TransactionNotFoundException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public Guid TransactionId { get; init; }

    public static TransactionNotFoundException For(Guid id) =>
        new($"Transaction '{id}' was not found.") { TransactionId = id };
}

/// <summary>
/// Another live reversal already exists for this transaction. 409.
/// </summary>
/// <remarks>
/// Raised when the filtered unique index rejects a second live reversal. Phase 6 uses it;
/// it is declared here so that the constraint-to-exception mapping in the unit of work has
/// one home.
/// </remarks>
public sealed class ReversalAlreadyInProgressException : ApplicationLayerException
{
    public ReversalAlreadyInProgressException()
    {
    }

    public ReversalAlreadyInProgressException(string message)
        : base(message)
    {
    }

    public ReversalAlreadyInProgressException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public Guid OriginalTransactionId { get; init; }

    public static ReversalAlreadyInProgressException For(Guid originalTransactionId, Exception? cause = null)
    {
        var message = $"A reversal is already in progress for transaction '{originalTransactionId}'.";

        return cause is null
            ? new ReversalAlreadyInProgressException(message) { OriginalTransactionId = originalTransactionId }
            : new ReversalAlreadyInProgressException(message, cause) { OriginalTransactionId = originalTransactionId };
    }
}
