using FluentAssertions;
using FluentAssertions.Execution;
using TransactionOrchestration.Domain.Transactions;
using Xunit;

namespace TransactionOrchestration.Domain.Tests.Transactions;

/// <summary>
/// Asserts that the audit trail cannot be skipped and that it fully reconstructs how a
/// transaction reached its current state.
/// </summary>
public sealed class AuditTrailTests
{
    public static TheoryData<TransactionStatus> EveryReachablePaymentState() =>
        new()
        {
            TransactionStatus.Pending,
            TransactionStatus.Successful,
            TransactionStatus.Failed,
            TransactionStatus.Indeterminate,
            TransactionStatus.ReversalPending,
            TransactionStatus.Reversed,
        };

    [Fact]
    public void Creating_a_transaction_records_where_it_came_from()
    {
        var payment = Given.Payment();

        payment.AuditEntries.Should().ContainSingle();

        var entry = payment.AuditEntries[0];

        using var _ = new AssertionScope();
        entry.FromStatus.Should().BeNull("creation is not a transition out of anything");
        entry.ToStatus.Should().Be(TransactionStatus.Pending);
        entry.TransactionId.Should().Be(payment.Id);
    }

    [Theory]
    [MemberData(nameof(EveryReachablePaymentState))]
    public void The_audit_trail_reconstructs_the_current_status(TransactionStatus status)
    {
        // The strongest available proof that no transition skipped its audit entry.
        //
        // If any state change were ever applied without appending an entry, the chain
        // below would break: some entry's FromStatus would not equal the previous
        // entry's ToStatus, or the final ToStatus would not equal the live status. This
        // holds without needing to know which methods exist, so a transition method
        // added later is covered the moment it appears on a path to some state.
        var payment = Given.PaymentIn(status);
        var entries = payment.AuditEntries;

        using var _ = new AssertionScope();

        entries.Should().NotBeEmpty();
        entries[0].FromStatus.Should().BeNull("the first entry is always creation");
        entries[0].ToStatus.Should().Be(TransactionStatus.Pending);

        for (var i = 1; i < entries.Count; i++)
        {
            entries[i].FromStatus.Should().Be(
                entries[i - 1].ToStatus,
                "audit entry {0} must continue from where entry {1} left off", i, i - 1);
        }

        entries[^1].ToStatus.Should().Be(
            payment.Status, "the trail must end at the status the transaction is actually in");
    }

    [Fact]
    public void Each_transition_appends_exactly_one_entry()
    {
        var payment = Given.Payment();
        payment.AuditEntries.Should().HaveCount(1, "creation");

        payment.MarkSucceeded(Given.Context());
        payment.AuditEntries.Should().HaveCount(2);

        var reversal = payment.InitiateReversal(
            Guid.NewGuid(), Given.Reference(), payment.Amount, Given.Context());
        payment.AuditEntries.Should().HaveCount(3);
        reversal.AuditEntries.Should().HaveCount(1, "the reversal records its own creation");

        payment.RecordReversalOutcome(reversal, SettlementOutcome.Succeeded, Given.Context());
        payment.AuditEntries.Should().HaveCount(4);
        reversal.AuditEntries.Should().HaveCount(2);
    }

    [Fact]
    public void A_refused_transition_writes_no_entry()
    {
        var payment = Given.PaymentIn(TransactionStatus.Failed);
        var before = payment.AuditEntries.Count;

        var attempt = () => payment.MarkSucceeded(Given.Context());
        attempt.Should().Throw<Exception>();

        payment.AuditEntries.Should().HaveCount(before,
            "an attempt that was refused did not happen, and must not appear to have happened");
    }

    [Fact]
    public void An_entry_carries_everything_needed_to_answer_who_did_this_and_why()
    {
        var metadata = new Dictionary<string, string>
        {
            ["downstreamReference"] = "CBS-99887766",
            ["declineCode"] = "51",
        };

        var context = Given.Context(
            channel: Channel.AgencyBanking,
            actor: "agent-00417",
            correlationId: "corr-abcdef01",
            occurredAt: Given.At.AddMinutes(5),
            reason: "Insufficient funds",
            metadata: metadata);

        var payment = Given.Payment();
        payment.MarkFailed(context);

        var entry = payment.AuditEntries[^1];

        using var _ = new AssertionScope();
        entry.FromStatus.Should().Be(TransactionStatus.Pending);
        entry.ToStatus.Should().Be(TransactionStatus.Failed);
        entry.Actor.Should().Be("agent-00417");
        entry.Channel.Should().Be(Channel.AgencyBanking);
        entry.CorrelationId.Should().Be("corr-abcdef01");
        entry.Reason.Should().Be("Insufficient funds");
        entry.OccurredAt.Should().Be(Given.At.AddMinutes(5));
        entry.Metadata.Should().BeEquivalentTo(metadata);
    }

    [Fact]
    public void The_transition_channel_can_differ_from_the_channel_that_created_the_transaction()
    {
        // A mobile-banking payment reconciled by the worker: the transaction stays
        // MobileBanking, the reconciliation entry is Internal. Collapsing these would
        // make it impossible to tell a customer action from a system action.
        var payment = Given.Payment(channel: Channel.MobileBanking);
        payment.MarkOutcomeUncertain(Given.Context(Channel.MobileBanking));
        payment.MarkSucceeded(Given.Context(Channel.Internal, actor: "reconciliation-sweep"));

        payment.Channel.Should().Be(Channel.MobileBanking);
        payment.AuditEntries[^1].Channel.Should().Be(Channel.Internal);
        payment.AuditEntries[^1].Actor.Should().Be("reconciliation-sweep");
    }

    [Fact]
    public void Status_cannot_be_written_from_outside_the_aggregate()
    {
        // Cheap guard against the change that would quietly dismantle everything above:
        // making the setter public so that some service can "just fix" a status.
        var setter = typeof(Transaction).GetProperty(nameof(Transaction.Status))!.SetMethod;

        setter.Should().NotBeNull();
        setter!.IsPublic.Should().BeFalse(
            "every status change must go through the method that also writes the audit entry");
    }

    [Fact]
    public void The_audit_collection_cannot_be_mutated_by_a_caller()
    {
        // Declaring a property as IReadOnlyList<T> proves nothing on its own: if the
        // aggregate hands back its backing List<T>, a caller casts it to ICollection<T>
        // and appends an entry describing a transition that never happened. This test
        // performs that exact cast and requires it to fail.
        var payment = Given.PaymentIn(TransactionStatus.Successful);
        var entries = payment.AuditEntries;
        var forged = payment.AuditEntries[0];

        entries.Should().BeAssignableTo<ICollection<TransactionAuditEntry>>();
        ((ICollection<TransactionAuditEntry>)entries).IsReadOnly.Should().BeTrue();

        var tamper = () => ((ICollection<TransactionAuditEntry>)entries).Add(forged);
        tamper.Should().Throw<NotSupportedException>();

        payment.AuditEntries.Should().HaveCount(2);
    }

    [Fact]
    public void UpdatedAt_follows_the_last_transition_and_CreatedAt_does_not_move()
    {
        var created = Given.At;
        var settled = Given.At.AddSeconds(2);

        var payment = Given.Payment(context: Given.Context(occurredAt: created));
        payment.MarkSucceeded(Given.Context(occurredAt: settled));

        payment.CreatedAt.Should().Be(created);
        payment.UpdatedAt.Should().Be(settled);
    }
}
