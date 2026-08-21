namespace TransactionOrchestration.Application.Abstractions;

/// <summary>
/// Flushes pending aggregate changes to the database.
/// </summary>
/// <remarks>
/// <para>
/// This does not commit. When a request is running under the idempotency executor — which
/// every POST does — an explicit database transaction is already open, and this only
/// flushes into it. The commit happens once, after the response has been captured against
/// the idempotency record, so that the work and the record of the work land together or
/// not at all.
/// </para>
/// <para>
/// The implementation translates database constraint violations into the Application-level
/// exceptions that describe them, so that no layer above this one has to know what a
/// PostgreSQL error code is.
/// </para>
/// </remarks>
public interface IUnitOfWork
{
    Task<int> SaveChangesAsync(CancellationToken cancellationToken);
}
