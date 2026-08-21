using TransactionOrchestration.Domain.Common;
using TransactionOrchestration.Domain.Exceptions;
using TransactionOrchestration.Domain.Transactions.Events;
using TransactionOrchestration.Domain.ValueObjects;

namespace TransactionOrchestration.Domain.Transactions;

/// <summary>
/// A payment or a reversal. The aggregate root, and the only place a transaction's
/// status can change.
/// </summary>
/// <remarks>
/// <para>
/// <b>Audit cannot be skipped.</b> <see cref="Status"/> has a private setter and is
/// assigned in exactly one place: <see cref="TransitionTo"/>. That method validates the
/// transition, sets the status, appends the audit entry and raises the domain event, in
/// that order, with no way to do any one of them alone. Every public transition method
/// funnels through it. This is the structural guarantee the brief asks for — not a
/// convention that a reviewer has to police, but the absence of any other code path.
/// </para>
/// <para>
/// <b>Payments and reversals share this type</b> because they share a table, per
/// ADR-0003. They do not share a lifecycle: see <see cref="TransactionStateMachine"/>.
/// </para>
/// </remarks>
public sealed class Transaction : AggregateRoot
{
    private readonly List<TransactionAuditEntry> _auditEntries = [];

    private Transaction(
        Guid id,
        TransactionType type,
        CustomerId customerId,
        TransactionReference reference,
        Money amount,
        Channel channel,
        Guid? originalTransactionId,
        AuditContext context)
    {
        Id = id;
        Type = type;
        CustomerId = customerId;
        Reference = reference;
        Amount = amount;
        Channel = channel;
        OriginalTransactionId = originalTransactionId;
        Status = TransactionStatus.Pending;
        CreatedAt = context.OccurredAt;
        UpdatedAt = context.OccurredAt;

        // Creation is audited here, in the constructor, for the same reason transitions
        // are audited inside TransitionTo: so that a transaction cannot exist without
        // the entry that says where it came from. FromStatus is null — creation is not
        // a transition, but it is the first thing anyone reading the trail wants.
        AppendAuditEntry(from: null, to: TransactionStatus.Pending, context);
    }

    /// <summary>
    /// Required by the ORM for materialisation. This is the single concession the
    /// domain makes to persistence, and it introduces no dependency — EF Core needs a
    /// parameterless constructor it can call, not a reference to itself.
    /// </summary>
    private Transaction()
    {
        CustomerId = null!;
        Reference = null!;
        Amount = null!;
    }

    public TransactionType Type { get; private set; }

    public CustomerId CustomerId { get; private set; }

    /// <summary>Caller-supplied identifier, unique per customer.</summary>
    public TransactionReference Reference { get; private set; }

    public Money Amount { get; private set; }

    /// <summary>The channel this transaction was created through.</summary>
    public Channel Channel { get; private set; }

    /// <summary>
    /// Assigned only by <see cref="TransitionTo"/>. If you are reading this looking for
    /// somewhere else that writes it, there isn't one, and adding one would silently
    /// remove the audit guarantee.
    /// </summary>
    public TransactionStatus Status { get; private set; }

    /// <summary>
    /// Set only on a <see cref="TransactionType.Reversal"/>, pointing at the payment it
    /// reverses. Null on payments.
    /// </summary>
    public Guid? OriginalTransactionId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>
    /// The append-only trail, newest last.
    /// </summary>
    /// <remarks>
    /// Wrapped rather than returned directly. Declaring the property as
    /// <see cref="IReadOnlyList{T}"/> while handing back the backing <c>List&lt;T&gt;</c>
    /// is not read-only at all — a caller can cast it to <c>ICollection&lt;T&gt;</c> and
    /// append an entry describing a transition that never happened. The wrapper makes
    /// that cast throw.
    /// </remarks>
    public IReadOnlyList<TransactionAuditEntry> AuditEntries => _auditEntries.AsReadOnly();

    /// <summary>True when no transition leads out of the current state.</summary>
    public bool IsTerminal => TransactionStateMachine.IsTerminal(Type, Status);

    /// <summary>
    /// Creates a payment in <see cref="TransactionStatus.Pending"/>.
    /// </summary>
    /// <param name="id">
    /// Supplied by the caller rather than generated here. Identifier strategy is a
    /// persistence concern — index locality at 1.8 billion rows a year argues for a
    /// time-ordered UUID, and that decision belongs in phase 3, not in the domain.
    /// </param>
    public static Transaction Initiate(
        Guid id,
        CustomerId customerId,
        TransactionReference reference,
        Money amount,
        Channel channel,
        AuditContext context)
    {
        ArgumentNullException.ThrowIfNull(customerId);
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(amount);
        ArgumentNullException.ThrowIfNull(context);

        var transaction = new Transaction(
            id,
            TransactionType.Payment,
            customerId,
            reference,
            amount,
            channel,
            originalTransactionId: null,
            context);

        transaction.RaiseDomainEvent(new TransactionInitiated(transaction, context));
        return transaction;
    }

