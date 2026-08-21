using Microsoft.EntityFrameworkCore;
using TransactionOrchestration.Application.Abstractions;
using TransactionOrchestration.Domain.Transactions;
using TransactionOrchestration.Domain.ValueObjects;

namespace TransactionOrchestration.Infrastructure.Persistence.Repositories;

internal sealed class TransactionRepository : ITransactionRepository
{
    private readonly OrchestrationDbContext _context;

    public TransactionRepository(OrchestrationDbContext context) => _context = context;

    public void Add(Transaction transaction) => _context.Transactions.Add(transaction);

    public Task<Transaction?> FindByIdAsync(Guid id, CancellationToken cancellationToken) =>
        _context.Transactions.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

    public Task<Transaction?> FindByIdWithAuditTrailAsync(Guid id, CancellationToken cancellationToken) =>
        _context.Transactions
            .Include(t => t.AuditEntries)
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

    /// <summary>
    /// Whether this customer already used this reference.
    /// </summary>
    /// <remarks>
    /// Advisory only. Nothing decides uniqueness on the strength of this answer: between
    /// the SELECT and the INSERT another request can create the row, so check-then-insert
    /// is a race by construction. The unique index is what enforces the rule; this exists
    /// for read paths that want to report the situation without attempting a write.
    /// </remarks>
    public Task<bool> ReferenceExistsAsync(
        CustomerId customerId,
        TransactionReference reference,
        CancellationToken cancellationToken) =>
        _context.Transactions.AnyAsync(
            t => t.CustomerId == customerId && t.Reference == reference,
            cancellationToken);
}
