using FluentAssertions;
using FluentAssertions.Execution;
using TransactionOrchestration.Domain.Exceptions;
using TransactionOrchestration.Domain.Transactions;
using TransactionOrchestration.Domain.ValueObjects;
using Xunit;

namespace TransactionOrchestration.Domain.Tests.Transactions;

/// <summary>
/// The reversal rules: who may be reversed, for how much, and how the payment follows
/// its reversal.
/// </summary>
public sealed class ReversalRuleTests
{
    [Theory]
    [InlineData(TransactionStatus.Pending)]
    [InlineData(TransactionStatus.Failed)]
    [InlineData(TransactionStatus.Indeterminate)]
    [InlineData(TransactionStatus.Reversed)]
    public void Only_a_successful_payment_may_be_reversed(TransactionStatus status)
    {
        var payment = Given.PaymentIn(status);

        var reverse = () => payment.InitiateReversal(
            Guid.NewGuid(), Given.Reference(), payment.Amount, Given.Context());

        reverse.Should().Throw<ReversalNotPermittedException>()
            .Which.Reason.Should().Be(ReversalRefusalReason.OriginalNotSuccessful);

        payment.Status.Should().Be(status, "a refused reversal must not disturb the payment");
    }

    [Fact]
    public void Reversing_an_Indeterminate_payment_is_refused_because_we_do_not_know_it_happened()
    {
        // Worth its own test rather than only a theory row. Reversing something that may
        // never have been debited would be a *credit* the bank cannot justify. The
        // Indeterminate row must first be reconciled to Successful, and then reversed.
        var payment = Given.PaymentIn(TransactionStatus.Indeterminate);

        var reverse = () => payment.InitiateReversal(
            Guid.NewGuid(), Given.Reference(), payment.Amount, Given.Context());

        reverse.Should().Throw<ReversalNotPermittedException>();

        // ...and after reconciliation resolves it, the reversal is allowed.
        payment.MarkSucceeded(Given.Context(Channel.Internal, actor: "reconciliation-sweep"));

        var afterReconciliation = () => payment.InitiateReversal(
            Guid.NewGuid(), Given.Reference(), payment.Amount, Given.Context());

        afterReconciliation.Should().NotThrow();
    }

    [Fact]
    public void A_reversal_cannot_itself_be_reversed()
    {
        var (_, reversal) = Given.ReversalPairIn(TransactionStatus.Successful);

        var reverseTheReversal = () => reversal.InitiateReversal(
            Guid.NewGuid(), Given.Reference(), reversal.Amount, Given.Context());

        reverseTheReversal.Should().Throw<ReversalNotPermittedException>()
            .Which.Reason.Should().Be(ReversalRefusalReason.OriginalIsAReversal);
    }

    [Fact]
    public void A_reversal_for_a_different_amount_is_refused()
    {
        var payment = Given.PaymentIn(TransactionStatus.Successful);
        var partial = Money.Create(500.00m, Currency.Ngn);

        var reverse = () => payment.InitiateReversal(
            Guid.NewGuid(), Given.Reference(), partial, Given.Context());

        reverse.Should().Throw<ReversalNotPermittedException>()
            .Which.Reason.Should().Be(ReversalRefusalReason.AmountDoesNotMatchOriginal);

        payment.Status.Should().Be(TransactionStatus.Successful);
    }

    [Fact]
    public void A_reversal_in_a_different_currency_is_refused_even_when_the_number_matches()
    {
        // Money equality covers amount and currency together, so this rule cannot be
        // implemented for one and forgotten for the other.
        var payment = Given.Payment(Given.Amount(1000.00m, Currency.Ngn));
        payment.MarkSucceeded(Given.Context());

        var sameNumberWrongCurrency = Money.Create(1000.00m, Currency.Usd);

        var reverse = () => payment.InitiateReversal(
            Guid.NewGuid(), Given.Reference(), sameNumberWrongCurrency, Given.Context());

        reverse.Should().Throw<ReversalNotPermittedException>()
            .Which.Reason.Should().Be(ReversalRefusalReason.AmountDoesNotMatchOriginal);
    }

    [Fact]
    public void Initiating_a_reversal_creates_a_linked_row_and_parks_the_payment()
    {
        var payment = Given.PaymentIn(TransactionStatus.Successful);
        var reversalId = Guid.NewGuid();
        var reversalReference = Given.Reference();

        var reversal = payment.InitiateReversal(
            reversalId, reversalReference, payment.Amount, Given.Context(Channel.InternetBanking));

        using var _ = new AssertionScope();

        reversal.Id.Should().Be(reversalId);
        reversal.Type.Should().Be(TransactionType.Reversal);
        reversal.Status.Should().Be(TransactionStatus.Pending);
        reversal.OriginalTransactionId.Should().Be(payment.Id);
        reversal.Reference.Should().Be(reversalReference, "a reversal is a financial record with its own reference");
        reversal.CustomerId.Should().Be(payment.CustomerId);
        reversal.Amount.Should().Be(payment.Amount);
        reversal.Channel.Should().Be(Channel.InternetBanking, "the reversal records the channel that asked for it");

        payment.Status.Should().Be(TransactionStatus.ReversalPending);
        payment.OriginalTransactionId.Should().BeNull("a payment does not point at anything");
    }

