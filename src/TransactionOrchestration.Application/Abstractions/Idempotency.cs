namespace TransactionOrchestration.Application.Abstractions;

/// <summary>
/// Size limits shared by the API (which validates inbound headers) and the persistence
/// layer (which sizes the columns).
/// </summary>
/// <remarks>
/// Declared here rather than on the persistence entity so that the API validates against
/// the contract, not against a storage detail it should not be reaching into.
/// </remarks>
public static class IdempotencyLimits
{
    public const int MaxKeyLength = 128;

    public const int MaxEndpointLength = 160;

    /// <summary>SHA-256 rendered as hex.</summary>
    public const int RequestHashLength = 64;
}

/// <summary>
/// Identifies one client request for idempotency purposes.
/// </summary>
/// <param name="Key">The <c>Idempotency-Key</c> header value.</param>
/// <param name="Endpoint">
/// Method and route template, e.g. <c>POST /v1/transactions</c>. Part of the primary key,
/// so the same key used against two different endpoints does not collide.
/// </param>
/// <param name="RequestHash">
/// SHA-256 of method, route template, route values and body.
/// <para>
/// <b>Route values are in the hash on purpose.</b> <c>POST /v1/transactions/{id}/reverse</c>
/// carries no meaningful body, so hashing the body alone would make every reverse request
/// hash identically — one key reused against two different transaction ids would replay
/// the first one's response and report a reversal that never happened.
/// </para>
/// </param>
public sealed record IdempotencyDescriptor(string Key, string Endpoint, string RequestHash);

/// <summary>What the idempotency executor did with a request.</summary>
public enum IdempotencyOutcome
{
    /// <summary>First time this key was seen. The work ran and its response was stored.</summary>
    Executed = 0,

    /// <summary>A completed request with this key and the same payload. The stored response is returned verbatim.</summary>
    Replayed = 1,

    /// <summary>
    /// This key is already bound to a different payload. The client has a bug — reusing a
    /// key across genuinely different requests — and we surface it rather than silently
    /// succeeding or silently executing the second one.
    /// </summary>
    RequestMismatch = 2,

    /// <summary>
    /// A request with this key is still running. Not an error the client caused; they
    /// should retry shortly.
    /// </summary>
    AlreadyInFlight = 3,
}

/// <summary>The result of an idempotent execution.</summary>
/// <param name="Outcome">Which of the four paths was taken.</param>
/// <param name="Response">The work's return value. Present only when <see cref="IdempotencyOutcome.Executed"/>.</param>
/// <param name="StatusCode">Status to return. For a replay this is the original request's status.</param>
/// <param name="ReplayedBody">The stored response body, verbatim. Present only for a replay.</param>
public sealed record IdempotentResult<TResponse>(
    IdempotencyOutcome Outcome,
    TResponse? Response,
    int StatusCode,
    string? ReplayedBody);

/// <summary>
/// Runs a piece of work at most once per <c>Idempotency-Key</c>, atomically with the
/// record that it ran.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is not middleware, and the distinction is the whole point.</b> The obvious
/// implementation — look the key up, call the handler, then store the response — is not
/// atomic. Two concurrent requests carrying the same key both miss the lookup, both
/// execute, and both create. The window is small and entirely real.
/// </para>
/// <para>
/// So the reservation is inserted as the first statement of the <i>same database
/// transaction as the work</i>, and completed with the response before that transaction
/// commits. The unique key decides the race inside PostgreSQL rather than inside our code.
/// </para>
/// <para>
/// <b>Losing the race is not automatically a conflict.</b> The loser takes a unique
/// violation, re-reads the winning row, and re-enters the same decision: if the winner has
/// already completed, its response is replayed. Only a winner still in flight produces
/// <see cref="IdempotencyOutcome.AlreadyInFlight"/>. Skipping that re-read would hand a
/// conflict to a client whose first request merely completed in the gap between our lookup
/// and our insert — which is the exact failure this mechanism exists to prevent.
/// </para>
/// <para>
/// If the work throws, nothing is committed, including the reservation. A failed attempt
/// therefore does not burn the key, and the client may retry it.
/// </para>
/// </remarks>
public interface IIdempotentRequestExecutor
{
    Task<IdempotentResult<TResponse>> ExecuteAsync<TResponse>(
        IdempotencyDescriptor descriptor,
        int successStatusCode,
        Func<CancellationToken, Task<TResponse>> work,
        CancellationToken cancellationToken);
}
