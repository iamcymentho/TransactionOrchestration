using TransactionOrchestration.Domain.Exceptions;

namespace TransactionOrchestration.Domain.ValueObjects;

/// <summary>
/// The caller's own identifier for a transaction, unique per customer.
/// </summary>
/// <remarks>
/// <para>
/// This is a business constraint, not a transport one. A reference collision means a
/// <i>different</i> transaction is wearing a name that is already taken, which is a
/// 409 Conflict. It is not the same thing as an <c>Idempotency-Key</c> replay, and the
/// two are deliberately never conflated — see ADR-0004.
/// </para>
/// <para>
/// The character set is restricted rather than free-form. This value is written to a
/// unique index, echoed back in API responses, and included in log lines and audit
/// entries, so control characters, newlines and unbounded length are all worth
/// refusing at the door. A newline inside a reference is a log-injection primitive.
/// </para>
/// </remarks>
public sealed record TransactionReference
{
    public const int MaxLength = 64;
    public const int MinLength = 6;

    private TransactionReference(string value) => Value = value;

    public string Value { get; }

    /// <exception cref="DomainValidationException">
    /// Empty, outside the length bounds, or containing characters outside
    /// <c>[A-Za-z0-9-_]</c>.
    /// </exception>
    public static TransactionReference Create(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw Invalid("Transaction reference is required.");
        }

        var trimmed = value.Trim();

        if (trimmed.Length is < MinLength or > MaxLength)
        {
            throw Invalid(
                $"Transaction reference must be between {MinLength} and {MaxLength} " +
                $"characters, but was {trimmed.Length}.");
        }

        foreach (var character in trimmed)
        {
            if (!IsPermitted(character))
            {
                throw Invalid(
                    "Transaction reference may contain only letters, digits, hyphen and underscore.");
            }
        }

        return new TransactionReference(trimmed);
    }

    private static bool IsPermitted(char character) =>
        char.IsAsciiLetterOrDigit(character) || character is '-' or '_';

    private static DomainValidationException Invalid(string message) =>
        new(message) { PropertyName = nameof(TransactionReference) };

    public override string ToString() => Value;
}