    // --- The cascade ------------------------------------------------------------

    [Fact]
    public void A_successful_reversal_moves_the_payment_to_Reversed()
    {
        var (payment, reversal) = Given.ReversalPairIn(TransactionStatus.Pending);

        payment.RecordReversalOutcome(reversal, SettlementOutcome.Succeeded, Given.Context());

        reversal.Status.Should().Be(TransactionStatus.Successful);
        payment.Status.Should().Be(TransactionStatus.Reversed);
    }

    [Fact]
    public void A_failed_reversal_restores_the_payment_so_it_can_be_reversed_again()
    {
        // This is the edge the original specification omitted. Without it the payment
        // stays in ReversalPending forever and every retry is refused by the *payment*,
        // not by the index — so the filtered index's `Status <> 'Failed'` filter, which
        // exists precisely to allow retries, would be defeated one layer up.
        var (payment, reversal) = Given.ReversalPairIn(TransactionStatus.Pending);

        payment.RecordReversalOutcome(reversal, SettlementOutcome.Failed, Given.Context());

        reversal.Status.Should().Be(TransactionStatus.Failed);
        payment.Status.Should().Be(TransactionStatus.Successful);

        var retry = () => payment.InitiateReversal(
            Guid.NewGuid(), Given.Reference(), payment.Amount, Given.Context());

        retry.Should().NotThrow("a failed reversal attempt must not permanently block a retry");
    }

    [Fact]
    public void An_uncertain_reversal_leaves_the_payment_parked_until_reconciliation()
    {
        var (payment, reversal) = Given.ReversalPairIn(TransactionStatus.Pending);

        payment.RecordReversalOutcome(reversal, SettlementOutcome.Uncertain, Given.Context());

        reversal.Status.Should().Be(TransactionStatus.Indeterminate);
        payment.Status.Should().Be(TransactionStatus.ReversalPending,
            "the payment cannot move until the reversal's outcome is known");
    }

    [Theory]
    [InlineData(SettlementOutcome.Succeeded, TransactionStatus.Successful, TransactionStatus.Reversed)]
    [InlineData(SettlementOutcome.Failed, TransactionStatus.Failed, TransactionStatus.Successful)]
    public void Reconciliation_resolves_an_uncertain_reversal_and_the_payment_then_cascades(
        SettlementOutcome resolvedOutcome,
        TransactionStatus expectedReversalStatus,
        TransactionStatus expectedPaymentStatus)
    {
        // The case the "sweep stranded parents" formulation misses: an Indeterminate
        // reversal resolving later. Because the payment's movement is expressed as a
        // consequence of the reversal's, the same method call handles it with no extra
        // path to get wrong.
        var (payment, reversal) = Given.ReversalPairIn(TransactionStatus.Indeterminate);

        payment.RecordReversalOutcome(
            reversal, resolvedOutcome, Given.Context(Channel.Internal, actor: "reconciliation-sweep"));

        reversal.Status.Should().Be(expectedReversalStatus);
        payment.Status.Should().Be(expectedPaymentStatus);
    }

    [Fact]
    public void A_reversal_belonging_to_a_different_payment_is_refused()
    {
        var (paymentA, _) = Given.ReversalPairIn(TransactionStatus.Pending);
        var (_, reversalOfB) = Given.ReversalPairIn(TransactionStatus.Pending);

        var apply = () => paymentA.RecordReversalOutcome(
            reversalOfB, SettlementOutcome.Succeeded, Given.Context());

        apply.Should().Throw<ReversalNotPermittedException>()
            .Which.Reason.Should().Be(ReversalRefusalReason.ReversalDoesNotBelongToOriginal);

        paymentA.Status.Should().Be(TransactionStatus.ReversalPending);
    }

    [Fact]
    public void Recording_an_outcome_against_a_payment_that_is_not_awaiting_reversal_is_refused()
    {
        var (payment, reversal) = Given.ReversalPairIn(TransactionStatus.Successful);

        // The payment is already Reversed; a duplicated settlement callback must not
        // re-apply the cascade.
        var again = () => payment.RecordReversalOutcome(
            reversal, SettlementOutcome.Succeeded, Given.Context());

        again.Should().Throw<InvalidStateTransitionException>();
        payment.Status.Should().Be(TransactionStatus.Reversed);
        reversal.Status.Should().Be(TransactionStatus.Successful);
    }
}
