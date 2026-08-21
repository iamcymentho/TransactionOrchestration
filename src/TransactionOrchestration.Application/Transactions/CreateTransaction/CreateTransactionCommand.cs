using TransactionOrchestration.Domain.Transactions;

namespace TransactionOrchestration.Application.Transactions.CreateTransaction;

/// <summary>
/// A request to accept a new payment.
/// </summary>
/// <remarks>
/// Primitive-typed on purpose. This is the boundary where untrusted input arrives; turning
/// a string into a <c>CustomerId</c> or a decimal into <c>Money</c> is a validation step,
/// and it happens inside the handler where a failure can be reported properly. Typing the
/// command with value objects would push construction — and therefore the first
/// opportunity to fail — into the caller, which is the API layer.
/// <para>
/// <see cref="Actor"/> and <see cref="CorrelationId"/> are ambient request facts supplied
/// by the API, not fields a channel sends in the body.
/// </para>
/// </remarks>
public sealed record CreateTransactionCommand
{
    public required string CustomerId { get; init; }

    public required string Reference { get; init; }

    public required decimal Amount { get; init; }

    public required string Currency { get; init; }

    public required Channel Channel { get; init; }

    /// <summary>Who is acting. Becomes the audit entry's actor.</summary>
    public required string Actor { get; init; }

    public required string CorrelationId { get; init; }
}
