using FluentAssertions;
using TransactionOrchestration.Domain.Exceptions;
using TransactionOrchestration.Domain.Transactions;
using Xunit;

namespace TransactionOrchestration.Domain.Tests.Transactions;

/// <summary>
/// Asserts that real entities honour the transition table: every legal transition is
/// accepted, every illegal one throws.
/// </summary>
/// <remarks>
/// <para>
/// <b>What this proves, and what it does not.</b> It proves the entity refuses what the
/// table forbids. It does not prove the table is right —
/// <see cref="TransactionStateMachineTests"/> does that, against a hand-written
/// specification. The two together are what make the pair meaningful; either alone is
/// half an argument.
/// </para>
/// <para>
/// <b>On coverage.</b> Only transitions the public API can express are attempted. There
/// is no method that says "move to Pending", so <c>Failed -&gt; Pending</c> cannot be
/// attempted and is not tested here — it is unreachable by construction, which is a
/// stronger guarantee than a test. The targets exercised are those an outside caller
/// could actually ask for.
/// </para>
/// <para>
/// For reversals the refusal sometimes comes from the payment's ownership guard rather
/// than from the reversal's own table. That is still the system correctly refusing, and
/// it is called out here rather than papered over.
/// </para>
/// </remarks>
public sealed class TransactionTransitionTests
{
    /// <summary>Targets a caller can name directly on a payment.</summary>
    private static readonly TransactionStatus[] AttemptablePaymentTargets =
    [
        TransactionStatus.Successful,
        TransactionStatus.Failed,
        TransactionStatus.Indeterminate,
        TransactionStatus.ReversalPending,
    ];

    /// <summary>Targets expressible through <c>RecordReversalOutcome</c>.</summary>
    private static readonly TransactionStatus[] AttemptableReversalTargets =
    [
        TransactionStatus.Successful,
        TransactionStatus.Failed,
        TransactionStatus.Indeterminate,
    ];

    public static TheoryData<TransactionStatus, TransactionStatus> PaymentAttempts()
    {
        var data = new TheoryData<TransactionStatus, TransactionStatus>();

        foreach (var from in Enum.GetValues<TransactionStatus>().Where(s => s != TransactionStatus.Unspecified))
        {
            foreach (var to in AttemptablePaymentTargets)
            {
                data.Add(from, to);
            }
        }

        return data;
    }

