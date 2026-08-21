namespace TransactionOrchestration.Application.Abstractions;

/// <summary>
/// Produces primary keys for transaction rows.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this is a port rather than <c>Guid.NewGuid()</c> at the call site.</b> The
/// choice of identifier is not a domain decision and not an arbitrary one — it is an
/// index-locality decision, and the reason for it lives entirely in the database:
/// </para>
/// <list type="bullet">
///   <item>
///     A random UUIDv4 primary key scatters inserts uniformly across the B-tree. At the
///     planning ceiling of five million transactions a day, that means page splits,
///     random I/O on a working set far larger than cache, and WAL amplification from
///     full-page writes. It is a measurable cost, not a theoretical one.
///   </item>
///   <item>
///     A time-ordered UUIDv7 appends to the right-hand edge of the index instead, which
///     is the access pattern PostgreSQL is happiest with.
///   </item>
/// </list>
/// <para>
/// None of that is something the Domain should have an opinion about, so
/// <c>Transaction.Initiate</c> takes the identifier rather than minting one. This
/// interface is what makes that separation real instead of decorative: without it, the
/// Application layer would simply call <c>Guid.NewGuid()</c> and the extra parameter
/// would buy nothing.
/// </para>
/// <para>
/// <b>The identifier is never supplied by a channel.</b> Callers of the API provide a
/// <c>Reference</c> — their own identifier, unique per customer — and an
/// <c>Idempotency-Key</c>. Neither becomes our primary key. Letting a client choose a
/// primary key would allow resource-squatting and would turn the key space into
/// something an attacker can probe. See docs/security-review.md.
/// </para>
/// </remarks>
public interface ITransactionIdGenerator
{
    /// <summary>
    /// A new, unique, non-guessable identifier that sorts by creation time in the
    /// database's ordering.
    /// </summary>
    Guid NewId();
}
