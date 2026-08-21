using FluentAssertions;
using TransactionOrchestration.Domain.Common;
using TransactionOrchestration.Domain.Transactions;
using TransactionOrchestration.Domain.Transactions.Events;
using Xunit;

namespace TransactionOrchestration.Domain.Tests.Transactions;

/// <summary>
/// Domain events are raised by the same call that changes state and writes the audit
/// entry. Phase 9 turns each into an outbox row inside the same database transaction,
/// so an event that failed to be raised would be a state change the outside world never
/// hears about — silently, and only for that one code path.
/// </summary>
public sealed class DomainEventTests
{
    [Fact]
    public void Creating_a_payment_announces_it()
    {
        var payment = Given.Payment();

        payment.DomainEvents.Should().ContainSingle()
            .Which.Should().BeOfType<TransactionInitiated>();
    }

    [Fact]
    public void Every_state_change_raises_exactly_one_event()
    {
        var payment = Given.Payment();
        payment.DomainEvents.Should().HaveCount(1);

        payment.MarkSucceeded(Given.Context());
        payment.DomainEvents.Should().HaveCount(2);

        var reversal = payment.InitiateReversal(
            Guid.NewGuid(), Given.Reference(), payment.Amount, Given.Context());
        payment.DomainEvents.Should().HaveCount(3);
        reversal.DomainEvents.Should().HaveCount(1);

        payment.RecordReversalOutcome(reversal, SettlementOutcome.Succeeded, Given.Context());
        payment.DomainEvents.Should().HaveCount(4);
        reversal.DomainEvents.Should().HaveCount(2);
    }

    [Fact]
    public void The_event_count_always_matches_the_audit_entry_count()
    {
        // Both are produced by TransitionTo, which takes the event as a required
        // parameter. If the two ever diverge, someone has found a way to change state
        // outside that method — which is the thing the whole design forbids.
        foreach (var status in new[]
                 {
                     TransactionStatus.Pending,
                     TransactionStatus.Successful,
                     TransactionStatus.Failed,
                     TransactionStatus.Indeterminate,
                     TransactionStatus.ReversalPending,
                     TransactionStatus.Reversed,
                 })
        {
            var payment = Given.PaymentIn(status);

            payment.DomainEvents.Should().HaveCount(
                payment.AuditEntries.Count,
                "a transaction in {0} must announce exactly what it audited", status);
        }
    }

    [Fact]
    public void A_failed_reversal_does_not_announce_the_payment_as_newly_succeeded()
    {
        // The payment moves ReversalPending -> Successful, but "TransactionSucceeded"
        // would be a lie: it succeeded some time ago, and what just happened is that an
        // attempt to undo it failed. A channel showing "payment successful" here would
        // tell the customer the wrong story.
        var (payment, reversal) = Given.ReversalPairIn(TransactionStatus.Pending);

        // Only the events this operation raises are interesting. The payment already
        // carries a TransactionSucceeded from when it actually settled, and in
        // production ClearDomainEvents runs after each save, so a request never sees a
        // previous request's events.
        var alreadyRaised = payment.DomainEvents.Count;

        payment.RecordReversalOutcome(reversal, SettlementOutcome.Failed, Given.Context());

        var raisedNow = payment.DomainEvents.Skip(alreadyRaised).ToList();

        payment.Status.Should().Be(TransactionStatus.Successful);
        raisedNow.Should().ContainSingle().Which.Should().BeOfType<ReversalFailed>();
        raisedNow.Should().NotContain(e => e is TransactionSucceeded);
    }

    [Fact]
    public void A_successful_reversal_announces_both_rows_distinctly()
    {
        var (payment, reversal) = Given.ReversalPairIn(TransactionStatus.Pending);

        payment.RecordReversalOutcome(reversal, SettlementOutcome.Succeeded, Given.Context());

        payment.DomainEvents[^1].Should().BeOfType<TransactionReversed>();
        reversal.DomainEvents[^1].Should().BeOfType<TransactionSucceeded>();
    }

    [Fact]
    public void Event_types_are_stable_strings_not_CLR_type_names()
    {
        // Consumers outside this service must not be coupled to our assembly layout, and
        // a rename refactor must not silently change the contract on the wire.
        var payment = Given.PaymentIn(TransactionStatus.Reversed);

        payment.DomainEvents.Select(e => e.EventType).Should().Equal(
            "transaction.initiated.v1",
            "transaction.succeeded.v1",
            "transaction.reversal-initiated.v1",
            "transaction.reversed.v1");
    }

    [Fact]
    public void Every_event_carries_the_correlation_id_of_the_request_that_caused_it()
    {
        var payment = Given.Payment(context: Given.Context(correlationId: "corr-deadbeef"));
        payment.MarkSucceeded(Given.Context(correlationId: "corr-cafebabe"));

        payment.DomainEvents[0].CorrelationId.Should().Be("corr-deadbeef");
        payment.DomainEvents[1].CorrelationId.Should().Be("corr-cafebabe");
    }

    [Fact]
    public void Events_can_be_drained_once_they_are_in_the_outbox()
    {
        var payment = Given.PaymentIn(TransactionStatus.Successful);
        payment.DomainEvents.Should().NotBeEmpty();

        payment.ClearDomainEvents();

        payment.DomainEvents.Should().BeEmpty("a second save must not duplicate them");
        payment.AuditEntries.Should().NotBeEmpty("draining events must not touch the audit trail");
    }

    [Fact]
    public void The_event_collection_cannot_be_mutated_by_a_caller()
    {
        var payment = Given.Payment();
        var events = payment.DomainEvents;

        var tamper = () => ((ICollection<IDomainEvent>)events).Add(events[0]);

        tamper.Should().Throw<NotSupportedException>(
            "forging an integration event that no state change produced must not be possible");
    }
}
