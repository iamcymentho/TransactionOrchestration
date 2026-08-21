using TransactionOrchestration.Domain.Transactions;

namespace TransactionOrchestration.Domain.Exceptions;

/// <summary>
/// An attempt was made to move a transaction between two states that the state machine
/// does not connect.
/// </summary>
/// <remarks>
/// This is deliberately not modelled as a validation failure. "Settle a transaction
/// that has already been reversed" is not a malformed request — it is a well-formed
/// request arriving at the wrong moment, usually because of a retry or a race. The
/// distinction matters at the edge: 409 tells a channel "your view of this transaction
/// is stale, re-read it", where 400 would tell it "your payload is wrong", which is
/// false and sends the integrator looking in the wrong place.
/// </remarks>
public sealed class InvalidStateTransitionException : DomainException
{
    public InvalidStateTransitionException()
    {
    }

    public InvalidStateTransitionException(string message)
        : base(message)
    {
    }

    public InvalidStateTransitionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public TransactionType TransactionType { get; init; }

    public TransactionStatus FromStatus { get; init; }

    public TransactionStatus ToStatus { get; init; }

    internal static InvalidStateTransitionException For(
        TransactionType type,
        TransactionStatus from,
        TransactionStatus to) =>
        new($"A {type} transaction cannot move from {from} to {to}.")
        {
            TransactionType = type,
            FromStatus = from,
            ToStatus = to,
        };
}
