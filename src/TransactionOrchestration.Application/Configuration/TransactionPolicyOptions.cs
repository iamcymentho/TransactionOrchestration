using TransactionOrchestration.Domain.Transactions;
using TransactionOrchestration.Domain.ValueObjects;

namespace TransactionOrchestration.Application.Configuration;

/// <summary>
/// Which currencies and channels this deployment currently accepts.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is the configurable half of a deliberate split.</b> The <i>universe</i> of
/// currencies lives in the domain, because a currency carries a minor-unit rule and the
/// domain cannot validate an amount in a currency it has never been told about. What
/// configuration controls is which subset of that universe is open for business today.
/// </para>
/// <para>
/// So NGN can be switched off without a code change — an operational decision, made
/// operationally. CHF cannot be switched on without adding its scale rule to
/// <see cref="Currency"/> — a code change, because it is one.
/// </para>
/// <para>
/// Channels work the same way: suspending agency banking during an incident is
/// configuration, adding a sixth channel is integration work.
/// </para>
/// <para>
/// An empty list means "everything the domain supports", so a deployment that has no
/// opinion does not have to restate the defaults and then drift from them.
/// </para>
/// </remarks>
public sealed class TransactionPolicyOptions
{
    public const string SectionName = "TransactionPolicy";

    /// <summary>ISO 4217 codes. Empty means every currency the domain supports.</summary>
    public IReadOnlyList<string> EnabledCurrencies { get; init; } = [];

    /// <summary>Channel names. Empty means every channel the domain supports.</summary>
    public IReadOnlyList<string> EnabledChannels { get; init; } = [];

    /// <summary>
    /// Upper bound on a single transaction, in the transaction's own currency.
    /// </summary>
    /// <remarks>
    /// Not a domain rule — the domain has no opinion about how large a payment may be, and
    /// a limit that varies by deployment, customer segment or regulator is policy by
    /// definition. Zero disables the check.
    /// </remarks>
    public decimal MaximumAmount { get; init; }

    /// <summary>How long a completed idempotency record is replayable.</summary>
    public TimeSpan IdempotencyRetention { get; init; } = TimeSpan.FromHours(24);

    /// <summary>
    /// How long an in-flight reservation is honoured before another attempt may reclaim it.
    /// </summary>
    /// <remarks>
    /// Bounds the poisoned-key case: a reservation that commits and then has its process
    /// die during settlement would otherwise block that key forever. Should comfortably
    /// exceed the settlement timeout, or a slow-but-healthy request could have its key
    /// stolen by a retry while it is still working.
    /// </remarks>
    public TimeSpan IdempotencyReservationLease { get; init; } = TimeSpan.FromSeconds(30);

    public bool IsCurrencyEnabled(Currency currency) =>
        EnabledCurrencies.Count == 0 ||
        EnabledCurrencies.Any(code => string.Equals(code, currency.Code, StringComparison.OrdinalIgnoreCase));

    public bool IsChannelEnabled(Channel channel) =>
        EnabledChannels.Count == 0 ||
        EnabledChannels.Any(name => string.Equals(name, channel.ToString(), StringComparison.OrdinalIgnoreCase));

    public IEnumerable<string> DescribeEnabledCurrencies() =>
        EnabledCurrencies.Count == 0 ? Currency.All.Select(c => c.Code) : EnabledCurrencies;

    public IEnumerable<string> DescribeEnabledChannels() =>
        EnabledChannels.Count == 0
            ? Enum.GetNames<Channel>().Where(name => name != nameof(Channel.Unspecified))
            : EnabledChannels;
}
