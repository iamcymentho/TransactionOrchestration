namespace TransactionOrchestration.Domain.Exceptions;

/// <summary>
/// Base for every rule this domain enforces.
/// </summary>
/// <remarks>
/// The three subclasses exist because they map to three different HTTP responses, and
/// deciding which one applies is a domain judgement, not a controller's:
/// <list type="bullet">
///   <item><see cref="DomainValidationException"/> — the input could never be valid. 400.</item>
///   <item><see cref="InvalidStateTransitionException"/> — valid input, wrong moment. 409.</item>
///   <item><see cref="ReversalNotPermittedException"/> — valid input, reversal rule says no. 422.</item>
/// </list>
/// </remarks>
public abstract class DomainException : Exception
{
    protected DomainException()
    {
    }

    protected DomainException(string message)
        : base(message)
    {
    }

    protected DomainException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
