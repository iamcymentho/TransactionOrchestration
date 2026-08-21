using FluentAssertions;
using TransactionOrchestration.Domain.Transactions;
using Xunit;

namespace TransactionOrchestration.Domain.Tests.Transactions;

/// <summary>
/// Asserts the transition table itself against an independently written specification.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this test exists separately from the entity tests.</b> A test that asks
/// <see cref="TransactionStateMachine"/> which transitions are legal and then checks
/// that <c>Transaction</c> agrees proves only that the entity consults the table. It
/// would pass just as happily if the table were wrong.
/// </para>
/// <para>
/// So the expected transitions below are written out by hand, from the specification,
/// with no reference to the production table. If someone adds an edge to
/// <c>TransactionStateMachine</c> — say, <c>Indeterminate -&gt; Pending</c>, to "retry
/// the debit" — this test fails and makes them come here and argue for it.
/// </para>
/// </remarks>
public sealed class TransactionStateMachineTests
{
    /// <summary>
    /// The specification, restated. Every state of every type appears exactly once, so
    /// a new status cannot be added without a deliberate decision recorded here.
    /// </summary>
    private static readonly Dictionary<(TransactionType Type, TransactionStatus From), TransactionStatus[]> Expected =
        new()
        {
            // --- Payments -------------------------------------------------------
            [(TransactionType.Payment, TransactionStatus.Pending)] =
                [TransactionStatus.Successful, TransactionStatus.Failed, TransactionStatus.Indeterminate],

            // Reconciliation resolves to a definite answer. No edge back to Pending:
            // re-attempting a debit out of Indeterminate is a second debit.
            [(TransactionType.Payment, TransactionStatus.Indeterminate)] =
                [TransactionStatus.Successful, TransactionStatus.Failed],

            [(TransactionType.Payment, TransactionStatus.Successful)] =
                [TransactionStatus.ReversalPending],

            // The cascade. Reversed when the reversal succeeds; back to Successful when
            // it fails, so that a failed reversal does not strand the payment.
            [(TransactionType.Payment, TransactionStatus.ReversalPending)] =
                [TransactionStatus.Reversed, TransactionStatus.Successful],

            [(TransactionType.Payment, TransactionStatus.Failed)] = [],
            [(TransactionType.Payment, TransactionStatus.Reversed)] = [],

            // --- Reversals ------------------------------------------------------
            [(TransactionType.Reversal, TransactionStatus.Pending)] =
                [TransactionStatus.Successful, TransactionStatus.Failed, TransactionStatus.Indeterminate],

            [(TransactionType.Reversal, TransactionStatus.Indeterminate)] =
                [TransactionStatus.Successful, TransactionStatus.Failed],

            // Both terminal. A reversal is never reversed.
            [(TransactionType.Reversal, TransactionStatus.Successful)] = [],
            [(TransactionType.Reversal, TransactionStatus.Failed)] = [],

            // Not reachable for a reversal at all.
            [(TransactionType.Reversal, TransactionStatus.ReversalPending)] = [],
            [(TransactionType.Reversal, TransactionStatus.Reversed)] = [],
        };

    public static TheoryData<TransactionType, TransactionStatus> EveryTypeAndStatus()
    {
        var data = new TheoryData<TransactionType, TransactionStatus>();

        foreach (var type in RealTypes)
        {
            foreach (var status in RealStatuses)
            {
                data.Add(type, status);
            }
        }

        return data;
    }

    private static IEnumerable<TransactionType> RealTypes =>
        Enum.GetValues<TransactionType>().Where(t => t != TransactionType.Unspecified);

    private static IEnumerable<TransactionStatus> RealStatuses =>
        Enum.GetValues<TransactionStatus>().Where(s => s != TransactionStatus.Unspecified);

    [Theory]
    [MemberData(nameof(EveryTypeAndStatus))]
    public void The_transition_table_matches_the_specification(
        TransactionType type,
        TransactionStatus from)
    {
        var actual = TransactionStateMachine.AllowedTransitionsFrom(type, from);

        Expected.Should().ContainKey((type, from),
            "the specification must state what is legal from every state of every type");

        actual.Should().BeEquivalentTo(Expected[(type, from)]);
    }

    [Fact]
    public void The_specification_covers_every_type_and_status_combination()
    {
        // Guards the test above: if a seventh status were added and nobody added a row
        // to Expected, the theory would still pass for the six it knows about.
        var required = from type in RealTypes
                       from status in RealStatuses
                       select (type, status);

        Expected.Keys.Should().BeEquivalentTo(required);
    }

    [Theory]
    [InlineData(TransactionType.Payment, TransactionStatus.Failed)]
    [InlineData(TransactionType.Payment, TransactionStatus.Reversed)]
    [InlineData(TransactionType.Reversal, TransactionStatus.Successful)]
    [InlineData(TransactionType.Reversal, TransactionStatus.Failed)]
    public void Terminal_states_have_no_way_out(TransactionType type, TransactionStatus status)
    {
        TransactionStateMachine.IsTerminal(type, status).Should().BeTrue();
    }

    [Theory]
    [InlineData(TransactionType.Payment, TransactionStatus.Pending)]
    [InlineData(TransactionType.Payment, TransactionStatus.Successful)]
    [InlineData(TransactionType.Payment, TransactionStatus.Indeterminate)]
    [InlineData(TransactionType.Payment, TransactionStatus.ReversalPending)]
    [InlineData(TransactionType.Reversal, TransactionStatus.Pending)]
    [InlineData(TransactionType.Reversal, TransactionStatus.Indeterminate)]
    public void Non_terminal_states_have_a_way_out(TransactionType type, TransactionStatus status)
    {
        TransactionStateMachine.IsTerminal(type, status).Should().BeFalse();
    }

    [Fact]
    public void Indeterminate_never_leads_back_to_Pending_for_either_type()
    {
        // Called out on its own because it is the single most costly edge someone could
        // add by accident. "The debit timed out, so try it again" reads as helpful and
        // charges the customer twice.
        foreach (var type in RealTypes)
        {
            TransactionStateMachine
                .IsTransitionAllowed(type, TransactionStatus.Indeterminate, TransactionStatus.Pending)
                .Should().BeFalse("a timed-out debit is resolved by reconciliation, never by retrying it");
        }
    }

    [Fact]
    public void A_reversal_can_never_reach_the_reversal_specific_states()
    {
        foreach (var from in RealStatuses)
        {
            var allowed = TransactionStateMachine.AllowedTransitionsFrom(TransactionType.Reversal, from);

            allowed.Should().NotContain(TransactionStatus.ReversalPending);
            allowed.Should().NotContain(TransactionStatus.Reversed);
        }
    }
}
