using TransactionOrchestration.Domain.Exceptions;

namespace TransactionOrchestration.Domain.ValueObjects;

/// <summary>
/// A strictly positive amount in a known currency.
/// </summary>
/// <remarks>
/// <para>
/// Amounts are never passed around as bare decimals. A decimal has no currency, so
/// nothing stops a 1,000 NGN transaction being compared against, or reversed by, 1,000
/// USD — and the compiler will not say a word. Bundling the two makes that comparison
/// a type error instead of an incident.
/// </para>
/// <para>
/// Equality is value equality over <i>both</i> members, which is what makes the
/// reversal rule a one-line check: a reversal matches its original when
/// <c>reversal.Amount == original.Amount</c>. Currency mismatch and amount mismatch are
/// the same test, so neither can be implemented and the other forgotten.
/// </para>
/// </remarks>
public sealed record Money
{
    private Money(decimal amount, Currency currency)
    {
        Amount = amount;
        Currency = currency;
    }

    public decimal Amount { get; }

    public Currency Currency { get; }

    /// <summary>
    /// Creates an amount, rejecting anything that is not a payable sum of money.
    /// </summary>
    /// <exception cref="DomainValidationException">
    /// The amount is zero or negative, or has more decimal places than the currency
    /// permits.
    /// </exception>
    public static Money Create(decimal amount, Currency currency)
    {
        ArgumentNullException.ThrowIfNull(currency);

        // Strictly positive. A zero-value transaction is not a cheap edge case to
        // permit "just in case": it has no meaning to settle, no meaning to reverse,
        // and it would sit in the ledger looking like a bug in something upstream.
        if (amount <= 0m)
        {
            throw new DomainValidationException(
                $"Amount must be greater than zero, but was {amount}.")
            {
                PropertyName = nameof(Amount),
            };
        }

        // Scale is a correctness concern, not a formatting one. 100.999 NGN cannot be
        // debited; something would have to round it, and silently rounding someone
        // else's money is exactly the behaviour an auditor asks about.
        if (decimal.Round(amount, currency.DecimalPlaces) != amount)
        {
            throw new DomainValidationException(
                $"{currency.Code} permits {currency.DecimalPlaces} decimal place(s), " +
                $"but {amount} has more.")
            {
                PropertyName = nameof(Amount),
            };
        }

        return new Money(amount, currency);
    }

    /// <summary>Convenience overload for callers holding a raw currency code.</summary>
    public static Money Create(decimal amount, string currencyCode) =>
        Create(amount, Currency.FromCode(currencyCode));

    public override string ToString() =>
        $"{Amount.ToString($"F{Currency.DecimalPlaces}", System.Globalization.CultureInfo.InvariantCulture)} {Currency.Code}";
}
