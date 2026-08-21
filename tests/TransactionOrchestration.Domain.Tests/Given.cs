using TransactionOrchestration.Domain.Transactions;
using TransactionOrchestration.Domain.ValueObjects;

namespace TransactionOrchestration.Domain.Tests;

/// <summary>
/// Builders that put a transaction into a given state by walking the real public API.
/// </summary>
/// <remarks>
/// There is deliberately no back door here — no reflection, no internal setter, no
/// "just construct it in state X" shortcut. If a state cannot be reached by legal
/// transitions then it is not reachable in production either, and a test that reached
/// it by force would be asserting against a situation that cannot occur.
/// <para>
/// That constraint is why <see cref="ReversalPairIn"/> returns a pair: a reversal only
/// exists alongside the payment that created it, and its state is only ever changed
/// through that payment.
/// </para>
/// </remarks>
internal static class Given
{
    /// <summary>Fixed instant. The domain never reads the clock, so tests need not either.</summary>
    public static readonly DateTimeOffset At = new(2026, 1, 15, 9, 30, 0, TimeSpan.Zero);

    private static int _referenceCounter;

    public static AuditContext Context(
        Channel channel = Channel.MobileBanking,
        string actor = "channel-user-42",
        string correlationId = "corr-00000001",
        DateTimeOffset? occurredAt = null,
        string? reason = null,
        IReadOnlyDictionary<string, string>? metadata = null) =>
        AuditContext.Create(actor, channel, correlationId, occurredAt ?? At, reason, metadata);

    public static Money Amount(decimal amount = 1000.00m, Currency? currency = null) =>
        Money.Create(amount, currency ?? Currency.Ngn);

    public static TransactionReference Reference() =>
        TransactionReference.Create($"REF-{Interlocked.Increment(ref _referenceCounter):D8}");

    public static CustomerId Customer(string value = "CUST-000001") => CustomerId.Create(value);

    public static Transaction Payment(
        Money? amount = null,
        Channel channel = Channel.MobileBanking,
        CustomerId? customer = null,
        AuditContext? context = null) =>
        Transaction.Initiate(
            Guid.NewGuid(),
            customer ?? Customer(),
            Reference(),
            amount ?? Amount(),
            channel,
            context ?? Context());

    /// <summary>Drives a fresh payment into <paramref name="status"/> by legal transitions.</summary>
    public static Transaction PaymentIn(TransactionStatus status)
    {
        var payment = Payment();

        switch (status)
        {
            case TransactionStatus.Pending:
                break;

            case TransactionStatus.Successful:
                payment.MarkSucceeded(Context());
                break;

            case TransactionStatus.Failed:
                payment.MarkFailed(Context());
                break;

            case TransactionStatus.Indeterminate:
                payment.MarkOutcomeUncertain(Context());
                break;

            case TransactionStatus.ReversalPending:
                payment.MarkSucceeded(Context());
                payment.InitiateReversal(Guid.NewGuid(), Reference(), payment.Amount, Context());
                break;

            case TransactionStatus.Reversed:
                payment.MarkSucceeded(Context());
                var reversal = payment.InitiateReversal(Guid.NewGuid(), Reference(), payment.Amount, Context());
                payment.RecordReversalOutcome(reversal, SettlementOutcome.Succeeded, Context());
                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(status), status, "No legal path reaches this state for a payment.");
        }

        return payment;
    }

    /// <summary>
    /// A payment and its reversal, with the reversal in <paramref name="reversalStatus"/>
    /// and the payment in whichever state the cascade rule puts it.
    /// </summary>
    public static (Transaction Payment, Transaction Reversal) ReversalPairIn(TransactionStatus reversalStatus)
    {
        var payment = PaymentIn(TransactionStatus.Successful);
        var reversal = payment.InitiateReversal(Guid.NewGuid(), Reference(), payment.Amount, Context());

        switch (reversalStatus)
        {
            case TransactionStatus.Pending:
                break;

            case TransactionStatus.Successful:
                payment.RecordReversalOutcome(reversal, SettlementOutcome.Succeeded, Context());
                break;

            case TransactionStatus.Failed:
                payment.RecordReversalOutcome(reversal, SettlementOutcome.Failed, Context());
                break;

            case TransactionStatus.Indeterminate:
                payment.RecordReversalOutcome(reversal, SettlementOutcome.Uncertain, Context());
                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(reversalStatus),
                    reversalStatus,
                    "No legal path reaches this state for a reversal.");
        }

        return (payment, reversal);
    }
}
