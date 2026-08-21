namespace TransactionOrchestration.Domain.Exceptions;

/// <summary>
/// A reversal was requested that the reversal rules forbid — the original is not
/// successful, the original is itself a reversal, or the requested amount does not
/// match the original exactly.
/// </summary>
/// <remarks>
/// Separate from <see cref="InvalidStateTransitionException"/> because the reason
/// matters to whoever is reading the response. "This transaction cannot be reversed
/// because it failed" and "this transaction cannot be reversed because you asked to
/// reverse 500 of 1000" are both refusals, but only one of them is fixable by the
/// caller, and the caller needs to be told which.
/// </remarks>
public sealed class ReversalNotPermittedException : DomainException
{
    public ReversalNotPermittedException()
    {
    }

    public ReversalNotPermittedException(string message)
        : base(message)
    {
    }

    public ReversalNotPermittedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Machine-readable reason, surfaced as an RFC 7807 problem type.</summary>
    public ReversalRefusalReason Reason { get; init; }
}

/// <summary>
/// Why a reversal was refused. Every member here corresponds to a test in
/// <c>ReversalRuleTests</c>.
/// </summary>
public enum ReversalRefusalReason
{
    Unspecified = 0,

    /// <summary>Only a Successful transaction may be reversed.</summary>
    OriginalNotSuccessful = 1,

    /// <summary>A reversal cannot itself be reversed.</summary>
    OriginalIsAReversal = 2,

    /// <summary>Partial reversals are not supported; amount and currency must match.</summary>
    AmountDoesNotMatchOriginal = 3,

    /// <summary>The reversal presented does not belong to the transaction it was applied to.</summary>
    ReversalDoesNotBelongToOriginal = 4,
}
