using TransactionOrchestration.Domain.Transactions;
using TransactionOrchestration.Domain.ValueObjects;

namespace TransactionOrchestration.Application.Abstractions;

/// <summary>
/// Access to transaction aggregates.
/// </summary>
/// <remarks>
/// Deliberately narrow. There is no <c>Update</c> and no <c>Delete</c>: a transaction is
/// changed by calling a method on the aggregate, and the unit of work notices. A
/// financial record is never deleted at all.
/// <para>
/// Persisting is <see cref="IUnitOfWork"/>'s job, not this interface's, because a single
/// request routinely changes more than one aggregate — a reversal touches two — and those
/// changes must commit together or not at all.
/// </para>
/// </remarks>
public interface ITransactionRepository
{
    /// <summary>Registers a new transaction. Nothing is written until the unit of work saves.</summary>
    void Add(Transaction transaction);

    Task<Transaction?> FindByIdAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Loads a transaction together with its audit trail. Separate from
    /// <see cref="FindByIdAsync"/> because the trail is unbounded in principle and most
    /// callers do not want it.
    /// </summary>
    Task<Transaction?> FindByIdWithAuditTrailAsync(Guid id, CancellationToken cancellationToken);

    Task<bool> ReferenceExistsAsync(
        CustomerId customerId,
        TransactionReference reference,
        CancellationToken cancellationToken);
}
