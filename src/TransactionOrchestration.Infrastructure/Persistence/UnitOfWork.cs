using Microsoft.EntityFrameworkCore;
using Npgsql;
using TransactionOrchestration.Application.Abstractions;
using TransactionOrchestration.Application.Exceptions;
using TransactionOrchestration.Domain.Transactions;

namespace TransactionOrchestration.Infrastructure.Persistence;

/// <summary>
/// Flushes changes and translates database constraint violations into the Application
/// exceptions that name them.
/// </summary>
/// <remarks>
/// <para>
/// The translation is the point. Uniqueness in this service is enforced by indexes, not by
/// application checks, precisely because a check-then-act is a race — so violations are a
/// normal, expected control-flow path rather than an infrastructure fault. Somewhere has
/// to turn a PostgreSQL <c>23505</c> and a constraint name into "this customer already used
/// that reference", and this is the last layer that knows what a constraint name is.
/// </para>
/// <para>
/// Constraint names are matched exactly. An unrecognised violation is rethrown untouched:
/// inventing a friendly message for a constraint nobody has thought about would hide a new
/// failure mode behind a familiar-looking error.
/// </para>
/// </remarks>
internal sealed class UnitOfWork : IUnitOfWork
{
    internal const string ReferenceUniqueIndex = "UX_Transactions_CustomerId_Reference";
    internal const string LiveReversalUniqueIndex = "UX_Transactions_OneLiveReversalPerOriginal";

    private readonly OrchestrationDbContext _context;

    public UnitOfWork(OrchestrationDbContext context) => _context = context;

    public async Task<int> SaveChangesAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (UniqueViolation(exception) is { } violation)
        {
            throw Translate(violation, exception);
        }
    }

    private static PostgresException? UniqueViolation(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } postgres
            ? postgres
            : null;

    private static Exception Translate(PostgresException violation, DbUpdateException exception) =>
        violation.ConstraintName switch
        {
            ReferenceUniqueIndex => ReferenceAlreadyExists(exception),
            LiveReversalUniqueIndex => ReversalAlreadyInProgress(exception),

            // Unknown constraint. Rethrowing preserves the original diagnostic rather than
            // dressing an unfamiliar failure up as one we understand.
            _ => exception,
        };

    private static ReferenceAlreadyExistsException ReferenceAlreadyExists(DbUpdateException exception)
    {
        var offending = exception.Entries
            .Select(entry => entry.Entity)
            .OfType<Transaction>()
            .FirstOrDefault();

        return ReferenceAlreadyExistsException.For(
            offending?.CustomerId.Value ?? "unknown",
            offending?.Reference.Value ?? "unknown",
            exception);
    }

    private static ReversalAlreadyInProgressException ReversalAlreadyInProgress(DbUpdateException exception)
    {
        var offending = exception.Entries
            .Select(entry => entry.Entity)
            .OfType<Transaction>()
            .FirstOrDefault(transaction => transaction.OriginalTransactionId is not null);

        return ReversalAlreadyInProgressException.For(
            offending?.OriginalTransactionId ?? Guid.Empty,
            exception);
    }
}
