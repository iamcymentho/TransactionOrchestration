using TransactionOrchestration.Domain.Exceptions;

namespace TransactionOrchestration.Domain.ValueObjects;

/// <summary>
/// An ISO 4217 currency that this domain knows how to handle.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why the set lives here and not in configuration.</b> The brief calls for the
/// allowed currencies to be configurable. They are — but not entirely, and the split
/// is deliberate.
/// </para>
/// <para>
/// A currency is not just a label. It carries a minor-unit rule: NGN, USD, GBP and EUR
/// all have two decimal places, but JPY has none and KWD has three. Without that rule
/// the domain cannot decide whether an amount is well-formed, so it cannot accept a
/// currency it has never been told about. The <i>universe</i> of currencies therefore
/// lives in the domain.
/// </para>
/// <para>
/// What configuration controls is which subset of that universe a given deployment
/// accepts, enforced by the Application layer (phase 4). So NGN can be switched off
/// without a code change; CHF cannot be switched on without adding its minor-unit
/// rule here. That is the honest boundary, and it is the right one: "which currencies
/// does this bank transact in today" is policy, "how many decimal places does a naira
/// have" is not.
/// </para>
/// <para>
/// Modelled as a sealed class with static instances rather than a struct, because a
/// <c>default(Currency)</c> struct would have a null code and every consumer would
/// have to defend against a currency that is not a currency.
/// </para>
/// </remarks>
public sealed class Currency : IEquatable<Currency>
{
    /// <summary>Nigerian naira.</summary>
    public static readonly Currency Ngn = new("NGN", 2);

    /// <summary>United States dollar.</summary>
    public static readonly Currency Usd = new("USD", 2);

    /// <summary>Pound sterling.</summary>
    public static readonly Currency Gbp = new("GBP", 2);

    /// <summary>Euro.</summary>
    public static readonly Currency Eur = new("EUR", 2);

    private static readonly Dictionary<string, Currency> ByCode =
        new(StringComparer.Ordinal)
        {
            [Ngn.Code] = Ngn,
            [Usd.Code] = Usd,
            [Gbp.Code] = Gbp,
            [Eur.Code] = Eur,
        };

    private Currency(string code, int decimalPlaces)
    {
        Code = code;
        DecimalPlaces = decimalPlaces;
    }

    /// <summary>Uppercase ISO 4217 alphabetic code, e.g. <c>NGN</c>.</summary>
    public string Code { get; }

    /// <summary>Number of minor-unit digits this currency permits.</summary>
    public int DecimalPlaces { get; }

    /// <summary>Every currency the domain can handle, in declaration order.</summary>
    public static IReadOnlyCollection<Currency> All { get; } = [Ngn, Usd, Gbp, Eur];

    /// <summary>
    /// Resolves a currency code. Case-insensitive on input, because channels are
    /// inconsistent about it and rejecting "ngn" would be pedantry rather than safety.
    /// </summary>
    /// <exception cref="DomainValidationException">The code is not one we handle.</exception>
    public static Currency FromCode(string code)
    {
        if (!TryFromCode(code, out var currency))
        {
            throw new DomainValidationException(
                $"'{code}' is not a supported currency. Supported: {string.Join(", ", ByCode.Keys)}.")
            {
                PropertyName = nameof(Code),
            };
        }

        return currency;
    }

    public static bool TryFromCode(string? code, out Currency currency)
    {
        if (!string.IsNullOrWhiteSpace(code))
        {
            return ByCode.TryGetValue(code.Trim().ToUpperInvariant(), out currency!);
        }

        currency = null!;
        return false;
    }

    public bool Equals(Currency? other) =>
        other is not null && string.Equals(Code, other.Code, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as Currency);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Code);

    public override string ToString() => Code;

    public static bool operator ==(Currency? left, Currency? right) =>
        left is null ? right is null : left.Equals(right);

    public static bool operator !=(Currency? left, Currency? right) => !(left == right);
}
