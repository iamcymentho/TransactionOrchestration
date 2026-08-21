namespace TransactionOrchestration.Infrastructure.Persistence.Idempotency;

/// <summary>
/// A transport-level record of one <c>Idempotency-Key</c> against one endpoint.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is not the same mechanism as <c>Reference</c> uniqueness, and the two are
/// never conflated.</b> A duplicate <c>Reference</c> means a <i>different</i> transaction
/// is wearing a name that is already taken — a business conflict, answered with 409. An
/// <c>Idempotency-Key</c> replay means the <i>same</i> request arrived twice because a
/// client retried — answered by replaying the original response. Collapsing them would
/// return 409 to a client whose only mistake was a flaky network. See ADR-0004.
/// </para>
/// <para>
/// <b>Why a row is reserved before the work happens.</b> The obvious implementation —
/// middleware looks the key up, calls the handler, then stores the response — is not
/// atomic. Two concurrent requests carrying the same key both miss the lookup, both
/// execute, and both create. This row is therefore inserted as the <i>first statement of
/// the same database transaction as the work</i>, with the response columns still null,
/// and filled in before commit. The unique key then decides the race in the database
/// rather than in application code.
/// </para>
/// <para>
/// <b>Losing the race does not mean 409.</b> The loser takes a unique violation and must
/// re-read the winning row: if the winner has completed, its stored response is replayed;
/// only if the winner is still reserved is 409 correct. Without that re-read, a client
/// whose first request completed in the gap between our lookup and our insert gets a
/// conflict — which is precisely the failure this mechanism exists to prevent, merely
/// with a narrower window.
/// </para>
/// <para>
/// <b>Why reservations expire.</b> A reservation that rolls back with its transaction is
/// harmless. A reservation that <i>commits</i> and then has its process die during
/// settlement is not: the key would be poisoned forever, and every retry would see a
/// reserved row that will never complete. <see cref="ReservedUntil"/> bounds that.
/// </para>
/// </remarks>
public sealed class IdempotencyRecord
{
    private IdempotencyRecord()
    {
        Key = null!;
        Endpoint = null!;
        RequestHash = null!;
    }

    public IdempotencyRecord(
        string key,
        string endpoint,
        string requestHash,
        DateTimeOffset createdAt,
        DateTimeOffset reservedUntil,
        DateTimeOffset expiresAt)
    {
        Key = key;
        Endpoint = endpoint;
        RequestHash = requestHash;
        CreatedAt = createdAt;
        ReservedUntil = reservedUntil;
        ExpiresAt = expiresAt;
    }

    /// <summary>The client's <c>Idempotency-Key</c> header value. Half of the primary key.</summary>
    public string Key { get; private set; }

    /// <summary>
    /// Which endpoint the key was used against, so the same key on two different
    /// endpoints does not collide. The other half of the primary key.
    /// </summary>
    public string Endpoint { get; private set; }

    /// <summary>
    /// Hash of the request that first claimed this key.
    /// </summary>
    /// <remarks>
    /// Covers method, route template, <b>route values</b> and body — not the body alone.
    /// <c>POST /v1/transactions/{id}/reverse</c> carries no meaningful body, so hashing
    /// only the body would make every reverse request hash identically: one key reused
    /// against two different transaction ids would replay the first one's response and
    /// report a reversal that never happened.
    /// </remarks>
    public string RequestHash { get; private set; }

    /// <summary>Null while the request is still in flight.</summary>
    public int? ResponseStatusCode { get; private set; }

    /// <summary>Null while the request is still in flight.</summary>
    public string? ResponseBody { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>
    /// After this instant an unfinished reservation may be reclaimed by a new attempt.
    /// </summary>
    public DateTimeOffset ReservedUntil { get; private set; }

    /// <summary>
    /// After this instant the whole record may be swept, and the key is treated as new.
    /// </summary>
    public DateTimeOffset ExpiresAt { get; private set; }

    /// <summary>True once the original request finished and its response was captured.</summary>
    public bool IsCompleted => ResponseStatusCode is not null;

    /// <summary>True when the request that claimed this key never finished and its lease has lapsed.</summary>
    public bool IsReservationExpired(DateTimeOffset now) => !IsCompleted && now >= ReservedUntil;

    public void Complete(int responseStatusCode, string? responseBody)
    {
        ResponseStatusCode = responseStatusCode;
        ResponseBody = responseBody;
    }

    /// <summary>
    /// Takes over an abandoned reservation for a fresh attempt, replacing the hash and
    /// extending the lease.
    /// </summary>
    public void Reclaim(string requestHash, DateTimeOffset now, DateTimeOffset reservedUntil, DateTimeOffset expiresAt)
    {
        RequestHash = requestHash;
        ResponseStatusCode = null;
        ResponseBody = null;
        CreatedAt = now;
        ReservedUntil = reservedUntil;
        ExpiresAt = expiresAt;
    }
}
