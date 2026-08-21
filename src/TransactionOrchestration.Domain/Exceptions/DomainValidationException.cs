namespace TransactionOrchestration.Domain.Exceptions;

/// <summary>
/// A value object was handed something it can never accept — a zero amount, an
/// unsupported currency, an empty reference.
/// </summary>
/// <remarks>
/// The Application layer validates request payloads before the domain sees them, so in
/// normal operation this exception is not thrown. It is the backstop: it guarantees a
/// value object cannot exist in an invalid state regardless of which code path built
/// it, including code paths written later by someone who forgot the validator.
/// </remarks>
public sealed class DomainValidationException : DomainException
{
    public DomainValidationException()
    {
    }

    public DomainValidationException(string message)
        : base(message)
    {
    }

    public DomainValidationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>The field that failed, for RFC 7807 <c>errors</c> mapping.</summary>
    public string? PropertyName { get; init; }
}