    /// <summary>Settlement confirmed. <c>Pending | Indeterminate -&gt; Successful</c>.</summary>
    public void MarkSucceeded(AuditContext context)
    {
        RequirePayment(nameof(MarkSucceeded));
        TransitionTo(TransactionStatus.Successful, context, static (t, c) => new TransactionSucceeded(t, c));
    }

    /// <summary>Settlement refused. <c>Pending | Indeterminate -&gt; Failed</c>.</summary>
    public void MarkFailed(AuditContext context)
    {
        RequirePayment(nameof(MarkFailed));
        TransitionTo(TransactionStatus.Failed, context, static (t, c) => new TransactionFailed(t, c));
    }

    /// <summary>
    /// Settlement gave no answer. <c>Pending -&gt; Indeterminate</c>.
    /// </summary>
    /// <remarks>
    /// There is no path from here back to Pending. The only way out is reconciliation
    /// resolving it to Successful or Failed. Retrying the debit out of this state is how
    /// a customer gets charged twice, so the state machine does not offer the edge.
    /// </remarks>
    public void MarkOutcomeUncertain(AuditContext context)
    {
        RequirePayment(nameof(MarkOutcomeUncertain));
        TransitionTo(TransactionStatus.Indeterminate, context, static (t, c) => new TransactionOutcomeUncertain(t, c));
    }

    /// <summary>
    /// Creates the reversal for this payment and moves this payment to
    /// <see cref="TransactionStatus.ReversalPending"/>, in one call.
    /// </summary>
    /// <param name="amountToReverse">
    /// The amount the caller asked to reverse. It must equal this payment's amount
    /// exactly — partial reversals are not supported. Taking it as a parameter rather
    /// than assuming it is what makes that rule enforceable: a channel sending 500
    /// against a 1,000 payment gets a refusal, where copying the original's amount
    /// silently would quietly reverse the full 1,000 instead.
    /// </param>
    /// <returns>The reversal, in <see cref="TransactionStatus.Pending"/>.</returns>
    /// <exception cref="ReversalNotPermittedException">
    /// This is a reversal, or it is not Successful, or the amount does not match.
    /// </exception>
    public Transaction InitiateReversal(
        Guid reversalId,
        TransactionReference reversalReference,
        Money amountToReverse,
        AuditContext context)
    {
        ArgumentNullException.ThrowIfNull(reversalReference);
        ArgumentNullException.ThrowIfNull(amountToReverse);
        ArgumentNullException.ThrowIfNull(context);

        if (Type is not TransactionType.Payment)
        {
            throw new ReversalNotPermittedException(
                "A reversal cannot itself be reversed.")
            {
                Reason = ReversalRefusalReason.OriginalIsAReversal,
            };
        }

        if (Status is not TransactionStatus.Successful)
        {
            throw new ReversalNotPermittedException(
                $"Only a Successful transaction may be reversed, but this one is {Status}.")
            {
                Reason = ReversalRefusalReason.OriginalNotSuccessful,
            };
        }

        // Money equality covers amount AND currency, so a currency mismatch cannot be
        // implemented separately and then forgotten.
        if (amountToReverse != Amount)
        {
            throw new ReversalNotPermittedException(
                $"A reversal must match the original exactly. Original is {Amount}, " +
                $"requested {amountToReverse}. Partial reversals are not supported.")
            {
                Reason = ReversalRefusalReason.AmountDoesNotMatchOriginal,
            };
        }

        // The reversal carries THIS payment's Money instance, not the caller's. They
        // compare equal, but decimal keeps its scale: 1000.0 and 1000.00 are equal and
        // would persist differently. The stored reversal is byte-identical to what it
        // reverses.
        var reversal = new Transaction(
            reversalId,
            TransactionType.Reversal,
            CustomerId,
            reversalReference,
            Amount,
            context.Channel,
            originalTransactionId: Id,
            context);

        reversal.RaiseDomainEvent(new TransactionInitiated(reversal, context));

        TransitionTo(TransactionStatus.ReversalPending, context, static (t, c) => new ReversalInitiated(t, c));

        return reversal;
    }

