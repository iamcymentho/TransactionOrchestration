using TransactionOrchestration.Domain.Exceptions;

namespace TransactionOrchestration.Domain.ValueObjects;

/// <summary>
/// An opaque identifier for a customer, owned by another system.
/// </summary>
/// <remarks>
/// There is no Customers table here and this service does not verify that the customer
/// exists — that is a different bounded context. What this type buys is the thing a
/// bare <c>string</c> cannot: <c>CustomerId</c> and <c>TransactionReference</c> are both
/// short strings that appear next to each other in every signature in this domain and
/// in the unique index that scopes one to the other. Swapping them compiles, and the
/// resulting bug is a uniqueness constraint silently enforcing the wrong thing.
/// </remarks>
public sealed record CustomerId
{
    /// <summary>Matches the column width chosen in phase 3.</summary>
    public const int MaxLength = 64;

    private CustomerId(string value) => Value = value;

    public string Value { get; }

    /// <exception cref="DomainValidationException">Empty, whitespace, or too long.</exception>
    public static CustomerId Create(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new DomainValidationException("Customer identifier is required.")
            {
                PropertyName = nameof(CustomerId),
            };
        }

        var trimmed = value.Trim();

        if (trimmed.Length > MaxLength)
        {
            throw new DomainValidationException(
                $"Customer identifier must be at most {MaxLength} characters, but was {trimmed.Length}.")
            {
                PropertyName = nameof(CustomerId),
            };
        }

        return new CustomerId(trimmed);
    }

    public override string ToString() => Value;
}
