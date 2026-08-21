using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using TransactionOrchestration.Application.Abstractions;
using TransactionOrchestration.Application.Configuration;

namespace TransactionOrchestration.Infrastructure.Persistence.Idempotency;

/// <summary>
/// Runs work at most once per <c>Idempotency-Key</c>, atomically with the record of it.
/// </summary>
/// <remarks>
/// The algorithm, in full, because the ordering is the entire mechanism:
/// <code>
/// look up (Key, Endpoint)
///   completed and live   -> hash matches ? replay stored response : 422
///   reserved and leased  -> 409, still in flight
///   reserved and lapsed  -> reclaim (below)
///   expired or missing   -> reserve (below)
///
/// reserve/reclaim:
///   BEGIN
///   INSERT (or UPDATE, when reclaiming) the record with no response yet
///     on unique violation or concurrency failure:
///        ROLLBACK, re-read the winner, and RE-ENTER the decision above
///   run the work            (still inside the same transaction)
///   UPDATE the record with the response and status
///   COMMIT
/// </code>
/// <para>
/// Two details are doing the real work.
/// </para>
/// <para>
/// <b>The reservation is inside the transaction.</b> Look up, call the handler, then store
/// the response — the shape middleware naturally takes — is not atomic: two concurrent
/// requests with the same key both miss the lookup, both execute, both create. Reserving
/// first, in the same transaction as the work, moves that decision into PostgreSQL.
/// </para>
/// <para>
/// <b>The loser re-reads instead of returning a conflict.</b> A client whose first request
/// completed in the gap between our lookup and our insert is a legitimate retry and
/// deserves its response replayed. Returning 409 to it would reproduce the very failure
/// this class exists to prevent, only with a narrower window.
/// </para>
/// </remarks>
internal sealed class IdempotentRequestExecutor : IIdempotentRequestExecutor
{
    private readonly OrchestrationDbContext _context;
    private readonly TimeProvider _clock;
    private readonly TransactionPolicyOptions _policy;
    private readonly JsonSerializerOptions _json;
    private readonly ILogger<IdempotentRequestExecutor> _logger;

    public IdempotentRequestExecutor(
        OrchestrationDbContext context,
        TimeProvider clock,
        IOptions<TransactionPolicyOptions> policy,
        IOptions<JsonSerializerOptions> json,
        ILogger<IdempotentRequestExecutor> logger)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(json);