    /// <summary>
    /// Records what happened to this payment's reversal, moving both rows.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is the only way a reversal's status changes,</b> and that is deliberate.
    /// The rule is: <i>a payment leaves ReversalPending only when its reversal reaches a
    /// terminal state.</i>
    /// </para>
    /// <list type="bullet">
    ///   <item><c>Succeeded</c> — reversal to Successful, payment to Reversed.</item>
    ///   <item><c>Failed</c> — reversal to Failed, payment back to Successful, so it can be reversed again.</item>
    ///   <item><c>Uncertain</c> — reversal to Indeterminate, payment stays in ReversalPending.</item>
    /// </list>
    /// <para>
    /// Expressing it as one rule on one method, rather than as two independent updates,
    /// is what makes the third case safe. A reversal that times out leaves the payment
    /// parked until reconciliation resolves the reversal — at which point this same
    /// method runs again with a definite outcome and the payment cascades. There is no
    /// separate "sweep stranded parents" path to get wrong, because the parent's
    /// movement is a consequence of the reversal's, never an independent decision.
    /// </para>
    /// <para>
    /// <see cref="MarkSucceeded"/> and friends refuse to run on a reversal precisely so
    /// that this cascade cannot be bypassed.
    /// </para>
    /// </remarks>
    /// <exception cref="ReversalNotPermittedException">
    /// <paramref name="reversal"/> does not belong to this payment.
    /// </exception>
    /// <exception cref="InvalidStateTransitionException">
    /// This payment is not in <see cref="TransactionStatus.ReversalPending"/>, or the
    /// reversal has already reached a terminal state.
    /// </exception>
    public void RecordReversalOutcome(
        Transaction reversal,
        SettlementOutcome outcome,
        AuditContext context)
    {
        ArgumentNullException.ThrowIfNull(reversal);
        ArgumentNullException.ThrowIfNull(context);

        if (Type is not TransactionType.Payment)
        {
            throw new ReversalNotPermittedException("Only a payment can own a reversal.")
            {
                Reason = ReversalRefusalReason.OriginalIsAReversal,
            };
        }

        // Ownership is checked before anything else so that a mismatched pair reports
        // the mismatch rather than whichever downstream rule happens to trip first.
        if (reversal.Type is not TransactionType.Reversal ||
            reversal.OriginalTransactionId != Id ||
            reversal.CustomerId != CustomerId)
        {
            throw new ReversalNotPermittedException(
                $"Transaction {reversal.Id} is not a reversal of transaction {Id}.")
            {
                Reason = ReversalRefusalReason.ReversalDoesNotBelongToOriginal,
            };
        }

        if (reversal.Amount != Amount)
        {
            throw new ReversalNotPermittedException(
                $"Reversal {reversal.Id} is for {reversal.Amount} but the original is {Amount}.")
            {
                Reason = ReversalRefusalReason.AmountDoesNotMatchOriginal,
            };
        }

        if (Status is not TransactionStatus.ReversalPending)
        {
            throw InvalidStateTransitionException.For(Type, Status, TransactionStatus.Reversed);
        }

        switch (outcome)
        {
            case SettlementOutcome.Succeeded:
                reversal.TransitionTo(
                    TransactionStatus.Successful, context, static (t, c) => new TransactionSucceeded(t, c));
                TransitionTo(
                    TransactionStatus.Reversed, context, static (t, c) => new TransactionReversed(t, c));
                break;

            case SettlementOutcome.Failed:
                reversal.TransitionTo(
                    TransactionStatus.Failed, context, static (t, c) => new TransactionFailed(t, c));
                TransitionTo(
                    TransactionStatus.Successful, context, static (t, c) => new ReversalFailed(t, c));
                break;

            case SettlementOutcome.Uncertain:
                // Only the reversal moves. The payment stays in ReversalPending until
                // reconciliation gives a definite answer and this method runs again.
                reversal.TransitionTo(
                    TransactionStatus.Indeterminate, context, static (t, c) => new TransactionOutcomeUncertain(t, c));
                break;

            default:
                throw new DomainValidationException(
                    $"'{outcome}' is not a settlement outcome this domain recognises.")
                {
                    PropertyName = nameof(outcome),
                };
        }
    }

    /// <summary>
    /// Validates, applies, audits and announces a state change. The single point at
    /// which <see cref="Status"/> is written.
    /// </summary>
    /// <param name="raiseEvent">
    /// Not optional. Taking the event as a required parameter means a transition cannot
    /// be added later that changes state and audits it but forgets to tell anyone —
    /// which would leave the outbox silently out of step with the ledger.
    /// </param>
    private void TransitionTo(
        TransactionStatus to,
        AuditContext context,
        Func<Transaction, AuditContext, IDomainEvent> raiseEvent)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TransactionStateMachine.IsTransitionAllowed(Type, Status, to))
        {
            throw InvalidStateTransitionException.For(Type, Status, to);
        }

        var from = Status;
        Status = to;
        UpdatedAt = context.OccurredAt;

        AppendAuditEntry(from, to, context);
        RaiseDomainEvent(raiseEvent(this, context));
    }

    private void AppendAuditEntry(TransactionStatus? from, TransactionStatus to, AuditContext context) =>
        _auditEntries.Add(new TransactionAuditEntry(Id, from, to, context));

    private void RequirePayment(string methodName)
    {
        if (Type is TransactionType.Reversal)
        {
            throw new InvalidStateTransitionException(
                $"{methodName} cannot be called on a reversal. A reversal's status is changed " +
                $"only through {nameof(RecordReversalOutcome)} on the payment it reverses, so that " +
                $"the payment always moves with it.")
            {
                TransactionType = Type,
                FromStatus = Status,
            };
        }
    }
}