    public static TheoryData<TransactionStatus, TransactionStatus> ReversalAttempts()
    {
        var data = new TheoryData<TransactionStatus, TransactionStatus>();

        // A reversal is only ever constructible in these four states.
        TransactionStatus[] reachable =
        [
            TransactionStatus.Pending,
            TransactionStatus.Successful,
            TransactionStatus.Failed,
            TransactionStatus.Indeterminate,
        ];

        foreach (var from in reachable)
        {
            foreach (var to in AttemptableReversalTargets)
            {
                data.Add(from, to);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(PaymentAttempts))]
    public void A_payment_accepts_exactly_the_transitions_the_state_machine_allows(
        TransactionStatus from,
        TransactionStatus to)
    {
        var payment = Given.PaymentIn(from);
        var isLegal = TransactionStateMachine.IsTransitionAllowed(TransactionType.Payment, from, to);

        var attempt = () => AttemptOnPayment(payment, to);

        if (isLegal)
        {
            attempt.Should().NotThrow();
            payment.Status.Should().Be(to);
        }
        else
        {
            attempt.Should().Throw<DomainException>(
                "moving a payment from {0} to {1} is not a legal transition", from, to);
            payment.Status.Should().Be(from, "a refused transition must leave the state untouched");
        }
    }

    [Theory]
    [MemberData(nameof(ReversalAttempts))]
    public void A_reversal_accepts_exactly_the_transitions_the_state_machine_allows(
        TransactionStatus from,
        TransactionStatus to)
    {
        var (payment, reversal) = Given.ReversalPairIn(from);
        var isLegal = TransactionStateMachine.IsTransitionAllowed(TransactionType.Reversal, from, to);

        var attempt = () => payment.RecordReversalOutcome(reversal, OutcomeFor(to), Given.Context());

        if (isLegal)
        {
            attempt.Should().NotThrow();
            reversal.Status.Should().Be(to);
        }
        else
        {
            attempt.Should().Throw<DomainException>(
                "moving a reversal from {0} to {1} is not a legal transition", from, to);
            reversal.Status.Should().Be(from);
        }
    }

    [Fact]
    public void A_reversals_status_cannot_be_changed_directly()
    {
        // The cascade rule depends on this. If MarkSucceeded worked on a reversal, the
        // reversal could reach a terminal state while its payment sat in ReversalPending
        // forever — the exact stranding the cascade exists to prevent.
        var (_, reversal) = Given.ReversalPairIn(TransactionStatus.Pending);

        var markSucceeded = () => reversal.MarkSucceeded(Given.Context());
        var markFailed = () => reversal.MarkFailed(Given.Context());
        var markUncertain = () => reversal.MarkOutcomeUncertain(Given.Context());

        markSucceeded.Should().Throw<InvalidStateTransitionException>()
            .WithMessage("*RecordReversalOutcome*", "the refusal must say what to call instead");
        markFailed.Should().Throw<InvalidStateTransitionException>();
        markUncertain.Should().Throw<InvalidStateTransitionException>();

        reversal.Status.Should().Be(TransactionStatus.Pending);
    }

    [Theory]
    [InlineData(TransactionStatus.Failed)]
    [InlineData(TransactionStatus.Reversed)]
    public void A_terminal_payment_refuses_every_further_change(TransactionStatus terminal)
    {
        var payment = Given.PaymentIn(terminal);

        payment.IsTerminal.Should().BeTrue();

        foreach (var target in AttemptablePaymentTargets)
        {
            var attempt = () => AttemptOnPayment(payment, target);
            attempt.Should().Throw<DomainException>();
        }

        payment.Status.Should().Be(terminal);
    }

    [Fact]
    public void Settling_an_already_settled_payment_throws_rather_than_succeeding_silently()
    {
        // A duplicated settlement callback is a real event, not a hypothetical. It must
        // be refused loudly: quietly re-applying it would rewrite UpdatedAt and append a
        // second audit entry describing a transition that did not happen.
        var payment = Given.PaymentIn(TransactionStatus.Successful);

        var again = () => payment.MarkSucceeded(Given.Context());

        again.Should().Throw<InvalidStateTransitionException>()
            .Which.FromStatus.Should().Be(TransactionStatus.Successful);
    }

    [Fact]
    public void An_indeterminate_payment_can_be_resolved_in_either_direction()
    {
        var resolvedSuccessful = Given.PaymentIn(TransactionStatus.Indeterminate);
        resolvedSuccessful.MarkSucceeded(Given.Context(Channel.Internal, actor: "reconciliation-sweep"));
        resolvedSuccessful.Status.Should().Be(TransactionStatus.Successful);

        var resolvedFailed = Given.PaymentIn(TransactionStatus.Indeterminate);
        resolvedFailed.MarkFailed(Given.Context(Channel.Internal, actor: "reconciliation-sweep"));
        resolvedFailed.Status.Should().Be(TransactionStatus.Failed);
    }

    private static void AttemptOnPayment(Transaction payment, TransactionStatus target)
    {
        switch (target)
        {
            case TransactionStatus.Successful:
                payment.MarkSucceeded(Given.Context());
                break;

            case TransactionStatus.Failed:
                payment.MarkFailed(Given.Context());
                break;

            case TransactionStatus.Indeterminate:
                payment.MarkOutcomeUncertain(Given.Context());
                break;

            case TransactionStatus.ReversalPending:
                payment.InitiateReversal(Guid.NewGuid(), Given.Reference(), payment.Amount, Given.Context());
                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(target), target, "Not a target a caller can name directly.");
        }
    }

    private static SettlementOutcome OutcomeFor(TransactionStatus target) => target switch
    {
        TransactionStatus.Successful => SettlementOutcome.Succeeded,
        TransactionStatus.Failed => SettlementOutcome.Failed,
        TransactionStatus.Indeterminate => SettlementOutcome.Uncertain,
        _ => throw new ArgumentOutOfRangeException(nameof(target), target, null),
    };
}