        _context = context;
        _clock = clock;
        _policy = policy.Value;
        _json = json.Value;
        _logger = logger;
    }

    public async Task<IdempotentResult<TResponse>> ExecuteAsync<TResponse>(
        IdempotencyDescriptor descriptor,
        int successStatusCode,
        Func<CancellationToken, Task<TResponse>> work,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(work);

        var now = _clock.GetUtcNow();

        var existing = await FindAsync(descriptor, tracking: true, cancellationToken);

        if (Decide<TResponse>(existing, descriptor, now) is { } settled)
        {
            return settled;
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        var record = Reserve(existing, descriptor, now);

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (LostTheRace(exception))
        {
            // Two ways to lose, and they come from different paths:
            //   - a unique violation, when two first attempts both INSERT;
            //   - a concurrency failure, when two attempts both reclaim the same lapsed
            //     reservation, which is an UPDATE and so cannot violate the key.
            await transaction.RollbackAsync(cancellationToken);

            // Nothing of the caller's work is tracked yet — the handler has not run — so
            // clearing is safe here and leaves the context usable for the re-read.
            _context.ChangeTracker.Clear();

            _logger.IdempotencyRaceLost(descriptor.Endpoint);

            return await ResolveAgainstWinnerAsync<TResponse>(descriptor, cancellationToken);
        }

        var response = await work(cancellationToken);

        // Captured before the commit, so the stored response and the work it describes
        // become visible in the same instant. A response written afterwards could be lost
        // by a crash, leaving a completed transaction whose retry would execute again.
        record.Complete(successStatusCode, JsonSerializer.Serialize(response, _json));

        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new IdempotentResult<TResponse>(IdempotencyOutcome.Executed, response, successStatusCode, null);
    }

    /// <summary>
    /// Returns a settled outcome, or null meaning "proceed to reserve".
    /// </summary>
    private IdempotentResult<TResponse>? Decide<TResponse>(
        IdempotencyRecord? record,
        IdempotencyDescriptor descriptor,
        DateTimeOffset now)
    {
        if (record is null || now >= record.ExpiresAt)
        {
            // Missing, or retained past its usefulness. An expired key is a new key.
            //
            // Note what this does NOT mean: replaying a create whose retention has lapsed
            // is not the same as being allowed to create it again. The work will run, and
            // the (CustomerId, Reference) unique index will refuse it with a 409 — which
            // is correct, because it genuinely is a second attempt at a reference that is
            // now taken.
            return null;
        }

        if (!record.IsCompleted)
        {
            return record.IsReservationExpired(now)
                ? null
                : new IdempotentResult<TResponse>(
                    IdempotencyOutcome.AlreadyInFlight, default, (int)HttpStatusCode.Conflict, null);
        }

        if (!string.Equals(record.RequestHash, descriptor.RequestHash, StringComparison.Ordinal))
        {
            // Same key, different request. The client has a bug; surfacing it beats
            // silently executing the second request or silently replaying the first.
            // 422 follows draft-ietf-httpapi-idempotency-key-header.
            _logger.IdempotencyKeyReused(descriptor.Endpoint);

            return new IdempotentResult<TResponse>(
                IdempotencyOutcome.RequestMismatch, default, (int)HttpStatusCode.UnprocessableEntity, null);
        }

        return new IdempotentResult<TResponse>(
            IdempotencyOutcome.Replayed,
            default,
            record.ResponseStatusCode!.Value,
            record.ResponseBody);
    }

    private IdempotencyRecord Reserve(
        IdempotencyRecord? existing,
        IdempotencyDescriptor descriptor,
        DateTimeOffset now)
    {
        var reservedUntil = now + _policy.IdempotencyReservationLease;
        var expiresAt = now + _policy.IdempotencyRetention;

        if (existing is not null)
        {
            // Reclaiming an abandoned or expired record. Guarded by xmin: a second
            // reclaimer fails with a concurrency exception rather than both proceeding.
            existing.Reclaim(descriptor.RequestHash, now, reservedUntil, expiresAt);
            return existing;
        }

        var record = new IdempotencyRecord(
            descriptor.Key, descriptor.Endpoint, descriptor.RequestHash, now, reservedUntil, expiresAt);

        _context.IdempotencyKeys.Add(record);
        return record;
    }

    private async Task<IdempotentResult<TResponse>> ResolveAgainstWinnerAsync<TResponse>(
        IdempotencyDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        var winner = await FindAsync(descriptor, tracking: false, cancellationToken);

        return Decide<TResponse>(winner, descriptor, _clock.GetUtcNow())
               // The winner disappeared between our violation and our read — its own
               // transaction rolled back. Nothing is in flight and nothing is stored, so
               // there is no answer to give except "try again"; retrying here would risk
               // looping against a client that keeps failing.
               ?? new IdempotentResult<TResponse>(
                   IdempotencyOutcome.AlreadyInFlight, default, (int)HttpStatusCode.Conflict, null);
    }

    private Task<IdempotencyRecord?> FindAsync(
        IdempotencyDescriptor descriptor,
        bool tracking,
        CancellationToken cancellationToken)
    {
        var query = tracking
            ? _context.IdempotencyKeys
            : _context.IdempotencyKeys.AsNoTracking();

        return query.FirstOrDefaultAsync(
            record => record.Key == descriptor.Key && record.Endpoint == descriptor.Endpoint,
            cancellationToken);
    }

    private static bool LostTheRace(Exception exception) =>
        exception is DbUpdateConcurrencyException ||
        (exception is DbUpdateException update &&
         update.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation });
}

internal static partial class IdempotencyLog
{
    [LoggerMessage(
        EventId = 2000,
        Level = LogLevel.Information,
        Message = "Lost the idempotency reservation race on {Endpoint}; resolving against the winning request.")]
    public static partial void IdempotencyRaceLost(this ILogger logger, string endpoint);

    [LoggerMessage(
        EventId = 2001,
        Level = LogLevel.Warning,
        Message = "An Idempotency-Key on {Endpoint} was reused for a different request payload.")]
    public static partial void IdempotencyKeyReused(this ILogger logger, string endpoint);
}
